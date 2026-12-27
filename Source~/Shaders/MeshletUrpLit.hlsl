// UnityMeshShader — URP Lit 셰이딩 PS (2026-11-26). URP 17.6 의 라이팅 코드(Lighting.hlsl → UniversalFragmentPBR, 그림자, SH,
// 반사 프로브, 추가 라이트(Forward+ 클러스터), SSAO, 포그)를 그대로 include 해 DXC 로 컴파일한다 → Unity URP Lit 과 같은 식.
//
// 빌드 (build.bat): -HV 2018 (URP 라이브러리는 HLSL 2018 문법) -auto-binding-space 1 -I Build/inc (Packages/... 정션)
//   URP 가 선언하는 cbuffer / 텍스처 / 샘플러 ($Globals, UnityPerDraw, LightShadows, AdditionalLights, urp_ZBinBuffer ...) 는
//   레지스터를 지정하지 않았으므로 space1 에 자동 배치된다. 우리 리소스(MeshletRender.hlsl)는 space0 에 명시.
//   Tools/urp_bindings.py 가 컴파일 결과(-Fc)의 바인딩 표와 cbuffer 레이아웃을 읽어
//     - Build/UrpBindingsGenerated.h      : space1 레지스터 / 크기 / 샘플러 종류 (플러그인 루트 시그니처·디스크립터)
//     - Runtime/MeshletUrpLayout.cs       : 스냅샷 버퍼 레이아웃, UnityPerDraw 멤버 오프셋 (C# 이 채움)
//     - Resources/MeshletUrpSnapshot.compute : URP 가 이 카메라에 설정한 전역 값을 같은 레이아웃으로 버퍼에 복사하는 Unity 컴퓨트
//   를 만든다. 카메라마다 스냅샷 컴퓨트가 돈 뒤 이 PS 가 그 버퍼를 CBV 로 읽는다 → URP C# 설정 코드를 다시 구현하지 않는다.
//
// 키워드: 전역(파이프라인) 키워드는 이 프로젝트 PC_High (Forward+) 구성의 상위 집합으로 고정하고, 꺼진 기능은 데이터로 무력화한다
//   (SSAO 없음 → 흰 텍스처, 그림자 받지 않음 → 섀도 좌표 z = 2 = BEYOND_SHADOW_FAR, 추가 라이트 / 프로브 0개 → 루프 0회).
//   포그 모드는 URP 의 dynamic_branch 경로와 같은 런타임 분기 (D.fogMode). 머티리얼 키워드(_NORMALMAP 등)는 MeshletRender.hlsl 의
//   런타임 플래그(D.materialFlags) 로 LitInput.hlsl InitializeStandardLitSurfaceData 를 그대로 옮긴 함수가 처리한다.
//   _SPECULAR_SETUP 만 URP BRDF.hlsl 안의 컴파일 분기라 PS 변형으로 (build.bat -D _SPECULAR_SETUP=1).

// ** 규칙 (2026-12-01): 이 PS 에 URP Lit 계산을 추가하면 Unity 셰이더 "HuskyWork/Meshlet Lit" (Shaders/MeshletLit/) 에도 같이 추가한다 —
//    계산은 MeshletLitShared.hlsl (양쪽 공용), 체크리스트는 Docs/CG-DEV-Study/Meshlet/meshlet-lit-shader.md "기능 추가 규칙".

#define MESHLET_URP_LIT 1       // MeshletRender.hlsl: 커스텀 셰이더의 MeshletTex 를 여기서 정의한다 (URP 전역 밉 바이어스 포함)
#include "MeshletRender.hlsl"   // 우리 선언 (space0) + AS/MS (이 파일에서는 PS 만 진입점)

// ---- Unity 셰이더 컴파일러가 D3D12 에 주는 환경 ----
#define SHADER_API_D3D11 1
#define SHADER_STAGE_FRAGMENT 1
#define SHADER_TARGET 50
#ifndef UNITY_VERSION
#define UNITY_VERSION 60060009   // Unity 6000.6.9f1 이 넘기는 값 (에디터 실측, 2026-12-01). build.bat 이 빌드하는 에디터의 값을 -D 로 넘긴다
#endif
// URP 17.7+ (2026-12-23): D3D 의 Forward+ 클러스터 버퍼가 StructuredBuffer<uint> 가 됐다. 이 PS 는 스냅샷 CBV 에서 읽으므로 URP 헤더에 남아 있는
// cbuffer 선언 (urp_ZBinBuffer / urp_TileBuffer) 을 고른다 → 17.6 과 같은 레이아웃. 스냅샷 컴퓨트는 LoadZBin / LoadTileWord 로 읽어 채운다.
#define API_PREFERS_UBO_OVER_SSBO 1

#include "MeshletUrpKeywords.hlsl"   // 전역 키워드 (스냅샷 컴퓨트도 같은 파일을 쓴다)

// ---- 포그: URP USE_DYNAMIC_BRANCH_FOG_KEYWORD 경로와 같은 모양 (if (FOG_LINEAR) ...) ----
#define FOG_LINEAR_KEYWORD_DECLARED 1
#define FOG_EXP_KEYWORD_DECLARED 1
#define FOG_EXP2_KEYWORD_DECLARED 1
#define FOG_LINEAR (D.fogMode == 1u)
#define FOG_EXP (D.fogMode == 2u)
#define FOG_EXP2 (D.fogMode == 3u)

