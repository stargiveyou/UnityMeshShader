#ifndef HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED

// Meshlet Lit 표면 / 조명 — 한 소스 (2026-12-01).
// 두 곳이 이 파일을 그대로 include 한다 → 같은 머티리얼이면 같은 식으로 셰이딩한다:
//   1) UnityMeshShader 네이티브 URP Lit PS (Source~/Shaders/MeshletUrpLit.hlsl, DXC 로 DLL 에 임베드 — build.bat 다시 돌려야 반영)
//      머티리얼 값 = DrawData (C# MeshletMaterialReader 가 Unity 머티리얼에서 읽은 값), 플래그 = DrawData.materialFlags
//   2) Unity 셰이더 "HuskyWork/Meshlet Lit" (MeshletLit.shader → MeshletLitForwardPass.hlsl / MeshletLitGBufferPass.hlsl / MeshletLitDepthNormalsPass.hlsl)
//      머티리얼 값 = UnityPerMaterial, 플래그 = 머티리얼 키워드 (MeshletLitInput.hlsl — 컴파일 상수라 분기가 사라진다)
//
// 내용은 URP 17.6 Lit 의 LitInput.hlsl InitializeStandardLitSurfaceData + LitForwardPass.hlsl InitializeInputData / LitPassFragment 에서
// meshlet 이 지원하는 부분만 (라이트맵 / 섀도마스크 / LOD 크로스페이드 / 투명 / 디버그 뷰 없음, SH 는 픽셀마다).
// 패럴랙스 (_PARALLAXMAP, 2026-12-02): MeshletLitParallaxUV — 탄젠트 공간 뷰 방향은 호출하는 쪽이 준다 (아래 함수 설명).
//   Parallax Occlusion Mapping (_PARALLAX_OCCLUSION, 2026-12-26) 은 MeshletLitParallax.hlsl — 호출하는 쪽이 MeshletLitSurface 전에 이 함수 대신 부른다.
// DBuffer 데칼 (_DBUFFER_MRT1/2/3, 2026-12-02): MeshletLitApplyDecals — MeshletLitLighting 이 bakedGI 앞에서 부른다.
// 머티리얼 옵션 (2026-12-02): 스페큘러 하이라이트 / 환경 반사 끄기, 클리어코트 (Complex Lit), 투명 (알파 출력, Preserve Specular, Multiply) —
//   조명은 UniversalFragmentPBR 를 옮긴 MeshletLitFragmentPBR 이 키워드 대신 머티리얼 플래그 (MAT_*) 로 분기한다 (네이티브 PS 변형을 늘리지 않으려고).
//   URP 17.7+ 에서는 옮긴 식 대신 URP UniversalFragmentPBR 를 바로 부른다 (런타임 인자가 생겼다). 아래 옮긴 식은 17.6 이하용이고,
//   그 범위에서 URP 버전이 바뀌면 Lighting.hlsl UniversalFragmentPBR / LightingPhysicallyBased, GlobalIllumination.hlsl GlobalIllumination /
//   GlossyEnvironmentReflection 과 다시 맞춘다 (17.6 기준).
//
// include 전에: URP Core.hlsl + Lighting.hlsl. 그리고 include 하는 쪽이 정의:
//   half4 MeshletLitSample(uint slot, float2 uv)   // slot = TEX_* (MeshletLitDefines.hlsl). 호출부가 상수를 넘기므로 분기가 사라진다
// _SPECULAR_SETUP 은 URP BRDF.hlsl 안의 컴파일 분기라 양쪽 모두 셰이더 변형 (네이티브: PS 변형, Unity: 머티리얼 키워드).
// _DBUFFER_MRT1/2/3 (URP DBuffer.hlsl 의 텍스처 선언): Unity 는 URP 전역 키워드 변형, 네이티브는 MRT3 고정 + 런타임 텍스처 수.

// 규칙 (2026-12-01): 네이티브에 URP Lit 계산을 추가하면 여기 (공용) 에 넣고 Unity 셰이더 쪽 (MeshletLit.shader / MeshletLitInput.hlsl /
// MeshletLitShaderGUI) 도 같이 갱신한다 — 체크리스트: Docs/CG-DEV-Study/Meshlet/meshlet-lit-shader.md "기능 추가 규칙".

#include "MeshletLitDefines.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/ParallaxMapping.hlsl"   // GetViewDirectionTangentSpace, ParallaxOffset1Step (URP LitInput.hlsl 과 같은 파일)

half4 MeshletLitSample(uint slot, float2 uv);   // include 하는 쪽이 정의

// LitInput.hlsl ApplyPerPixelDisplacement (_PARALLAXMAP) — ParallaxMapping 과 같은 식: 높이 = _ParallaxMap.g (uv = 타일링 적용한 베이스 UV),
// 1 스텝 오프셋 (ParallaxOffset1Step). 표면 계산 (MeshletLitSurface) 전에 uv 를 옮긴다 → 베이스 / 노멀 / 디테일 / 알파 모두 옮긴 uv.
// viewDirTS = 탄젠트 공간 뷰 방향 (GetViewDirectionTangentSpace). URP Lit 과 Unity 셰이더는 정점에서 구해 보간하고 (REQUIRES_TANGENT_SPACE_VIEW_DIR_INTERPOLATOR),
// 네이티브 PS 는 보간된 노멀 / 탄젠트 / 위치로 픽셀에서 같은 함수를 부른다 (MS 출력을 늘리지 않으려고 — 큰 삼각형에서 아주 작은 차이).
float2 MeshletLitParallaxUV(MeshletLitMaterial m, half3 viewDirTS, float2 uv)
{
    if ((m.flags & MAT_PARALLAX) == 0)
        return uv;
    half h = MeshletLitSample(TEX_PARALLAX, uv).g;
    return uv + ParallaxOffset1Step(h, m.parallax, viewDirTS);
}

