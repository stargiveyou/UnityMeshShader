#ifndef HUSKYLIBS_MESHLET_LIT_DEPTH_NORMALS_PASS_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_DEPTH_NORMALS_PASS_INCLUDED

// "HuskyWork/Meshlet Lit" DepthNormals 패스 (URP SSAO / 노멀 프리패스) — 네이티브 SSAO 프리패스 (MeshletRender.hlsl PSMeshletDepthNormals)
// 와 같은 출력: 색 패스와 같은 픽셀 노멀 (공유 MeshletLitSurface 의 normalTS → MeshletLitNormalWS), 알파 클립은 일반 clip (알파 투 커버리지 없음).
// 렌더링 레이어 (_WRITE_RENDERING_LAYERS, 2026-12-02 데칼 레이어): URP LitDepthNormalsPass 와 같이 SV_Target1 에 EncodeMeshRenderingLayer
// (네이티브: PSMeshletDepthNormalsLayers — 프리패스가 URP 렌더링 레이어 텍스처를 두 번째 타깃으로 쓴다).
// 알파 (_WRITE_SMOOTHNESS, 2026-12-25): URP SSR 이 읽는 스무스니스. 머티리얼이 SSR 을 껐으면 0 = 반사 없음 (URP LitDepthNormalsPass 와 같음).

#include "MeshletLitForwardPass.hlsl"   // 정점 단계 / 입력 구조체 / 공유 코드

void MeshletLitDepthNormalsFragment(MeshletLitVaryings input
    , out half4 outNormalWS : SV_Target0
#ifdef _WRITE_RENDERING_LAYERS
    , out uint outRenderingLayers : SV_Target1
#endif
)
{
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

    MeshletLitMaterial mat = MeshletLitGetMaterial();
    mat.flags &= ~MAT_ALPHA_TO_COVERAGE;
    float2 uv = input.uv * mat.baseMapST.xy + mat.baseMapST.zw;
    uv = MeshletLitForwardParallaxUV(mat, input, uv);   // URP LitDepthNormalsPass 도 노멀 / 알파 전에 옮긴다
    SurfaceData surfaceData = MeshletLitSurface(mat, uv, (mat.flags & MAT_ALPHA_CLIP) != 0);

    MeshletLitPixel px;
    px.positionCS = input.positionCS;
    px.positionWS = input.positionWS;
    px.normalWS = input.normalWS;
    px.tangentWS = input.tangentWS;
    half3x3 tangentToWorld;
    float3 normalWS = MeshletLitNormalWS(px, surfaceData.normalTS, (mat.flags & (MAT_NORMAL_MAP | MAT_DETAIL)) != 0, false, tangentToWorld);

    half smoothness = 0.0;
#if defined(_WRITE_SMOOTHNESS) && !defined(_SCREENSPACEREFLECTIONS_OFF)
    smoothness = surfaceData.smoothness;
#endif

#if defined(_GBUFFER_NORMALS_OCT)
    // URP LitDepthNormalsPass 와 같음 (디퍼드 정확한 G 버퍼 노멀)
    float2 octNormalWS = PackNormalOctQuadEncode(normalWS);
    float2 remappedOctNormalWS = saturate(octNormalWS * 0.5 + 0.5);
    half3 packedNormalWS = PackFloat2To888(remappedOctNormalWS);
    outNormalWS = half4(packedNormalWS, smoothness);
#else
    outNormalWS = half4(normalWS, smoothness);   // MeshletLitNormalWS 가 이미 NormalizeNormalPerPixel
#endif
#ifdef _WRITE_RENDERING_LAYERS
    outRenderingLayers = EncodeMeshRenderingLayer();
#endif
}

#endif // HUSKYLIBS_MESHLET_LIT_DEPTH_NORMALS_PASS_INCLUDED