// ---- 레이트레이싱 메인 라이트 그림자 (2026-11-28, MeshletRenderer.rayTracing) ----
// URP 는 메인 라이트 그림자를 RealtimeLights.hlsl GetMainLight → Shadows.hlsl MainLightShadow 로 구한다. Shadows.hlsl 을 먼저 include 한 뒤
// 그 이름을 아래 함수로 바꿔 두면 (매크로), 이어서 include 되는 URP 라이팅 코드가 전부 이 함수를 거친다.
//   D.urpFlags bit4 (URP_FLAG_RT_SHADOW) = 이 드로우는 섀도맵 대신 화면 공간 레이트레이싱 그림자 텍스처를 읽는다
//   (C# MeshletRayTracing 이 깊이 텍스처에서 픽셀마다 그림자 레이를 쏴 만든 R8 — 같은 픽셀 좌표, 라이트 강도 반영됨).
//   텍스처는 URP 가 선언해 둔 _ScreenSpaceShadowmapTexture 자리를 쓴다 (space1 자동 배치 → 플러그인이 URP SRV 로 건다).
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#if defined(_SHADOWS_PCSS)
// PCSS 의 가림 탐색이 쓰는 점 샘플러. 색 PS 와 G 버퍼 PS 는 루트 시그니처를 같이 쓰므로 샘플러 번호가 같아야 하는데, DXC 는 쓰는 샘플러에
// 선언 순서로 번호를 준다. URP 의 sampler_PointClamp 는 색 PS 만 쓰면서 앞 번호를 차지해 나머지를 민다 → 맨 뒤 번호로 고정한 것으로 바꿔 쓴다
// (앞의 s0..s2 = LinearClamp, TrilinearClamp, LinearClampCompare. URP 샘플러 수가 바뀌면 urp_bindings.py 가 빌드를 멈춘다)
SamplerState sampler_MeshletShadowPointClamp : register(s3, space1);
#define sampler_PointClamp sampler_MeshletShadowPointClamp
#endif
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

#define URP_FLAG_RT_SHADOW 16u
// DBuffer 데칼 (2026-12-02): D.urpFlags bit5-6 = 이 카메라 URP DBuffer 의 텍스처 수 (0 = 데칼 없음, 1..3 = _DBUFFER_MRT1..3 에 해당).
// C# 이 색 패스를 기록할 때 URP resourceData.dBuffer 에서 정하고, 텍스처는 space1 SRV _DBufferTexture0..2 (URP DBuffer.hlsl 선언).
#define URP_FLAG_DBUFFER_SHIFT 5u
uint MeshletDecalMrt() { return (D.urpFlags >> URP_FLAG_DBUFFER_SHIFT) & 3u; }
// 노출 (URP 17.7+, 2026-12-23): D.urpFlags bit7 = Use Exposure 가 켜져 있고 이 카메라의 _ExposureMultiplierTexture 가 묶였다.
// 꺼져 있으면 URP 의 _EXPOSURE 없는 변형과 같은 값 (1) 을 쓰고 텍스처를 읽지 않는다.
#define URP_FLAG_EXPOSURE 128u
#if defined(UNITY_EXPOSURE_FUNCTIONS_INCLUDED)
bool MeshletExposureOn() { return (D.urpFlags & URP_FLAG_EXPOSURE) != 0u; }
float MeshletPreExposure() { return MeshletExposureOn() ? GetPreExposureMultiplier() : 1.0; }
#define MESHLET_PRE_EXPOSURE() MeshletPreExposure()
// 반사 프로브의 캡처 노출 (GlobalIllumination.hlsl 이 부른다): 꺼져 있으면 저장된 값이 남아 있어도 쓰지 않는다
float MeshletProbeExposure(float probeExposureMultiplier) { return MeshletExposureOn() ? SelectProbeExposureMultiplier(probeExposureMultiplier) : 1.0; }
#define SelectProbeExposureMultiplier MeshletProbeExposure
#endif
// 노출의 역수 (2026-12-25): SSR 과 Surface Cache GI 텍스처는 노출이 곱해진 값이라 URP 가 읽을 때 되돌린다 (GlobalIllumination.hlsl).
// 노출이 꺼진 카메라는 텍스처가 묶이지 않아 URP 함수가 0 을 돌려주므로 1 로 바꾼다 (_EXPOSURE 없는 URP 변형과 같은 값)
#if defined(UNITY_DECLARE_EXPOSURE_TEXTURE_INCLUDED)
float MeshletInvPreExposure() { return MeshletExposureOn() ? GetInvPreExposureMultiplier() : 1.0; }
#define GetInvPreExposureMultiplier MeshletInvPreExposure
#endif
// SSR (URP _SCREEN_SPACE_REFLECTION, 2026-12-25): D.urpFlags bit11 = 이 카메라의 SSR 텍스처가 묶였다, bit12 = 머티리얼이 끔 (_SCREENSPACEREFLECTIONS_OFF).
// URP SampleScreenSpaceReflection.hlsl 이 이 이름을 bool 식으로 읽는다 (FOG_LINEAR 와 같은 방식) → 반사 프로브와 섞는 식은 URP 그대로
#define URP_FLAG_REFLECTION 2048u
#define URP_FLAG_REFLECTION_OFF 4096u
bool MeshletReflectionOn() { return (D.urpFlags & (URP_FLAG_REFLECTION | URP_FLAG_REFLECTION_OFF)) == URP_FLAG_REFLECTION; }
#define _SCREEN_SPACE_REFLECTION_KEYWORD_DECLARED 1
#define _SCREEN_SPACE_REFLECTION MeshletReflectionOn()
#if UNITY_VERSION >= 70000000
// Surface Cache GI (Unity 7 URP _SCREEN_SPACE_IRRADIANCE, 2026-12-25): D.urpFlags bit14 = 이 카메라의 텍스처가 묶였다. 키워드는 SH 경로를 컴파일에서
// 빼므로 켜지 않고, 텍스처만 여기서 선언해 런타임에 고른다 (MeshletLitShared.hlsl MeshletLitBakedGI). Unity 6 에는 넣지 않는다 (6000.7 의 URP 에는 기능이 있다).
#define URP_FLAG_IRRADIANCE 16384u
TEXTURE2D_X(_ScreenSpaceIrradiance);
#define MESHLET_SCREEN_SPACE_IRRADIANCE ((D.urpFlags & URP_FLAG_IRRADIANCE) != 0u)
#endif
// G 버퍼 PS (2026-12-23, PSMeshletUrpGBuffer): bit8 = 그림자를 받지 않는 드로우 (URP _RECEIVE_SHADOWS_OFF), bit9 = 노멀을 옥타헤드럴로
// (렌더러의 Accurate G-buffer Normals = URP _GBUFFER_NORMALS_OCT)
#define URP_FLAG_GBUFFER_SHADOWS_OFF 256u
#define URP_FLAG_GBUFFER_NORMALS_OCT 512u
#define URP_FLAG_LIGHT_LAYERS 1024u   // bit10 = 라이트의 렌더링 레이어로 거른다 (URP _LIGHT_LAYERS, MeshletLightLayersOn)
static float2 s_MeshletPixel;   // 이 픽셀의 SV_Position.xy (PS 진입점이 채운다)