// LitInput.hlsl ScaleDetailAlbedo
half3 MeshletLitScaleDetailAlbedo(half3 detailAlbedo, half scale)
{
    return half(2.0) * detailAlbedo * scale - scale + half(1.0);
}

// URP ShaderVariablesFunctions.hlsl AlphaClip + SharpenAlphaStrict. URP 는 MSAA 불투명 패스에서 (_AlphaToMaskAvailable)
// 알파 클립 머티리얼의 알파를 경계에서 선명하게 만들어 내보내고 렌더 상태 AlphaToMask 가 그것을 MSAA 커버리지로 바꾼다.
// a2c 가 꺼져 있으면 clip(alpha - cutoff).
half MeshletLitAlphaClip(half alpha, half cutoff, bool a2c)
{
    bool zeroCutoff = (cutoff <= 0.0);
    half dAlpha = fwidth(alpha);
    half sharpened = saturate(((alpha - cutoff - (0.5 * dAlpha)) / max(dAlpha, 0.0001)) + 1.0);
    half alphaToCoverageAlpha = zeroCutoff ? half(1.0) : sharpened;
    half clipVal = (a2c && !zeroCutoff) ? (alphaToCoverageAlpha - 0.0001) : (alpha - cutoff);
    clip(clipVal);
    return a2c ? alphaToCoverageAlpha : alpha;
}

// LitInput.hlsl InitializeStandardLitSurfaceData (URP 17.6) — #ifdef 머티리얼 키워드를 m.flags 비트로 바꾼 것 외에는 같다.
// uv = 타일링 적용한 베이스 UV (TRANSFORM_TEX(_BaseMap)). alphaClip = 머티리얼 알파 클립 (_ALPHATEST_ON).
SurfaceData MeshletLitSurface(MeshletLitMaterial m, float2 uv, bool alphaClip)
{
    uint mf = m.flags;
    SurfaceData o = (SurfaceData)0;

    // SampleAlbedoAlpha + Alpha (AlphaDiscard)
    half4 albedoAlpha = (mf & MAT_BASE_MAP) != 0 ? MeshletLitSample(TEX_BASE, uv) : half4(1, 1, 1, 1);
    bool smoothnessFromAlbedo = (mf & MAT_SMOOTHNESS_ALBEDO) != 0;
    half4 baseColor = m.baseColor;
    half alpha = smoothnessFromAlbedo ? baseColor.a : albedoAlpha.a * baseColor.a;
    if (alphaClip)
        alpha = MeshletLitAlphaClip(alpha, m.alphaCutoff, (mf & MAT_ALPHA_TO_COVERAGE) != 0);
    o.alpha = alpha;

    // SampleMetallicSpecGloss
    half4 specGloss;
    if ((mf & MAT_METALLIC_MAP) != 0)
    {
        specGloss = MeshletLitSample(TEX_METALLIC, uv);
        specGloss.a = smoothnessFromAlbedo ? albedoAlpha.a * m.smoothness : specGloss.a * m.smoothness;
    }
    else
    {
        specGloss.rgb = (mf & MAT_SPECULAR_SETUP) != 0 ? m.specColor.rgb : half3(m.metallic, m.metallic, m.metallic);
        specGloss.a = smoothnessFromAlbedo ? albedoAlpha.a * m.smoothness : m.smoothness;
    }
    o.albedo = albedoAlpha.rgb * baseColor.rgb;
    // AlphaModulate (_ALPHAMODULATE_ON — 투명 Multiply 블렌드, 2026-12-02)
    if ((mf & MAT_ALPHA_MODULATE) != 0)
        o.albedo = lerp(half3(1.0, 1.0, 1.0), o.albedo, o.alpha);

#if defined(_SPECULAR_SETUP)
    o.metallic = half(1.0);
    o.specular = specGloss.rgb;
#else
    o.metallic = specGloss.r;
    o.specular = half3(0.0, 0.0, 0.0);
#endif
    o.smoothness = specGloss.a;

    // SampleNormal (UnpackNormalScale) / SampleOcclusion / SampleEmission
    o.normalTS = (mf & MAT_NORMAL_MAP) != 0 ? UnpackNormalScale(MeshletLitSample(TEX_NORMAL, uv), m.bumpScale) : half3(0.0, 0.0, 1.0);
    o.occlusion = (mf & MAT_OCCLUSION_MAP) != 0 ? LerpWhiteTo(MeshletLitSample(TEX_OCCLUSION, uv).g, m.occlusionStrength) : half(1.0);
    o.emission = 0;
    if ((mf & MAT_EMISSION) != 0)
        o.emission = (mf & MAT_EMISSION_MAP) != 0 ? MeshletLitSample(TEX_EMISSION, uv).rgb * m.emissionColor : m.emissionColor;
    // SampleClearCoat (_CLEARCOAT / _CLEARCOATMAP — URP Complex Lit, 2026-12-02). 끄면 URP 와 같은 (0, 0)
    o.clearCoatMask = half(0.0);
    o.clearCoatSmoothness = half(0.0);
    if ((mf & (MAT_CLEARCOAT | MAT_CLEARCOAT_MAP)) != 0)
    {
        half2 clearCoat = half2(m.clearCoatMask, m.clearCoatSmoothness);
        if ((mf & MAT_CLEARCOAT_MAP) != 0)
            clearCoat *= MeshletLitSample(TEX_CLEARCOAT, uv).rg;
        o.clearCoatMask = clearCoat.r;
        o.clearCoatSmoothness = clearCoat.g;
    }

    // _DETAIL: ApplyDetailAlbedo / ApplyDetailNormal
    if ((mf & MAT_DETAIL) != 0)
    {
        half detailMask = MeshletLitSample(TEX_DETAIL_MASK, uv).a;
        float2 detailUv = uv * m.detailAlbedoMapST.xy + m.detailAlbedoMapST.zw;
        half3 detailAlbedo = MeshletLitSample(TEX_DETAIL_ALBEDO, detailUv).rgb;
        detailAlbedo = (mf & MAT_DETAIL_SCALED) != 0 ? MeshletLitScaleDetailAlbedo(detailAlbedo, m.detailAlbedoMapScale) : half(2.0) * detailAlbedo;
        o.albedo *= LerpWhiteTo(detailAlbedo, detailMask);
        half3 detailNormalTS = normalize(UnpackNormalScale(MeshletLitSample(TEX_DETAIL_NORMAL, detailUv), m.detailNormalMapScale));
        o.normalTS = lerp(o.normalTS, BlendNormalRNM(o.normalTS, detailNormalTS), detailMask);
    }
    return o;
}

