// 렌더러들의 패스 합치기 (2026-12-27): 카메라에서 같은 종류, 같은 이벤트의 패스를 하나로 모은다
//
// 렌더러마다 패스를 따로 넣으면 렌더러가 많을 때 드로우보다 패스가 더 비싸다. 메인 스레드는 패스마다 URP 의 정렬 / 단계별 훑기와 RenderGraph 의 기록, 컴파일,
// 실행을 거치고, 렌더 스레드는 패스마다 플러그인 이벤트 하나 (Unity 의 상태 정리 + 플러그인의 상태 요청과 다시 묶기) 를 치른다.
// 지금은 렌더러들이 넣으려는 패스를 받아 두었다가 (Enqueue), 종류와 이벤트가 같은 것이 둘 이상이면 함께 쓰는 패스 하나에 렌더러들을 모아 넣는다 (Flush).
// 그 패스가 렌더러마다 드로우를 만들어 이벤트 하나로 넘긴다. 혼자면 그 렌더러의 패스를 그대로 넣는다 (GPU 샘플러 이름도 렌더러의 것).
//
// 그리는 순서: 같은 종류 안에서는 렌더러들이 넣은 순서 그대로다 (투명은 배처가 정렬한 순서 — 이벤트가 같으면 예전에도 이어서 실행됐다).
// 다른 종류가 같은 이벤트에 있으면 예전에는 렌더러마다 번갈아 돌았고 (A 색, A 모션, B 색, B 모션), 지금은 MeshletPassStage 의 순서로 종류마다 모인다 (A 색, B 색, A 모션, B 모션).
// 뒤 종류가 앞 종류의 결과를 읽는 순서라서 (모션 벡터는 색 / 프리패스의 깊이에 테스트한다) 렌더러끼리 가리는 것까지 맞는다.
// 메인 스레드에서만 쓴다.

using System.Collections.Generic;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>패스 종류. 이벤트가 같으면 이 순서로 실행한다.</summary>
    internal enum MeshletPassStage { Shadow, DepthNormals, GBuffer, Color, Motion, Transparent, Count }

    /// <summary>meshlet 패스 공통: 그리는 렌더러들 (렌더러의 것은 자기 하나, 함께 쓰는 것은 카메라마다 MeshletPasses 가 채운다).</summary>
    internal abstract class MeshletStagePass : ScriptableRenderPass
    {
        public readonly MeshletPassStage stage;
        public readonly string samplerName;
        public readonly List<MeshletRenderer> owners = new List<MeshletRenderer>();
        /// <summary>ConfigureInput 에 넘길 값 (URP 는 넘긴 값을 읽는 멤버를 공개하지 않는다).</summary>
        public ScriptableRenderPassInput urpInput;

        /// <summary>owner = null 이면 함께 쓰는 패스.</summary>
        protected MeshletStagePass(MeshletPassStage stage, MeshletRenderer owner, string samplerName)
        {
            this.stage = stage;
            this.samplerName = samplerName;
            profilingSampler = new ProfilingSampler(samplerName);
            if (owner != null)
                owners.Add(owner);
        }
    }

    public static class MeshletPasses
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 렌더러마다 패스를 하나씩 넣는다 (비교 / 진단용, 렌더러마다의 GPU 시간을 볼 때).</summary>
        public static bool merge = true;

        sealed class Stage
        {
            public readonly List<MeshletStagePass> queued = new List<MeshletStagePass>(); // 이번 카메라에서 렌더러들이 넣은 자기 패스
            public readonly List<MeshletStagePass> shared = new List<MeshletStagePass>(); // 함께 쓰는 패스 (이벤트마다 하나, 카메라마다 다시 쓴다)
            public int used;
        }

        static readonly Stage[] s_Stages = CreateStages();
        static ScriptableRenderer s_Renderer;

        static Stage[] CreateStages()
        {
            var stages = new Stage[(int)MeshletPassStage.Count];
            for (int i = 0; i < stages.Length; i++)
                stages[i] = new Stage();
            return stages;
        }

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera). 앞 카메라의 패스는 모두 기록됐으므로 렌더러를 놓는다.</summary>
        internal static void BeginCamera()
        {
            s_Renderer = null;
            foreach (Stage s in s_Stages)
            {
                s.queued.Clear();
                for (int i = 0; i < s.used; i++)
                    s.shared[i].owners.Clear();
                s.used = 0;
            }
        }

        /// <summary>렌더러의 패스를 넣는다 (renderPassEvent, requiresIntermediateTexture, urpInput 을 정한 뒤). 실제로는 Flush 가 넣는다.</summary>
        internal static void Enqueue(ScriptableRenderer renderer, MeshletStagePass pass)
        {
            pass.ConfigureInput(pass.urpInput);
            if (!merge)
            {
                pass.owners[0].OnPassEnqueued(pass);
                renderer.EnqueuePass(pass);
                return;
            }
            s_Renderer = renderer;
            s_Stages[(int)pass.stage].queued.Add(pass);
        }

        /// <summary>
        /// 모든 렌더러가 패스를 넣은 뒤, 이 카메라의 공용 패스 (HiZ 빌드, 깊이 복사 등 — 같은 이벤트면 meshlet 패스 뒤에 돌아야 한다) 를 넣기 전.
        /// </summary>
        internal static void Flush()
        {
            if (s_Renderer == null)
                return;
            foreach (Stage s in s_Stages)
            {
                List<MeshletStagePass> queued = s.queued;
                for (int i = 0; i < queued.Count; i++)
                {
                    MeshletStagePass first = queued[i];
                    if (first == null)
                        continue; // 앞 패스와 함께 들어갔다
                    MeshletStagePass target = first;
                    for (int j = i + 1; j < queued.Count; j++)
                    {
                        MeshletStagePass other = queued[j];
                        if (other == null || other.renderPassEvent != first.renderPassEvent)
                            continue;
                        if (target == first)
                            Join(target = RentShared(s, first), first);
                        Join(target, other);
                        queued[j] = null;
                    }
                    if (target != first)
                        target.ConfigureInput(target.urpInput);
                    foreach (MeshletRenderer owner in target.owners)
                        owner.OnPassEnqueued(target);
                    s_Renderer.EnqueuePass(target);
                }
                queued.Clear();
            }
            s_Renderer = null;
        }

        static MeshletStagePass RentShared(Stage s, MeshletStagePass like)
        {
            if (s.used == s.shared.Count)
                s.shared.Add(MeshletRenderer.CreateSharedPass(like.stage));
            MeshletStagePass pass = s.shared[s.used++];
            pass.renderPassEvent = like.renderPassEvent;
            pass.requiresIntermediateTexture = false;
            pass.urpInput = ScriptableRenderPassInput.None;
            return pass;
        }

        static void Join(MeshletStagePass shared, MeshletStagePass own)
        {
            shared.owners.Add(own.owners[0]);
            shared.requiresIntermediateTexture |= own.requiresIntermediateTexture;
            shared.urpInput |= own.urpInput;
        }

        /// <summary>마지막 렌더러가 꺼질 때: 렌더러를 붙잡고 있지 않게 비운다.</summary>
        internal static void ReleaseAll() => BeginCamera();
    }
}
