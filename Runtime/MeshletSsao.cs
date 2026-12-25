// URP SSAO 에 meshlet 넣기 (2026-11-27, MeshletRenderer.screenSpaceAmbientOcclusion)
//
// URP SSAO (Screen Space Ambient Occlusion 렌더러 기능) 는 BeforeRenderingOpaques 에서 _CameraDepthTexture + _CameraNormalsTexture 로
// AO 를 계산한다. 두 텍스처는 URP 깊이(-노멀) 프리패스가 만드는데 meshlet 은 그때 그려지지 않으므로 (색 패스 = AfterRenderingOpaques)
//   - meshlet 픽셀의 AO 는 뒤쪽 배경 기준 (보통 1 = 가림 없음) → meshlet 은 SSAO 를 받지 않고,
//   - meshlet 이 URP 물체에 AO 를 드리우지도 않는다.
// 해결: 렌더러마다 SSAO 프리패스 (MeshletRenderer.MeshletDepthNormalsPass, AfterRenderingPrePasses) 가 URP 프리패스 결과 위에 meshlet 의
// 월드 노멀 (URP LitDepthNormalsPass 와 같은 식) + 깊이를 더한다. 깊이를 어디에 쓰는지는 URP 구성에 따라 다르다:
//   - 깊이 프라이밍 없음 (MSAA 등): _CameraDepthTexture 가 깊이 포맷이고 URP 프리패스가 직접 그렸다 → 거기에 깊이 테스트 + 쓰기.
//   - 깊이 프라이밍 (PC_High: Forced): URP 프리패스는 카메라 깊이 첨부에 그리고 R32F _CameraDepthTexture 로 복사했다 →
//     첨부에 그린 뒤 (URP 불투명 패스의 ZTest Equal 이 meshlet 뒤 픽셀을 미리 버리게 되고, meshlet 색 패스도 같은 깊이로 통과),
//     이 파일의 공용 패스가 모든 프리패스 뒤 (같은 이벤트, 나중에 넣음) 에 첨부 → _CameraDepthTexture 로 다시 복사한다.
// 깊이 제한 (limitDepth): URP SSAO 는 선형 깊이 > Falloff 인 픽셀을 건너뛰므로 그보다 먼 meshlet 은 프리패스에서 뺀다 (결과 같음) —
//   렌더러 바운드가 전부 멀면 CPU 에서 패스를 안 넣고, 아니면 AS / 인스턴스 컬링 CS 가 구 단위로 (PASS_FLAG_MAX_DEPTH).
// SSAO 기능이 없거나 꺼진 카메라에는 넣지 않는다 (비용 없음).
// Deferred 카메라 (2026-12-24): URP 프리패스가 카메라 깊이 첨부에 그리고 _CameraDepthTexture 로 복사하므로 깊이는 프라이밍과 같은 경로다.
//   노멀 텍스처는 G 버퍼의 노멀 타깃이라 Accurate G-buffer Normals 면 옥타헤드럴로 인코딩해 쓴다. SSAO 이벤트가 프리패스와 같은
//   AfterRenderingPrePasses 지만 URP 가 기능의 패스를 나중에 넣으므로 meshlet 프리패스 → 복사 → SSAO 순서다.
//   After Opaque 옵션이면 URP 도 프리패스 없이 G 버퍼의 노멀 / 깊이로 계산한다 → meshlet 프리패스도 넣지 않는다 (G 버퍼에 그린 meshlet 은 그대로 보인다).
// 같은 프리패스가 레이트레이싱 그림자 (깊이) 와 DBuffer 데칼 (2026-12-02, MeshletDecals.cs — 보이는 데칼 깊이까지, 렌더링 레이어 포함),
// SSR / Screen Space Shadows / Surface Cache GI (2026-12-25, MeshletUrpFeatures.cs) 에도 쓰인다.