// 픽셀 노멀 (LitForwardPass.hlsl InitializeInputData 의 노멀 부분). tangentFrame = 노멀맵 / 디테일 (탄젠트 프레임을 거친다),
// flipBackface = 뒷면이면 정점 노멀을 뒤집는다 (네이티브의 등록 안 된 양면 Shader Graph 머티리얼만 — URP Lit / Meshlet Lit 은 뒤집지 않음).
// tangentToWorld 는 InputData 용으로 돌려준다 (탄젠트 프레임을 쓰지 않으면 0).
float3 MeshletLitNormalWS(MeshletLitPixel p, half3 normalTS, bool tangentFrame, bool flipBackface, out half3x3 tangentToWorldOut)
{
    float3 normalVS = p.normalWS;
    float4 tangentVS = p.tangentWS;
    if (flipBackface)
        normalVS = -normalVS;
    float3 normalWS;
    tangentToWorldOut = (half3x3)0;
    if (tangentFrame)
    {
        float sgn = tangentVS.w;
        float3 bitangent = sgn * cross(normalVS.xyz, tangentVS.xyz);
        half3x3 tangentToWorld = half3x3(tangentVS.xyz, bitangent.xyz, normalVS.xyz);
        tangentToWorldOut = tangentToWorld;
        normalWS = TransformTangentToWorld(normalTS, tangentToWorld);
    }
    else
        normalWS = normalVS;
    return NormalizeNormalPerPixel(normalWS);
}

// LitForwardPass.hlsl InitializeInputData (라이트맵 없음: 섀도마스크 1). bakedGI 는 데칼이 노멀을 바꾼 뒤 MeshletLitLighting 이 구한다
// (URP LitPassFragment: InitializeInputData → ApplyDecalToSurfaceData → InitializeBakedGIData 순서).
// shadowCoord = 메인 라이트 섀도 좌표 (네이티브: 캐스케이드 수로 / Unity: TransformWorldToShadowCoord — 같은 값)
InputData MeshletLitInputData(MeshletLitPixel p, half3 normalTS, bool tangentFrame, bool flipBackface, float4 shadowCoord)
{
    InputData inputData = (InputData)0;
    inputData.positionWS = p.positionWS;
    inputData.positionCS = p.positionCS;
    half3 viewDirWS = GetWorldSpaceNormalizeViewDir(p.positionWS);
    half3x3 tangentToWorld;
    inputData.normalWS = MeshletLitNormalWS(p, normalTS, tangentFrame, flipBackface, tangentToWorld);
    inputData.tangentToWorld = tangentToWorld;
    inputData.viewDirectionWS = viewDirWS;
    inputData.shadowCoord = shadowCoord;
    inputData.fogCoord = InitializeInputDataFog(float4(inputData.positionWS, 1.0), 0.0);   // URP 17.6 은 _FOG_FRAGMENT (픽셀 포그)
    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(p.positionCS);
    inputData.shadowMask = half4(1, 1, 1, 1);                                // SAMPLE_SHADOWMASK (라이트맵 없음)
#if defined(SOFT_SHADOW_QUALITY_PCSS)
    inputData.geometricNormalWS = p.normalWS;                                // Unity 7 URP: 추가 라이트 그림자의 수신 노멀 바이어스 (LitForwardPass.hlsl 과 같은 정점 노멀)
#endif
    return inputData;
}

// DBuffer 데칼 (2026-12-02): URP DBuffer.hlsl ApplyDecal / ApplyDecalToSurfaceData 와 같은 식. 키워드 _DBUFFER_MRT1/2/3 대신
// mrt (= 이 카메라 DBuffer 의 텍스처 수 1..3, 0 = 데칼 없음) 로 읽을 칸을 고른다. 텍스처 선언은 URP DBuffer.hlsl (Lighting.hlsl 이 include):
//   Unity 셰이더: URP Lit 과 같은 multi_compile _DBUFFER_MRT1/2/3 → mrt = 키워드 상수 (MESHLET_LIT_DBUFFER_MRT) 라 분기가 사라진다.
//   네이티브 PS: _DBUFFER_MRT3 고정 (텍스처 3 개 선언, MeshletUrpKeywords.hlsl) + mrt = 카메라 값 (D.urpFlags, C# 이 URP DBuffer 에서) —
//   없는 칸은 읽지 않는다 (URP 의 그 키워드 변형과 같은 결과).
// 투명 (_SURFACE_TYPE_TRANSPARENT) 이면 URP 처럼 데칼을 받지 않는다: Unity 셰이더는 URP DBuffer.hlsl 이 _DBUFFER 를 정의하지 않고,
// 네이티브는 호출부 (MeshletLitLighting) 가 mrt = 0 으로 부른다.
void MeshletLitApplyDecals(uint mrt, inout SurfaceData surfaceData, inout InputData inputData)
{
#if defined(_DBUFFER)
    if (mrt == 0u)
        return;
    int2 coord = int2(inputData.positionCS.xy);
    // FETCH_DBUFFER / DecodeFromDBuffer. 알파 합성 (가중치 1 = 데칼 없음)
    half4 dBuffer0 = LOAD_TEXTURE2D_X(_DBufferTexture0, coord);   // 베이스 색 (색 × 알파, 1 − 알파)
    surfaceData.albedo = surfaceData.albedo * dBuffer0.w + dBuffer0.xyz;
#if defined(_DBUFFER_MRT2) || defined(_DBUFFER_MRT3)
    if (mrt >= 2u)
    {
        half4 dBuffer1 = LOAD_TEXTURE2D_X(_DBufferTexture1, coord);   // 월드 노멀 (0.5 + 0.5n), 1 − 알파
        half4 decalNormalWS = half4(dBuffer1.xyz * 2.0 - (254.0 / 255.0), dBuffer1.w);
        if (decalNormalWS.w < 1.0)
        {
            half3 normalWS = inputData.normalWS;   // ApplyDecal 의 inout half3
            normalWS = SafeNormalize(normalWS * decalNormalWS.w + decalNormalWS.xyz);
            inputData.normalWS = normalWS;
        }
    }
#endif
#if defined(_DBUFFER_MRT3)
    if (mrt >= 3u)
    {
        half4 dBuffer2 = LOAD_TEXTURE2D_X(_DBufferTexture2, coord);   // 메탈릭, AO, 스무스니스, MAOS 1 − 알파
        half maosAlpha = dBuffer2.w;
#if defined(_SPECULAR_SETUP)
        if (maosAlpha < 1.0)
        {
            half3 decalSpecularColor = ComputeFresnel0((dBuffer0.w < 1.0) ? dBuffer0.xyz : half3(1.0, 1.0, 1.0), dBuffer2.x, DEFAULT_SPECULAR_VALUE);
            surfaceData.specular = surfaceData.specular * maosAlpha + decalSpecularColor * (1.0f - maosAlpha);
        }
#else
        surfaceData.metallic = surfaceData.metallic * maosAlpha + dBuffer2.x;
#endif
        surfaceData.occlusion = surfaceData.occlusion * maosAlpha + dBuffer2.y;
        surfaceData.smoothness = surfaceData.smoothness * maosAlpha + dBuffer2.z;
    }
#endif
#endif
}

