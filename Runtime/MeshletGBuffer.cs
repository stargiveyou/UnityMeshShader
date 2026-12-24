// URP Deferred / Deferred+ 카메라의 G 버퍼에 meshlet 그리기 (2026-12-24, MeshletRenderer.shadingPath)
//
// URP 의 Deferred 카메라가 그리는 순서:
//   AfterRenderingPrePasses   SSAO, DBuffer 데칼 (읽는 것이 있을 때만 깊이-노멀 프리패스가 먼저 돈다)
//   BeforeRenderingGbuffer    G 버퍼 텍스처를 만든 직후
//   URP G 버퍼 패스           MeshRenderer. 바로 뒤에 깊이를 _CameraDepthTexture 로 복사한다 (프리패스 뒤에 이미 복사했으면 다시 하지 않는다)
//   AfterRenderingGbuffer     G 버퍼 데칼
//   Deferred 조명             스텐실이 Lit 인 픽셀의 위치를 _CameraDepthTexture 에서 되살려 조명을 계산한다
// meshlet 은 세 단계로 끼어든다:
//   1) BeforeRenderingGbuffer 렌더러마다 G 버퍼 패스 (MeshletRenderer.MeshletGBufferPass, HiZ 를 쓰면 1차)
//   2) AfterRenderingGbuffer  URP 물체 + 1차 meshlet 의 깊이로 HiZ 를 만들고 2차 (MeshletHiZ) → URP 물체도 meshlet 을 가린다
//   3) AfterRenderingGbuffer  깊이 → _CameraDepthTexture 다시 복사 (아래 DepthCopyPass). URP 의 복사본에는 2차 meshlet 이 없고, 프리패스 뒤에
//      복사한 카메라에서는 1차 meshlet 도 없을 수 있다 (SSAO Falloff 너머 등) → 빠진 픽셀은 배경의 깊이로 조명이 계산된다
// 이 이벤트들에 G 버퍼 데칼 같은 URP 기능의 패스도 있지만, URP 는 beginCameraRendering 뒤에 기능의 패스를 넣고 같은 이벤트는 넣은 순서대로
// 실행하므로 meshlet 이 먼저다.

