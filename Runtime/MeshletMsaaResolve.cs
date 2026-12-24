// MSAA 카메라: meshlet 을 그린 뒤 색의 해상 (resolve) 사본을 새로 만든다 (2026-12-25)
//
// MSAA 색 텍스처는 샘플을 담은 면과 셰이더가 읽는 해상 사본으로 되어 있고, 사본은 렌더 패스가 끝날 때 (StoreAndResolve) 만들어진다. meshlet 은 렌더 패스가
// 아니라 플러그인이 샘플 면에 직접 그리므로 사본에는 meshlet 이 없다. 뒤에 URP 의 렌더 패스 (스카이박스) 가 있으면 그때 사본이 다시 만들어지지만, 배경이
// 단색이면 없다 -> SSR, 이전 프레임 색 (color history), 불투명 텍스처에서 meshlet 이 빠졌다.
//
// 해결: 모든 불투명 meshlet 색 패스 뒤에 그리는 것이 없는 래스터 패스를 하나 넣는다. 해상이 필요한지는 RenderGraph 가 정한다 - 뒤에서 색을 텍스처로 읽는
// 패스가 있을 때만 해상한다. 카메라당 1번, MSAA 카메라에서만.
// 투명 meshlet 뒤에는 넣지 않는다: 기본 이벤트가 URP 투명 패스 앞이라 그 렌더 패스가 해상한다.

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    internal static class MeshletMsaaResolve
    {
        static ResolvePass s_Pass;
        static Camera s_Camera;          // 이번 beginCameraRendering 에서 불투명 색 패스를 넣은 카메라
        static RenderPassEvent s_Event;  // 그 패스들 가운데 가장 늦은 이벤트

        /// <summary>렌더러 BeginCamera: 이 카메라에 불투명 색 패스 (Forward) 를 넣었다 -> EndCamera 가 해상 패스를 넣는다.</summary>
        internal static void Request(Camera camera, RenderPassEvent colorEvent)
        {
            s_Event = s_Camera == camera && s_Event > colorEvent ? s_Event : colorEvent;
            s_Camera = camera;
        }

        /// <summary>MeshletBatcher.OnBeginCamera: HiZ 2차 패스까지 넣은 뒤 (같은 이벤트라 넣은 순서대로 실행).</summary>
        internal static void EndCamera(Camera camera)
        {
            if (s_Camera != camera)
                return;
            s_Camera = null;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;
            s_Pass ??= new ResolvePass();
            s_Pass.renderPassEvent = s_Event;
            data.scriptableRenderer.EnqueuePass(s_Pass);
        }

        sealed class ResolvePass : ScriptableRenderPass
        {
            class PassData { }

            public ResolvePass()
            {
                profilingSampler = new ProfilingSampler("Meshlet MSAA Resolve");
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                if (frameData.Get<UniversalCameraData>().cameraTargetDescriptor.msaaSamples <= 1 || resourceData.isActiveTargetBackBuffer)
                    return;
                TextureHandle color = resourceData.activeColorTexture;
                if (!color.IsValid())
                    return;
                using (var builder = renderGraph.AddRasterRenderPass<PassData>("Meshlet MSAA Resolve", out _, profilingSampler))
                {
                    builder.SetRenderAttachment(color, 0, AccessFlags.ReadWrite); // 그린 것을 유지한 채 저장 (+ 읽는 패스가 있으면 해상)
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (PassData data, RasterGraphContext ctx) => { });
                }
            }
        }
    }
}