// ---- PBR 조명 (2026-12-02): URP 17.6 Lighting.hlsl UniversalFragmentPBR 를 옮기고 키워드 분기를 머티리얼 플래그로 ----
// URP 는 아래 기능을 셰이더 키워드 (컴파일 분기) 로 켜고 끈다. 네이티브 PS 는 변형을 늘리지 않으려고 같은 식을 런타임 플래그로 계산한다
// (Unity 셰이더는 키워드 → 플래그가 컴파일 상수라 분기가 사라져 URP 와 같은 코드). 플래그가 모두 꺼지면 UniversalFragmentPBR 과 같은 식:
//   MAT_SPECULAR_HIGHLIGHTS_OFF (_SPECULARHIGHLIGHTS_OFF) — LightingPhysicallyBased 의 specularHighlightsOff
//   MAT_ENV_REFLECTIONS_OFF (_ENVIRONMENTREFLECTIONS_OFF) — GlossyEnvironmentReflection 이 _GlossyEnvironmentColor
//   MAT_CLEARCOAT / MAT_CLEARCOAT_MAP (_CLEARCOAT / _CLEARCOATMAP) — CreateClearCoatBRDFData, 직접광 / 간접광의 클리어코트 층
//   MAT_ALPHA_PREMULTIPLY (_ALPHAPREMULTIPLY_ON) — InitializeBRDFData 의 diffuse *= alpha
//   MAT_TRANSPARENT (_SURFACE_TYPE_TRANSPARENT) — SSAO 없음 (GetScreenSpaceAmbientOcclusion = 1)
// 메타 퀘스트 / 디버그 뷰 경로는 뺐다 (meshlet 은 Windows D3D12 만).

// GlobalIllumination.hlsl GlossyEnvironmentReflection (5 인자). envOff = _ENVIRONMENTREFLECTIONS_OFF 경로 (SSR 은 그대로)
half3 MeshletLitGlossyEnvironmentReflection(half3 reflectVector, float3 positionWS, half perceptualRoughness, half occlusion,
    float2 normalizedScreenSpaceUV, bool envOff)
{
    if (!envOff)
        return GlossyEnvironmentReflection(reflectVector, positionWS, perceptualRoughness, occlusion, normalizedScreenSpaceUV);
    half3 irradiance = 0;
    #if defined(_SCREENSPACEREFLECTIONS_OFF)
    half4 ssrColor = 0;
    #else
    half4 ssrColor = GetScreenSpaceReflection(normalizedScreenSpaceUV, positionWS, perceptualRoughness);
    #endif
    #if !defined(STEREO_INSTANCING_ON) || defined(UNITY_COMPILER_DXC)
    if (ssrColor.a < 1.0)
    #endif
    {
        irradiance = _GlossyEnvironmentColor.rgb;
    }
    irradiance = lerp(irradiance.rgb, ssrColor.rgb, ssrColor.a);
    return irradiance * occlusion;
}

// GlobalIllumination.hlsl GlobalIllumination (9 인자) — 클리어코트 층 / 환경 반사 끄기가 런타임 값
half3 MeshletLitGlobalIllumination(BRDFData brdfData, BRDFData brdfDataClearCoat, float clearCoatMask,
    half3 bakedGI, half occlusion, float3 positionWS, half3 normalWS, half3 viewDirectionWS, float2 normalizedScreenSpaceUV,
    bool clearCoat, bool envOff)
{
    half3 reflectVector = reflect(-viewDirectionWS, normalWS);
    half NoV = saturate(dot(normalWS, viewDirectionWS));
    half fresnelTerm = Pow4(1.0 - NoV);

    half3 indirectDiffuse = bakedGI;
    half3 indirectSpecular = MeshletLitGlossyEnvironmentReflection(reflectVector, positionWS, brdfData.perceptualRoughness, 1.0h,
                                                                   normalizedScreenSpaceUV, envOff);
    half3 color = EnvironmentBRDF(brdfData, indirectDiffuse, indirectSpecular, fresnelTerm);

    if (IsOnlyAOLightingFeatureEnabled())
    {
        color = half3(1,1,1); // "Base white" for AO debug lighting mode
    }

    if (clearCoat)
    {
        half3 coatIndirectSpecular = MeshletLitGlossyEnvironmentReflection(reflectVector, positionWS, brdfDataClearCoat.perceptualRoughness, 1.0h,
                                                                           normalizedScreenSpaceUV, envOff);
        half3 coatColor = EnvironmentBRDFClearCoat(brdfDataClearCoat, clearCoatMask, coatIndirectSpecular, fresnelTerm);
        half coatFresnel = kDielectricSpec.x + kDielectricSpec.a * fresnelTerm;
        return (color * (1.0 - coatFresnel * clearCoatMask) + coatColor) * occlusion;
    }
    return color * occlusion;
}

