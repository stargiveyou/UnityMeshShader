// HiZ 오클루전 컬링 (2026-11-27, Docs/CG-DEV-Study/Meshlet/dev-plan-4-hiz.md)
//
// Indirect (GPU 인스턴싱 Indirect / 배칭 그룹) 색 패스를 2 단계로 그린다 (Nanite 식 2-pass, 인스턴스 + meshlet 단위):
//   1차 (각 렌더러의 색 패스, hizMode Main): 컬링 CS 가 인스턴스 구를 "이전 프레임 HiZ + 그때의 viewProj" 로 판정 →
//        가려진 인스턴스는 그리지 않고 보류 목록에 (HiZ 가 아직 없으면 판정 없이 전부 그림).
//   HiZ 빌드 (이 클래스의 패스, 카메라당 1개): 1차까지 그린 카메라 깊이 (URP 불투명 + 1차 meshlet) → 플러그인 HiZ mip 피라미드.
//   2차 (이 클래스의 패스, 카메라당 1개, hizMode Post): 렌더러들의 1차 패스가 넘긴 기록 (2차 드로우 + 그림자 받기 / URP 값) 을
//        차례로 그린다 — 보류 목록만 이번 HiZ (이번 viewProj) 로 다시 판정해 보이는 것을 그림 (AS 도 meshlet 구를 이번 HiZ 로 판정).
//        → 결과 그림은 HiZ 를 끈 것과 같다 (판정이 보수적이고, 보류된 것은 2차가 다시 본다).
//        (처음에는 렌더러마다 2차 패스를 따로 넣었는데, 패스마다 그림자 받기 / URP 값을 다시 계산해 CPU +0.6 ms → 패스 1개로)
//   Meshlet 단위 (2026-12-24, meshletCulling): 1차 AS 도 살아남은 인스턴스의 meshlet 을 이전 프레임 HiZ 로 판정해 가려진 것을 보류 meshlet 목록에 →
//        2차 (hizMode List, 1차 드로우마다 1개) 가 이번 HiZ 로 다시 판정해 그린다. 목록은 플러그인이 카메라마다 가진 버퍼 1개를 1차 드로우들에 나눠 준다
//        (번호 = 카메라 안의 1차 드로우 순서). 자리가 없거나 가득 차면 1차가 바로 그린다.
//   Direct / 인스턴싱 끔 (2026-12-24): meshlet 단위로만 거른다. HiZ 빌드 비용이 이득을 지우는 경우가 많아 (Tests/hizMeshletGain.cs), Indirect 가 이미
//        HiZ 를 만드는 카메라에서만 함께 쓴다 (buildForDirect 로 바꿀 수 있다).
//   모션 벡터 패스 (hizMode Test): 이번 HiZ 로 판정만 (가려지면 버림).
// Deferred 카메라 (2026-12-24): G 버퍼에 그리는 렌더러가 참여하면 1차는 URP G 버퍼 패스 앞 (MeshletGBuffer.k_Event), HiZ 빌드와 2차는 그 뒤
//   (MeshletGBuffer.k_LateEvent — Deferred 조명 앞) 다. HiZ 는 카메라당 한 번만 만들므로 그 카메라에서 Forward 로 그리는 렌더러는 2 단계 대신
//   이미 만든 이번 HiZ 로 판정만 한다 (모션 벡터 패스와 같음).
// 참여: passEvent == k_Event (AfterRenderingOpaques) 이거나 G 버퍼에 그리는 렌더러의 Indirect 드로우 (프러스텀 밖 렌더러는 색 패스부터 없음). 같은 이벤트 안에서
//   URP 는 넣은 순서를 지키므로 [렌더러들의 1차 패스] → [HiZ 빌드] → [2차 패스] 순서가 된다 (MeshletBatcher.OnBeginCamera 가 이 순서로 넣는다).
// HiZ 는 카메라마다 플러그인 소유 텍스처 1개 (핸들). 빌드 번호 seq 로 "이번 프레임 HiZ" 를 확인한다 (같은 Unity 프레임에 여러 번
//   cam.Render() 해도 안전). 그림자 패스는 빛 시점이라 쓰지 않는다.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletHiZ
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 모든 렌더러가 HiZ 없이 그린다 (비교 / 진단용). 렌더러별로는 MeshletRenderer.occlusionCulling.</summary>
        public static bool enabled = true;

        /// <summary>1차 패스의 meshlet 단위 판정 (기본 켬). 끄면 인스턴스 단위로만 거르고 Direct / 인스턴싱 끔 드로우는 HiZ 를 쓰지 않는다 (비교 / 진단용).</summary>
        public static bool meshletCulling = true;

        /// <summary>
        /// Direct / 인스턴싱 끔 렌더러만 있는 카메라에서도 HiZ 를 만든다 (기본 끔: Indirect 가 HiZ 를 만드는 카메라에서만 함께 쓴다).
        /// 큰 단독 메시가 많이 가려지는 장면에서 켜 볼 만하지만, HiZ 빌드 비용이 이득보다 클 수 있다.
        /// </summary>
        public static bool buildForDirect = false;

        /// <summary>1차 패스가 meshlet 을 보류할 수 있는가 (스위치 + DLL).</summary>
        internal static bool meshletLists => meshletCulling && MeshShaderNative.supportsHiZMeshlets;

        /// <summary>HiZ 2 단계에 참여하는 Forward 색 패스 이벤트 (이 이벤트의 끝에서 HiZ 를 만든다).</summary>
        public const RenderPassEvent k_Event = RenderPassEvent.AfterRenderingOpaques;

        sealed class CameraState
        {
            public int handle;
            public uint seq;
        }

        /// <summary>렌더러의 1차 색 패스가 넘기는 2차 기록: 2차 드로우 (Post 모드) + 그 패스가 계산한 그림자 받기 / URP Lit 값.</summary>
        internal sealed class PostRecord
        {
            public MeshletDrawParams[] draws;
            public bool receive;
            public MeshletShadowReceiver receiver;
            public int shadowWidth, shadowHeight;
            public bool urp;
            public byte[] urpPerDraw;           // 렌더러의 UnityPerDraw 배열 (이 카메라를 다 그릴 때까지 그대로)
            public RenderTexture probeAtlas;
        }

        static readonly Dictionary<Camera, CameraState> s_Cameras = new Dictionary<Camera, CameraState>();
        static readonly List<PostRecord> s_Records = new List<PostRecord>();
        static readonly List<Camera> s_Dead = new List<Camera>();
        static Camera s_Camera;
        static CameraState s_State;
        static int s_Participants, s_GBufferParticipants;
        static uint s_ListId;
        static BuildPass s_BuildPass;
        static PostPass s_PostPass;
        static int s_PurgeCounter;

        /// <summary>지난 카메라에서 HiZ 2 단계에 참여한 렌더러 (배칭 그룹은 1) 수 (진단).</summary>
        public static int lastParticipantCount { get; private set; }

        /// <summary>진단: 카메라의 HiZ 핸들 (없으면 0).</summary>
        public static int GetHandle(Camera camera) => camera != null && s_Cameras.TryGetValue(camera, out var st) ? st.handle : 0;

        /// <summary>
        /// 이번 카메라의 HiZ 를 G 버퍼 단계에서 만드는가 (G 버퍼에 그리는 렌더러가 참여함). 패스 기록 시점에만 맞다 (모든 렌더러의 BeginCamera 뒤).
        /// true 면 나중에 그리는 Forward 색 패스는 2 단계로 나누지 않고 이번 HiZ 로 판정만 한다.
        /// </summary>
        internal static bool builtInGBufferStage => s_GBufferParticipants > 0;

        /// <summary>이번 카메라가 HiZ 를 만드는가 (참여한 렌더러가 있음). builtInGBufferStage 처럼 패스 기록 시점에만 맞다.</summary>
        internal static bool willBuild => s_Participants > 0;

        /// <summary>1차 드로우의 보류 meshlet 목록 번호 (카메라 안에서 1 부터).</summary>
        internal static uint NextListId() => ++s_ListId;

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera 의 처음): 이번 카메라의 빌드 번호를 정한다.</summary>
        internal static void BeginCamera(Camera camera)
        {
            s_Records.Clear();
            s_Participants = s_GBufferParticipants = 0;
            s_ListId = 0;
            s_Camera = null;
            s_State = null;
            if ((++s_PurgeCounter & 63) == 0)
                PurgeDeadCameras();
            if (!enabled || camera == null || !MeshShaderNative.supportsHiZ)
                return;
            if (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView)
                return;
            if (!s_Cameras.TryGetValue(camera, out var st))
            {
                int handle = MeshShaderNative.CreateHiZ();
                if (handle <= 0)
                    return;
                st = new CameraState { handle = handle };
                s_Cameras.Add(camera, st);
            }
            st.seq++;
            s_Camera = camera;
            s_State = st;
        }

        /// <summary>
        /// 렌더러가 이 카메라의 HiZ 2 단계에 참여 (렌더러 BeginCamera 가 1차 색 패스를 넣은 직후 — 바운드가 카메라 프러스텀 밖인 렌더러는
        /// 색 패스 자체를 넣지 않으므로 여기 오지 않는다). gbuffer = 1차를 G 버퍼에 그린다. 반환 = 참여 (handle / seq 를 드로우에 넣는다).
        /// build = false 면 HiZ 를 만들게 하지는 않고, 다른 렌더러가 만들 때만 쓴다 (쓸 수 있는지는 패스 기록 시점에 willBuild 로 확인).
        /// </summary>
        internal static bool TryJoin(Camera camera, bool gbuffer, bool build, out int handle, out uint seq)
        {
            handle = 0;
            seq = 0;
            if (s_State == null || camera != s_Camera)
                return false;
            if (build)
            {
                s_Participants++;
                if (gbuffer)
                    s_GBufferParticipants++;
            }
            handle = s_State.handle;
            seq = s_State.seq;
            return true;
        }

        /// <summary>렌더러의 1차 색 패스 (RecordRenderGraph) 가 2차 기록을 넘긴다. 이 카메라의 2차 패스가 기록 순서대로 그린다.</summary>
        internal static void AddPostRecord(Camera camera, PostRecord record)
        {
            if (camera == s_Camera && s_State != null && record?.draws != null && record.draws.Length > 0)
                s_Records.Add(record);
        }

        /// <summary>카메라의 모든 1차 패스를 넣은 뒤: HiZ 빌드 패스 → 2차 패스 (같은 이벤트, 이 순서).</summary>
        internal static void EndCamera(Camera camera)
        {
            lastParticipantCount = s_Participants;
            if (s_State == null || camera != s_Camera || s_Participants == 0)
                return;
            var data = camera.GetUniversalAdditionalCameraData();
            var renderer = data != null ? data.scriptableRenderer : null;
            if (renderer == null)
                return;
            RenderPassEvent evt = builtInGBufferStage ? MeshletGBuffer.k_LateEvent : k_Event;
            s_BuildPass ??= new BuildPass();
            s_BuildPass.Setup(s_State.handle, s_State.seq, evt);
            renderer.EnqueuePass(s_BuildPass);
            s_PostPass ??= new PostPass();
            s_PostPass.renderPassEvent = evt;
            renderer.EnqueuePass(s_PostPass);
        }

        /// <summary>모든 카메라 HiZ 해제 (마지막 렌더러가 꺼질 때).</summary>
        internal static void ReleaseAll()
        {
            foreach (var kv in s_Cameras)
                MeshShaderNative.ReleaseHiZ(kv.Value.handle);
            s_Cameras.Clear();
            s_Records.Clear();
            s_Participants = s_GBufferParticipants = 0;
            s_Camera = null;
            s_State = null;
        }

        static void PurgeDeadCameras()
        {
            s_Dead.Clear();
            foreach (var kv in s_Cameras)
                if (kv.Key == null)
                    s_Dead.Add(kv.Key);
            foreach (var c in s_Dead)
            {
                MeshShaderNative.ReleaseHiZ(s_Cameras[c].handle);
                s_Cameras.Remove(c);
            }
        }

        /// <summary>HiZ 빌드 패스: activeDepthTexture (1차 meshlet 까지 그린 카메라 깊이) → 플러그인 kEventHiZ.</summary>
        sealed class BuildPass : ScriptableRenderPass
        {
            int m_Handle;
            uint m_Seq;

            class PassData
            {
                public TextureHandle depth;
                public MeshletHiZEvent e;
            }

            public BuildPass()
            {
                profilingSampler = new ProfilingSampler("Meshlet HiZ Build");
            }

            public void Setup(int handle, uint seq, RenderPassEvent evt)
            {
                m_Handle = handle;
                m_Seq = seq;
                renderPassEvent = evt;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                // 1차 / 2차 색 패스와 같은 조건 (중간 텍스처, 단일 뷰). 빌드하지 않으면 번호가 맞지 않아 2차가 보류 전부를 그린다
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled || !resourceData.activeDepthTexture.IsValid())
                    return;
                using (var builder = renderGraph.AddUnsafePass<PassData>("Meshlet HiZ Build", out var passData, profilingSampler))
                {
                    passData.depth = resourceData.activeDepthTexture;
                    passData.e = new MeshletHiZEvent
                    {
                        handle = m_Handle,
                        seq = m_Seq,
                        // 색 패스 C.viewProj 와 같은 식 (MeshletRenderer.BuildConstants): 지터 포함, 중간 RT
                        viewProj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix(),
                    };
                    builder.UseTexture(passData.depth, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) => Execute(data, ctx));
                }
            }

            static void Execute(PassData data, UnsafeGraphContext ctx)
            {
                RTHandle depth = data.depth;
                if (depth == null || depth.rt == null)
                    return;
                MeshletHiZEvent e = data.e;
                e.depthBuffer = MeshletRenderer.NativeRenderBuffer(depth.rt, true);
                if (e.depthBuffer == System.IntPtr.Zero)
                    return;
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.hizEventId, NativeEventRing.Write(e));
            }
        }

        /// <summary>
        /// HiZ 2차 패스 (카메라당 1개, HiZ 빌드 뒤): 렌더러들의 1차 패스가 넘긴 기록을 차례로 그린다 (색 또는 G 버퍼 / 깊이 = 1차와 같은 대상).
        /// 한 카메라의 기록은 모두 Forward 이거나 모두 G 버퍼다 (G 버퍼 단계에서 HiZ 를 만들면 Forward 렌더러는 기록을 넘기지 않는다).
        /// 그림자 받기 / URP Lit 값은 1차 패스가 계산한 것을 그대로 쓴다.
        /// </summary>
        sealed class PostPass : ScriptableRenderPass
        {
            class PassData
            {
                public TextureHandle color, depth, shadowMap, ssao, additionalShadowMap, rtShadow, exposure;
                public MeshletScreenTextures screen; // SSR / Surface Cache GI (2026-12-25)
                public readonly TextureHandle[] dbuffer = new TextureHandle[3]; // URP DBuffer 데칼 (2026-12-02) — 1차 패스가 드로우의 urpFlags 에 텍스처 수를 넣었다
                public readonly List<PostRecord> records = new List<PostRecord>();
                public MeshletPrepare.Phase prepare; // 모든 기록의 2차 컬링 / 목록 인자를 한꺼번에 (없으면 null)
                public bool gbuffer;
                public readonly TextureHandle[] targets = new TextureHandle[MeshletGBufferParams.k_TargetCount]; // G 버퍼 (번호 = MeshletGBufferTarget)
            }

            public PostPass()
            {
                profilingSampler = new ProfilingSampler("Meshlet HiZ Post");
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordOther.Auto();
                if (s_Records.Count == 0)
                    return; // 1차가 아무것도 그리지 않았다 → 보류도 없음
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled || cameraData.camera != s_Camera)
                    return;
                bool gbuffer = builtInGBufferStage;
                if (gbuffer && !MeshletGBuffer.HasTargets(resourceData))
                    return;
                bool receive = false, urp = false;
                foreach (var r in s_Records)
                {
                    receive |= r.receive;
                    urp |= r.urp;
                }
                using (var builder = renderGraph.AddUnsafePass<PassData>("Meshlet HiZ Post", out var passData, profilingSampler))
                {
                    passData.gbuffer = gbuffer;
                    passData.color = gbuffer ? TextureHandle.nullHandle : resourceData.activeColorTexture;
                    passData.depth = resourceData.activeDepthTexture;
                    if (gbuffer)
                        MeshletGBuffer.UseTargets(builder, renderGraph, resourceData, passData.targets);
                    // G 버퍼: 섀도맵은 라이트를 직접 더하는 커스텀 셰이더만 읽고, SSAO / 레이트레이싱 그림자는 읽지 않는다 (MeshletRenderer.MeshletGBufferPass)
                    passData.shadowMap = (receive || gbuffer) && resourceData.mainShadowsTexture.IsValid() ? resourceData.mainShadowsTexture : TextureHandle.nullHandle;
                    passData.ssao = urp && !gbuffer && resourceData.ssaoTexture.IsValid() ? resourceData.ssaoTexture : TextureHandle.nullHandle;
                    passData.additionalShadowMap = urp && resourceData.additionalShadowsTexture.IsValid() ? resourceData.additionalShadowsTexture : TextureHandle.nullHandle;
                    // 레이트레이싱 그림자: 1차 패스가 드로우에 플래그를 켰다 (urpFlags). 텍스처는 이 카메라의 그림자 패스가 만든 것
                    passData.rtShadow = urp && !gbuffer && MeshletRayTracing.TryGetShadowTexture(cameraData.camera, out TextureHandle rtShadow) ? rtShadow : TextureHandle.nullHandle;
                    if (passData.rtShadow.IsValid())
                        builder.UseTexture(passData.rtShadow, AccessFlags.Read);
                    int dbufferCount = urp ? MeshletDecals.GetDBuffer(resourceData, passData.dbuffer) : 0;
                    for (int i = 0; i < passData.dbuffer.Length; i++)
                    {
                        if (i >= dbufferCount)
                            passData.dbuffer[i] = TextureHandle.nullHandle;
                        else
                            builder.UseTexture(passData.dbuffer[i], AccessFlags.Read);
                    }
                    // 노출 (2026-12-23): 1차 패스가 드로우에 플래그를 켰다 (urpFlags)
                    passData.exposure = urp ? MeshletUrpLighting.GetExposureTexture(resourceData) : TextureHandle.nullHandle;
                    if (passData.exposure.IsValid())
                        builder.UseTexture(passData.exposure, AccessFlags.Read);
                    // SSR / Surface Cache GI (2026-12-25): 플래그는 역시 1차 패스가 켰다
                    passData.screen = urp ? MeshletUrpFeatures.GetTextures(resourceData, false) : default;
                    passData.screen.UseTextures(builder);
                    passData.records.Clear();
                    passData.records.AddRange(s_Records);
                    s_Records.Clear();
                    passData.prepare = null;
                    foreach (var r in passData.records) // 인스턴스 업로드는 1차 패스가 이미 넣었다
                        passData.prepare = MeshletPrepare.Join(gbuffer ? MeshletPassKind.GBuffer : MeshletPassKind.Color, renderPassEvent, r.draws, default,
                            afterHiZ: true) ?? passData.prepare;
                    if (passData.color.IsValid())
                        builder.UseTexture(passData.color, AccessFlags.ReadWrite);
                    if (passData.depth.IsValid())
                        builder.UseTexture(passData.depth, AccessFlags.ReadWrite);
                    if (passData.shadowMap.IsValid())
                        builder.UseTexture(passData.shadowMap, AccessFlags.Read);
                    if (passData.ssao.IsValid())
                        builder.UseTexture(passData.ssao, AccessFlags.Read);
                    if (passData.additionalShadowMap.IsValid())
                        builder.UseTexture(passData.additionalShadowMap, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) => Execute(data, ctx));
                }
            }

            static void Execute(PassData data, UnsafeGraphContext ctx)
            {
                System.IntPtr colorBuffer = System.IntPtr.Zero, depthBuffer, targets = System.IntPtr.Zero;
                uint srgb = 0;
                if (data.gbuffer ? !MeshletGBuffer.ResolveTargets(data.targets, data.depth, out targets, out depthBuffer)
                                 : !MeshletRenderer.ResolveTargets(data.color, data.depth, false, out colorBuffer, out depthBuffer, out srgb))
                    return;
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                if (data.prepare != null)
                    MeshletPrepare.Issue(cmd, data.prepare, default);
                foreach (var r in data.records)
                    MeshletRenderer.IssueDraws(cmd, colorBuffer, depthBuffer, srgb, r.draws, r.receive, r.receiver, r.shadowWidth, r.shadowHeight,
                        data.shadowMap, r.urp, r.urpPerDraw, r.probeAtlas, data.ssao, data.additionalShadowMap, data.rtShadow, data.dbuffer, data.exposure,
                        data.screen, targets);
                data.records.Clear();
            }
        }
    }
}
