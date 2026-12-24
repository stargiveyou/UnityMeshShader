#ifndef HUSKYLIBS_MESHLET_UNLIT_INPUT_INCLUDED
#define HUSKYLIBS_MESHLET_UNLIT_INPUT_INCLUDED

// "HuskyWork/Meshlet Unlit" 머티리얼 입력 (모든 패스 공통, SRP Batcher 호환 UnityPerMaterial) — 2026-12-02.
// 프로퍼티 = URP Unlit 과 같은 이름 (불투명만) → URP Unlit 머티리얼에서 셰이더만 바꿔도 값이 유지되고, MeshletRenderer 가 같은 값을 읽는다
// (C# MeshletMaterialReader: 셰이더 이름에 "Unlit" → MAT_UNLIT).
//
//  프로퍼티 / 키워드                      → MeshletDrawData / materialFlags (../MeshletLit/MeshletLitDefines.hlsl)
//  _BaseMap (+_ST), _BaseColor            → baseMapST, baseColor, MAT_BASE_MAP (비면 white — URP Unlit 기본 텍스처와 같은 값)
//  _Cutoff, _ALPHATEST_ON (_AlphaClip)    → alphaCutoff, MAT_ALPHA_CLIP
//  _AlphaToMask                           → MAT_ALPHA_TO_COVERAGE (MSAA 일 때)
//  _Cull                                  → MAT_DOUBLE_SIDED / 래스터 컬링
//  _Surface 1 → _SURFACE_TYPE_TRANSPARENT, _ALPHAMODULATE_ON (Multiply), _SrcBlend.. / _ZWrite (2026-12-02)
//                                         → MAT_TRANSPARENT / MAT_ALPHA_MODULATE, 블렌드 (네이티브 blendState)
//  (셰이더 자체)                          → MAT_UNLIT | MAT_URP_LIT_SHADER (양면 뒷면 노멀을 뒤집지 않음 — URP UnlitDepthNormalsPass 와 같음)

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/SurfaceInput.hlsl"   // _BaseMap, Alpha() — 그림자 / 깊이 / 노멀 / 모션 벡터 패스가 URP 코드 그대로 쓴다
#include "../MeshletLit/MeshletLitDefines.hlsl"

CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    half4  _BaseColor;
    half   _Cutoff;
    half   _AlphaToMask;
CBUFFER_END

// URP 17.7 (Unity 6.7 / 7) 의 그림자 / 깊이 / 노멀 패스는 _ALPHATEST_ON 에서 베이스 맵을 머티리얼 입력 파일의 이 함수로 읽는다 (URP LitInput.hlsl 과 같은 이름 / 내용).
// SurfaceInput.hlsl 에는 없다. 이전 URP 는 부르지 않는다
half4 SampleBaseMap(float2 uv) { return half4(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv)); }

// MeshletLitShared.hlsl 이 요구하는 텍스처 샘플 (Unlit 은 베이스 맵만 읽는다)
half4 MeshletLitSample(uint slot, float2 uv)
{
    return half4(SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv));
}

// 머티리얼 키워드 / 값 → 공유 머티리얼 (네이티브 DrawData 와 같은 비트 / 값)
MeshletLitMaterial MeshletUnlitGetMaterial()
{
    MeshletLitMaterial m = (MeshletLitMaterial)0;
    m.flags = MAT_BASE_MAP | MAT_UNLIT | MAT_URP_LIT_SHADER;
#if defined(_SURFACE_TYPE_TRANSPARENT)
    m.flags |= MAT_TRANSPARENT;
#endif
#if defined(_ALPHAMODULATE_ON)
    m.flags |= MAT_ALPHA_MODULATE;
#endif
#if defined(_ALPHATEST_ON)
    m.flags |= MAT_ALPHA_CLIP;
    // 알파 투 커버리지: URP 가 MSAA 불투명 패스에서 _AlphaToMaskAvailable 을 켜고, 렌더 상태 AlphaToMask[_AlphaToMask]
    if (_AlphaToMaskAvailable != 0.0 && _AlphaToMask > 0.5)
        m.flags |= MAT_ALPHA_TO_COVERAGE;
#endif
    m.baseColor = _BaseColor;
    m.baseMapST = _BaseMap_ST;
    m.alphaCutoff = _Cutoff;
    return m;
}

#endif // HUSKYLIBS_MESHLET_UNLIT_INPUT_INCLUDED