using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using CopyDepthPass = UnityEngine.Rendering.Universal.Internal.CopyDepthPass;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletSsao
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 모든 MeshletRenderer 가 SSAO 프리패스를 넣지 않는다 — 비교 / 진단용.</summary>
        public static bool enabled = true;

        /// <summary>SSAO 프리패스 이벤트: URP 깊이(-노멀) 프리패스 + 그 깊이 복사 뒤, SSAO (BeforeRenderingOpaques) 앞.</summary>
        public const RenderPassEvent k_PrepassEvent = RenderPassEvent.AfterRenderingPrePasses;

        /// <summary>
        /// 프리패스 깊이 제한 (기본 켬): SSAO Falloff (+ 반경) 보다 먼 meshlet 은 프리패스에서 뺀다. URP SSAO 는 선형 깊이 > Falloff 인 픽셀을
        /// 건너뛰고 (AO 0), 가리개는 받는 면 ± 반경 안의 깊이만 보므로 결과가 같다 — 먼 숲 / 항공 시점에서 프리패스 비용이 거의 0 이 된다.
        /// 비교 / 진단용 스위치.
        /// </summary>
        public static bool limitDepth = true;

        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo s_RendererFeatures = typeof(ScriptableRenderer).GetField("m_RendererFeatures", k_Any);
        static FieldInfo s_SsaoSettings, s_Intensity, s_Radius, s_Falloff, s_AfterOpaque; // ScreenSpaceAmbientOcclusion.m_Settings (internal 클래스) 의 필드

        /// <summary>
        /// 이 렌더러에 켜진 URP SSAO 기능이 있는가 (렌더러 기능 목록은 ScriptableRenderer 의 private 필드라 리플렉션).
        /// 목록을 못 읽으면 (URP 버전 변경) false — 프리패스를 넣지 않는다. maxDepth = 프리패스가 그릴 최대 선형 깊이
        /// (Falloff × 1.02 + 반경 × 1.5 × 1.5 + 0.5 m, URP AAOPass 의 반경 배율 1.5 와 half 정밀도 여유). 설정을 못 읽으면 무한대.
        /// </summary>
        public static bool IsActive(ScriptableRenderer renderer, out string reason, out float maxDepth) => IsActive(renderer, null, out reason, out maxDepth);

        /// <summary>camera = 볼륨 (SSAO 볼륨 오버라이드) 을 평가할 카메라. null 이면 현재 볼륨 스택.</summary>
        public static bool IsActive(ScriptableRenderer renderer, Camera camera, out string reason, out float maxDepth)
        {
            maxDepth = float.PositiveInfinity;
            if (renderer is not UniversalRenderer)
            {
                reason = "UniversalRenderer 가 아님";
                return false;
            }
            if (s_RendererFeatures?.GetValue(renderer) is not List<ScriptableRendererFeature> features)
            {
                reason = "렌더러 기능 목록을 읽을 수 없음 (URP 버전)";
                return false;
            }
            foreach (var f in features)
            {
                if (f == null || !f.isActive || f.GetType().Name != "ScreenSpaceAmbientOcclusion")
                    continue;
                // URP AAOPass.Setup 과 같은 조건 (강도 / 반경 / Falloff > 0 이어야 SSAO 패스가 들어간다)
                // URP 17.7+ 는 볼륨 오버라이드만 본다 (기능의 m_Settings 는 남아 있어도 쓰이지 않는다). 볼륨이 있는 17.6 은 재정의가 있을 때만 볼륨.
                VolumeSource source = ReadVolume(camera, out bool volumeActive, out bool limitedDepth, out float intensity, out float radius, out float falloff, out bool afterOpaque);
                if (source == VolumeSource.Failed)
                {
                    reason = "SSAO 켜짐 (볼륨 값을 읽을 수 없음 → 깊이 제한 없이)";
                    return true;
                }
                if (source == VolumeSource.Volume)
                {
                    if (!volumeActive)
                    {
                        reason = "SSAO 볼륨 강도 / 반경 / Falloff 가 0 (또는 모드 None)";
                        return false;
                    }
                    // GTAO 는 최소 픽셀 반경 때문에 먼 곳일수록 월드 반경이 커진다 → 멀리 있는 가리개도 필요하므로 깊이 제한을 두지 않는다
                    if (limitedDepth)
                        maxDepth = falloff * 1.02f + radius * 2.25f + 0.5f;
                }
                else if (TryReadSettings(f, out intensity, out radius, out falloff, out afterOpaque))
                {
                    if (intensity <= 0f || radius <= 0f || falloff <= 0f)
                    {
                        reason = "SSAO 강도 / 반경 / Falloff 가 0";
                        return false;
                    }
                    maxDepth = falloff * 1.02f + radius * 2.25f + 0.5f;
                }
                if (afterOpaque && MeshletGBuffer.IsDeferred(renderer))
                {
                    reason = "SSAO 가 G 버퍼를 읽음 (After Opaque) — G 버퍼에 그린 meshlet 만 보임";
                    return false;
                }
                reason = "SSAO 켜짐";
                return true;
            }
            reason = "렌더러에 SSAO 기능이 없거나 꺼짐";
            return false;
        }

        // ---- SSAO 볼륨 오버라이드 (2026-12-23, Unity 7) ----
        // 형식이 없는 URP 버전에서도 컴파일되도록 리플렉션으로 읽는다 (멤버는 모두 public).
        // URP 는 beginCameraRendering 뒤에 볼륨을 갱신하므로 이 시점의 VolumeManager 스택은 앞 카메라의 값이다 → 자체 스택에 같은 레이어 / 트리거로 평가한다.
        enum VolumeSource { None, Volume, Failed }

        static readonly System.Type s_VolumeType = typeof(UniversalRenderer).Assembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusionVolumeOverride");
        static readonly MethodInfo s_VolumeIsActive = s_VolumeType?.GetMethod("IsActive", System.Type.EmptyTypes);
        static readonly MethodInfo s_VolumeIsSsaoMode = s_VolumeType?.GetMethod("IsSSAOMode", System.Type.EmptyTypes);         // URP 17.7+ (볼륨만 씀)
        static readonly MethodInfo s_VolumeIsStandardMode = s_VolumeType?.GetMethod("IsStandardMode", System.Type.EmptyTypes); // 볼륨이 있는 17.6
        static readonly PropertyInfo s_VolumeIntensity = s_VolumeType?.GetProperty("intensity");
        static readonly PropertyInfo s_VolumeRadius = s_VolumeType?.GetProperty("radius");
        static readonly PropertyInfo s_VolumeFalloff = s_VolumeType?.GetProperty("falloffDistance");
        static readonly PropertyInfo s_VolumeAfterOpaque = s_VolumeType?.GetProperty("afterOpaque"); // 못 읽으면 프리패스를 넣는다 (그림은 같고 비용만 든다)
        static VolumeStack s_Stack;
        static Camera s_StackCamera; // 이번 beginCameraRendering 에서 s_Stack 을 평가한 카메라 (EndCamera 가 비운다)

        /// <summary>SSAO 볼륨이 없는 URP 이거나, 있으면 필요한 멤버를 모두 읽을 수 있는가 (MeshletUrpReflection 점검).</summary>
        internal static bool canReadVolume => s_VolumeType == null ||
            (s_VolumeIsActive != null && (s_VolumeIsSsaoMode ?? s_VolumeIsStandardMode) != null && s_VolumeIntensity != null && s_VolumeRadius != null && s_VolumeFalloff != null);

        static VolumeSource ReadVolume(Camera camera, out bool active, out bool ssaoMode, out float intensity, out float radius, out float falloff,
            out bool afterOpaque)
        {
            active = ssaoMode = afterOpaque = false;
            intensity = radius = falloff = 0f;
            if (s_VolumeType == null)
                return VolumeSource.None;
            var manager = VolumeManager.instance;
            if (!canReadVolume || manager == null || !manager.isInitialized)
                return VolumeSource.Failed;
            VolumeStack stack = camera != null ? EvaluateStack(manager, camera) : manager.stack;
            VolumeComponent volume = stack != null && stack.isValid ? stack.GetComponent(s_VolumeType) : null;
            if (volume == null)
                return VolumeSource.Failed;
            if (s_VolumeIsSsaoMode == null && !volume.AnyPropertiesIsOverridden())
                return VolumeSource.None; // 17.6: 재정의가 없으면 기능의 설정을 쓴다
            active = (bool)s_VolumeIsActive.Invoke(volume, null);
            ssaoMode = (bool)(s_VolumeIsSsaoMode ?? s_VolumeIsStandardMode).Invoke(volume, null);
            // 이 프로퍼티들은 VolumeParameter 가 아니라 값을 돌려준다
            if (s_VolumeIntensity.GetValue(volume) is not float i || s_VolumeRadius.GetValue(volume) is not float r || s_VolumeFalloff.GetValue(volume) is not float f)
                return VolumeSource.Failed;
            intensity = i;
            radius = r;
            falloff = f;
            afterOpaque = s_VolumeAfterOpaque?.GetValue(volume) is true;
            return VolumeSource.Volume;
        }

        /// <summary>
        /// beginCameraRendering 시점에 이 카메라의 볼륨 값 (MeshletUrpFeatures 도 쓴다). 형식이 없거나 볼륨을 평가할 수 없으면 null.
        /// </summary>
        internal static VolumeComponent GetVolume(Camera camera, System.Type type)
        {
            var manager = VolumeManager.instance;
            if (type == null || manager == null || !manager.isInitialized)
                return null;
            VolumeStack stack = EvaluateStack(manager, camera);
            return stack != null && stack.isValid ? stack.GetComponent(type) : null;
        }

        // URP UniversalRenderPipeline.UpdateVolumeFramework / GetVolumeLayerMaskAndTrigger 와 같은 선택
        static VolumeStack EvaluateStack(VolumeManager manager, Camera camera)
        {
            camera.TryGetComponent(out UniversalAdditionalCameraData data);
            bool everyFrame = camera.cameraType == CameraType.SceneView || !Application.isPlaying || (data != null && data.requiresVolumeFrameworkUpdate);
            if (!everyFrame && data != null && data.volumeStack != null && data.volumeStack.isValid)
                return data.volumeStack; // ViaScripting: 카메라가 들고 있는 스택
            if (s_StackCamera == camera && s_Stack != null && s_Stack.isValid)
                return s_Stack; // 같은 카메라의 다른 렌더러가 이미 평가함
            LayerMask layerMask = 1; // Default
            Transform trigger = camera.transform;
            UniversalAdditionalCameraData source = data;
            if (camera.cameraType == CameraType.SceneView)
                source = SceneViewVolumeSource(); // Scene 뷰는 게임 카메라의 설정을 따른다
            if (source != null)
            {
                layerMask = source.volumeLayerMask;
                if (source.volumeTrigger != null)
                    trigger = source.volumeTrigger;
            }
            if (s_Stack == null || !s_Stack.isValid)
                s_Stack = manager.CreateStack();
            manager.Update(s_Stack, trigger, layerMask);
            s_StackCamera = camera;
            return s_Stack;
        }

        // MainCamera 태그가 있으면 그 카메라, 없으면 첫 번째 게임 카메라
        static UniversalAdditionalCameraData SceneViewVolumeSource()
        {
            if (Camera.main != null && Camera.main.TryGetComponent(out UniversalAdditionalCameraData main))
                return main;
            foreach (Camera other in Camera.allCameras)
                if ((other.cameraType == CameraType.Game || other.cameraType == CameraType.VR) && other.TryGetComponent(out UniversalAdditionalCameraData data))
                    return data;
            return null;
        }

        static bool TryReadSettings(ScriptableRendererFeature feature, out float intensity, out float radius, out float falloff, out bool afterOpaque)
        {
            intensity = radius = falloff = 0f;
            afterOpaque = false;
            s_SsaoSettings ??= feature.GetType().GetField("m_Settings", k_Any);
            object settings = s_SsaoSettings?.GetValue(feature);
            if (settings == null)
                return false;
            if (s_Falloff == null)
            {
                var t = settings.GetType();
                s_Intensity = t.GetField("Intensity", k_Any);
                s_Radius = t.GetField("Radius", k_Any);
                s_Falloff = t.GetField("Falloff", k_Any);
                s_AfterOpaque = t.GetField("AfterOpaque", k_Any);
            }
            if (s_Intensity?.GetValue(settings) is not float i || s_Radius?.GetValue(settings) is not float r || s_Falloff?.GetValue(settings) is not float f)
                return false;
            intensity = i;
            radius = r;
            falloff = f;
            afterOpaque = s_AfterOpaque?.GetValue(settings) is true;
            return true;
        }

        /// <summary>
        /// 원근 카메라의 선형 깊이로 보아 바운드가 전부 maxDepth 보다 먼가 (렌더러 단위 CPU 생략 — 프리패스 이벤트 자체를 넣지 않는다).
        /// </summary>
        public static bool BeyondDepth(Camera camera, Bounds worldBounds, float maxDepth)
        {
            if (!limitDepth || float.IsInfinity(maxDepth) || camera.orthographic)
                return false;
            Vector3 forward = camera.transform.forward;
            float depth = Vector3.Dot(forward, worldBounds.center - camera.transform.position);
            return depth - worldBounds.extents.magnitude > maxDepth;
        }

        /// <summary>
        /// 프리패스가 쓸 대상 (RecordRenderGraph 안에서, URP 프리패스 뒤). normals 가 무효면 깊이만 (SSAO 소스 = 깊이).
        /// copy = 카메라 깊이 첨부에 쓰므로 공용 패스가 _CameraDepthTexture 로 다시 복사해야 함 (깊이 프라이밍, Deferred).
        /// oct = 노멀을 옥타헤드럴로 인코딩해 써야 함 (Deferred 의 Accurate G-buffer Normals).
        /// </summary>
        internal static bool TryGetTargets(RenderGraph renderGraph, UniversalResourceData resourceData, UniversalCameraData cameraData,
            out TextureHandle normals, out TextureHandle depth, out bool copy, out bool snorm, out bool oct, out string description)
        {
            normals = depth = TextureHandle.nullHandle;
            copy = snorm = oct = false;
            if (!resourceData.cameraDepthTexture.IsValid())
            {
                description = "_CameraDepthTexture 없음 (이 카메라는 깊이 텍스처를 만들지 않음)";
                return false;
            }
            TextureDesc depthTexture = renderGraph.GetTextureDesc(resourceData.cameraDepthTexture);
            string depthName;
            if (GraphicsFormatUtility.IsDepthFormat(depthTexture.format))
            {
                depth = resourceData.cameraDepthTexture; // URP 프리패스가 직접 그린 깊이 텍스처
                depthName = "_CameraDepthTexture";
            }
            else
            {
                // 깊이 프라이밍 / Deferred: 프리패스 깊이는 카메라 깊이 첨부에 있고 _CameraDepthTexture 는 그 R32F 복사본
                if (!resourceData.activeDepthTexture.IsValid())
                {
                    description = "카메라 깊이 첨부 없음";
                    return false;
                }
                TextureDesc attachment = renderGraph.GetTextureDesc(resourceData.activeDepthTexture);
                if (attachment.msaaSamples != MSAASamples.None || attachment.width != depthTexture.width || attachment.height != depthTexture.height)
                {
                    description = "카메라 깊이 첨부가 깊이 텍스처와 다름 (MSAA / 크기)";
                    return false;
                }
                depth = resourceData.activeDepthTexture;
                copy = true;
                depthName = "카메라 깊이 첨부 → _CameraDepthTexture 복사";
            }
            if (resourceData.cameraNormalsTexture.IsValid())
            {
                normals = resourceData.cameraNormalsTexture;
                TextureDesc n = renderGraph.GetTextureDesc(normals);
                snorm = GraphicsFormatUtility.IsSNormFormat(n.format);
                oct = MeshletGBuffer.IsOctNormals(renderGraph, normals);
                description = $"노멀 ({n.format}{(oct ? ", 옥타헤드럴" : "")}) + 깊이 ({depthName})";
            }
            else
                description = $"깊이만 ({depthName}, 노멀 텍스처 없음 — SSAO 소스 = 깊이)";
            return true;
        }

        // ---- 깊이 프라이밍 / Deferred: 모든 프리패스 뒤 카메라 깊이 첨부 → _CameraDepthTexture 다시 복사 (카메라 렌더당 1회) ----
        // 순서: URP 는 같은 이벤트의 패스를 넣은 순서대로 기록한다 (안정 정렬). 프리패스들은 렌더러 BeginCamera 에서, 복사는 그 뒤
        // MeshletBatcher 가 EndCamera 로 같은 이벤트 (AfterRenderingPrePasses) 에 넣는다 → 프리패스 → 복사 → URP SSAO
        // (SSAO 이벤트 = Forward 는 AfterRenderingPrePasses + 1, Deferred 는 AfterRenderingPrePasses — 기능의 패스는 beginCameraRendering 뒤에 들어온다.
        // URP 17.6 ScreenSpaceAmbientOcclusion.ResolveFeatureSettings).
        static DepthCopyPass s_CopyPass;
        static Camera s_RequestCamera; // 이번 beginCameraRendering 에서 프리패스를 넣은 카메라
        static Camera s_WrittenCamera; // 이번 카메라 렌더에서 프리패스가 첨부에 썼다 (기록 시점에 표시 → 복사 패스가 확인)

        /// <summary>렌더러 BeginCamera: 이 카메라에 프리패스를 넣었다 → EndCamera 가 공용 복사 패스를 넣는다.</summary>
        internal static void RequestDepthCopy(Camera camera) => s_RequestCamera = camera;

        /// <summary>MeshletBatcher.OnBeginCamera 끝 (모든 렌더러의 프리패스를 넣은 뒤).</summary>
        internal static void EndCamera(Camera camera)
        {
            s_StackCamera = null;
            if (s_RequestCamera != camera)
                return;
            s_RequestCamera = null;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;
            if (s_CopyPass == null)
            {
                s_CopyPass = new DepthCopyPass();
                RenderPipelineManager.endCameraRendering += (ctx, cam) =>
                {
                    if (s_WrittenCamera == cam)
                        s_WrittenCamera = null;
                };
            }
            s_CopyPass.renderPassEvent = k_PrepassEvent;
            data.scriptableRenderer.EnqueuePass(s_CopyPass);
        }

        internal static void MarkAttachmentWritten(Camera camera) => s_WrittenCamera = camera;

        sealed class DepthCopyPass : ScriptableRenderPass
        {
            static CopyDepthPass s_Copy;

            public DepthCopyPass()
            {
                profilingSampler = new ProfilingSampler("Meshlet SSAO Depth Copy");
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (s_WrittenCamera != cameraData.camera)
                    return; // 이번 렌더에서 첨부에 쓴 프리패스가 없음 (프라이밍 아님 / 그릴 것 없음)
                s_WrittenCamera = null;
                if (!resourceData.cameraDepthTexture.IsValid() || !resourceData.activeDepthTexture.IsValid())
                    return;
                if (s_Copy == null)
                {
                    if (!GraphicsSettings.TryGetRenderPipelineSettings<UniversalRendererResources>(out var resources) || resources.copyDepthPS == null)
                        return;
                    s_Copy = new CopyDepthPass(RenderPassEvent.AfterRenderingPrePasses, resources.copyDepthPS);
                }
                // URP 의 프리패스 뒤 복사와 같은 방식 (bindAsCameraDepth = true: _CameraDepthTexture 전역 재설정, 내용만 meshlet 포함으로 바뀜)
                s_Copy.Render(renderGraph, frameData, resourceData.cameraDepthTexture, resourceData.activeDepthTexture, true, "Meshlet SSAO Depth Copy");
            }
        }
    }
}
