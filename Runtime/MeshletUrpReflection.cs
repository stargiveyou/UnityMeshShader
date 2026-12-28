// URP 내부 멤버 점검 (2026-12-23)
//
// 이 패키지는 공개 API 가 없는 URP 값 몇 개를 리플렉션으로 읽는다. URP 가 이름을 바꾸면 그 기능만 조용히 꺼지므로 (예: Unity 7 의 추가 라이트 섀도 패스),
// 처음 카메라를 그릴 때 한 번 모두 확인하고 없는 것이 있으면 어떤 기능이 꺼지는지 콘솔에 경고한다. 모두 있으면 아무것도 출력하지 않는다.
// 리플렉션을 새로 추가하면 여기에도 추가한다.

using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using ForwardLights = UnityEngine.Rendering.Universal.Internal.ForwardLights;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletUrpReflection
    {
        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static bool s_Checked;

        internal static void CheckOnce()
        {
            if (s_Checked)
                return;
            s_Checked = true;
            List<string> missing = FindMissing();
            if (missing.Count > 0)
                Debug.LogWarning($"[UnityMeshShader] 이 URP 버전 (Unity {Application.unityVersion}) 에서 찾을 수 없는 내부 멤버가 있어 일부 기능이 꺼지거나 대체 계산을 씁니다:\n- " +
                                 string.Join("\n- ", missing));
            // URP Lit PS 는 DLL 을 빌드한 에디터의 URP 셰이더로 컴파일된다. 다른 버전에서 쓰면 식이 다를 수 있다 (예: Unity 7 은 직접광에 1/PI → 17.6 DLL 은 약 3 배 밝음)
            string[] v = Application.unityVersion.Split('.');
            int built = MeshletUrpLayout.UnityVersion / 10000;
            if (v.Length >= 2 && int.TryParse(v[0], out int major) && int.TryParse(v[1], out int minor) && major + minor != built)
                Debug.LogWarning($"[UnityMeshShader] 플러그인 DLL 의 URP Lit 셰이더가 다른 Unity 버전 ({MeshletUrpLayout.UnityVersion}) 의 URP 로 빌드됐습니다 " +
                                 $"(현재 {Application.unityVersion}). 밝기나 그림자가 URP Lit 과 다를 수 있으니 이 프로젝트에서 Source~/build.bat 으로 다시 빌드하세요.");
        }

        /// <summary>찾을 수 없는 URP 내부 멤버와 영향받는 기능. 비어 있으면 모두 있다.</summary>
        public static List<string> FindMissing()
        {
            var missing = new List<string>();
            void Need(bool found, string what)
            {
                if (!found)
                    missing.Add(what);
            }

            Need(MeshletShadows.canReadAdditionalSlices, "AdditionalLightsShadowCasterPass 의 섀도 슬라이스: 점 / 스폿 라이트에 meshlet 그림자가 생기지 않음");
            Need(Has(typeof(UniversalRenderPipelineAsset), "softShadowQuality"), "UniversalRenderPipelineAsset.softShadowQuality: 소프트 섀도 품질이 에셋 설정과 다를 수 있음");
#if UNITY_7000_0_OR_NEWER
            Need(Has(typeof(UniversalRenderPipelineAsset), "mainLightShadowsPCSS"), "UniversalRenderPipelineAsset.mainLightShadowsPCSS: 레이트레이싱 그림자를 쓰는 카메라의 다른 물체가 PCSS 대신 일반 소프트 섀도로 그려짐");
#endif
            Need(Has(typeof(ScriptableRenderer), "m_RendererFeatures"), "ScriptableRenderer.m_RendererFeatures: SSAO / 데칼 / SSR / Screen Space Shadows / Surface Cache GI / 레이트레이싱 수신자 연동이 꺼짐");
            Need(Has(typeof(UniversalRenderer), "renderingModeActual"), "UniversalRenderer.renderingModeActual: Deferred 카메라에서도 meshlet 을 Forward 로 그림");
            Need(MeshletSsao.canReadVolume, "ScreenSpaceAmbientOcclusionVolumeOverride: SSAO 프리패스의 깊이 제한이 꺼짐");

            Need(MeshletUrpFeatures.canReadReflection, "ScreenSpaceReflectionRendererFeature / ScreenSpaceReflectionVolumeSettings / UniversalResourceData.ssrTexture: meshlet 이 SSR 에서 빠짐");
            Need(MeshletUrpFeatures.canReadSurfaceCache, "SurfaceCacheGIVolumeOverride.enabled / UniversalResourceData.irradianceTexture: meshlet 이 Surface Cache GI 의 간접광을 받지 않음");
            Need(MeshletUrpLighting.canReadExposure, "UniversalResourceData.exposureMultiplier: Use Exposure 가 켜져 있으면 meshlet 밝기가 URP Lit 과 다름");
            Need(MeshletShadows.canReadSlopeBias, "ShadowUtils.GetSlopeScaleDepthBias: Depth Bias Mode 가 Slope Scale 이면 meshlet 그림자 바이어스가 URP 와 다름");

            Need(MeshletShadowCulling.canReadFilter, "UniversalShadowData.softShadowKernelRadiusPercent / UniversalRenderPipelineAsset.mainLightShadowsPCSS / UniversalAdditionalLightData 의 PCSS 값: 화면에 보이지 않는 그림자의 캐스터도 그림 (느려질 뿐 화면은 같음)");

            Type manager = PropertyType(typeof(ForwardLights), "reflectionProbeManager");
            Need(Has(typeof(UniversalRenderer), "m_ForwardLights") && manager != null && PropertyType(manager, "atlasRT") != null,
                "ForwardLights.reflectionProbeManager.atlasRT: 반사 프로브 대신 스카이 반사만 보임");
            Need(typeof(DecalRendererFeature).GetMethod("GetTechnique", k_Any, null, new[] { typeof(ScriptableRenderer) }, null) != null &&
                 Has(typeof(DecalRendererFeature), "requiresDecalLayers"), "DecalRendererFeature.GetTechnique / requiresDecalLayers: 데칼 연동이 꺼짐");

            Type motion = PropertyType(typeof(UniversalAdditionalCameraData), "motionVectorsPersistentData");
            Need(motion != null && Has(motion, "viewProjection") && Has(motion, "previousViewProjection"),
                "UniversalAdditionalCameraData.motionVectorsPersistentData: 모션 벡터를 자체 이력으로 계산함");
            Need(typeof(UniversalCameraData).GetMethod("IsTemporalAAEnabled", k_Any, null, Type.EmptyTypes, null) != null &&
                 typeof(UniversalCameraData).GetMethod("GetProjectionMatrixNoJitter", k_Any, null, new[] { typeof(int) }, null) != null,
                "UniversalCameraData.IsTemporalAAEnabled / GetProjectionMatrixNoJitter: TAA 판단과 지터 없는 투영을 대체 계산함");
            Type taa = typeof(UniversalCameraData).GetField("taaSettings", k_Any)?.FieldType;
            Need(Has(typeof(UniversalCameraData), "imageScalingMode") && taa != null && Has(taa, "mipBias"),
                "UniversalCameraData.imageScalingMode / taaSettings.mipBias: 업스케일링에서 텍스처 밉 바이어스가 URP 와 다를 수 있음");
            return missing;
        }

        static bool Has(Type type, string name) => type.GetField(name, k_Any) != null || type.GetProperty(name, k_Any) != null;

        static Type PropertyType(Type type, string name) => type.GetProperty(name, k_Any)?.PropertyType;
    }
}
