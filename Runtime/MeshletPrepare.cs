// 모아서 준비 (2026-12-25): 여러 렌더러의 Indirect 드로우를 그리기 전에 한꺼번에 컬링한다
//
// Indirect 드로우는 컬링 CS 가 만든 목록과 인자로 그린다. 드로우마다 컬링하면 컴퓨트 / 복사 / 상태 전환이 드로우 사이에 끼어 GPU 가 매번 앞 드로우가
// 끝나기를 기다린다 (드로우 하나에 수십 µs, HiZ 는 드로우를 셋으로 나누므로 세 번). 렌더러가 많으면 그리는 시간보다 이 대기가 길다.
//
// 그래서 카메라 안에서 같은 단계 (패스 종류 + 이벤트) 의 패스들을 묶어, 가장 먼저 실행되는 패스가 이벤트 하나로 모두 컬링하게 한다 (플러그인 PrepareDraws).
// HiZ 2차 패스는 HiZ 를 다시 만든 뒤에 컬링해야 하므로 1차와 이벤트가 같아도 다른 단계다.
//   기록 (RecordRenderGraph): 패스마다 드로우 값을 다 정한 뒤 Join → 드로우에 준비 번호가 붙는다 (cullFlags 의 8..31 비트).
//   실행: 단계의 첫 패스가 인스턴스 업로드와 준비 이벤트를 넣는다. 드로우는 자기 번호의 결과로 ExecuteIndirect 만 한다.
// 그림은 드로우마다 컬링할 때와 같다. 번호의 결과가 없으면 (버퍼를 못 만듦, 진단 플래그) 플러그인이 그 드로우를 예전처럼 스스로 컬링한다.

using System;
using System.Collections.Generic;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletPrepare
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 드로우마다 컬링한다 (비교 / 진단용).</summary>
        public static bool enabled = true;

        const int k_IdShift = 8;            // MeshletDrawParams.cullFlags 안의 준비 번호 (플러그인 kCullFlagIdShift)
        const uint k_MaxId = 0xFFFFFFu;

        static readonly ProfilingSampler s_Sampler = new ProfilingSampler("Meshlet Prepare");
        static readonly List<Phase> s_Phases = new List<Phase>(); // 이번 카메라
        static uint s_Id;

        /// <summary>함께 준비하는 패스들. 렌더 함수가 카메라의 기록이 끝난 뒤에 읽으므로 카메라마다 새로 만든다.</summary>
        internal sealed class Phase
        {
            internal MeshletPassKind kind;
            internal RenderPassEvent passEvent;
            internal bool afterHiZ;
            internal bool issued;
            internal readonly List<MeshletDrawParams[]> draws = new List<MeshletDrawParams[]>();
            internal readonly List<MeshletRenderer.InstanceUpload> uploads = new List<MeshletRenderer.InstanceUpload>();
        }

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera).</summary>
        internal static void BeginCamera() => s_Phases.Clear();

        /// <summary>
        /// 패스 기록에서, 드로우 값을 다 정한 뒤: 드로우를 이번 카메라의 같은 단계에 넣는다. 반환 = 렌더 함수가 Issue 에 넘길 단계
        /// (모아서 준비할 드로우가 없거나 쓸 수 없으면 null → 그 패스는 예전처럼 자기 업로드만 넣는다). afterHiZ = HiZ 빌드 뒤의 2차 패스.
        /// </summary>
        internal static Phase Join(MeshletPassKind kind, RenderPassEvent passEvent, MeshletDrawParams[] draws, in MeshletRenderer.InstanceUpload upload,
            bool afterHiZ = false)
        {
            if (!enabled || !MeshShaderNative.supportsPrepare)
                return null;
            using var cpu = MeshletCpu.Prepare.Auto();
            bool any = false;
            for (int i = 0; i < draws.Length; i++)
            {
                if (!NeedsPrepare(draws[i]))
                    continue;
                any = true;
                s_Id = s_Id >= k_MaxId ? 1u : s_Id + 1u; // 0 = 준비 없음
                draws[i].cullFlags = (draws[i].cullFlags & ((1u << k_IdShift) - 1u)) | s_Id << k_IdShift;
            }
            if (!any)
                return null;

            Phase phase = null;
            foreach (Phase p in s_Phases)
                if (p.kind == kind && p.passEvent == passEvent && p.afterHiZ == afterHiZ && !p.issued)
                    phase = p;
            if (phase == null)
            {
                phase = new Phase { kind = kind, passEvent = passEvent, afterHiZ = afterHiZ };
                s_Phases.Add(phase);
            }
            phase.draws.Add(draws);
            if (upload.handle > 0)
                phase.uploads.Add(upload);
            return phase;
        }

        /// <summary>Indirect 드로우와, HiZ 보류 meshlet 목록을 쓰는 드로우 (목록을 비우고 인자를 만드는 것도 모은다).</summary>
        static bool NeedsPrepare(in MeshletDrawParams p) =>
            p.instancingMode == (uint)MeshletInstancingMode.Indirect || p.hizMode >> MeshletDrawParams.k_HiZListIdShift != 0;

        /// <summary>렌더 함수에서 드로우 앞에: 단계의 첫 패스면 단계 전체의 인스턴스 업로드와 준비 이벤트를, 단계가 없으면 (null) 이 패스의 업로드를 넣는다.</summary>
        internal static void Issue(CommandBuffer cmd, Phase phase, in MeshletRenderer.InstanceUpload upload)
        {
            if (phase == null)
            {
                MeshShaderNative.IssueInstanceUpload(cmd, upload.handle, upload.seq);
                return;
            }
            if (phase.issued)
                return;
            phase.issued = true;
            using var cpu = MeshletCpu.IssuePrepare.Auto();
            using (new ProfilingScope(cmd, s_Sampler))
            {
                foreach (var u in phase.uploads)
                    MeshShaderNative.IssueInstanceUpload(cmd, u.handle, u.seq);
                // 드로우 사본의 연결 리스트 (뒤에서부터 쓴다). 준비에는 색 타깃이 필요 없어 colorBuffer 칸이 다음 사본을 가리킨다 (0 = 끝)
                IntPtr next = IntPtr.Zero;
                for (int i = phase.draws.Count - 1; i >= 0; i--)
                {
                    MeshletDrawParams[] draws = phase.draws[i];
                    for (int j = draws.Length - 1; j >= 0; j--)
                    {
                        if (!NeedsPrepare(draws[j]))
                            continue;
                        MeshletDrawParams p = draws[j];
                        p.colorBuffer = next;
                        next = NativeEventRing.Write(p);
                    }
                }
                cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.prepareEventId, next);
            }
        }
    }
}