#if !defined(URP_LIGHT_ACCUM3)   // URP 17.6 이하. 17.7+ 는 아래 MeshletGetMainLight / MeshletGetAdditionalLight
half MeshletMainLightShadow(float4 shadowCoord, float3 positionWS, half4 shadowMask, half4 occlusionProbeChannels)
{
    if ((D.urpFlags & URP_FLAG_RT_SHADOW) != 0u)
        return half(LOAD_TEXTURE2D(_ScreenSpaceShadowmapTexture, uint2(s_MeshletPixel)).x);
    return MainLightShadow(shadowCoord, positionWS, shadowMask, occlusionProbeChannels);
}
#define MainLightShadow MeshletMainLightShadow
#endif

// ---- 레이트레이싱 추가 라이트 (점 / 스폿) 그림자 (2026-11-30) ----
// 같은 방식으로 Shadows.hlsl 의 AdditionalLightShadow 를 바꿔 둔다 (RealtimeLights.hlsl GetAdditionalLight 가 부른다).
//   _MeshletRtAdditionalShadows : 화면 공간 RGBA8 — 채널 하나가 라이트 하나 (슬롯 0..3) 의 그림자 (1 = 밝음, 라이트의 그림자 강도 반영).
//   _MeshletRtSlotLights        : 슬롯 0..3 이 맡은 추가 라이트 인덱스 (URP _AdditionalLights* 배열의 인덱스, 없으면 -1).
// 슬롯을 받지 못한 라이트 (다섯 번째부터, 또는 그림자 없는 라이트) 는 URP 섀도맵 경로 그대로.
// 둘 다 이 PS 가 선언한 전역이라 urp_bindings.py 가 SRV 슬롯 / 스냅샷 복사를 만든다 (C# MeshletRayTracing 이 전역 값을 설정).
TEXTURE2D(_MeshletRtAdditionalShadows);
float4 _MeshletRtSlotLights;

#if !defined(URP_LIGHT_ACCUM3)
half MeshletAdditionalLightShadow(int lightIndex, float3 positionWS, half3 lightDirection, half4 shadowMask, half4 occlusionProbeChannels)
{
    if ((D.urpFlags & URP_FLAG_RT_SHADOW) != 0u)
    {
        float index = float(lightIndex);
        float4 slot = float4(_MeshletRtSlotLights.x == index ? 1.0 : 0.0, _MeshletRtSlotLights.y == index ? 1.0 : 0.0,
                             _MeshletRtSlotLights.z == index ? 1.0 : 0.0, _MeshletRtSlotLights.w == index ? 1.0 : 0.0);
        if (dot(slot, float4(1.0, 1.0, 1.0, 1.0)) > 0.5)
            return half(saturate(dot(LOAD_TEXTURE2D(_MeshletRtAdditionalShadows, uint2(s_MeshletPixel)), slot)));
    }
    return AdditionalLightShadow(lightIndex, positionWS, lightDirection, shadowMask, occlusionProbeChannels);
}
#define AdditionalLightShadow MeshletAdditionalLightShadow
#else
// ---- URP 17.7+ (Unity 6.7 / 7, 2026-12-23) ----
// MainLightShadow / AdditionalLightShadow 의 인자가 버전마다 달라졌다 (17.7.0 안에서도 Unity 7 베타와 Graphics 저장소가 다르다: 수신 노멀, 화면 좌표, PCSS).
// 그 함수들 대신 한 단계 위의 GetMainLight / GetAdditionalLight 를 바꾼다 (이쪽 인자는 6.7 부터 그대로) — 레이트레이싱 그림자를 읽는 라이트는
// receiveShadows = false 로 불러 섀도맵 샘플을 건너뛰고 shadowAttenuation 을 텍스처 값으로 채운다.
#if defined(_SHADOWS_PCSS)
// ---- Unity 7 PCSS (2026-12-24) ----
// 메인 라이트: URP GetMainLight(InputData) 가 캐스케이드 인덱스로 _MainLightPCSS* 를 읽는다. 이 PS 는 _MAIN_LIGHT_SHADOWS_CASCADE 를 늘 켜 두므로
// 캐스케이드가 하나뿐인 카메라에서는 URP 함수가 빈 칸 (4) 을 골라 그림자가 사라진다 → MeshletShadowCoord 처럼 실제 캐스케이드 수로 고른다.
half MeshletMainLightCascadeIndex(float3 positionWS)
{
    return (D.urpFlags & 7u) > 1u ? ComputeCascadeIndex(positionWS) : half(0.0);
}
#define GetMainLightCascadeIndex MeshletMainLightCascadeIndex
#endif
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/RealtimeLights.hlsl"

#if defined(_SHADOWS_PCSS)
// 추가 라이트: URP 는 라이트별 값을 StructuredBuffer (_AdditionalLightsPCSSData) 로 넘기는데 플러그인은 space1 에 텍스처만 건다.
// 스냅샷 컴퓨트가 같은 값을 이 배열로 복사하고 (urp_bindings.py COPY_FROM), 아래 함수가 URP 대신 읽는다. 배열 순서는 Shadows.hlsl 선언과 같다.
float4 _MeshletAdditionalLightsPCSSData[3 * MAX_VISIBLE_LIGHTS];

