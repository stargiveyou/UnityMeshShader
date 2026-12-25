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
        static readonly List<Phase> s_Phases = new List<Phase>(); // 앞의 s_PhaseCount 개가 이번 카메라의 것, 나머지는 다시 쓸 것
        static int s_PhaseCount;
        static uint s_Id;

        /// <summary>함께 준비하는 패스들. 렌더 함수가 카메라의 기록이 끝난 뒤에 읽으므로 다음 카메라가 시작할 때 다시 쓴다.</summary>
        internal sealed class Phase
        {
            internal MeshletPassKind kind;
            internal RenderPassEvent passEvent;
            internal bool afterHiZ;
            internal bool issued;
            internal readonly List<IntPtr> draws = new List<IntPtr>(); // 준비할 드로우 (MeshletDrawParams, 이벤트 링)
            internal readonly List<MeshletRenderer.InstanceUpload> uploads = new List<MeshletRenderer.InstanceUpload>();
        }

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera).</summary>
        internal static void BeginCamera() => s_PhaseCount = 0;

        /// <summary>
        /// 패스 기록에서, 드로우 값을 다 정한 뒤: 드로우를 이번 카메라의 같은 단계에 넣는다. 반환 = 렌더 함수가 Issue 에 넘길 단계
        /// (모아서 준비할 드로우가 없거나 쓸 수 없으면 null → 그 패스는 예전처럼 자기 업로드만 넣는다). afterHiZ = HiZ 빌드 뒤의 2차 패스.
        /// </summary>
        internal static Phase Join(MeshletPassKind kind, RenderPassEvent passEvent, MeshletDrawList draws, in MeshletRenderer.InstanceUpload upload,
            bool afterHiZ = false)
        {
            if (!enabled || !MeshShaderNative.supportsPrepare)
                return null;
            using var cpu = MeshletCpu.Prepare.Auto();
            Phase phase = null;
            for (int i = 0; i < draws.Count; i++)
            {
                ref MeshletDrawParams p = ref draws[i];
                if (!NeedsPrepare(p))
                    continue;
                s_Id = s_Id >= k_MaxId ? 1u : s_Id + 1u; // 0 = 준비 없음
                p.cullFlags = (p.cullFlags & ((1u << k_IdShift) - 1u)) | s_Id << k_IdShift;
                phase ??= GetPhase(kind, passEvent, afterHiZ);
                phase.draws.Add(draws.Pointer(i));
            }
            if (phase != null && upload.handle > 0)
                phase.uploads.Add(upload);
            return phase;
        }

        static Phase GetPhase(MeshletPassKind kind, RenderPassEvent passEvent, bool afterHiZ)
        {
            for (int i = 0; i < s_PhaseCount; i++)
            {
                Phase p = s_Phases[i];
                if (p.kind == kind && p.passEvent == passEvent && p.afterHiZ == afterHiZ && !p.issued)
                    return p;
            }
            if (s_PhaseCount == s_Phases.Count)
                s_Phases.Add(new Phase());
            Phase phase = s_Phases[s_PhaseCount++];
            phase.kind = kind;
            phase.passEvent = passEvent;
            phase.afterHiZ = afterHiZ;
            phase.issued = false;
            phase.draws.Clear();
            phase.uploads.Clear();
            return phase;
        }

        /// <summary>Indirect 드로우와, HiZ 보류 meshlet 목록을 쓰는 드로우 (목록을 비우고 인자를 만드는 것도 모은다).</summary>
        static bool NeedsPrepare(in MeshletDrawParams p) =>
            p.instancingMode == (uint)MeshletInstancingMode.Indirect || p.hizMode >> MeshletDrawParams.k_HiZListIdShift != 0;

        /// <summary>
        /// 렌더 함수에서 드로우 앞에: 단계의 첫 패스면 단계 전체의 인스턴스 업로드와 준비를 이벤트로 넣고, 단계가 없으면 (null) 이 패스의 업로드를 넣는다
        /// (묶음을 쓰면 드로우와 함께 넘어가도록 events 에 더한다).
        /// </summary>
        internal static unsafe void Issue(CommandBuffer cmd, ref MeshletEventList events, Phase phase, in MeshletRenderer.InstanceUpload upload)
        {
            if (phase == null)
            {
                MeshletEvents.Upload(cmd, ref events, upload);
                return;
            }
            if (phase.issued)
                return;
            phase.issued = true;
            using var cpu = MeshletCpu.IssuePrepare.Auto();
            using (new ProfilingScope(cmd, s_Sampler))
            {
                var list = new MeshletEventList();
                foreach (var u in phase.uploads)
                    MeshletEvents.Upload(cmd, ref list, u);
                if (MeshletEvents.useLists)
                {
                    // 준비는 드로우의 대상 / 그림자 / URP 포인터를 읽지 않으므로, 뒤 패스가 아직 채우지 않은 드로우를 그대로 넘겨도 된다
                    foreach (IntPtr draw in phase.draws)
                        list.AddPrepare(draw);
                    list.Issue(cmd);
                    return;
                }
                // 예전 DLL: 드로우 사본의 연결 리스트 (뒤에서부터 쓴다). 준비에는 색 타깃이 필요 없어 colorBuffer 칸이 다음 사본을 가리킨다 (0 = 끝)
                IntPtr next = IntPtr.Zero;
                for (int i = phase.draws.Count - 1; i >= 0; i--)
                {
                    IntPtr copy = NativeEventRing.Write(*(MeshletDrawParams*)phase.draws[i]);
                    ((MeshletDrawParams*)copy)->colorBuffer = next;
                    next = copy;
                }
                cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.prepareEventId, next);
            }
        }
    }
}