// Lighting.hlsl LightingPhysicallyBased (Light 판) — 클리어코트 층이 런타임 값 (specularHighlightsOff 는 URP 도 런타임 인자)
half3 MeshletLitLightingPhysicallyBased(BRDFData brdfData, BRDFData brdfDataClearCoat, Light light, half3 normalWS, half3 viewDirectionWS,
    half clearCoatMask, bool specularHighlightsOff, bool clearCoat)
{
    half3 lightColor = light.color;
    half3 lightDirectionWS = light.direction;
    float lightAttenuation = light.distanceAttenuation * light.shadowAttenuation;
    half NdotL = saturate(dot(normalWS, lightDirectionWS));
    half3 radiance = lightColor * (lightAttenuation * NdotL);
    half3 brdf = brdfData.diffuse;
    [branch]
    if (!specularHighlightsOff)
    {
        brdf += brdfData.specular * DirectBRDFSpecular(brdfData, normalWS, lightDirectionWS, viewDirectionWS);
        if (clearCoat)
        {
            // Clear coat evaluates the specular a second time and has some common terms with the base specular.
            half brdfCoat = kDielectricSpec.r * DirectBRDFSpecular(brdfDataClearCoat, normalWS, lightDirectionWS, viewDirectionWS);
            // Mix clear coat and base layer using khronos glTF recommended formula (NoV for direct too, Pow4 fresnel)
            half NoV = saturate(dot(normalWS, viewDirectionWS));
            half coatFresnel = kDielectricSpec.x + kDielectricSpec.a * Pow4(1.0 - NoV);
            brdf = brdf * (1.0 - clearCoatMask * coatFresnel) + brdfCoat * clearCoatMask;
        }
    }
    return brdf * radiance;
}

// ---- 노출 (URP 17.7+ 의 Use Exposure, 2026-12-23) ----
// 조명을 다 더한 뒤 (포그 포함) 카메라의 노출 배율을 곱하고 fp16 범위로 자른다 (LitForwardPass.hlsl LitPassFragment 와 같은 순서).
// 17.6 이하는 기능이 없어 그대로. 네이티브 PS 는 MESHLET_PRE_EXPOSURE 를 런타임 판정으로 바꿔 둔다 (MeshletUrpLit.hlsl).
#if defined(UNITY_EXPOSURE_FUNCTIONS_INCLUDED)
    #define MESHLET_LIGHT3 URP_LIGHT_ACCUM3   // 노출을 곱하기 전에는 fp16 을 넘을 수 있다
    #define MESHLET_LIGHT4 URP_LIGHT_ACCUM4
    #if !defined(MESHLET_PRE_EXPOSURE)
        #define MESHLET_PRE_EXPOSURE() GetPreExposureMultiplier()
    #endif
    MESHLET_LIGHT3 MeshletApplyExposure(MESHLET_LIGHT3 color) { return ClampExposed(MESHLET_PRE_EXPOSURE() * color); }
#else
    #define MESHLET_LIGHT3 half3
    #define MESHLET_LIGHT4 half4
    half3 MeshletApplyExposure(half3 color) { return color; }
#endif

// ---- 간접광 (URP InitializeBakedGI): 오브젝트의 SH, 또는 Surface Cache GI (Unity 7, 2026-12-25) ----
// Unity 셰이더는 URP Lit 과 같은 키워드 _SCREEN_SPACE_IRRADIANCE, 네이티브 PS 는 런타임 판정 MESHLET_SCREEN_SPACE_IRRADIANCE (MeshletUrpLit.hlsl).
// 둘 다 Unity 7 (UNITY_VERSION >= 70000000) 에서만 정의된다 → Unity 6 은 늘 SH.
// 투명은 URP 처럼 화면 공간 값 (불투명 표면의 것) 대신 앰비언트 프로브 — 네이티브는 C# 이 투명 패스에 비트를 켜지 않아 SH 로 간다.
MESHLET_LIGHT3 MeshletLitBakedGI(InputData inputData, uint mf)
{
#if defined(_SCREEN_SPACE_IRRADIANCE)
    if ((mf & MAT_TRANSPARENT) != 0)
        return EvaluateAmbientProbe(inputData.normalWS);
    return SampleScreenSpaceGI(inputData.positionCS.xy, GetInvPreExposureMultiplier());
#else
#if defined(MESHLET_SCREEN_SPACE_IRRADIANCE)
    if (MESHLET_SCREEN_SPACE_IRRADIANCE)
        return LOAD_TEXTURE2D_X(_ScreenSpaceIrradiance, inputData.positionCS.xy).rgb * GetInvPreExposureMultiplier();   // SampleScreenSpaceGI
#endif
    return SAMPLE_GI(0, half3(0, 0, 0), inputData.normalWS);   // SampleSHPixel → 픽셀당 SH L0L1L2
#endif
}

