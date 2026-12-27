#ifndef HUSKYLIBS_MESHLET_LIT_INPUT_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_INPUT_INCLUDED

// "HuskyWork/Meshlet Lit" 머티리얼 입력 (모든 패스 공통, SRP Batcher 호환 UnityPerMaterial).
// 프로퍼티 = UnityMeshShader 가 표준 Lit 으로 읽는 것만 (C# MeshletMaterialReader 의 URP Lit 경로 / MeshletDrawData 필드와 1:1),
// 이름은 URP Lit 과 같다 → URP Lit 머티리얼에서 셰이더만 바꿔도 값이 유지되고, MeshletRenderer 가 같은 값을 읽는다.
//
//  프로퍼티 / 키워드                                   → MeshletDrawData / materialFlags (MeshletLitDefines.hlsl)
//  _BaseMap (+_ST), _BaseColor                         → baseMapST, baseColor, MAT_BASE_MAP (항상, 비면 white)
//  _Cutoff, _ALPHATEST_ON (_AlphaClip)                 → alphaCutoff, MAT_ALPHA_CLIP
//  _AlphaToMask                                        → MAT_ALPHA_TO_COVERAGE (MSAA 일 때)
//  _SPECULAR_SETUP (_WorkflowMode 0), _SpecColor       → MAT_SPECULAR_SETUP (네이티브는 PS 변형), specColor
//  _Metallic, _Smoothness                              → metallic, smoothness
//  _METALLICSPECGLOSSMAP: _MetallicGlossMap / _SpecGlossMap → MAT_METALLIC_MAP (TEX_METALLIC)
//  _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A                → MAT_SMOOTHNESS_ALBEDO
//  _NORMALMAP: _BumpMap, _BumpScale                    → MAT_NORMAL_MAP, bumpScale
//  _PARALLAXMAP: _ParallaxMap, _Parallax               → MAT_PARALLAX (TEX_PARALLAX), parallax (2026-12-02)
//  _PARALLAX_OCCLUSION (_ParallaxOcclusion), _ParallaxSteps → parallaxSteps (네이티브 shaderParams[6].x, 0 = 끔 — 2026-12-26, URP Lit 에는 없는 프로퍼티)
//  _OCCLUSIONMAP: _OcclusionMap, _OcclusionStrength    → MAT_OCCLUSION_MAP, occlusionStrength
//  _EMISSION: _EmissionMap, _EmissionColor             → MAT_EMISSION | MAT_EMISSION_MAP, emissionColor
//  _DETAIL_MULX2 / _DETAIL_SCALED: _DetailMask, _DetailAlbedoMap (+_ST, Scale), _DetailNormalMap (+Scale)
//                                                      → MAT_DETAIL (| MAT_DETAIL_SCALED), detail* 필드
//  _Cull                                               → MAT_DOUBLE_SIDED / 래스터 컬링
//  _ReceiveShadows (_RECEIVE_SHADOWS_OFF)              → 그림자 받기 (드로우 플래그)
//  (2026-12-02) _SpecularHighlights 0 → _SPECULARHIGHLIGHTS_OFF  → MAT_SPECULAR_HIGHLIGHTS_OFF
//  _EnvironmentReflections 0 → _ENVIRONMENTREFLECTIONS_OFF       → MAT_ENV_REFLECTIONS_OFF
//  _ScreenSpaceReflections 0 → _SCREENSPACEREFLECTIONS_OFF (2026-12-25) → 드로우 플래그 (k_UrpFlagReflectionOff)
//  _ClearCoat → _CLEARCOAT / _CLEARCOATMAP: _ClearCoatMask, _ClearCoatSmoothness, _ClearCoatMap → MAT_CLEARCOAT(_MAP), clearCoat* (네이티브 shaderParams[7].xy), TEX_CLEARCOAT
//  _Surface 1 → _SURFACE_TYPE_TRANSPARENT, _ALPHAPREMULTIPLY_ON / _ALPHAMODULATE_ON, _SrcBlend.. / _ZWrite
//                                                      → MAT_TRANSPARENT / MAT_ALPHA_PREMULTIPLY / MAT_ALPHA_MODULATE, 블렌드 (네이티브 blendState)

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/SurfaceInput.hlsl"   // _BaseMap / _BumpMap / _EmissionMap, Alpha() — 그림자 / 깊이 / 모션 벡터 패스가 URP 코드 그대로 쓴다
#include "MeshletLitDefines.hlsl"

CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    float4 _DetailAlbedoMap_ST;
    half4  _BaseColor;
    half4  _SpecColor;
    half4  _EmissionColor;
    half   _Cutoff;
    half   _Smoothness;
    half   _Metallic;
    half   _BumpScale;
    half   _OcclusionStrength;
    half   _DetailAlbedoMapScale;
    half   _DetailNormalMapScale;
    half   _AlphaToMask;
    half   _Parallax;
    half   _ParallaxSteps;
    half   _ClearCoatMask;
    half   _ClearCoatSmoothness;
