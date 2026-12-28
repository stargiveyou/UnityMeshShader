// URP 화면 공간 기능과 meshlet 연동 (2026-12-25): SSR, Screen Space Shadows, Surface Cache GI, 화면에 바로 그리는 카메라
//
// 세 기능은 모두 불투명 패스 앞에서 URP 깊이 / 노멀 텍스처 (/ 모션 벡터) 를 읽어 화면 크기의 결과를 만들고, URP Lit 이 자기 픽셀의 값을 읽는다.
// meshlet 은 URP 프리패스에 없으므로 meshlet 픽셀의 결과는 뒤쪽 배경의 값이었다. 두 가지로 푼다.
//   1) 프리패스 - SSAO 와 같은 깊이-노멀 프리패스 (MeshletSsao.cs, MeshletRenderer.MeshletDepthNormalsPass) 를 이 기능들에도 넣는다.
//      SSR 은 노멀 텍스처의 알파에서 스무스니스를 읽으므로 그것도 쓰고, 이전 프레임으로 다시 투영하는 기능이면 모션 벡터도 프리패스 뒤에 그린다.
//   2) 결과 읽기 - 색 / G 버퍼 PS 가 URP 의 결과 텍스처를 읽는다 (MeshletUrpLit.hlsl, D.urpFlags). 텍스처가 없는 카메라는 예전과 같다.
//
// 기능마다 다른 점
//   SSR (ScreenSpaceReflectionRendererFeature)
//     - 불투명 앞 (기본): 반사 프로브 대신 SSR 텍스처를 섞는다 (GlossyEnvironmentReflection). 프리패스 + 모션 벡터가 필요하다.
//     - After Opaque: URP 가 다 그린 화면에 반사를 더하므로 셰이더는 읽지 않는다. Forward 는 프리패스의 노멀 / 스무스니스가, Deferred 는 G 버퍼가 재료다.
//     - 투명 meshlet 은 받지 않는다: URP 의 투명용 깊이-노멀 패스에 meshlet 이 없어 뒤쪽 불투명 표면의 반사를 읽게 된다.
//   Screen Space Shadows (ScreenSpaceShadows)
//     - Deferred: 조명이 화면 공간 그림자를 읽고, 그 그림자는 깊이 텍스처에서 만든다 → 프리패스가 있어야 meshlet 그림자가 맞다.
//     - Forward: meshlet 은 섀도맵을 직접 읽는다 (같은 섀도맵, 같은 필터). 프리패스를 넣지 않는다.
//   Surface Cache GI (SurfaceCacheGIRendererFeature. 6000.7 의 URP 에도 있지만 meshlet 은 Unity 7 에서만 받는다)
//     - 간접광 (SH) 대신 _ScreenSpaceIrradiance 를 읽는다. C# 은 UNITY_7000_0_OR_NEWER, 셰이더는 UNITY_VERSION >= 70000000 으로 나눈다.
//     - 투명 meshlet 은 URP 처럼 앰비언트 프로브를 쓴다 (예전과 같음).
//     - 주변의 간접광을 가리고 튕기는 쪽은 MeshletSurfaceCacheGI.cs (숨긴 MeshRenderer 를 짝으로 세운다).
//
// 형식과 멤버는 URP 버전마다 있거나 없으므로 리플렉션으로 찾는다. 없으면 그 기능만 꺼진다 (있는데 못 읽으면 MeshletUrpReflection 이 알린다).