// Lighting.hlsl UniversalFragmentPBR (17.6). mf = 머티리얼 플래그 (위 목록)
MESHLET_LIGHT4 MeshletLitFragmentPBR(InputData inputData, SurfaceData surfaceData, uint mf)
{
    const bool specularHighlightsOff = (mf & MAT_SPECULAR_HIGHLIGHTS_OFF) != 0;
    const bool clearCoat = (mf & (MAT_CLEARCOAT | MAT_CLEARCOAT_MAP)) != 0;
    const bool envOff = (mf & MAT_ENV_REFLECTIONS_OFF) != 0;
#if defined(URP_LIGHT_ACCUM3)
    // URP 17.7+ (Unity 6.7 / 7, 2026-12-23): UniversalFragmentPBR 가 키워드 대신 이 값들을 런타임 인자로 받는다 → 옮긴 식 대신 URP 함수를 그대로 부른다.
    // URP 가 식을 바꿔도 (예: Unity 7 의 직접광 1/PI 정규화) 그 URP 로 컴파일하면 URP Lit 과 같다. 아래 #else 는 17.6 이하.
    #if defined(_SPECULAR_SETUP)
    const bool specularSetup = true;
    #else
    const bool specularSetup = false;
    #endif
    #if defined(_RECEIVE_SHADOWS_OFF)
    const bool receiveShadows = false;
    #else
    const bool receiveShadows = true;   // 네이티브: 메인 라이트는 섀도 좌표 z = 2 로 끈다 (MeshletShadowCoord)
    #endif
    return MESHLET_LIGHT4(UniversalFragmentPBR(inputData, surfaceData, specularSetup, !specularHighlightsOff, (mf & MAT_ALPHA_PREMULTIPLY) != 0,
                                      clearCoat, receiveShadows, (mf & MAT_TRANSPARENT) != 0, !envOff));
#else
    BRDFData brdfData;

    // NOTE: can modify "surfaceData"...
    InitializeBRDFData(surfaceData, brdfData);
#if !defined(_ALPHAPREMULTIPLY_ON)
    // _ALPHAPREMULTIPLY_ON 키워드면 InitializeBRDFData 가 이미 곱했다 (Unity 셰이더)
    if ((mf & MAT_ALPHA_PREMULTIPLY) != 0)
        brdfData.diffuse *= surfaceData.alpha;
#endif

    // Clear-coat calculation... (CreateClearCoatBRDFData)
    BRDFData brdfDataClearCoat = (BRDFData)0;
    if (clearCoat)
        InitializeBRDFDataClearCoat(surfaceData.clearCoatMask, surfaceData.clearCoatSmoothness, brdfData, brdfDataClearCoat);
    half4 shadowMask = CalculateShadowMask(inputData);
    AmbientOcclusionFactor aoFactor = CreateAmbientOcclusionFactor(inputData, surfaceData);
    if ((mf & MAT_TRANSPARENT) != 0)
    {
        // _SURFACE_TYPE_TRANSPARENT: GetScreenSpaceAmbientOcclusion = (1, 1) → 간접 AO = min(1, 머티리얼 AO)
        aoFactor.directAmbientOcclusion = half(1.0);
        aoFactor.indirectAmbientOcclusion = min(half(1.0), surfaceData.occlusion);
    }
    uint meshRenderingLayers = GetMeshRenderingLayer();

    Light mainLight = GetMainLight(inputData, shadowMask, aoFactor);

    // NOTE: We don't apply AO to the GI here because it's done in the lighting calculation below...
    MixRealtimeAndBakedGI(mainLight, inputData.normalWS, inputData.bakedGI);

    LightingData lightingData = CreateLightingData(inputData, surfaceData);

    lightingData.giColor = MeshletLitGlobalIllumination(brdfData, brdfDataClearCoat, surfaceData.clearCoatMask,
                                                        inputData.bakedGI, aoFactor.indirectAmbientOcclusion, inputData.positionWS,
                                                        inputData.normalWS, inputData.viewDirectionWS, inputData.normalizedScreenSpaceUV,
                                                        clearCoat, envOff);
#ifdef _LIGHT_LAYERS
    if (IsMatchingLightLayer(mainLight.layerMask, meshRenderingLayers))
#endif
    {
        lightingData.mainLightColor = MeshletLitLightingPhysicallyBased(brdfData, brdfDataClearCoat, mainLight,
                                                                        inputData.normalWS, inputData.viewDirectionWS,
                                                                        surfaceData.clearCoatMask, specularHighlightsOff, clearCoat);
    }

    #if defined(_ADDITIONAL_LIGHTS)
    uint pixelLightCount = GetAdditionalLightsCount();

    #if USE_CLUSTER_LIGHT_LOOP
    [loop] for (uint lightIndex = 0; lightIndex < min(URP_FP_DIRECTIONAL_LIGHTS_COUNT, MAX_VISIBLE_LIGHTS); lightIndex++)
    {
        CLUSTER_LIGHT_LOOP_SUBTRACTIVE_LIGHT_CHECK

        Light light = GetAdditionalLight(lightIndex, inputData, shadowMask, aoFactor);

#ifdef _LIGHT_LAYERS
        if (IsMatchingLightLayer(light.layerMask, meshRenderingLayers))
#endif
        {
            lightingData.additionalLightsColor += MeshletLitLightingPhysicallyBased(brdfData, brdfDataClearCoat, light,
                                                                                    inputData.normalWS, inputData.viewDirectionWS,
                                                                                    surfaceData.clearCoatMask, specularHighlightsOff, clearCoat);
        }
    }
    #endif

    LIGHT_LOOP_BEGIN(pixelLightCount)
        Light light = GetAdditionalLight(lightIndex, inputData, shadowMask, aoFactor);

#ifdef _LIGHT_LAYERS
        if (IsMatchingLightLayer(light.layerMask, meshRenderingLayers))
#endif
        {
            lightingData.additionalLightsColor += MeshletLitLightingPhysicallyBased(brdfData, brdfDataClearCoat, light,
                                                                                    inputData.normalWS, inputData.viewDirectionWS,
                                                                                    surfaceData.clearCoatMask, specularHighlightsOff, clearCoat);
        }
    LIGHT_LOOP_END
    #endif

    #if defined(_ADDITIONAL_LIGHTS_VERTEX)
    lightingData.vertexLightingColor += inputData.vertexLighting * brdfData.diffuse;
    #endif

#if REAL_IS_HALF
    // Clamp any half.inf+ to HALF_MAX
    return min(CalculateFinalColor(lightingData, surfaceData.alpha), HALF_MAX);
#else
    return CalculateFinalColor(lightingData, surfaceData.alpha);
#endif
#endif // URP_LIGHT_ACCUM3
}