// Shadows.hlsl AdditionalLightShadow → SampleAdditionalLightRealtimeShadow → SampleShadowmapPCSSPunctual 의 PCSS 경로
half MeshletAdditionalLightShadowPCSS(int lightIndex, float3 positionWS, half3 lightDirection, half4 shadowMask, float3 normalWS, float2 positionSS)
{
    half4 shadowParams = GetAdditionalLightShadowParams(lightIndex);
    half realtimeShadow = half(1.0);
    int slice = int(shadowParams.w);
    if (slice >= 0)
    {
        if (shadowParams.z != half(0.0))   // 점 라이트: 큐브 면마다 슬라이스 하나
            slice += int(CubeMapFaceID(-lightDirection));
        float3 biasedWS = positionWS + normalWS * GetAdditionalLightShadowReceiverNormalBias(lightIndex);
        float4 shadowCoord = mul(_AdditionalLightsWorldToShadow[slice], float4(biasedWS, 1.0));
        shadowCoord.xyz /= shadowCoord.w;
        float4 pcss = _MeshletAdditionalLightsPCSSData[lightIndex];
        float4 atlas = _MeshletAdditionalLightsPCSSData[2 * MAX_VISIBLE_LIGHTS + slice];
        if (atlas.z > 0.0)                 // 0 = 그려지지 않은 슬라이스
        {
            realtimeShadow = half(SampleShadow_PCSS_Punctual(shadowCoord.xyz, positionSS, atlas.zw, atlas.xy, pcss.x, pcss.y, int(pcss.z), int(pcss.w),
                _MeshletAdditionalLightsPCSSData[MAX_VISIBLE_LIGHTS + lightIndex], _AdditionalShadowmapSize.zw, uint(_AdditionalShadowFadeParams.z), 0.0,
                _AdditionalLightsShadowmapTexture, sampler_LinearClampCompare, sampler_PointClamp));
            realtimeShadow = BEYOND_SHADOW_FAR(shadowCoord) ? half(1.0) : half(LerpWhiteTo(realtimeShadow, shadowParams.x));
        }
    }
    half bakedShadow = BakedShadowsAvailable() ? BakedShadow(shadowMask, half4(_AdditionalLightsOcclusionProbes[lightIndex]), shadowParams) : half(1.0);
    return MixRealtimeAndBakedShadows(realtimeShadow, bakedShadow, GetAdditionalLightShadowFade(positionWS));
}
#endif

bool MeshletRtShadow() { return (D.urpFlags & URP_FLAG_RT_SHADOW) != 0u; }
Light MeshletRtMainShadow(Light light)
{
    if (MeshletRtShadow())
        light.shadowAttenuation = half(LOAD_TEXTURE2D(_ScreenSpaceShadowmapTexture, uint2(s_MeshletPixel)).x);
    return light;
}
// 이 라이트가 받은 레이트레이싱 슬롯 (채널). 없으면 0
float4 MeshletRtSlot(uint lightIndex)
{
    if (!MeshletRtShadow())
        return float4(0.0, 0.0, 0.0, 0.0);
    float index = float(lightIndex);
    return float4(_MeshletRtSlotLights.x == index ? 1.0 : 0.0, _MeshletRtSlotLights.y == index ? 1.0 : 0.0,
                  _MeshletRtSlotLights.z == index ? 1.0 : 0.0, _MeshletRtSlotLights.w == index ? 1.0 : 0.0);
}
Light MeshletRtAdditionalShadow(Light light, float4 slot)
{
    if (any(slot > 0.5))
        light.shadowAttenuation = half(saturate(dot(LOAD_TEXTURE2D(_MeshletRtAdditionalShadows, uint2(s_MeshletPixel)), slot)));
    return light;
}

Light MeshletGetMainLight() { return GetMainLight(); }
Light MeshletGetMainLight(float4 shadowCoord, bool receiveShadows, bool transparent)
{
    return MeshletRtMainShadow(GetMainLight(shadowCoord, receiveShadows && !MeshletRtShadow(), transparent));
}
Light MeshletGetMainLight(float4 shadowCoord, float3 positionWS, half4 shadowMask, bool receiveShadows, bool transparent)
{
    return MeshletRtMainShadow(GetMainLight(shadowCoord, positionWS, shadowMask, receiveShadows && !MeshletRtShadow(), transparent));
}
Light MeshletGetMainLight(InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor, bool receiveShadows, bool transparent)
{
#if defined(_SHADOWS_PCSS)
    receiveShadows = receiveShadows && (D.urpFlags & 7u) != 0u;   // 받지 않는 드로우 (캐스케이드 0): PCSS 샘플을 건너뛴다. 결과 (감쇠 1) 는 같다
#endif
    return MeshletRtMainShadow(GetMainLight(inputData, shadowMask, aoFactor, receiveShadows && !MeshletRtShadow(), transparent));
}
Light MeshletGetAdditionalLight(uint i, float3 positionWS) { return GetAdditionalLight(i, positionWS); }
Light MeshletGetAdditionalLight(uint i, float3 positionWS, half4 shadowMask, bool receiveShadows)
{
    float4 slot = MeshletRtSlot(i);   // Forward+: 루프 인덱스 = 라이트 인덱스
    return MeshletRtAdditionalShadow(GetAdditionalLight(i, positionWS, shadowMask, receiveShadows && !any(slot > 0.5)), slot);
}
Light MeshletGetAdditionalLight(uint i, InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor, bool receiveShadows, bool transparent)
{
    float4 slot = MeshletRtSlot(i);
#if defined(_SHADOWS_PCSS)
    // URP 의 같은 함수와 같은 순서. PCSS 라이트의 그림자만 위 함수로 (URP 쪽은 usePCSS = false 라 StructuredBuffer 를 읽지 않는다)
    receiveShadows = receiveShadows && !any(slot > 0.5);
    bool pcss = receiveShadows && _AdditionalShadowParams[i].y == SOFT_SHADOW_QUALITY_PCSS;
    Light light = GetAdditionalLight(i, inputData.positionWS, shadowMask, receiveShadows && !pcss, inputData.geometricNormalWS, inputData.positionCS.xy, false);
    UNITY_BRANCH
    if (pcss)
        light.shadowAttenuation = MeshletAdditionalLightShadowPCSS(int(i), inputData.positionWS, light.direction, shadowMask, inputData.geometricNormalWS, inputData.positionCS.xy);
    if (!transparent && ScreenSpaceOcclusionAvailable() && IsLightingFeatureEnabled(DEBUGLIGHTINGFEATUREFLAGS_AMBIENT_OCCLUSION))
        light.color *= aoFactor.directAmbientOcclusion;
    return MeshletRtAdditionalShadow(light, slot);
#else
    return MeshletRtAdditionalShadow(GetAdditionalLight(i, inputData, shadowMask, aoFactor, receiveShadows && !any(slot > 0.5), transparent), slot);
#endif
}
// 예전 인자 (URP *.deprecated.hlsl) — 커스텀 셰이더와 프로젝트 HLSL 이 쓴다
Light MeshletGetMainLight(float4 shadowCoord) { return MeshletGetMainLight(shadowCoord, true, false); }
Light MeshletGetMainLight(float4 shadowCoord, float3 positionWS, half4 shadowMask) { return MeshletGetMainLight(shadowCoord, positionWS, shadowMask, true, false); }
Light MeshletGetMainLight(InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor) { return MeshletGetMainLight(inputData, shadowMask, aoFactor, true, false); }
Light MeshletGetAdditionalLight(uint i, float3 positionWS, half4 shadowMask) { return MeshletGetAdditionalLight(i, positionWS, shadowMask, true); }
Light MeshletGetAdditionalLight(uint i, InputData inputData, half4 shadowMask, AmbientOcclusionFactor aoFactor) { return MeshletGetAdditionalLight(i, inputData, shadowMask, aoFactor, true, false); }
#define GetMainLight MeshletGetMainLight
#define GetAdditionalLight MeshletGetAdditionalLight
#endif