using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>URP 가 색 / G 버퍼 패스 앞에서 만든 화면 공간 결과와 그것을 읽게 하는 urpFlags (없는 것은 무효 핸들, 비트 0).</summary>
    internal struct MeshletScreenTextures
    {
        public TextureHandle reflection, reflectionDistance; // SSR 색 / 광선 거리 (접촉 하드닝을 켰을 때만)
        public TextureHandle irradiance;                     // Surface Cache GI
        public uint urpFlags;

        public void UseTextures(IUnsafeRenderGraphBuilder builder)
        {
            if (reflection.IsValid())
                builder.UseTexture(reflection, AccessFlags.Read);
            if (reflectionDistance.IsValid())
                builder.UseTexture(reflectionDistance, AccessFlags.Read);
            if (irradiance.IsValid())
                builder.UseTexture(irradiance, AccessFlags.Read);
        }
    }

    public static class MeshletUrpFeatures
    {
        /// <summary>전역 스위치 (기본 켬): meshlet 이 URP SSR 에 들어가고 반사를 받는다 — 비교 / 진단용.</summary>
        public static bool screenSpaceReflection = true;

        /// <summary>전역 스위치 (기본 켬): Deferred 카메라의 Screen Space Shadows 용으로 meshlet 깊이를 프리패스에 넣는다 — 비교 / 진단용.</summary>
        public static bool screenSpaceShadows = true;

        /// <summary>전역 스위치 (기본 켬): meshlet 이 Surface Cache GI (Unity 7) 의 간접광을 받고, 주변의 간접광을 가리고 튕긴다 — 비교 / 진단용.</summary>
        public static bool surfaceCacheGI = true;

        const string k_UrpNamespace = "UnityEngine.Rendering.Universal.";
        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo s_RendererFeatures = typeof(ScriptableRenderer).GetField("m_RendererFeatures", k_Any);

        // ---- SSR ----
        static readonly Type s_SsrFeature = UrpType("ScreenSpaceReflectionRendererFeature");
        static readonly Type s_SsrVolume = UrpType("ScreenSpaceReflectionVolumeSettings");
        static readonly FieldInfo s_SsrAfterOpaque = s_SsrFeature?.GetField("afterOpaque", k_Any);
        static readonly FieldInfo s_SsrMode = s_SsrVolume?.GetField("mode", k_Any);
        static readonly FieldInfo s_SsrTemporal = s_SsrVolume?.GetField("temporalFiltering", k_Any);
        static readonly Func<UniversalResourceData, TextureHandle> s_GetSsr = ResourceGetter("ssrTexture");
        static readonly Func<UniversalResourceData, TextureHandle> s_GetSsrDistance = ResourceGetter("ssrRayDistanceTexture");
        static readonly Func<UniversalRenderingData, bool> s_WritesSmoothness = CreateSmoothnessGetter();

        // ---- 볼륨 안개 (Unity 7): 섀도맵 전체를 밉이 있는 모멘트 맵으로 바꿔 읽는다 ----
        static readonly Type s_FogFeature = UrpType("VolumetricFogRendererFeature");
        static readonly Type s_FogVolume = UrpType("FogVolumeComponent");
        static readonly FieldInfo s_FogEnabled = s_FogVolume?.GetField("volumetricFogEnabled", k_Any);

        // ---- 화면에 바로 그리는 카메라 ----
        static readonly PropertyInfo s_TileOnlyMode = typeof(UniversalRenderer).GetProperty("useTileOnlyMode", k_Any); // 없는 URP = 타일 전용 모드 없음

#if UNITY_7000_0_OR_NEWER
        // ---- Surface Cache GI. 플레이어에서는 SURFACE_CACHE_SUPPORTED 일 때만 형식이 있다 ----
        static readonly Type s_GiFeature = UrpType("SurfaceCacheGIRendererFeature");
        static readonly Type s_GiVolume = UrpType("SurfaceCacheGIVolumeOverride");
        static readonly FieldInfo s_GiEnabled = s_GiVolume?.GetField("enabled", k_Any);
        static readonly Func<UniversalResourceData, TextureHandle> s_GetIrradiance = ResourceGetter("irradianceTexture");
#endif

        static Type UrpType(string name) => typeof(UniversalRenderer).Assembly.GetType(k_UrpNamespace + name);

        static Func<UniversalResourceData, TextureHandle> ResourceGetter(string name)
        {
            MethodInfo getter = typeof(UniversalResourceData).GetProperty(name, k_Any)?.GetGetMethod(true);
            return getter != null && getter.ReturnType == typeof(TextureHandle)
                ? (Func<UniversalResourceData, TextureHandle>)Delegate.CreateDelegate(typeof(Func<UniversalResourceData, TextureHandle>), getter)
                : null;
        }

        static Func<UniversalRenderingData, bool> CreateSmoothnessGetter()
        {
            MethodInfo getter = typeof(UniversalRenderingData).GetProperty("writesSmoothnessToDepthNormalsAlpha", k_Any)?.GetGetMethod(true);
            return getter != null && getter.ReturnType == typeof(bool)
                ? (Func<UniversalRenderingData, bool>)Delegate.CreateDelegate(typeof(Func<UniversalRenderingData, bool>), getter)
                : null;
        }

        /// <summary>SSR 이 없는 URP 이거나, 있으면 필요한 멤버를 모두 읽을 수 있는가 (MeshletUrpReflection 점검).</summary>
        internal static bool canReadReflection => s_SsrFeature == null ||
            (s_SsrVolume != null && s_SsrAfterOpaque != null && s_SsrMode != null && s_SsrTemporal != null && s_GetSsr != null && s_WritesSmoothness != null);

        /// <summary>Surface Cache GI 가 없는 URP 이거나, 있으면 필요한 멤버를 모두 읽을 수 있는가 (MeshletUrpReflection 점검).</summary>
        internal static bool canReadSurfaceCache =>
#if UNITY_7000_0_OR_NEWER
            s_GiFeature == null || (s_GiEnabled != null && s_GetIrradiance != null);
#else
            true;
#endif

        // ---- 카메라마다 (MeshletBatcher.OnBeginCamera 가 렌더러들보다 먼저) ----
        static Camera s_Camera;
        static bool s_Deferred;
        static bool s_Ssr, s_SsrIsAfterOpaque, s_SsrIsTemporal;
        static RenderPassEvent s_SsrEvent;
        static bool s_Sss;
        static bool s_Gi;
        static bool s_NeedsIntermediate;
        static bool s_ShadowMapBlurred, s_HasScreenSpaceShadows;

        /// <summary>
        /// BeginCamera 뒤: 이 카메라에서 URP 가 메인 라이트 섀도맵을 넓게 흐려 읽는다 → 화면에 그림자를 드리우지 않는 캐스터도 결과에 섞인다
        /// (MeshletShadowCulling 을 쓰지 않는다). 알 수 없으면 true.
        /// </summary>
        internal static bool BlursShadowMap(Camera camera) => camera != s_Camera || s_ShadowMapBlurred;

        /// <summary>BeginCamera 뒤: URP 의 Screen Space Shadows 가 켜져 있다 (meshlet 이 그 결과를 읽는지와 관계없이). 모르면 true.</summary>
        internal static bool HasScreenSpaceShadows(Camera camera) => camera != s_Camera || s_HasScreenSpaceShadows;

        /// <summary>BeginCamera 뒤: 이 카메라에서 Surface Cache GI 가 돈다 (Unity 7).</summary>
        internal static bool surfaceCacheActive => s_Gi;

        /// <summary>beginCameraRendering (렌더러 BeginCamera 전): 이 카메라에서 돌 기능을 정한다 (URP 기능의 AddRenderPasses 와 같은 조건).</summary>
        internal static void BeginCamera(Camera camera)
        {
            s_Camera = camera;
            s_Deferred = s_Ssr = s_SsrIsAfterOpaque = s_SsrIsTemporal = s_Sss = s_Gi = false;
            s_NeedsIntermediate = false;
            s_ShadowMapBlurred = s_FogFeature != null; // 렌더러 기능을 읽지 못하면 켜져 있다고 본다
            s_HasScreenSpaceShadows = true;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer is not UniversalRenderer renderer)
                return;
            s_NeedsIntermediate = CanUseIntermediateTexture(renderer);
            s_Deferred = MeshletGBuffer.IsDeferred(renderer);
            if (s_RendererFeatures?.GetValue(renderer) is not List<ScriptableRendererFeature> features)
                return;
            s_ShadowMapBlurred = s_HasScreenSpaceShadows = false;
            foreach (ScriptableRendererFeature f in features)
            {
                if (f == null || !f.isActive)
                    continue;
                Type type = f.GetType();
                if (type == s_SsrFeature)
                    ReadReflection(f, camera);
                else if (type.Name == "ScreenSpaceShadows") // internal 클래스 (SSAO 와 같은 방식)
                {
                    s_HasScreenSpaceShadows = true;
                    ReadShadows();
                }
                else if (type == s_FogFeature)
                    s_ShadowMapBlurred = MeshletSsao.GetVolume(camera, s_FogVolume) is not { } fog || s_FogEnabled == null || ParameterValue(s_FogEnabled, fog) is not false;
#if UNITY_7000_0_OR_NEWER
                else if (type == s_GiFeature)
                    s_Gi = surfaceCacheGI && camera.cullingMask != 0 && s_GiEnabled != null &&
                           MeshletSsao.GetVolume(camera, s_GiVolume) is { } volume && ParameterValue(s_GiEnabled, volume) is true;
#endif
            }
        }

        static void ReadReflection(ScriptableRendererFeature feature, Camera camera)
        {
            if (!screenSpaceReflection || !canReadReflection || camera.orthographic)
                return;
            VolumeComponent volume = MeshletSsao.GetVolume(camera, s_SsrVolume);
            object mode = volume != null ? ParameterValue(s_SsrMode, volume) : null;
            if (mode == null || mode.ToString() == "Disabled")
                return;
            s_Ssr = true;
            s_SsrIsAfterOpaque = s_SsrAfterOpaque.GetValue(feature) is true;
            s_SsrIsTemporal = ParameterValue(s_SsrTemporal, volume) is true;
            // URP ScreenSpaceReflectionPass.Setup 의 After Opaque 이벤트
            s_SsrEvent = 25 + (mode.ToString() == "OpaquesAndTransparents" ? RenderPassEvent.AfterRenderingTransparents
                : s_Deferred ? RenderPassEvent.AfterRenderingSkybox : RenderPassEvent.BeforeRenderingTransparents);
        }

        static void ReadShadows()
        {
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            s_Sss = screenSpaceShadows && s_Deferred && asset != null && asset.supportsMainLightShadows;
        }

        static object ParameterValue(FieldInfo field, VolumeComponent volume)
        {
            object parameter = field.GetValue(volume);
            return parameter?.GetType().GetProperty("value")?.GetValue(parameter);
        }

        /// <summary>
        /// 색 / G 버퍼 패스에 ScriptableRenderPass.requiresIntermediateTexture 를 켤지. HDR, 후처리, MSAA 등을 모두 끈 Forward 카메라는 URP 가 화면
        /// (백버퍼) 에 바로 그리는데, 플러그인은 중간 텍스처에만 그릴 수 있어 meshlet 이 빠졌다.
        /// </summary>
        internal static bool RequiresIntermediateTexture(Camera camera) => s_NeedsIntermediate && camera == s_Camera;

        /// <summary>
        /// 이 렌더러에 중간 텍스처를 요청해도 되는가. 타일 전용 모드 (On-Tile) 는 중간 텍스처를 쓰지 않는 것이 전제라 요청하면 URP 가 예외를 던진다
        /// → 그 렌더러에서는 요청하지 않는다 (meshlet 은 그리지 않는다).
        /// </summary>
        internal static bool CanUseIntermediateTexture(ScriptableRenderer renderer) => s_TileOnlyMode?.GetValue(renderer) is not true;

        /// <summary>
        /// 이 기능들 때문에 깊이-노멀 프리패스가 필요한가. deferredOnly = 이 렌더러의 불투명 서브메시가 모두 G 버퍼에 그려진다.
        /// maxDepth = 프리패스가 그릴 최대 선형 깊이 (제한 없음 = 무한대). shadowDistance = 이 카메라의 그림자 거리까지도 필요하다: Deferred 조명은 그 밖에서
        /// 화면 공간 그림자를 쓰지 않는다 (GetMainLightShadowFade = 1). 거리는 Unity 7 에서 볼륨이 정하므로 패스를 기록할 때 cameraData 에서 읽는다.
        /// </summary>
        internal static bool WantsPrepass(Camera camera, bool deferredOnly, out float maxDepth, out bool shadowDistance, out string reason)
        {
            maxDepth = 0f;
            shadowDistance = false;
            reason = string.Empty;
            if (camera != s_Camera)
                return false;
            // SSR 광선은 화면의 어느 깊이에서도 부딪힌다 → 제한 없음. After Opaque 의 G 버퍼 meshlet 은 노멀 / 스무스니스가 이미 G 버퍼에 있다
            if (s_Ssr && !(s_SsrIsAfterOpaque && deferredOnly))
            {
                maxDepth = float.PositiveInfinity;
                reason = "SSR";
            }
            if (s_Gi)
            {
                maxDepth = float.PositiveInfinity;
                reason += (reason.Length > 0 ? " + " : "") + "Surface Cache GI";
            }
            if (s_Sss)
            {
                shadowDistance = true;
                reason += (reason.Length > 0 ? " + " : "") + "Screen Space Shadows";
            }
            return reason.Length > 0;
        }

        /// <summary>불투명 앞에서 모션 벡터를 읽는 기능이 있는가 → URP 는 프리패스 직후에 그리므로 meshlet 도 프리패스 바로 뒤에 (움직이지 않아도) 그린다.</summary>
        internal static bool WantsEarlyMotion(Camera camera) => camera == s_Camera && (s_Gi || (s_Ssr && !s_SsrIsAfterOpaque));

        /// <summary>
        /// After Opaque SSR 의 시간 필터가 모션 벡터를 읽는 이벤트. URP 의 모션 벡터는 늦어도 이 이벤트 앞에서 끝나고, 같은 이벤트면 먼저 넣은 meshlet 패스가
        /// URP 기능의 패스보다 먼저 돈다.
        /// </summary>
        internal static bool WantsMotionBefore(Camera camera, out RenderPassEvent readEvent)
        {
            readEvent = s_SsrEvent;
            return camera == s_Camera && s_Ssr && s_SsrIsAfterOpaque && s_SsrIsTemporal;
        }

        /// <summary>프리패스 기록: URP 프리패스가 노멀 텍스처의 알파에 스무스니스를 쓰는가 (SSR 이 켜진 카메라, URP _WRITE_SMOOTHNESS).</summary>
        internal static bool WritesSmoothness(UniversalRenderingData renderingData) => s_WritesSmoothness != null && s_WritesSmoothness(renderingData);

        /// <summary>색 / G 버퍼 / HiZ 2차 패스 기록: URP 가 이 카메라에 만든 화면 공간 결과. transparent = 투명 색 패스 (읽지 않는다).</summary>
        internal static MeshletScreenTextures GetTextures(UniversalResourceData resourceData, bool transparent)
        {
            MeshletScreenTextures t = default;
            t.reflection = t.reflectionDistance = t.irradiance = TextureHandle.nullHandle;
            if (transparent)
                return t;
            // SRV 칸이 없으면 (이 URP / DLL 의 셰이더에 없는 기능) 플래그를 켜지 않는다
            if (screenSpaceReflection && s_GetSsr != null && s_HasReflectionSrv)
            {
                t.reflection = s_GetSsr(resourceData);
                if (t.reflection.IsValid())
                {
                    t.urpFlags |= MeshletDrawData.k_UrpFlagReflection;
                    if (s_GetSsrDistance != null)
                        t.reflectionDistance = s_GetSsrDistance(resourceData);
                }
            }
#if UNITY_7000_0_OR_NEWER
            if (surfaceCacheGI && s_GetIrradiance != null && s_HasIrradianceSrv)
            {
                t.irradiance = s_GetIrradiance(resourceData);
                if (t.irradiance.IsValid())
                    t.urpFlags |= MeshletDrawData.k_UrpFlagIrradiance;
            }
#endif
            return t;
        }

        static readonly bool s_HasReflectionSrv = MeshletUrpLayout.Srv_ScreenSpaceReflectionTexture >= 0;
#if UNITY_7000_0_OR_NEWER
        static readonly bool s_HasIrradianceSrv = MeshletUrpLayout.Srv_ScreenSpaceIrradiance >= 0;
#endif
    }
}