// LitPassFragment: ApplyDecalToSurfaceData (_DBUFFER) → InitializeBakedGIData → UniversalFragmentPBR + MixFog.
// 반환 알파 = 표면 알파 (출력 알파 — 투명이면 그대로, 불투명이면 1 / 알파 투 커버리지 — 는 호출부가 정한다: URP OutputAlpha).
// mf = 머티리얼 플래그 (MeshletLitFragmentPBR), decalMrt = MeshletLitApplyDecals 의 mrt (0 = 데칼 없음, 투명이면 무시)
MESHLET_LIGHT4 MeshletLitLighting(InputData inputData, SurfaceData surfaceData, uint mf, uint decalMrt)
{
    MeshletLitApplyDecals((mf & MAT_TRANSPARENT) != 0 ? 0u : decalMrt, surfaceData, inputData);
    inputData.bakedGI = MeshletLitBakedGI(inputData, mf);   // InitializeBakedGIData
    MESHLET_LIGHT4 color = MeshletLitFragmentPBR(inputData, surfaceData, mf);
    color.rgb = MeshletApplyExposure(MixFog(color.rgb, inputData.fogCoord));
    return color;
}

// ---- G 버퍼 (2026-12-23) — URP LitGBufferPass.hlsl LitGBufferPassFragment + GBufferOutput.hlsl PackGBuffersBRDFData 와 같은 식 ----
// 플래그 값과 채널의 뜻은 URP GBufferCommon.hlsl 과 같다 (17.6 / 6.7 / 7 에서 같음을 확인). 그 파일의 함수 대신 여기서 묶는 이유:
// 17.6 은 하이라이트 끄기 / 그림자 받기 / 노멀 형식이 키워드 (컴파일 분기) 라 런타임 플래그로 고를 수 없다.
#define MESHLET_GBUFFER_RECEIVE_SHADOWS_OFF     1u   // kMaterialFlagReceiveShadowsOff
#define MESHLET_GBUFFER_SPECULAR_HIGHLIGHTS_OFF 2u   // kMaterialFlagSpecularHighlightsOff
#define MESHLET_GBUFFER_SPECULAR_SETUP          8u   // kMaterialFlagSpecularSetup (4 = 라이트맵 Subtractive — meshlet 은 라이트맵 없음)

struct MeshletLitGBuffer
{
    half4 albedoFlags;         // 알베도, 플래그 / 255
    half4 specularOcclusion;   // Specular 방식 = 스페큘러 색, Metallic 방식 = (반사율, 0, 0). 알파 = 머티리얼 AO (SSAO 는 Deferred 조명이 곱한다)
    half4 normalSmoothness;    // 월드 노멀 (−1..1) 또는 옥타헤드럴 (0..1), 스무스니스
    half3 lighting;            // (이미션 + 간접광) × 노출
};

// octNormals = URP _GBUFFER_NORMALS_OCT (렌더러의 Accurate G-buffer Normals). 나머지 인자는 MeshletLitLighting 과 같다.
// 직접광이 없으므로 GetMainLight 도 없다 (URP 는 라이트맵 Subtractive 에만 쓴다: MixRealtimeAndBakedGI). 포그는 URP 가 조명 뒤에 전체 화면으로 넣는다
MeshletLitGBuffer MeshletLitGBufferPack(InputData inputData, SurfaceData surfaceData, uint mf, uint decalMrt, bool receiveShadows, bool octNormals)
{
    MeshletLitApplyDecals(decalMrt, surfaceData, inputData);
    inputData.bakedGI = MeshletLitBakedGI(inputData, mf);
    const bool envOff = (mf & MAT_ENV_REFLECTIONS_OFF) != 0;
#if defined(_SPECULAR_SETUP)
    const bool specularSetup = true;
#else
    const bool specularSetup = false;
#endif
#if defined(URP_LIGHT_ACCUM3)
    BRDFData brdfData = InitializeBRDFData(surfaceData, specularSetup, false);
    MESHLET_LIGHT3 gi = GlobalIllumination(brdfData, (BRDFData)0, 0, inputData.bakedGI, surfaceData.occlusion, inputData.positionWS,
                                           inputData.normalWS, inputData.viewDirectionWS, inputData.normalizedScreenSpaceUV, false, !envOff);
#else
    BRDFData brdfData;
    InitializeBRDFData(surfaceData, brdfData);
    half3 gi = MeshletLitGlobalIllumination(brdfData, (BRDFData)0, 0, inputData.bakedGI, surfaceData.occlusion, inputData.positionWS,
                                            inputData.normalWS, inputData.viewDirectionWS, inputData.normalizedScreenSpaceUV, false, envOff);
#endif

    uint flags = receiveShadows ? 0u : MESHLET_GBUFFER_RECEIVE_SHADOWS_OFF;
    half3 specular = specularSetup ? brdfData.specular : half3(brdfData.reflectivity, 0.0, 0.0);
    if (specularSetup)
        flags |= MESHLET_GBUFFER_SPECULAR_SETUP;
    if ((mf & MAT_SPECULAR_HIGHLIGHTS_OFF) != 0)
    {
        flags |= MESHLET_GBUFFER_SPECULAR_HIGHLIGHTS_OFF;
        specular = half3(0.0, 0.0, 0.0);
    }
    half3 normal = inputData.normalWS;
    if (octNormals)
        normal = half3(PackFloat2To888(saturate(PackNormalOctQuadEncode(inputData.normalWS) * 0.5 + 0.5)));

    MeshletLitGBuffer g;
    g.albedoFlags = half4(brdfData.albedo, flags * (half(1.0) / half(255.0)));
    g.specularOcclusion = half4(specular, surfaceData.occlusion);
    g.normalSmoothness = half4(normal, surfaceData.smoothness);
    g.lighting = half3(MeshletApplyExposure(surfaceData.emission + gi));
    return g;
}