// ---- 라이트 레이어 (2026-12-23) ----
// _LIGHT_LAYERS 는 늘 켜고 컴파일하지만 URP 는 에셋의 Rendering Layers 가 켜져 있을 때만 라이트의 마스크를 채운다 (_MainLightLayerMask,
// _AdditionalLightsLayerMasks — 꺼져 있으면 0). 꺼진 카메라에서는 URP 의 _LIGHT_LAYERS 없는 변형처럼 거르지 않는다 (D.urpFlags bit10, C# GetLightFlags).
// 그 전에는 꺼진 에셋 (URP 기본값) 에서 모든 직접광이 빠졌다.
bool MeshletLightLayersOn() { return (D.urpFlags & URP_FLAG_LIGHT_LAYERS) != 0u; }
#if defined(URP_LIGHT_ACCUM3)   // URP 17.7+: Lighting.hlsl 이 이 이름을 bool 식으로 읽는다 (FOG_LINEAR 와 같은 방식)
#undef _LIGHT_LAYERS
#define _LIGHT_LAYERS MeshletLightLayersOn()
#define _LIGHT_LAYERS_KEYWORD_DECLARED 1
#endif
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

// 공유 조명 코드 (17.6 이하에서 옮긴 식) 와 커스텀 셰이더의 라이트 루프가 부르는 것
bool MeshletIsMatchingLightLayer(uint lightLayers, uint renderingLayers) { return !MeshletLightLayersOn() || IsMatchingLightLayer(lightLayers, renderingLayers); }
bool MeshletIsMatchingLightLayer(Light light, uint renderingLayers) { return MeshletIsMatchingLightLayer(light.layerMask, renderingLayers); }
#define IsMatchingLightLayer MeshletIsMatchingLightLayer

// 머티리얼 텍스처 (Wrap / Clamp 정적 샘플러, URP SAMPLE_TEXTURE2D = 전역 밉 바이어스 포함)
half4 MeshletSampleTex(Texture2D tex, uint index, float2 uv)
{
    if (s_MeshletUvGradient)   // Parallax Occlusion Mapping (2026-12-26): 옮기기 전 UV 의 그래디언트 (매크로가 전역 밉 바이어스를 곱한다)
    {
        float2 scale = MeshletUvGradientScale(index);
        if ((D.textureClampMask & (1u << index)) != 0)
            return half4(SAMPLE_TEXTURE2D_GRAD(tex, SamplerClamp, uv, s_MeshletUvDdx * scale, s_MeshletUvDdy * scale));
        return half4(SAMPLE_TEXTURE2D_GRAD(tex, SamplerWrap, uv, s_MeshletUvDdx * scale, s_MeshletUvDdy * scale));
    }
    if ((D.textureClampMask & (1u << index)) != 0)
        return half4(SAMPLE_TEXTURE2D(tex, SamplerClamp, uv));
    return half4(SAMPLE_TEXTURE2D(tex, SamplerWrap, uv));
}

// 커스텀 셰이더 (Custom/*.hlsl) 의 텍스처 샘플: 표준 Lit 과 같은 샘플러 / 밉 바이어스
float4 MeshletTex(Texture2D tex, uint index, float2 uv)
{
    return float4(MeshletSampleTex(tex, index, uv));
}

// ---- Meshlet Lit 표면 / 조명 — Unity 셰이더 "HuskyWork/Meshlet Lit" 과 같은 한 소스 (2026-12-01, Shaders/MeshletLit/MeshletLitShared.hlsl).
// 여기서는 그 파일이 요구하는 텍스처 샘플 (슬롯 → t5..t9 / t13..t15 / t19, 정적 Wrap / Clamp 샘플러) 과 DrawData → 머티리얼 값만 잇는다.
half4 MeshletLitSample(uint slot, float2 uv)
{
    switch (slot)
    {
    case TEX_BASE:          return MeshletSampleTex(BaseMap, TEX_BASE, uv);
    case TEX_NORMAL:        return MeshletSampleTex(NormalMap, TEX_NORMAL, uv);
    case TEX_METALLIC:      return MeshletSampleTex(MetallicGlossMap, TEX_METALLIC, uv);
    case TEX_OCCLUSION:     return MeshletSampleTex(OcclusionMap, TEX_OCCLUSION, uv);
    case TEX_EMISSION:      return MeshletSampleTex(EmissionMap, TEX_EMISSION, uv);
    case TEX_DETAIL_MASK:   return MeshletSampleTex(DetailMask, TEX_DETAIL_MASK, uv);
    case TEX_DETAIL_ALBEDO: return MeshletSampleTex(DetailAlbedoMap, TEX_DETAIL_ALBEDO, uv);
    case TEX_PARALLAX:      return MeshletSampleTex(ParallaxMap, TEX_PARALLAX, uv);
    case TEX_CLEARCOAT:     return MeshletSampleTex(MaterialTex9, TEX_CLEARCOAT, uv);   // _ClearCoatMap (2026-12-02)
    default:                return MeshletSampleTex(DetailNormalMap, TEX_DETAIL_NORMAL, uv);
    }
}

