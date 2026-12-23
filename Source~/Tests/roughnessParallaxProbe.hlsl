// 가능성 확인 (2026-12-01): meshlet URP PS 환경 (MeshletUrpLit.hlsl 과 같은 컴파일 조건) 에서
// 1) Built-in Standard (Roughness setup) 재질 함수 + 패럴랙스 (GPUIStandardInput.hlsl 식)
// 2) Built-in BRDF1 라이팅 (AdTQuantumLighting.hlsl) 이 컴파일되는지 — 오류 목록을 얻는 것이 목적
// 컴파일 (Source~ 에서): dxc -HV 2018 -auto-binding-space 1 -I Build/inc -I <프로젝트> -I Shaders [-D PROBE_ADT=1 [-D PROBE_SHIM=1]]
//   -T ps_6_5 -E PSRoughProbe Tests/roughnessParallaxProbe.hlsl
// 결과 (2026-12-01): 근사 (URP BRDF) OK / BRDF1 은 URP 17.6 API 차이로 7 오류 / 호환 함수 4 개 (PROBE_SHIM) 로 OK, 바인딩 · $Globals 레이아웃 = 지금 URP Lit PS 와 같음
#include "Assets/_HuskyWork/MeshShader/Source~/Shaders/MeshletUrpLit.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/ParallaxMapping.hlsl"   // GetViewDirectionTangentSpace (URP LitInput 과 같은 include)
#ifdef PROBE_ADT
#define _ADDITIONAL_LIGHTS 1
#ifdef PROBE_SHIM
// URP 17.6 호환 (AdTQuantumLighting.hlsl 이 쓰는 새 URP API → 17.6 의 같은 동작 함수). 원본 셰이더의 17.6 컴파일 오류도 같은 원인
half3 GlossyEnvironmentReflection(half3 reflectVector, float3 positionWS, half perceptualRoughness, half occlusion, float2 normalizedScreenSpaceUV, bool unused)
{ return GlossyEnvironmentReflection(reflectVector, positionWS, perceptualRoughness, occlusion, normalizedScreenSpaceUV); }
Light GetMainLight(InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor, bool receiveShadows, bool isTransparent)
{ return GetMainLight(inputData, shadowMask, aoFactor); }
Light GetAdditionalLight(uint i, InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor, bool receiveShadows, bool isTransparent, float3 geometricNormalWS)
{ return GetAdditionalLight(i, inputData, shadowMask, aoFactor); }
bool IsMatchingLightLayer(Light light, uint meshRenderingLayers) { return IsMatchingLightLayer(light.layerMask, meshRenderingLayers); }
#endif
#include "Assets/_HuskyWork/Vx_Shader_Refine/URP_Conversion/AdTQuantumLighting.hlsl"
#endif

// Built-in ParallaxOffset1Step (h = heightMap.g, URP ParallaxMapping 과 같은 식)
float2 ProbeParallax(float2 uv, float3 viewDirTS, float scale)
{
    half h = MeshletSampleTex(DetailMask, TEX_DETAIL_MASK, uv).g; // 높이 맵 자리 (슬롯 예시)
    h = h * scale - scale / 2.0;
    half3 v = normalize(viewDirTS);
    v.z += 0.42;
    return uv + h * (v.xy / v.z);
}

float4 PSRoughProbe(VertexOut v, PrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    s_MeshletPixel = v.pos.xy;
    float3 viewDirWS = GetWorldSpaceNormalizeViewDir(v.worldPos);
    float3 viewDirTS = GetViewDirectionTangentSpace(v.tangent, v.normal, viewDirWS);   // URP Lit 과 같은 함수 (픽셀에서)
    float2 uv = ProbeParallax(v.uv * D.baseMapST.xy + D.baseMapST.zw, viewDirTS, D.shaderParams[0].x);

    half3 albedo = MeshletSampleTex(BaseMap, TEX_BASE, uv).rgb * half3(D.baseColor.rgb);
    half metallic = MeshletSampleTex(MetallicGlossMap, TEX_METALLIC, uv).r;
    half roughness = MeshletSampleTex(OcclusionMap, TEX_OCCLUSION, uv).r;           // 러프니스 맵 자리 (슬롯 예시)
    half smoothness = 1.0 - roughness;

    InputData inputData = (InputData)0;
    inputData.positionWS = v.worldPos;
    inputData.positionCS = v.pos;
    inputData.normalWS = normalize(v.normal);
    inputData.viewDirectionWS = viewDirWS;
    inputData.shadowCoord = MeshletShadowCoord(v.worldPos, v.normal);
    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(v.pos);
    inputData.shadowMask = half4(1, 1, 1, 1);
    inputData.bakedGI = SampleSH(inputData.normalWS);

#ifdef PROBE_ADT
    // 정확한 경로: Built-in BRDF1 (원본 GPUIStandardForward 와 같은 호출)
    half oneMinusReflectivity = 0.96 - metallic * 0.96;
    half3 specColor = lerp(half3(0.04, 0.04, 0.04), albedo, metallic);
    AdTBRDF1Data brdf = AdTMakeBRDF1Data(albedo * oneMinusReflectivity, specColor, oneMinusReflectivity, smoothness);
    AdTIndirect gi = AdTGetIndirect(inputData.bakedGI, inputData, brdf.smoothness, 1.0);
    half3 giColor = BRDF1_Unity_PBS_Indirect(brdf, inputData.normalWS, inputData.viewDirectionWS, gi);
    AmbientOcclusionFactor aoFactor = GetScreenSpaceAmbientOcclusion(inputData.normalizedScreenSpaceUV);
    half3 color = AdTLightingBRDF1(brdf, giColor, inputData, aoFactor, inputData.normalWS, false);
    return float4(color, 1);
#else
    // 근사 경로: URP BRDF (지금 meshlet Lit 과 같은 UniversalFragmentPBR) 에 러프니스 → 스무스니스만 바꿔 넣음
    SurfaceData s = (SurfaceData)0;
    s.albedo = albedo; s.metallic = metallic; s.smoothness = smoothness; s.occlusion = 1; s.alpha = 1; s.normalTS = half3(0, 0, 1);
    return UniversalFragmentPBR(inputData, s);
#endif
}