// URP OutputAlpha (ShaderVariablesFunctions.hlsl): 투명 = 알파, 불투명 = 알파 투 커버리지면 (선명화한) 알파, 아니면 1
half MeshletLitOutputAlpha(uint mf, half alpha, bool materialClip)
{
    if ((mf & MAT_TRANSPARENT) != 0)
        return alpha;
    return materialClip && (mf & MAT_ALPHA_TO_COVERAGE) != 0 ? alpha : half(1.0);
}

// Unity 셰이더 (Meshlet Lit / Meshlet Unlit) 의 데칼 텍스처 수: URP 가 DBuffer 패스에서 켜는 전역 키워드 → 컴파일 상수.
// 네이티브 PS 는 쓰지 않는다 (_DBUFFER_MRT3 고정 + 카메라 값 MeshletDecalMrt()).
#if defined(_DBUFFER_MRT3)
    #define MESHLET_LIT_DBUFFER_MRT 3u
#elif defined(_DBUFFER_MRT2)
    #define MESHLET_LIT_DBUFFER_MRT 2u
#elif defined(_DBUFFER_MRT1)
    #define MESHLET_LIT_DBUFFER_MRT 1u
#else
    #define MESHLET_LIT_DBUFFER_MRT 0u
#endif

// ---- Meshlet Unlit (2026-12-02) — URP 17.6 UnlitForwardPass.hlsl UnlitPassFragment 와 같은 식 ----
// 두 곳이 같이 쓴다: 네이티브 URP PS (MeshletUrpLit.hlsl, MAT_UNLIT 머티리얼 — 셰이더 이름에 "Unlit") /
// Unity 셰이더 "HuskyWork/Meshlet Unlit" (Shaders/MeshletUnlit/). 디버그 뷰 / LOD 크로스페이드는 없다.
// 투명 (2026-12-02): MAT_TRANSPARENT 면 데칼 / SSAO 없음 (URP _SURFACE_TYPE_TRANSPARENT), MAT_ALPHA_MODULATE (Multiply) 면 AlphaModulate.

// 표면: _BaseMap × _BaseColor, 알파 클립 (AlphaDiscard — Lit 과 같은 MeshletLitAlphaClip, 알파 투 커버리지 포함), AlphaModulate.
// uv = 타일링 적용한 베이스 UV. 반환 = (색, 알파 — 알파 투 커버리지면 선명화한 알파)
half4 MeshletUnlitSurface(MeshletLitMaterial m, float2 uv, bool alphaClip)
{
    half4 texColor = (m.flags & MAT_BASE_MAP) != 0 ? MeshletLitSample(TEX_BASE, uv) : half4(1, 1, 1, 1);
    half3 color = texColor.rgb * m.baseColor.rgb;
    half alpha = texColor.a * m.baseColor.a;
    if (alphaClip)
        alpha = MeshletLitAlphaClip(alpha, m.alphaCutoff, (m.flags & MAT_ALPHA_TO_COVERAGE) != 0);
    if ((m.flags & MAT_ALPHA_MODULATE) != 0)
        color = lerp(half3(1.0, 1.0, 1.0), color, alpha);   // AlphaModulate (_ALPHAMODULATE_ON)
    return half4(color, alpha);
}

// 표면 색 → 최종 색: ApplyDecalToBaseColor (_DBUFFER, 베이스 색만) → UniversalFragmentUnlit (디버그 뷰가 없으면 색 그대로)
// → SSAO (_SCREEN_SPACE_OCCLUSION: 직접광 AO 를 곱함) → 포그 (픽셀 포그, Lit 과 같은 InitializeInputDataFog).
// mf = 머티리얼 플래그 (MAT_TRANSPARENT 면 데칼 / SSAO 없음), decalMrt = MeshletLitApplyDecals 와 같은 뜻 (0 = 데칼 없음, 베이스 색은 1 장 이상이면 읽는다)
MESHLET_LIGHT3 MeshletUnlitShade(half3 color, float4 positionCS, float3 positionWS, uint mf, uint decalMrt)
{
    const bool transparent = (mf & MAT_TRANSPARENT) != 0;
#if defined(_DBUFFER)
    if (decalMrt != 0u && !transparent)
    {
        half4 dBuffer0 = LOAD_TEXTURE2D_X(_DBufferTexture0, int2(positionCS.xy));   // 베이스 색 (색 × 알파, 1 − 알파)
        color = color * dBuffer0.w + dBuffer0.xyz;
    }
#endif
#if defined(_SCREEN_SPACE_OCCLUSION) && !defined(_SURFACE_TYPE_TRANSPARENT)
    if (!transparent)
    {
        AmbientOcclusionFactor aoFactor = GetScreenSpaceAmbientOcclusion(GetNormalizedScreenSpaceUV(positionCS));
        color *= aoFactor.directAmbientOcclusion;
    }
#endif
#if defined(UNITY_EXPOSURE_FUNCTIONS_INCLUDED)
    // URP Unlit: 표면 색에는 노출을 곱하지 않고 포그 색에만 곱한다 (UnlitForwardPass.hlsl BlendDistanceFogExposed)
    return ClampExposed(MixFogColor(MESHLET_LIGHT3(color), MESHLET_LIGHT3(unity_FogColor.rgb * MESHLET_PRE_EXPOSURE()),
                                    InitializeInputDataFog(float4(positionWS, 1.0), 0.0)));
#else
    return MixFog(color, InitializeInputDataFog(float4(positionWS, 1.0), 0.0));
#endif
}

#endif // HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED
