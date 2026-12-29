// "Meshlet 셰이더 만들기" 창을 확인하는 예제 셰이더 (2026-12-29). 직접 만든 URP 셰이더의 흔한 모양: 위를 보는 면에 눈이 쌓인다.
// customShaderToolCreate.cs 가 이 파일을 프로젝트의 Assets/MeshletExample 에 복사하고 meshlet 에 연결한다.
// 색 패스가 UniversalForwardOnly 라 Deferred+ 렌더러에서도 MeshRenderer 는 Forward 로 그려진다 (meshlet 은 G 버퍼로 그린다).
Shader "MeshletExample/Snow"
{
    Properties
    {
        [MainTexture] _BaseMap("Base Map", 2D) = "white" {}
        [MainColor] _BaseColor("Base Color", Color) = (1, 1, 1, 1)
        [Normal] _BumpMap("Normal Map", 2D) = "bump" {}
        _BumpScale("Normal Scale", Float) = 1
        _Smoothness("Smoothness", Range(0, 1)) = 0.4

        [Header(Snow)]
        _SnowMap("Snow Map", 2D) = "white" {}
        [NoScaleOffset] [Normal] _SnowNormal("Snow Normal", 2D) = "bump" {}
        _SnowColor("Snow Color", Color) = (0.92, 0.96, 1, 1)
        _SnowAmount("Snow Amount", Range(0, 2)) = 1.2
        _SnowSharpness("Snow Sharpness", Range(1, 16)) = 5
        _SnowSmoothness("Snow Smoothness", Range(0, 1)) = 0.75
        [Toggle(_SNOW_SPARKLE)] _SnowSparkle("Sparkle", Float) = 0
        [HDR] _SparkleColor("Sparkle Color", Color) = (0.6, 0.8, 1.2, 1)

        [Header(Render State)]
        [Toggle(_ALPHATEST_ON)] _AlphaClip("Alpha Clip", Float) = 0
        _Cutoff("Alpha Cutoff", Range(0, 1)) = 0.5
        [Enum(UnityEngine.Rendering.CullMode)] _Cull("Cull", Float) = 2
    }

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" "UniversalMaterialType" = "Lit" }

        HLSLINCLUDE
        #pragma target 4.5
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/SurfaceInput.hlsl"

        TEXTURE2D(_SnowMap);    SAMPLER(sampler_SnowMap);
        TEXTURE2D(_SnowNormal); SAMPLER(sampler_SnowNormal);

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
            float4 _SnowMap_ST;
            half4  _BaseColor;
            half4  _SnowColor;
            half4  _SparkleColor;
            float  _BumpScale;
            float  _Smoothness;
            float  _SnowAmount;
            float  _SnowSharpness;
            float  _SnowSmoothness;
            float  _Cutoff;
        CBUFFER_END

        // URP 의 그림자 / 깊이 패스가 알파 클립에서 부른다
        half4 SampleBaseMap(float2 uv) { return half4(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv)); }

        struct SnowAttributes
        {
            float4 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 tangentOS  : TANGENT;
            float2 uv         : TEXCOORD0;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        struct SnowVaryings
        {
            float4 positionCS : SV_POSITION;
            float3 positionWS : TEXCOORD0;
            float3 normalWS   : TEXCOORD1;
            float4 tangentWS  : TEXCOORD2;
            float2 uv         : TEXCOORD3;
            UNITY_VERTEX_INPUT_INSTANCE_ID
        };

        SnowVaryings SnowVertex(SnowAttributes input)
        {
            SnowVaryings output = (SnowVaryings)0;
            UNITY_SETUP_INSTANCE_ID(input);
            UNITY_TRANSFER_INSTANCE_ID(input, output);
            VertexPositionInputs position = GetVertexPositionInputs(input.positionOS.xyz);
            VertexNormalInputs normal = GetVertexNormalInputs(input.normalOS, input.tangentOS);
            output.positionCS = position.positionCS;
            output.positionWS = position.positionWS;
            output.normalWS = normal.normalWS;
            output.tangentWS = float4(normal.tangentWS, input.tangentOS.w * GetOddNegativeScale());
            output.uv = input.uv;
            return output;
        }

        // ---- 표면 계산. meshlet 으로 옮기는 부분 ----
        float SnowMask(float3 normalWS)
        {
            return saturate(pow(saturate(normalize(normalWS).y), _SnowSharpness) * _SnowAmount);
        }

        float SnowAlpha(float2 uv)
        {
            return SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, TRANSFORM_TEX(uv, _BaseMap)).a * _BaseColor.a;
        }

        float3 SnowNormalTS(float2 uv, float3 normalWS)
        {
            float3 rock = UnpackNormalScale(SAMPLE_TEXTURE2D(_BumpMap, sampler_BumpMap, TRANSFORM_TEX(uv, _BaseMap)), _BumpScale);
            float3 snow = UnpackNormalScale(SAMPLE_TEXTURE2D(_SnowNormal, sampler_SnowNormal, TRANSFORM_TEX(uv, _SnowMap)), 1.0);
            return normalize(lerp(rock, snow, SnowMask(normalWS)));
        }

        float3 SnowSparkle(float3 positionWS)
        {
            float3 wave = sin(positionWS * float3(23.0, 19.0, 29.0));
            return _SparkleColor.rgb * pow(saturate(wave.x * wave.y * wave.z), 2.0);
        }
        // ---- 여기까지 ----

        float3 SnowPixelNormal(SnowVaryings input, float3 normalTS)
        {
            float3 bitangent = input.tangentWS.w * cross(input.normalWS, input.tangentWS.xyz);
            return NormalizeNormalPerPixel(TransformTangentToWorld(normalTS, half3x3(input.tangentWS.xyz, bitangent, input.normalWS)));
        }
        ENDHLSL

        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex SnowVertex
            #pragma fragment SnowFragment
            #pragma shader_feature_local_fragment _SNOW_SPARKLE
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BLENDING
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_BOX_PROJECTION
            #pragma multi_compile_fragment _ _REFLECTION_PROBE_ATLAS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile _ _CLUSTER_LIGHT_LOOP
            #pragma multi_compile_fragment _ _EXPOSURE
            #pragma multi_compile_instancing
            #include_with_pragmas "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Fog.hlsl"
            #define _SHADOW_RECEIVER_NORMAL_BIAS 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            half4 SnowFragment(SnowVaryings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                SurfaceData surface = (SurfaceData)0;
                float mask = SnowMask(input.normalWS);
                float3 rock = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, TRANSFORM_TEX(input.uv, _BaseMap)).rgb * _BaseColor.rgb;
                float3 snow = SAMPLE_TEXTURE2D(_SnowMap, sampler_SnowMap, TRANSFORM_TEX(input.uv, _SnowMap)).rgb * _SnowColor.rgb;
                surface.albedo = lerp(rock, snow, mask);
                surface.smoothness = lerp(_Smoothness, _SnowSmoothness, mask);
                surface.occlusion = 1.0;
                surface.alpha = SnowAlpha(input.uv);
                surface.normalTS = SnowNormalTS(input.uv, input.normalWS);
            #if defined(_SNOW_SPARKLE)
                surface.emission = SnowSparkle(input.positionWS) * mask;
            #endif
            #if defined(_ALPHATEST_ON)
                clip(surface.alpha - _Cutoff);
            #endif

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.positionCS = input.positionCS;
                inputData.normalWS = SnowPixelNormal(input, surface.normalTS);
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
            #if defined(MAIN_LIGHT_CALCULATE_SHADOWS)
                inputData.shadowCoord = TransformWorldToShadowCoord(input.positionWS);
            #endif
                inputData.fogCoord = InitializeInputDataFog(float4(input.positionWS, 1.0), 0.0);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);
                inputData.shadowMask = half4(1, 1, 1, 1);
                inputData.bakedGI = SAMPLE_GI(0, half3(0, 0, 0), inputData.normalWS);

                half4 color = UniversalFragmentPBR(inputData, surface);
                color.rgb = MixFog(color.rgb, inputData.fogCoord);
                return half4(color.rgb, 1.0);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ColorMask 0
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex ShadowPassVertex
            #pragma fragment ShadowPassFragment
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include "Packages/com.unity.render-pipelines.universal/Shaders/ShadowCasterPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ColorMask R
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex DepthOnlyVertex
            #pragma fragment DepthOnlyFragment
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthOnlyPass.hlsl"
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormalsOnly"
            Tags { "LightMode" = "DepthNormalsOnly" }
            Cull [_Cull]

            HLSLPROGRAM
            #pragma vertex SnowVertex
            #pragma fragment SnowDepthNormals
            #pragma shader_feature_local_fragment _ALPHATEST_ON
            #pragma multi_compile_instancing

            half4 SnowDepthNormals(SnowVaryings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
            #if defined(_ALPHATEST_ON)
                clip(SnowAlpha(input.uv) - _Cutoff);
            #endif
                return half4(SnowPixelNormal(input, SnowNormalTS(input.uv, input.normalWS)), 0.0);
            }
            ENDHLSL
        }
    }
}
