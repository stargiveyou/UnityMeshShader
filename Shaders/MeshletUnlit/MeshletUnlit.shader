// UnityMeshShader Unlit 과 1:1 로 대응하는 Unity 셰이더 (2026-12-02). "HuskyWork/Meshlet Lit" 의 Unlit 판.
//
// - 프로퍼티 = URP Unlit 과 같은 이름 (_BaseMap / _BaseColor / _Cutoff / _AlphaClip / _Cull, 투명 _Surface / _Blend / _SrcBlend.. — 2026-12-02)
//   → URP Unlit 머티리얼에서 셰이더만 바꿔도 값이 유지된다. 대응표: MeshletUnlitInput.hlsl 머리말.
// - 색 패스 코드 = 네이티브 PS 의 Unlit 분기와 같은 파일 (../MeshletLit/MeshletLitShared.hlsl MeshletUnlitSurface / MeshletUnlitShade):
//   URP Unlit 과 같은 식 — 베이스 색, 알파 클립 (+ MSAA 알파 투 커버리지), DBuffer 데칼 (베이스 색), SSAO, 포그.
//   투명 (2026-12-02): Surface Type / Blend Mode (Alpha / Premultiply / Additive / Multiply) — MeshletRenderer 는 투명 패스에서 같은 블렌드로.
//   meshlet 이 지원하지 않는 URP Unlit 기능 (LOD 크로스페이드, 디버그 뷰) 은 없다.
// - 패스: Unlit (공유 코드, URP Unlit 처럼 LightMode 없음 = SRPDefaultUnlit), ShadowCaster / DepthOnly / DepthNormalsOnly / MotionVectors / Meta (URP 코드).
//   **ShadowCaster 는 URP Unlit 에 없다** — MeshletRenderer 는 머티리얼과 상관없이 렌더러의 Cast Shadows 로 그림자를 드리우므로 같게 맞췄다.
//   그림자를 드리우지 않으려면 렌더러의 Cast Shadows 를 끈다 (MeshRenderer / MeshletRenderer 둘 다).
// - 키워드는 머티리얼 에디터 (MeshletUnlitShaderGUI) 가 정한다 (URP Unlit 에디터와 같은 규칙).
Shader "HuskyWork/Meshlet Unlit"
{
    Properties
    {
        [MainTexture] _BaseMap("Texture", 2D) = "white" {}
        [MainColor] _BaseColor("Color", Color) = (1,1,1,1)
        _Cutoff("Alpha Cutoff", Range(0.0, 1.0)) = 0.5

        // 렌더 상태 (URP Unlit 과 같은 이름 — 투명은 2026-12-02 부터)
        _Surface("__surface", Float) = 0.0
        _Blend("__mode", Float) = 0.0
        [HideInInspector] _BlendOp("__blendop", Float) = 0.0
        [HideInInspector] _SrcBlend("__src", Float) = 1.0
        [HideInInspector] _DstBlend("__dst", Float) = 0.0
        [HideInInspector] _SrcBlendAlpha("__srcA", Float) = 1.0
        [HideInInspector] _DstBlendAlpha("__dstA", Float) = 0.0
        [HideInInspector] _ZWrite("__zw", Float) = 1.0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Render Face", Float) = 2.0
        [ToggleUI] _AlphaClip("Alpha Clipping", Float) = 0.0
        [HideInInspector] _AlphaToMask("__alphaToMask", Float) = 0.0
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "UniversalMaterialType" = "Unlit"
            "IgnoreProjector" = "True"
        }
        LOD 100

        Pass
        {
            Name "Unlit"

            Blend [_SrcBlend][_DstBlend], [_SrcBlendAlpha][_DstBlendAlpha]
            BlendOp [_BlendOp]
            ZWrite [_ZWrite]
            Cull [_Cull]
            AlphaToMask [_AlphaToMask]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex MeshletUnlitForwardVertex
            #pragma fragment MeshletUnlitForwardFragment

            // 머티리얼 키워드 (네이티브: MeshletDrawData.materialFlags)
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma shader_feature_local_fragment _SURFACE_TYPE_TRANSPARENT
            #pragma shader_feature_local_fragment _ALPHAMODULATE_ON

            // URP 전역 키워드 (URP Unlit 과 같은 것. 네이티브는 상위 집합 고정 + 데이터로 무력화 — Source~/Shaders/MeshletUrpKeywords.hlsl)
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fragment _ _DBUFFER_MRT1 _DBUFFER_MRT2 _DBUFFER_MRT3
            #pragma multi_compile_fragment _ _EXPOSURE   // Unity 6.7 / 7 Use Exposure (2026-12-23)
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Fog.hlsl"

            #pragma multi_compile_instancing

            #include "MeshletUnlitForwardPass.hlsl"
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
            #pragma multi_compile_instancing
            // 점 / 스폿 라이트 그림자 (네이티브 PASS_FLAG_PUNCTUAL_SHADOW)
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "MeshletUnlitInput.hlsl"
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
            #pragma multi_compile_instancing

            #include "MeshletUnlitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthOnlyPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            // URP Unlit 과 같은 이름 (깊이-노멀 프리패스가 DepthNormals / DepthNormalsOnly 둘 다 그린다). 노멀 = 정점 노멀 (네이티브 프리패스와 같음)
            Name "DepthNormalsOnly"
            Tags { "LightMode" = "DepthNormalsOnly" }

            ZWrite On
            Cull [_Cull]

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex DepthNormalsVertex
            #pragma fragment DepthNormalsFragment

            #pragma shader_feature_local _ALPHATEST_ON
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            // 렌더링 레이어 (데칼 레이어 — 네이티브 프리패스도 URP 렌더링 레이어 텍스처에 쓴다)
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RenderingLayers.hlsl"
            #pragma multi_compile_instancing

            #include "MeshletUnlitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/UnlitDepthNormalsPass.hlsl"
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

            #include "MeshletUnlitInput.hlsl"
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/ObjectMotionVectors.hlsl"
            ENDHLSL
        }

        // 간접광용 알베도 (2026-12-25, URP Unlit 의 Meta 패스 그대로)
        Pass
        {
            Name "Meta"
            Tags { "LightMode" = "Meta" }
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex UniversalVertexMeta
            #pragma fragment UniversalFragmentMetaUnlit
            #pragma shader_feature EDITOR_VISUALIZATION

            #include "MeshletUnlitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/UnlitMetaPass.hlsl"
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
    CustomEditor "HuskyLibs.Rendering.MeshShader.Editor.MeshletUnlitShaderGUI"
}
