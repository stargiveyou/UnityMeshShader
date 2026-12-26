// UnityMeshShader 표준 Lit 과 1:1 로 대응하는 Unity 셰이더 (2026-12-01).
//
// - 프로퍼티 / 키워드 = MeshletRenderer 가 표준 Lit 으로 읽는 것만 (C# MeshletMaterialReader URP Lit 경로, MeshletDrawData 필드).
//   이름은 URP Lit 과 같다 → URP Lit 머티리얼에서 셰이더만 바꿔도 값이 유지된다. 대응표: MeshletLitInput.hlsl 머리말.
// - 색 패스의 표면 / 조명 코드 = 네이티브 PS 와 같은 파일 (MeshletLitShared.hlsl) → MeshRenderer 로 그린 것과 MeshletRenderer 로 그린 것이
//   같은 식. meshlet 이 지원하지 않는 URP Lit 기능 (라이트맵 / 섀도마스크, 라이트 쿠키, LOD 크로스페이드, 디버그 뷰) 은 이 셰이더에도 없다.
//   2026-12-02 추가: 패럴랙스 (_PARALLAXMAP), DBuffer 데칼 (_DBUFFER_MRT1/2/3) + DepthNormals 렌더링 레이어, 스페큘러 하이라이트 / 환경 반사 끄기,
//   클리어코트 (URP Complex Lit 의 _CLEARCOAT / _CLEARCOATMAP), 투명 (Surface Type / Blend Mode / Preserve Specular — URP Lit 과 같은 프로퍼티).
//   2026-12-26 추가: Parallax Occlusion Mapping (_PARALLAX_OCCLUSION, MeshletLitParallax.hlsl) — URP Lit 에 없는 이 셰이더만의 선택 옵션 (기본 꺼짐).
// - 패스: UniversalForward (공유 코드), UniversalGBuffer (공유 코드, 2026-12-24), ShadowCaster / DepthOnly / MotionVectors (URP 코드 —
//   네이티브 패스가 같은 식을 쓴다), DepthNormals (공유 코드의 픽셀 노멀), Meta (URP 식 + 공유 표면 코드, 2026-12-25).
//   URP 의 Deferred / Deferred+ 렌더러는 불투명 물체를 UniversalGBuffer 패스로만 그린다 (UniversalForward 는 부르지 않는다).
//   클리어코트는 G 버퍼에 담을 수 없다 → 그 렌더러의 MeshRenderer 에서는 코팅 층 없이 그려진다 (MeshletRenderer 는 Forward 로 그려 코팅이 나온다).
// - 키워드는 머티리얼 에디터 (MeshletLitShaderGUI) 가 텍스처 / 값에서 정한다 (URP Lit 에디터와 같은 규칙).
Shader "HuskyWork/Meshlet Lit"
{
    Properties
    {
        // 워크플로 (0 = Specular → _SPECULAR_SETUP, 1 = Metallic)
        [HideInInspector] _WorkflowMode("WorkflowMode", Float) = 1.0

        [MainTexture] _BaseMap("Albedo", 2D) = "white" {}
        [MainColor] _BaseColor("Color", Color) = (1,1,1,1)

        _Cutoff("Alpha Cutoff", Range(0.0, 1.0)) = 0.5

        _Smoothness("Smoothness", Range(0.0, 1.0)) = 0.5
        _SmoothnessTextureChannel("Smoothness texture channel", Float) = 0

        _Metallic("Metallic", Range(0.0, 1.0)) = 0.0
        _MetallicGlossMap("Metallic", 2D) = "white" {}

        _SpecColor("Specular", Color) = (0.2, 0.2, 0.2)
        _SpecGlossMap("Specular", 2D) = "white" {}

        _BumpScale("Scale", Float) = 1.0
        _BumpMap("Normal Map", 2D) = "bump" {}

        _Parallax("Scale", Range(0.005, 0.08)) = 0.005
        _ParallaxMap("Height Map", 2D) = "black" {}
        // Parallax Occlusion Mapping (2026-12-26, URP Lit 에는 없다): 1 이고 높이 맵이 있으면 _PARALLAX_OCCLUSION. 0 = URP Lit 과 같은 1 스텝 패럴랙스
        [ToggleUI] _ParallaxOcclusion("Parallax Occlusion", Float) = 0.0
        _ParallaxSteps("Max Steps", Range(4, 64)) = 32

        _OcclusionStrength("Strength", Range(0.0, 1.0)) = 1.0
        _OcclusionMap("Occlusion", 2D) = "white" {}

        [HDR] _EmissionColor("Color", Color) = (0,0,0)
        _EmissionMap("Emission", 2D) = "white" {}

        _DetailMask("Detail Mask", 2D) = "white" {}
        _DetailAlbedoMapScale("Scale", Range(0.0, 2.0)) = 1.0
        _DetailAlbedoMap("Detail Albedo x2", 2D) = "linearGrey" {}
        _DetailNormalMapScale("Scale", Range(0.0, 2.0)) = 1.0
        [Normal] _DetailNormalMap("Normal Map", 2D) = "bump" {}

        // 스페큘러 하이라이트 / 환경 반사 끄기 (URP Lit 과 같은 이름, 0 → _SPECULARHIGHLIGHTS_OFF / _ENVIRONMENTREFLECTIONS_OFF)
        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _EnvironmentReflections("Environment Reflections", Float) = 1.0
        // SSR 받기 끄기 (URP Lit 과 같은 이름, 0 → _SCREENSPACEREFLECTIONS_OFF, 2026-12-25)
        [ToggleOff] _ScreenSpaceReflections("Screen Space Reflections", Float) = 1.0

        // 클리어코트 (URP Complex Lit 과 같은 이름 → _CLEARCOAT / _CLEARCOATMAP)
        [ToggleUI] _ClearCoat("Clear Coat", Float) = 0.0
        _ClearCoatMap("Clear Coat Map", 2D) = "white" {}
        _ClearCoatMask("Clear Coat Mask", Range(0.0, 1.0)) = 0.0
        _ClearCoatSmoothness("Clear Coat Smoothness", Range(0.0, 1.0)) = 1.0

        // 렌더 상태 (URP Lit 과 같은 이름 — 투명은 2026-12-02 부터: MeshletRenderer 가 투명 패스에서 같은 블렌드로 그린다)
        _Surface("__surface", Float) = 0.0
        _Blend("__blend", Float) = 0.0
        [HideInInspector] _BlendOp("__blendop", Float) = 0.0
        [HideInInspector] _SrcBlend("__src", Float) = 1.0
        [HideInInspector] _DstBlend("__dst", Float) = 0.0
        [HideInInspector] _SrcBlendAlpha("__srcA", Float) = 1.0
        [HideInInspector] _DstBlendAlpha("__dstA", Float) = 0.0
        [HideInInspector] _ZWrite("__zw", Float) = 1.0
        [HideInInspector] _BlendModePreserveSpecular("_BlendModePreserveSpecular", Float) = 1.0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Render Face", Float) = 2.0
        [ToggleUI] _AlphaClip("Alpha Clipping", Float) = 0.0
        [HideInInspector] _AlphaToMask("__alphaToMask", Float) = 0.0
        [ToggleUI] _ReceiveShadows("Receive Shadows", Float) = 1.0

    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "UniversalMaterialType" = "Lit"
            "IgnoreProjector" = "True"
        }
        LOD 300

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Blend [_SrcBlend][_DstBlend], [_SrcBlendAlpha][_DstBlendAlpha]
            BlendOp [_BlendOp]
            ZWrite [_ZWrite]
            Cull [_Cull]
            AlphaToMask [_AlphaToMask]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MeshletLitForwardVertex
            #pragma fragment MeshletLitForwardFragment

            // 머티리얼 키워드 (네이티브: MeshletDrawData.materialFlags / _SPECULAR_SETUP 은 PS 변형)
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _PARALLAXMAP
            #pragma shader_feature_local _PARALLAX_OCCLUSION
            #pragma shader_feature_local _RECEIVE_SHADOWS_OFF
            #pragma shader_feature_local _ _DETAIL_MULX2 _DETAIL_SCALED
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma shader_feature_local_fragment _EMISSION
            #pragma shader_feature_local_fragment _METALLICSPECGLOSSMAP
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local_fragment _OCCLUSIONMAP
            #pragma shader_feature_local_fragment _SPECULAR_SETUP
            // 2026-12-02: 투명 / 하이라이트 · 반사 끄기 / 클리어코트 (네이티브: materialFlags 런타임 분기, MeshletLitFragmentPBR)
            #pragma shader_feature_local_fragment _SURFACE_TYPE_TRANSPARENT
            #pragma shader_feature_local_fragment _ _ALPHAPREMULTIPLY_ON _ALPHAMODULATE_ON
            #pragma shader_feature_local_fragment _SPECULARHIGHLIGHTS_OFF
            #pragma shader_feature_local_fragment _ENVIRONMENTREFLECTIONS_OFF
            #pragma shader_feature_local_fragment _SCREENSPACEREFLECTIONS_OFF
            #pragma shader_feature_local_fragment _ _CLEARCOAT _CLEARCOATMAP

            // URP 전역 키워드: 네이티브 PS 가 지원하는 것만 (Source~/Shaders/MeshletUrpKeywords.hlsl — 네이티브는 상위 집합으로 고정하고
            // 꺼진 기능을 데이터로 무력화, 여기서는 URP 가 켠 변형)
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #if UNITY_VERSION >= 70000000
            #pragma multi_compile_fragment _ _SHADOWS_PCSS   // Unity 7 내장 PCSS (2026-12-24, 네이티브: 고정 + 라이트 값으로 판정). Unity 6 URP 에는 없다
            #endif
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fragment _ _SCREEN_SPACE_REFLECTION   // SSR (2026-12-25, 네이티브: 런타임 판정)
            #if UNITY_VERSION >= 70000000
            #pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE   // Unity 7 Surface Cache GI (2026-12-25, 네이티브: 런타임 판정). Unity 6 에는 넣지 않는다 (네이티브와 같음)
            #endif
            #pragma multi_compile _ _LIGHT_LAYERS
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _EXPOSURE   // Unity 6.7 / 7 Use Exposure (2026-12-23, 네이티브: 고정 + 런타임 판정)
            #pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3   // DBuffer 데칼 (2026-12-02, 네이티브: MRT3 고정 + 런타임 텍스처 수)
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Fog.hlsl"

            #pragma multi_compile_instancing

            #include "MeshletLitForwardPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            // URP Deferred / Deferred+ (2026-12-24). 이름은 "GBuffer" 여야 한다: URP 가 이 이름으로 Deferred 렌더러가 없는 빌드에서 변형을 뺀다.
            // 스텐실 (Lit) 은 URP 가 SubShader 의 UniversalMaterialType 태그로 정한다
            Name "GBuffer"
            Tags { "LightMode" = "UniversalGBuffer" }

            ZWrite [_ZWrite]
            ZTest LEqual
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles3 glcore
            #pragma vertex MeshletLitForwardVertex
            #pragma fragment MeshletLitGBufferFragment

            // 머티리얼 키워드 (불투명만 — 투명 / 클리어코트 키워드는 여기서 쓰지 않는다)
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _PARALLAXMAP
            #pragma shader_feature_local _PARALLAX_OCCLUSION
            #pragma shader_feature_local _ _DETAIL_MULX2 _DETAIL_SCALED
            #pragma shader_feature_local_fragment _RECEIVE_SHADOWS_OFF
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma shader_feature_local_fragment _EMISSION
            #pragma shader_feature_local_fragment _METALLICSPECGLOSSMAP
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local_fragment _OCCLUSIONMAP
            #pragma shader_feature_local_fragment _SPECULAR_SETUP
            #pragma shader_feature_local_fragment _SPECULARHIGHLIGHTS_OFF
            #pragma shader_feature_local_fragment _ENVIRONMENTREFLECTIONS_OFF
            #pragma shader_feature_local_fragment _SCREENSPACEREFLECTIONS_OFF

            // URP 전역 키워드: URP Lit 의 GBuffer 패스 중 ForwardLit 이 지원하는 기능만. 직접광 / 그림자 / SSAO / 포그는 URP 가 Deferred 조명에서 계산한다.
            // _REFLECTION_PROBE_ATLAS 는 URP Lit 처럼 선언하지 않는다 (선언하지 않으면 URP 가 클러스터에서 늘 아틀라스를 쓴다)
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _SCREEN_SPACE_REFLECTION   // SSR (2026-12-25, 네이티브: 런타임 판정)
            #if UNITY_VERSION >= 70000000
            #pragma multi_compile_fragment _ _SCREEN_SPACE_IRRADIANCE   // Unity 7 Surface Cache GI (2026-12-25, 네이티브: 런타임 판정). Unity 6 에는 넣지 않는다 (네이티브와 같음)
            #endif
            #pragma multi_compile_fragment _ _EXPOSURE
            #pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
            // G 버퍼 구성 (타깃 수 / 번호 / 노멀 인코딩): URP GBufferCommon.hlsl 이 이 키워드들로 정한다
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #pragma multi_compile_fragment _ _RENDER_PASS_ENABLED
            #pragma multi_compile_fragment _ LIGHTMAP_SHADOW_MIXING
            #pragma multi_compile_fragment _ SHADOWS_SHADOWMASK
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"

            #pragma multi_compile_instancing
            #pragma instancing_options renderinglayer

            #include "MeshletLitGBufferPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowPassVertex
            #pragma fragment ShadowPassFragment

            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma multi_compile_instancing
            // 점 / 스폿 라이트 그림자 (네이티브 PASS_FLAG_PUNCTUAL_SHADOW)
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "MeshletLitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/ShadowCasterPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ColorMask R
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DepthOnlyVertex
            #pragma fragment DepthOnlyFragment

            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma multi_compile_instancing

            #include "MeshletLitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthOnlyPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MeshletLitForwardVertex
            #pragma fragment MeshletLitDepthNormalsFragment

            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _PARALLAXMAP
            #pragma shader_feature_local _PARALLAX_OCCLUSION
            #pragma shader_feature_local _ _DETAIL_MULX2 _DETAIL_SCALED
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local_fragment _METALLICSPECGLOSSMAP
            #pragma shader_feature_local_fragment _SPECULAR_SETUP
            #pragma shader_feature_local_fragment _SCREENSPACEREFLECTIONS_OFF
            // SSR 이 켜지면 URP 가 노멀 텍스처의 알파에 매끄러움을 요구한다 (2026-12-25)
            #pragma multi_compile_fragment _ _WRITE_SMOOTHNESS
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            // 렌더링 레이어 (데칼 레이어, 2026-12-02 — 네이티브 프리패스도 URP 렌더링 레이어 텍스처에 쓴다)
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
            #pragma multi_compile_instancing

            #include "MeshletLitDepthNormalsPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "MotionVectors"
            Tags { "LightMode" = "MotionVectors" }
            ColorMask RG
            Cull [_Cull]

            HLSLPROGRAM
            #pragma shader_feature_local _ALPHATEST_ON

            #include "MeshletLitInput.hlsl"
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ObjectMotionVectors.hlsl"
            ENDHLSL
        }

        // 간접광용 알베도 / 이미션 (2026-12-25, URP Lit 의 Meta 패스와 같은 키워드)
        Pass
        {
            Name "Meta"
            Tags { "LightMode" = "Meta" }
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex UniversalVertexMeta
            #pragma fragment UniversalFragmentMetaLit

            #pragma shader_feature_local _ _DETAIL_MULX2 _DETAIL_SCALED
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma shader_feature_local_fragment _METALLICSPECGLOSSMAP
            #pragma shader_feature_local_fragment _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local_fragment _SPECULAR_SETUP
            #pragma shader_feature EDITOR_VISUALIZATION

            // URP Lit 처럼 늘 읽는다: 이미션을 쓸지는 키워드가 아니라 머티리얼의 Global Illumination 플래그로 정한다
            #define _EMISSION 1

            #include "MeshletLitMetaPass.hlsl"
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
    CustomEditor "HuskyLibs.Rendering.MeshShader.Editor.MeshletLitShaderGUI"
}