#include "../../Shaders/MeshletLit/MeshletLitShared.hlsl"

// DrawData (C# MeshletMaterialReader 가 Unity 머티리얼에서 읽은 값) → 공유 머티리얼 값
MeshletLitMaterial MeshletLitMaterialFromDrawData()
{
    MeshletLitMaterial m;
    m.flags = MESHLET_SURFACE_FLAGS;
    m.baseColor = half4(D.baseColor);
    m.baseMapST = D.baseMapST;
    m.alphaCutoff = half(D.alphaCutoff);
    m.smoothness = half(D.smoothness);
    m.metallic = half(D.metallic);
    m.specColor = half4(D.specColor);
    m.bumpScale = half(D.bumpScale);
    m.occlusionStrength = half(D.occlusionStrength);
    m.emissionColor = half3(D.emissionColor);
    m.detailAlbedoMapST = D.detailAlbedoMapST;
    m.detailAlbedoMapScale = half(D.detailAlbedoMapScale);
    m.detailNormalMapScale = half(D.detailNormalMapScale);
    m.parallax = half(D.parallax);
    m.parallaxSteps = half(MeshletParallaxSteps());
    // 클리어코트 (2026-12-02): 표준 Lit 은 커스텀 셰이더 파라미터를 쓰지 않으므로 마지막 칸 (C# MeshletMaterialInfo.ApplyTo)
    m.clearCoatMask = half(D.shaderParams[7].x);
    m.clearCoatSmoothness = half(D.shaderParams[7].y);
    return m;
}

// ---- 커스텀 셰이더 (2026-11-27): 셰이더 ID 로 표면 함수 선택 (MeshletShaders.hlsl). 조명 / 그림자 / 포그는 아래 공통 코드 ----
// 표준 Lit 표면 (알파 클립 없이) — 커스텀 셰이더가 일부만 바꿀 때의 출발점
SurfaceData MeshletStandardSurface(MeshletPixel i)
{
    return MeshletLitSurface(MeshletLitMaterialFromDrawData(), i.uv * D.baseMapST.xy + D.baseMapST.zw, false);
}

#define MESHLET_SHADER_SURFACE 1
#include "MeshletShaders.hlsl"   // MeshletCustomSurface
#undef MESHLET_SHADER_SURFACE

// TransformWorldToShadowCoord (Shadows.hlsl) — _MAIN_LIGHT_SHADOWS(_CASCADE) 키워드 대신 캐스케이드 수(D.urpFlags)로.
// 받지 않으면 z = 2 → BEYOND_SHADOW_FAR → 감쇠 1 (URP _RECEIVE_SHADOWS_OFF / 그림자 없는 카메라와 같은 결과)
// normalWS = 정점 노멀 (Unity 7 URP 의 수신 노멀 바이어스에만 쓴다)
float4 MeshletShadowCoord(float3 positionWS, float3 normalWS)
{
    uint cascades = D.urpFlags & 7u;
    if (cascades == 0)
        return float4(0.0, 0.0, 2.0, 0.0);
#if defined(SOFT_SHADOW_QUALITY_PCSS)
    half4 cascadeWeights = half4(1.0, 0.0, 0.0, 0.0);
    half cascadeIndex = half(0.0);
    if (cascades > 1)
        cascadeIndex = ComputeCascadeIndexAndWeights(positionWS, cascadeWeights);
    positionWS += normalWS * GetMainLightShadowReceiverNormalBias(cascadeWeights);
#else
    half cascadeIndex = cascades > 1 ? ComputeCascadeIndex(positionWS) : half(0.0);
#endif
    return float4(mul(_MainLightWorldToShadow[cascadeIndex], float4(positionWS, 1.0)).xyz, 0.0);
}

// 디버그 오버레이 (ShadeMeshlet 과 같음): 선택한 meshlet 강조, 와이어프레임
float3 MeshletDebugOverlay(float3 c, uint meshlet, float3 bary)
{
    if ((C.flags & FLAG_HIGHLIGHT) != 0 && meshlet != C.selectedMeshlet)
        c *= 0.15;
    if ((C.flags & FLAG_WIREFRAME) != 0)
    {
        float3 d = fwidth(bary);
        float3 a = smoothstep(float3(0, 0, 0), d * 1.2, bary);
        float edge = 1.0 - min(a.x, min(a.y, a.z));
        c = lerp(c, float3(0.02, 0.02, 0.02), edge * 0.85);
    }
    return c;
}