CBUFFER_END

TEXTURE2D(_MetallicGlossMap);   SAMPLER(sampler_MetallicGlossMap);
TEXTURE2D(_SpecGlossMap);       SAMPLER(sampler_SpecGlossMap);   // 스페큘러 워크플로: 메탈릭 슬롯 (URP LitInput SAMPLE_METALLICSPECULAR)
TEXTURE2D(_OcclusionMap);       SAMPLER(sampler_OcclusionMap);
TEXTURE2D(_DetailMask);         SAMPLER(sampler_DetailMask);
TEXTURE2D(_DetailAlbedoMap);    SAMPLER(sampler_DetailAlbedoMap);
TEXTURE2D(_DetailNormalMap);    SAMPLER(sampler_DetailNormalMap);
TEXTURE2D(_ParallaxMap);        SAMPLER(sampler_ParallaxMap);
TEXTURE2D(_ClearCoatMap);       SAMPLER(sampler_ClearCoatMap);

// URP 17.7 (Unity 6.7 / 7) 의 그림자 / 깊이 / 노멀 패스는 _ALPHATEST_ON 에서 베이스 맵을 머티리얼 입력 파일의 이 함수로 읽는다 (URP LitInput.hlsl 과 같은 이름 / 내용).
// SurfaceInput.hlsl 에는 없다. 이전 URP 는 부르지 않는다
half4 SampleBaseMap(float2 uv) { return half4(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv)); }

#if defined(_PARALLAX_OCCLUSION) && !defined(_PARALLAXMAP)
#undef _PARALLAX_OCCLUSION   // 높이 맵 없이 키워드만 켜진 머티리얼 (머티리얼 에디터는 같이 켠다)
#endif
#if defined(_PARALLAX_OCCLUSION)
// Parallax Occlusion Mapping (2026-12-26): 네이티브와 같은 파일. 표면 텍스처는 옮기기 전 UV 의 그래디언트로 읽는다 (URP 매크로가 전역 밉 바이어스를 곱한다)
#include "MeshletLitParallax.hlsl"
float MeshletParallaxHeight(float2 uv, float lod) { return SAMPLE_TEXTURE2D_LOD(_ParallaxMap, sampler_ParallaxMap, uv, lod).g; }
float2 MeshletParallaxMapSize()
{
    uint w, h;
    _ParallaxMap.GetDimensions(w, h);
    return float2(w, h);
}
#define MESHLET_LIT_TEXTURE(tex, uv)        SAMPLE_TEXTURE2D_GRAD(tex, sampler##tex, uv, s_MeshletUvDdx, s_MeshletUvDdy)
#define MESHLET_LIT_DETAIL_TEXTURE(tex, uv) SAMPLE_TEXTURE2D_GRAD(tex, sampler##tex, uv, s_MeshletUvDdx * _DetailAlbedoMap_ST.xy, s_MeshletUvDdy * _DetailAlbedoMap_ST.xy)
#else
#define MESHLET_LIT_TEXTURE(tex, uv)        SAMPLE_TEXTURE2D(tex, sampler##tex, uv)
#define MESHLET_LIT_DETAIL_TEXTURE(tex, uv) SAMPLE_TEXTURE2D(tex, sampler##tex, uv)
#endif

// MeshletLitShared.hlsl 이 요구하는 텍스처 샘플 (슬롯 → 이 머티리얼의 텍스처, 텍스처마다의 샘플러)
half4 MeshletLitSample(uint slot, float2 uv)
{
    switch (slot)
    {
    case TEX_BASE:          return half4(MESHLET_LIT_TEXTURE(_BaseMap, uv));
    case TEX_NORMAL:        return half4(MESHLET_LIT_TEXTURE(_BumpMap, uv));
#if defined(_SPECULAR_SETUP)
    case TEX_METALLIC:      return half4(MESHLET_LIT_TEXTURE(_SpecGlossMap, uv));
#else
    case TEX_METALLIC:      return half4(MESHLET_LIT_TEXTURE(_MetallicGlossMap, uv));
#endif
    case TEX_OCCLUSION:     return half4(MESHLET_LIT_TEXTURE(_OcclusionMap, uv));
    case TEX_EMISSION:      return half4(MESHLET_LIT_TEXTURE(_EmissionMap, uv));
    case TEX_DETAIL_MASK:   return half4(MESHLET_LIT_TEXTURE(_DetailMask, uv));
    case TEX_DETAIL_ALBEDO: return half4(MESHLET_LIT_DETAIL_TEXTURE(_DetailAlbedoMap, uv));
    case TEX_PARALLAX:      return half4(MESHLET_LIT_TEXTURE(_ParallaxMap, uv));
    case TEX_CLEARCOAT:     return half4(MESHLET_LIT_TEXTURE(_ClearCoatMap, uv));
    default:               return half4(MESHLET_LIT_DETAIL_TEXTURE(_DetailNormalMap, uv));
    }
}

