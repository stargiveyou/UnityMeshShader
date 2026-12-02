#ifndef HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED

// Meshlet Lit 표면 / 조명 — 한 소스 (2026-12-01).
// 두 곳이 이 파일을 그대로 include 한다 → 같은 머티리얼이면 같은 식으로 셰이딩한다:
//   1) UnityMeshShader 네이티브 URP Lit PS (Source~/Shaders/MeshletUrpLit.hlsl, DXC 로 DLL 에 임베드 — build.bat 다시 돌려야 반영)
//      머티리얼 값 = DrawData (C# MeshletMaterialReader 가 Unity 머티리얼에서 읽은 값), 플래그 = DrawData.materialFlags
//   2) Unity 셰이더 "HuskyWork/Meshlet Lit" (MeshletLit.shader → MeshletLitForwardPass.hlsl / MeshletLitDepthNormalsPass.hlsl)
//      머티리얼 값 = UnityPerMaterial, 플래그 = 머티리얼 키워드 (MeshletLitInput.hlsl — 컴파일 상수라 분기가 사라진다)
//
// 내용은 URP 17.6 Lit 의 LitInput.hlsl InitializeStandardLitSurfaceData + LitForwardPass.hlsl InitializeInputData / LitPassFragment 에서
// meshlet 이 지원하는 부분만 (라이트맵 / 섀도마스크 / LOD 크로스페이드 / 투명 / 디버그 뷰 없음, SH 는 픽셀마다).
// 패럴랙스 (_PARALLAXMAP, 2026-12-02): MeshletLitParallaxUV — 탄젠트 공간 뷰 방향은 호출하는 쪽이 준다 (아래 함수 설명).
// DBuffer 데칼 (_DBUFFER_MRT1/2/3, 2026-12-02): MeshletLitApplyDecals — MeshletLitLighting 이 bakedGI 앞에서 부른다.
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
    o.clearCoatMask = half(0.0);
    o.clearCoatSmoothness = half(0.0);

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
    return inputData;
}

// DBuffer 데칼 (2026-12-02): URP DBuffer.hlsl ApplyDecal / ApplyDecalToSurfaceData 와 같은 식. 키워드 _DBUFFER_MRT1/2/3 대신
// mrt (= 이 카메라 DBuffer 의 텍스처 수 1..3, 0 = 데칼 없음) 로 읽을 칸을 고른다. 텍스처 선언은 URP DBuffer.hlsl (Lighting.hlsl 이 include):
//   Unity 셰이더: URP Lit 과 같은 multi_compile _DBUFFER_MRT1/2/3 → mrt = 키워드 상수 (MESHLET_LIT_DBUFFER_MRT) 라 분기가 사라진다.
//   네이티브 PS: _DBUFFER_MRT3 고정 (텍스처 3 개 선언, MeshletUrpKeywords.hlsl) + mrt = 카메라 값 (D.urpFlags, C# 이 URP DBuffer 에서) —
//   없는 칸은 읽지 않는다 (URP 의 그 키워드 변형과 같은 결과).
void MeshletLitApplyDecals(uint mrt, inout SurfaceData surfaceData, inout InputData inputData)
{
#if defined(_DBUFFER_MRT1) || defined(_DBUFFER_MRT2) || defined(_DBUFFER_MRT3)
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

// LitPassFragment: ApplyDecalToSurfaceData (_DBUFFER) → InitializeBakedGIData → UniversalFragmentPBR + MixFog (알파는 호출부가 정한다 — OutputAlpha)
// decalMrt = MeshletLitApplyDecals 의 mrt (0 = 데칼 없음)
half3 MeshletLitLighting(InputData inputData, SurfaceData surfaceData, uint decalMrt)
{
    MeshletLitApplyDecals(decalMrt, surfaceData, inputData);
    inputData.bakedGI = SAMPLE_GI(0, half3(0, 0, 0), inputData.normalWS);   // InitializeBakedGIData: SampleSHPixel → 픽셀당 SH L0L1L2
    half4 color = UniversalFragmentPBR(inputData, surfaceData);
    color.rgb = MixFog(color.rgb, inputData.fogCoord);
    return color.rgb;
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
// Unity 셰이더 "HuskyWork/Meshlet Unlit" (Shaders/MeshletUnlit/). 디버그 뷰 / LOD 크로스페이드 / 투명 (_ALPHAMODULATE_ON) 은 없다.

// 표면: _BaseMap × _BaseColor, 알파 클립 (AlphaDiscard — Lit 과 같은 MeshletLitAlphaClip, 알파 투 커버리지 포함).
// uv = 타일링 적용한 베이스 UV. 반환 = (색, 알파 — 알파 투 커버리지면 선명화한 알파)
half4 MeshletUnlitSurface(MeshletLitMaterial m, float2 uv, bool alphaClip)
{
    half4 texColor = (m.flags & MAT_BASE_MAP) != 0 ? MeshletLitSample(TEX_BASE, uv) : half4(1, 1, 1, 1);
    half3 color = texColor.rgb * m.baseColor.rgb;
    half alpha = texColor.a * m.baseColor.a;
    if (alphaClip)
        alpha = MeshletLitAlphaClip(alpha, m.alphaCutoff, (m.flags & MAT_ALPHA_TO_COVERAGE) != 0);
    return half4(color, alpha);
}

// 표면 색 → 최종 색: ApplyDecalToBaseColor (_DBUFFER, 베이스 색만) → UniversalFragmentUnlit (디버그 뷰가 없으면 색 그대로)
// → SSAO (_SCREEN_SPACE_OCCLUSION: 직접광 AO 를 곱함) → 포그 (픽셀 포그, Lit 과 같은 InitializeInputDataFog).
// decalMrt = MeshletLitApplyDecals 와 같은 뜻 (0 = 데칼 없음, 베이스 색은 1 장 이상이면 읽는다)
half3 MeshletUnlitShade(half3 color, float4 positionCS, float3 positionWS, uint decalMrt)
{
#if defined(_DBUFFER_MRT1) || defined(_DBUFFER_MRT2) || defined(_DBUFFER_MRT3)
    if (decalMrt != 0u)
    {
        half4 dBuffer0 = LOAD_TEXTURE2D_X(_DBufferTexture0, int2(positionCS.xy));   // 베이스 색 (색 × 알파, 1 − 알파)
        color = color * dBuffer0.w + dBuffer0.xyz;
    }
#endif
#if defined(_SCREEN_SPACE_OCCLUSION)
    AmbientOcclusionFactor aoFactor = GetScreenSpaceAmbientOcclusion(GetNormalizedScreenSpaceUV(positionCS));
    color *= aoFactor.directAmbientOcclusion;
#endif
    return MixFog(color, InitializeInputDataFog(float4(positionWS, 1.0), 0.0));
}

#endif // HUSKYLIBS_MESHLET_LIT_SHARED_INCLUDED