// 색 PS (Forward) 와 G 버퍼 PS 가 함께 쓰는 표면 계산 (Unlit 이 아닌 머티리얼): 머티리얼 / 커스텀 셰이더 → SurfaceData, 노멀 → InputData.
// 데칼과 간접광은 다음 단계 (MeshletLitLighting / MeshletLitGBufferPack) 가 URP 와 같은 순서로 계산한다. uv = 타일링 적용한 베이스 UV
void MeshletUrpLitSurface(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace, MeshletLitMaterial mat, float2 uv, bool materialClip,
    out SurfaceData surfaceData, out InputData inputData)
{
    // 표면: 표준 Lit (공유 MeshletLitSurface = LitInput.hlsl 과 같은 식) 또는 커스텀 셰이더 (셰이더 ID, Shader Graph PBRForwardPass 와 같은 순서 — 표면 → 알파 클립)
    uint shaderId = MeshletShaderId();
    if (shaderId == 0u)
    {
        [branch]
        if (mat.parallaxSteps > 0.0)
        {
            // Parallax Occlusion Mapping (2026-12-26). 표면 코드를 나눠 둔다 → 켜지 않은 드로우는 예전과 같은 명령만 실행한다
            float2 uvDdx = ddx(uv), uvDdy = ddy(uv);
            MeshletSetUvGradient(uvDdx, uvDdy);
            float3 viewDirTS = MeshletParallaxViewDirTS(v.normal, v.tangent, GetWorldSpaceNormalizeViewDir(v.worldPos));
            uv = MeshletParallaxOcclusionUV(uv, uvDdx, uvDdy, viewDirTS, mat.parallax, mat.parallaxSteps, _GlobalMipBias.x);
            surfaceData = MeshletLitSurface(mat, uv, materialClip);
            s_MeshletUvGradient = false;
        }
        else
        {
            // 패럴랙스 (LitPassFragment 의 ApplyPerPixelDisplacement, 2026-12-02): 탄젠트 공간 뷰 방향을 픽셀에서 (URP Lit 은 정점에서 구해 보간)
            if ((mat.flags & MAT_PARALLAX) != 0)
            {
                half3 viewDirTS = GetViewDirectionTangentSpace(half4(v.tangent), half3(v.normal), GetWorldSpaceNormalizeViewDir(v.worldPos));
                uv = MeshletLitParallaxUV(mat, viewDirTS, uv);
            }
            surfaceData = MeshletLitSurface(mat, uv, materialClip);
        }
    }
    else
    {
        surfaceData = MeshletCustomSurface(shaderId, MakeMeshletPixel(v, prim, bary, isFrontFace));
        if (materialClip)
            surfaceData.alpha = MeshletLitAlphaClip(surfaceData.alpha, mat.alphaCutoff, (mat.flags & MAT_ALPHA_TO_COVERAGE) != 0);
    }
    surfaceData.albedo *= half3(InstanceTint(v.instance));  // 인스턴스 틴트 (없으면 1)

    // 등록되지 않은 양면 Shader Graph 머티리얼은 뒷면 노멀을 뒤집는다 (URP Lit / Meshlet Lit 은 뒤집지 않음).
    // 커스텀 셰이더는 뒤집지 않는다 — 뒷면 처리는 <이름>_NormalTS 가 한다 (Shader Graph 는 늘 탄젠트 프레임을 거친다: _NORMALMAP)
    uint mf = mat.flags;
    bool unityFront = (mf & MAT_FLIP_FACING) != 0 ? !isFrontFace : isFrontFace;
    bool flipBackface = shaderId == 0u && (mf & MAT_DOUBLE_SIDED) != 0 && (mf & MAT_URP_LIT_SHADER) == 0 && !unityFront;
    bool tangentFrame = shaderId != 0u || (mf & (MAT_NORMAL_MAP | MAT_DETAIL)) != 0;
    MeshletLitPixel px;
    px.positionCS = v.pos;
    px.positionWS = v.worldPos;
    px.normalWS = v.normal;
    px.tangentWS = v.tangent;
    inputData = MeshletLitInputData(px, surfaceData.normalTS, tangentFrame, flipBackface, MeshletShadowCoord(v.worldPos, v.normal));
}

// LitForwardPass.hlsl LitPassFragment + InitializeInputData + InitializeBakedGIData (URP 17.6, 라이트맵 / 디버그 제외.
// LOD 크로스페이드는 URP LODFadeCrossFade 대신 meshlet 컷 디더 — LodFadeClip, 2026-12-01)
// Unlit 머티리얼 (MAT_UNLIT, 2026-12-02) 은 같은 PS 의 앞쪽 분기 = UnlitForwardPass.hlsl UnlitPassFragment (공유 MeshletUnlitSurface / MeshletUnlitShade).
float4 MeshletUrpLitShade(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace, bool alphaTest)
{
    s_MeshletPixel = v.pos.xy;
    // 알파 테스트 PSO: LOD 크로스페이드 (URP LitPassFragment 의 LODFadeCrossFade 자리 — 여기서는 표면 계산 전에 버려 비용을 아낀다),
    // 머티리얼 알파 클립은 MAT_ALPHA_CLIP 일 때만 (크로스페이드만 켠 불투명 머티리얼도 이 PSO)
    if (alphaTest)
        LodFadeClip(PrimLodFade(prim), v.pos.xy);
    const bool materialClip = alphaTest && MaterialAlphaClip();
    MeshletLitMaterial mat = MeshletLitMaterialFromDrawData();
    float2 uv = v.uv * mat.baseMapST.xy + mat.baseMapST.zw;   // TRANSFORM_TEX(_BaseMap)

    // ---- Unlit (2026-12-02): 베이스 색 × 인스턴스 틴트 → 데칼 (베이스 색) → SSAO → 포그. Unity 셰이더 "HuskyWork/Meshlet Unlit" 과 같은 소스.
    // 그 전에는 URP 조명 없는 예전 PS 에서 베이스 색 + 이미션만 (포그 / SSAO / 데칼 / 알파 투 커버리지 없음) ----
    if ((mat.flags & MAT_UNLIT) != 0u)
    {
        half4 unlit = MeshletUnlitSurface(mat, uv, materialClip);
        half3 unlitColor = unlit.rgb * half3(InstanceTint(v.instance));
        // 이미션: URP Unlit 에는 없다. 이름에 "Unlit" 이 든 다른 셰이더가 _EMISSION 을 쓰면 예전 PS 처럼 더한다 (Meshlet Unlit 은 끔)
        if ((mat.flags & MAT_EMISSION) != 0u)
            unlitColor += (mat.flags & MAT_EMISSION_MAP) != 0u ? MeshletLitSample(TEX_EMISSION, uv).rgb * mat.emissionColor : mat.emissionColor;
        float3 uc = MeshletUnlitShade(unlitColor, v.pos, v.worldPos, mat.flags, MeshletDecalMrt());
        return float4(MeshletDebugOverlay(uc, v.meshlet, bary), MeshletLitOutputAlpha(mat.flags, unlit.a, materialClip));
    }

    SurfaceData surfaceData;
    InputData inputData;
    MeshletUrpLitSurface(v, prim, bary, isFrontFace, mat, uv, materialClip, surfaceData, inputData);
    // DBuffer 데칼 (2026-12-02): URP LitPassFragment / Shader Graph PBRForwardPass 처럼 표준 Lit · 커스텀 셰이더 모두 (bakedGI 앞)
    // 머티리얼 옵션 (하이라이트 / 반사 끄기, 클리어코트, 투명 — 2026-12-02) 은 mf 로 런타임 분기 (MeshletLitFragmentPBR)
    uint mf = mat.flags;
    MESHLET_LIGHT4 litColor = MeshletLitLighting(inputData, surfaceData, mf, MeshletDecalMrt());
    float3 c = MeshletDebugOverlay(litColor.rgb, v.meshlet, bary);
    // URP OutputAlpha: 투명 = 알파, 불투명 = 알파 투 커버리지가 가능하면 선명화한 알파 (커버리지 마스크가 된다), 아니면 1
    return float4(c, MeshletLitOutputAlpha(mf, litColor.a, materialClip));
}