// 머티리얼 키워드 → MeshletDrawData.materialFlags 와 같은 비트 (C# MeshletMaterialReader.ReadUrpLit 과 같은 규칙).
// 키워드는 컴파일 상수라 공유 코드의 플래그 분기가 컴파일 때 사라진다 (URP Lit 의 #ifdef 와 같은 비용).
uint MeshletLitKeywordFlags()
{
    uint flags = MAT_BASE_MAP | MAT_URP_LIT_SHADER;
#if defined(_NORMALMAP)
    flags |= MAT_NORMAL_MAP;
#endif
#if defined(_METALLICSPECGLOSSMAP)
    flags |= MAT_METALLIC_MAP;
#endif
#if defined(_OCCLUSIONMAP)
    flags |= MAT_OCCLUSION_MAP;
#endif
#if defined(_EMISSION)
    flags |= MAT_EMISSION | MAT_EMISSION_MAP;
#endif
#if defined(_ALPHATEST_ON)
    flags |= MAT_ALPHA_CLIP;
#endif
#if defined(_SPECULAR_SETUP)
    flags |= MAT_SPECULAR_SETUP;
#endif
#if defined(_DETAIL_MULX2) || defined(_DETAIL_SCALED)
    flags |= MAT_DETAIL;
#endif
#if defined(_DETAIL_SCALED)
    flags |= MAT_DETAIL_SCALED;
#endif
#if defined(_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A)
    flags |= MAT_SMOOTHNESS_ALBEDO;
#endif
#if defined(_PARALLAXMAP)
    flags |= MAT_PARALLAX;
#endif
#if defined(_SPECULARHIGHLIGHTS_OFF)
    flags |= MAT_SPECULAR_HIGHLIGHTS_OFF;
#endif
#if defined(_ENVIRONMENTREFLECTIONS_OFF)
    flags |= MAT_ENV_REFLECTIONS_OFF;
#endif
#if defined(_CLEARCOAT)
    flags |= MAT_CLEARCOAT;
#endif
#if defined(_CLEARCOATMAP)
    flags |= MAT_CLEARCOAT_MAP;
#endif
#if defined(_SURFACE_TYPE_TRANSPARENT)
    flags |= MAT_TRANSPARENT;
#endif
#if defined(_ALPHAPREMULTIPLY_ON)
    flags |= MAT_ALPHA_PREMULTIPLY;
#endif
#if defined(_ALPHAMODULATE_ON)
    flags |= MAT_ALPHA_MODULATE;
#endif
    return flags;
}

MeshletLitMaterial MeshletLitGetMaterial()
{
    MeshletLitMaterial m;
    m.flags = MeshletLitKeywordFlags();
#if defined(_ALPHATEST_ON)
    // 알파 투 커버리지: URP 가 MSAA 불투명 패스에서 _AlphaToMaskAvailable 을 켜고, 머티리얼 렌더 상태 AlphaToMask[_AlphaToMask]
    // (네이티브는 플러그인이 MSAA 타깃 + _AlphaToMask 일 때 같은 비트를 세운다)
    if (_AlphaToMaskAvailable != 0.0 && _AlphaToMask > 0.5)
        m.flags |= MAT_ALPHA_TO_COVERAGE;
#endif
    m.baseColor = _BaseColor;
    m.baseMapST = _BaseMap_ST;
    m.alphaCutoff = _Cutoff;
    m.smoothness = _Smoothness;
    m.metallic = _Metallic;
    m.specColor = _SpecColor;
    m.bumpScale = _BumpScale;
    m.occlusionStrength = _OcclusionStrength;
    m.emissionColor = _EmissionColor.rgb;
    m.detailAlbedoMapST = _DetailAlbedoMap_ST;
    m.detailAlbedoMapScale = _DetailAlbedoMapScale;
    m.detailNormalMapScale = _DetailNormalMapScale;
    m.parallax = _Parallax;
#if defined(_PARALLAX_OCCLUSION)
    m.parallaxSteps = _ParallaxSteps;
#else
    m.parallaxSteps = 0.0;
#endif
    m.clearCoatMask = _ClearCoatMask;
    m.clearCoatSmoothness = _ClearCoatSmoothness;
    return m;
}

#endif // HUSKYLIBS_MESHLET_LIT_INPUT_INCLUDED
