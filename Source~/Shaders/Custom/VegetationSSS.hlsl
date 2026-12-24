// Shader Graphs/VegetationSSS_Graph  (Assets/Scenes/Garden/Shaders/VegetationSSS_Graph.shadergraph, URP Lit 타깃, 메탈릭 워크플로)
// C# 쪽: Runtime/CustomShaders/VegetationSSS.cs
//
// 텍스처 슬롯   0 _BaseMap (RGB 베이스 색, A 알파)   1 _NormalMap   3 _MaskMap (R 스무스니스, G 오클루전)   4 _ScatteringColor
// 파라미터      P0 = (_Smoothness, _NormalStrength, _Vertex_Color_AO, _ENABLE_SSS 키워드 0/1)
//               P1 = (_ScatteringIntensity, _FresnelDamping, 0, 0)
// 그래프의 계산 (노드 → 여기):
//   Base Color = BaseMap.rgb, Alpha = BaseMap.a, Alpha Clip Threshold = 0.5 (상수, C# 이 alphaCutoff 로 넘긴다)
//   Normal     = NormalStrength(UnpackNormal(NormalMap), _NormalStrength), 뒷면 (Is Front Face = false) 은 × -1
//   Metallic   = 0
//   Smoothness = _Smoothness × MaskMap.r
//   Occlusion  = MaskMap.g × lerp(1, 정점 색.g, _Vertex_Color_AO)
//   Emission   = Occlusion × [_ENABLE_SSS] AdditionalLightSSS(추가 라이트) × _ScatteringIntensity × ScatteringColor × lerp(1, Fresnel, _FresnelDamping)
//   Position   = 연결 안 됨 (바람 서브그래프는 그래프에 있지만 쓰이지 않는다)
// UV 는 모든 텍스처가 UV0 그대로 (타일링 / 오프셋 없음).

#if defined(MESHLET_SHADER_COMMON)

float VegetationSSS_Alpha(float2 uv)
{
    return MESHLET_TEX0(uv).a;
}

float3 VegetationSSS_NormalTS(MeshletPixel i)
{
    float3 n = MeshletUnpackNormalRGorAG(MESHLET_TEX1(i.uv), 1.0);          // Sample Texture 2D (Normal) = UnpackNormal
    float strength = MESHLET_PARAM(0).y;
    n = float3(n.rg * strength, lerp(1.0, n.b, saturate(strength)));        // Normal Strength 노드
    return i.frontFace ? n : -n;                                            // Is Front Face → Branch (False = × -1)
}

#elif defined(MESHLET_SHADER_SURFACE)

// 그래프의 Custom Function 노드가 쓰는 파일을 그대로 include 한다 (AdditionalLightSSS_float) → 그래프와 항상 같은 식
// 그 파일이 없는 프로젝트에서는 추가 라이트 산란 없이 (Emission = 0) 빌드한다 (2026-12-23) → 어느 프로젝트에서나 build.bat 이 돈다
#if __has_include("Assets/SharedAssets/Shaders/HLSL/CustomFunctionNodes.hlsl")
#include "Assets/SharedAssets/Shaders/HLSL/CustomFunctionNodes.hlsl"
#else
void AdditionalLightSSS_float(float3 positionWS, float3 normalWS, float2 screenUV, out float3 contribution) { contribution = float3(0.0, 0.0, 0.0); }
#endif

SurfaceData VegetationSSS_Surface(MeshletPixel i)
{
    float4 p0 = MESHLET_PARAM(0), p1 = MESHLET_PARAM(1);
    half4 base = half4(MESHLET_TEX0(i.uv));
    half4 mask = half4(MESHLET_TEX3(i.uv));

    SurfaceData s = (SurfaceData)0;
    s.albedo = base.rgb;
    s.alpha = base.a;
    s.metallic = half(0.0);
    s.specular = half3(0.0, 0.0, 0.0);
    s.smoothness = saturate(half(p0.x) * mask.r);
    s.normalTS = half3(VegetationSSS_NormalTS(i));
    // _Vertex_Color_AO 가 0 이면 (나무 껍질 머티리얼) 정점 색을 읽지 않는다 — lerp(1, g, 0) = 1
    half occlusion = mask.g;
    if (p0.z != 0.0)
        occlusion *= lerp(half(1.0), half(MeshletVertexColor(i).g), half(p0.z));
    s.occlusion = occlusion;
    s.emission = half3(0.0, 0.0, 0.0);
    s.clearCoatMask = half(0.0);
    s.clearCoatSmoothness = half(1.0);

    // _ENABLE_SSS. 추가 라이트가 없는 카메라에서는 AdditionalLightSSS 가 0 이므로 통째로 건너뛴다 (Emission = 0)
    if (p0.w != 0.0 && MeshletHasAdditionalLights())
    {
        // Shader Graph BuildSurfaceDescriptionInputs: 보간된 노멀 길이로 TBN 을 다시 정규화한다
        float renorm = 1.0 / length(i.normalWS);
        float3 normalWS = renorm * i.normalWS;
        float3 tangentWS = renorm * i.tangentWS.xyz;
        float3 bitangentWS = renorm * (i.tangentWS.w * cross(i.normalWS, i.tangentWS.xyz));
        // Transform 노드 (Tangent → World, Direction, Normalize)
        float3 sssNormalWS = TransformTangentToWorldDir(float3(s.normalTS), float3x3(tangentWS, bitangentWS, normalWS), true);
        float3 contribution;
        AdditionalLightSSS_float(i.positionWS, sssNormalWS, GetNormalizedScreenSpaceUV(i.positionCS), contribution);
        // Fresnel Effect 노드 (Normal = 월드 정점 노멀, View Dir = 월드, Power 1)
        float fresnel = pow(1.0 - saturate(dot(normalize(normalWS), GetWorldSpaceNormalizeViewDir(i.positionWS))), 1.0);
        float3 scattering = MESHLET_TEX4(i.uv).rgb;
        s.emission = half3(occlusion * (contribution * p1.x * scattering * lerp(1.0, fresnel, p1.y)));
    }
    return s;
}

#endif