// HMS_LEAN 변형 (불투명 2026-12-03, 크로스페이드가 꺼진 알파 클립 2026-12-26) 은 삼각형 속성 입력 없음 (MESHLET_PRIM_INPUT — 커스텀 셰이더 / 정점 색 /
// 하이라이트 없는 드로우만). HMS_NO_TANGENT 변형 (2026-12-26) 은 탄젠트 입력도 없다 (노멀맵 / 디테일 / 패럴랙스 없는 머티리얼만)
float4 PSMeshletUrpLit(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    MESHLET_PRIM_DEFAULT
    return MeshletUrpLitShade(UnpackVaryings(a, prim), prim, bary, isFrontFace, false);
}

float4 PSMeshletUrpLitAlphaTest(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    MESHLET_PRIM_DEFAULT
    return MeshletUrpLitShade(UnpackVaryings(a, prim), prim, bary, isFrontFace, true);
}

// ---------------------------------------------------------------------------
// G 버퍼 (2026-12-23, passKind = GBuffer): URP Deferred / Deferred+ 의 LitGBufferPass.hlsl LitGBufferPassFragment 와 같은 값.
// 표면 / 노멀 / 데칼은 위 색 PS 와 같은 함수, 직접광 / 포그 / SSAO 는 없다 (URP 의 Deferred 조명과 포그 패스가 계산한다).
// 타깃 번호의 뜻은 고정 (C# MeshletGBufferTarget). URP 는 켜진 기능에 따라 5, 6 번을 당겨 쓰지만 플러그인이 RTV 를 직접 묶으므로
// 카메라 구성에 없는 타깃은 비워 두면 된다 → 렌더링 레이어 / 섀도 마스크 유무로 PS 를 늘리지 않는다.
// Unlit / 클리어코트 / 투명 머티리얼과 디버그 오버레이 (와이어프레임, meshlet 강조) 는 G 버퍼에 넣을 수 없다 → Forward PS 로 그려야 한다.
// ---------------------------------------------------------------------------
struct MeshletGBufferOut
{
    float4 albedo          : SV_Target0;   // 알베도, 머티리얼 플래그 (sRGB)
    float4 specular        : SV_Target1;   // 스페큘러 색 또는 반사율, 머티리얼 AO
    float4 normal          : SV_Target2;   // 월드 노멀, 스무스니스
    float4 lighting        : SV_Target3;   // 이미션 + 간접광 (카메라 색)
    float  depth           : SV_Target4;   // SV_Position.z (Deferred 조명이 위치를 되살리는 데 쓴다)
    uint   renderingLayers : SV_Target5;   // C# 이 _RenderingLayerMaxInt 로 자른 값
    float4 shadowMask      : SV_Target6;   // 라이트맵이 없으므로 항상 1 (색 PS 의 inputData.shadowMask 와 같음)
};

MeshletGBufferOut MeshletUrpGBufferShade(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace, bool alphaTest)
{
    s_MeshletPixel = v.pos.xy;
    if (alphaTest)
        LodFadeClip(PrimLodFade(prim), v.pos.xy);   // 색 / 깊이 패스와 같은 디더
    const bool materialClip = alphaTest && MaterialAlphaClip();
    MeshletLitMaterial mat = MeshletLitMaterialFromDrawData();
    float2 uv = v.uv * mat.baseMapST.xy + mat.baseMapST.zw;
    SurfaceData surfaceData;
    InputData inputData;
    MeshletUrpLitSurface(v, prim, bary, isFrontFace, mat, uv, materialClip, surfaceData, inputData);
    MeshletLitGBuffer g = MeshletLitGBufferPack(inputData, surfaceData, mat.flags, MeshletDecalMrt(),
                                                (D.urpFlags & URP_FLAG_GBUFFER_SHADOWS_OFF) == 0u, (D.urpFlags & URP_FLAG_GBUFFER_NORMALS_OCT) != 0u);
    MeshletGBufferOut o;
    o.albedo = g.albedoFlags;
    o.specular = g.specularOcclusion;
    o.normal = g.normalSmoothness;
    o.lighting = float4(g.lighting, 1.0);
    o.depth = v.pos.z;
    o.renderingLayers = D.renderingLayers;
    // 값은 늘 1. C (b0) 를 읽는 이유: 번호 없는 변형은 C 를 하나도 쓰지 않아 DXC 가 $Globals 를 b0 에 놓고, 루트 시그니처 (b2) 와 어긋난다
    o.shadowMask = C.flags != 0xFFFFFFFFu ? 1.0 : 0.0;
    return o;
}

MeshletGBufferOut PSMeshletUrpGBuffer(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace)
{
    MESHLET_PRIM_DEFAULT
    return MeshletUrpGBufferShade(UnpackVaryings(a, prim), prim, bary, isFrontFace, false);
}

MeshletGBufferOut PSMeshletUrpGBufferAlphaTest(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace)
{
    MESHLET_PRIM_DEFAULT
    return MeshletUrpGBufferShade(UnpackVaryings(a, prim), prim, bary, isFrontFace, true);
}