using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using CopyDepthPass = UnityEngine.Rendering.Universal.Internal.CopyDepthPass;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletGBuffer
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 Deferred 카메라에서도 모든 MeshletRenderer 가 Forward 로 그린다 — 비교 / 진단용.</summary>
        public static bool enabled = true;

        /// <summary>렌더러의 G 버퍼 패스 이벤트.</summary>
        public const RenderPassEvent k_Event = RenderPassEvent.BeforeRenderingGbuffer;

        /// <summary>HiZ 빌드 / 2차 / 깊이 복사 이벤트 (URP G 버퍼 패스 뒤, G 버퍼 데칼과 Deferred 조명 앞).</summary>
        public const RenderPassEvent k_LateEvent = RenderPassEvent.AfterRenderingGbuffer;

        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly PropertyInfo s_RenderingModeActual = typeof(UniversalRenderer).GetProperty("renderingModeActual", k_Any);

        /// <summary>
        /// 이 렌더러가 지금 Deferred / Deferred+ 로 그리는가. 설정이 아니라 실제 모드다 (와이어프레임 뷰 등에서는 URP 가 Forward 로 바꾼다).
        /// URP 내부 값이라 리플렉션 — 못 읽으면 false (MeshletUrpReflection 이 경고한다).
        /// </summary>
        internal static bool IsDeferred(ScriptableRenderer renderer) =>
            renderer is UniversalRenderer && s_RenderingModeActual?.GetValue(renderer) is RenderingMode mode &&
            (mode == RenderingMode.Deferred || mode == RenderingMode.DeferredPlus);

        // ---- 카메라마다 (MeshletBatcher.OnBeginCamera 가 렌더러들보다 먼저) ----
        static Camera s_Camera;
        static bool s_Active;
        static string s_Reason = string.Empty;
        static Camera s_CopyCamera; // 이번 beginCameraRendering 에서 G 버퍼 패스를 넣은 카메라

        internal static void BeginCamera(Camera camera)
        {
            s_Camera = camera;
            s_CopyCamera = null;
            s_Active = false;
            var data = camera.GetUniversalAdditionalCameraData();
            if (!enabled)
                s_Reason = "전역 스위치 MeshletGBuffer.enabled 가 꺼짐";
            else if (data == null || !IsDeferred(data.scriptableRenderer))
                s_Reason = "카메라의 렌더러가 Deferred 가 아님";
            else
            {
                s_Active = true;
                s_Reason = string.Empty;
            }
        }

        /// <summary>이 카메라에 G 버퍼가 있는가 (BeginCamera 기준).</summary>
        internal static bool IsActive(Camera camera, out string reason)
        {
            reason = s_Reason;
            return s_Active && camera == s_Camera;
        }

        // ------------------------------------------------------------------
        // G 버퍼 타깃 (1차 / HiZ 2차 패스 공용)
        // ------------------------------------------------------------------

        /// <summary>패스 기록: URP 가 이번 카메라에 G 버퍼를 만들었는가.</summary>
        internal static bool HasTargets(UniversalResourceData resourceData)
        {
            TextureHandle[] gBuffer = resourceData.gBuffer;
            return gBuffer != null && gBuffer.Length > (int)MeshletGBufferTarget.Depth && gBuffer[0].IsValid();
        }

        /// <summary>
        /// 패스 기록: URP G 버퍼를 쓰기로 선언하고 정해진 번호 (MeshletGBufferTarget) 로 옮긴다. 없는 타깃은 무효 핸들.
        /// 타깃을 처음 쓰는 패스가 되면 RenderGraph 가 그 앞에서 지운다. 반환 = 타깃 수.
        /// </summary>
        internal static int UseTargets(IUnsafeRenderGraphBuilder builder, RenderGraph renderGraph, UniversalResourceData resourceData, TextureHandle[] targets)
        {
            for (int i = 0; i < targets.Length; i++)
                targets[i] = TextureHandle.nullHandle;
            TextureHandle[] gBuffer = resourceData.gBuffer;
            int count = 0;
            for (int i = 0; i < gBuffer.Length; i++)
            {
                if (!gBuffer[i].IsValid())
                    continue;
                // URP 는 5 번부터 켜진 기능 순서로 채운다 (렌더링 레이어, 섀도 마스크) → 포맷으로 구분한다
                int target = i <= (int)MeshletGBufferTarget.Depth ? i
                    : ViewOf(renderGraph.GetTextureDesc(gBuffer[i]).format) == MeshletTargetView.UInt ? (int)MeshletGBufferTarget.RenderingLayers
                    : (int)MeshletGBufferTarget.ShadowMask;
                targets[target] = gBuffer[i];
                builder.UseTexture(gBuffer[i], AccessFlags.ReadWrite);
                count++;
            }
            return count;
        }

        /// <summary>
        /// 노멀 텍스처가 옥타헤드럴 인코딩인가 (Accurate G-buffer Normals). URP 가 그때만 노멀 텍스처를 UNorm 으로 만든다 (아니면 SNorm / float).
        /// G 버퍼의 노멀 타깃과 Deferred 카메라의 _CameraNormalsTexture 는 같은 텍스처다.
        /// </summary>
        internal static bool IsOctNormals(RenderGraph renderGraph, TextureHandle normals) =>
            GraphicsFormatUtility.IsUNormFormat(renderGraph.GetTextureDesc(normals).format);

        /// <summary>
        /// 렌더 함수에서: 타깃 + Lit 스텐실 블록을 이벤트 링에 쓰고 (MeshletRenderer.IssueDraws 의 gbuffer), 깊이의 네이티브 버퍼를 얻는다.
        /// 네이티브 버퍼를 하나라도 못 얻으면 false — 일부 타깃만 쓰면 그 픽셀의 조명이 다른 물체의 값과 섞이므로 그리지 않는다.
        /// </summary>
        internal static bool ResolveTargets(TextureHandle[] targets, TextureHandle depthHandle, out IntPtr gbuffer, out IntPtr depthBuffer)
        {
            gbuffer = IntPtr.Zero;
            RTHandle depth = depthHandle;
            depthBuffer = depth != null && depth.rt != null ? MeshletRenderer.NativeRenderBuffer(depth.rt, true) : IntPtr.Zero;
            if (depthBuffer == IntPtr.Zero)
                return false;
            var block = new MeshletGBufferParams
            {
                stencilRef = MeshletGBufferParams.k_StencilMaterialLit,
                stencilWriteMask = MeshletGBufferParams.k_StencilMaterialMask,
            };
            for (int i = 0; i < targets.Length; i++)
            {
                if (!targets[i].IsValid())
                    continue;
                RTHandle target = targets[i];
                IntPtr buffer = target != null && target.rt != null ? MeshletRenderer.NativeRenderBuffer(target.rt, false) : IntPtr.Zero;
                if (buffer == IntPtr.Zero)
                    return false;
                block.SetTarget((MeshletGBufferTarget)i, buffer, ViewOf(target.rt.graphicsFormat));
            }
            gbuffer = NativeEventRing.Write(block);
            return true;
        }

        static MeshletTargetView ViewOf(GraphicsFormat format)
        {
            switch (format)
            {
                case GraphicsFormat.R8_UInt:
                case GraphicsFormat.R16_UInt:
                case GraphicsFormat.R32_UInt:
                    return MeshletTargetView.UInt;
                default:
                    return GraphicsFormatUtility.IsSRGBFormat(format) ? MeshletTargetView.SRgb
                        : GraphicsFormatUtility.IsSNormFormat(format) ? MeshletTargetView.SNorm : MeshletTargetView.Default;
            }
        }

        // ------------------------------------------------------------------
        // 깊이 → _CameraDepthTexture (카메라당 1회, 모든 meshlet G 버퍼 드로우 뒤)
        // ------------------------------------------------------------------

        static DepthCopyPass s_CopyPass;

        /// <summary>렌더러 BeginCamera: 이 카메라에 G 버퍼 패스를 넣었다 → EndCamera 가 깊이 복사 패스를 넣는다.</summary>
        internal static void RequestDepthCopy(Camera camera) => s_CopyCamera = camera;

        /// <summary>MeshletBatcher.OnBeginCamera: HiZ 2차 패스를 넣은 뒤 (같은 이벤트라 넣은 순서대로 실행).</summary>
        internal static void EndCamera(Camera camera)
        {
            if (s_CopyCamera != camera)
                return;
            s_CopyCamera = null;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;
            s_CopyPass ??= new DepthCopyPass();
            data.scriptableRenderer.EnqueuePass(s_CopyPass);
        }

        sealed class DepthCopyPass : ScriptableRenderPass
        {
            CopyDepthPass m_Copy;

            public DepthCopyPass()
            {
                profilingSampler = new ProfilingSampler("Meshlet GBuffer Depth Copy");
                renderPassEvent = k_LateEvent;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                if (resourceData.isActiveTargetBackBuffer || frameData.Get<UniversalCameraData>().xr.enabled || !HasTargets(resourceData))
                    return; // meshlet G 버퍼 패스와 같은 조건
                if (!resourceData.cameraDepthTexture.IsValid() || !resourceData.activeDepthTexture.IsValid())
                    return;
                if (m_Copy == null)
                {
                    if (!GraphicsSettings.TryGetRenderPipelineSettings<UniversalRendererResources>(out var resources) || resources.copyDepthPS == null)
                        return;
                    m_Copy = new CopyDepthPass(k_LateEvent, resources.copyDepthPS, customPassName: "Meshlet GBuffer Depth Copy"); // 이름을 주지 않으면 GPU 시간이 URP 의 "CopyDepth" 로 잡힌다
                }
                m_Copy.Render(renderGraph, frameData, resourceData.cameraDepthTexture, resourceData.activeDepthTexture, true, "Meshlet GBuffer Depth Copy");
            }
        }
    }
}
