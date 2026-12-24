#ifndef HUSKYLIBS_MESHLET_LIT_GBUFFER_PASS_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_GBUFFER_PASS_INCLUDED

// "HuskyWork/Meshlet Lit" UniversalGBuffer 패스 (2026-12-24, URP Deferred / Deferred+) — 네이티브 G 버퍼 PS (MeshletUrpLit.hlsl
// MeshletUrpGBufferShade) 와 같은 순서: 표면 (MeshletLitSurface) → 픽셀 노멀 / InputData → 데칼 + 간접광 + 타깃 값 (MeshletLitGBufferPack).
// 타깃 번호는 URP GBufferFragOutput 을 그대로 쓴다: 깊이 / 렌더링 레이어 / 섀도 마스크는 켜진 키워드에 따라 있고 번호도 바뀐다.

#include "MeshletLitForwardPass.hlsl"   // 정점 단계 / 입력 구조체 / 공유 코드
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferOutput.hlsl"

GBufferFragOutput MeshletLitGBufferFragment(MeshletLitVaryings input)
{
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

    MeshletLitMaterial mat = MeshletLitGetMaterial();
    mat.flags &= ~MAT_ALPHA_TO_COVERAGE;   // Deferred 에는 MSAA 가 없다 → 일반 clip
    float2 uv = input.uv * mat.baseMapST.xy + mat.baseMapST.zw;
    uv = MeshletLitForwardParallaxUV(mat, input, uv);
    SurfaceData surfaceData = MeshletLitSurface(mat, uv, (mat.flags & MAT_ALPHA_CLIP) != 0);

    MeshletLitPixel px;
    px.positionCS = input.positionCS;
    px.positionWS = input.positionWS;
    px.normalWS = input.normalWS;
    px.tangentWS = input.tangentWS;
    bool tangentFrame = (mat.flags & (MAT_NORMAL_MAP | MAT_DETAIL)) != 0;
    InputData inputData = MeshletLitInputData(px, surfaceData.normalTS, tangentFrame, false, float4(0, 0, 0, 0));

#if defined(_RECEIVE_SHADOWS_OFF)
    const bool receiveShadows = false;
#else
    const bool receiveShadows = true;
#endif
#if defined(_GBUFFER_NORMALS_OCT)
    const bool octNormals = true;
#else
    const bool octNormals = false;
#endif
    MeshletLitGBuffer g = MeshletLitGBufferPack(inputData, surfaceData, mat.flags, MESHLET_LIT_DBUFFER_MRT, receiveShadows, octNormals);

    GBufferFragOutput output;
    output.gBuffer0 = g.albedoFlags;
    output.gBuffer1 = g.specularOcclusion;
    output.gBuffer2 = g.normalSmoothness;
    output.color = half4(g.lighting, 1.0);
#if defined(GBUFFER_FEATURE_DEPTH)
    output.depth = input.positionCS.z;
#endif
#if defined(GBUFFER_FEATURE_SHADOWMASK)
    output.shadowMask = inputData.shadowMask;   // 라이트맵이 없으므로 1 (ForwardLit / 네이티브와 같음)
#endif
#if defined(GBUFFER_FEATURE_RENDERING_LAYERS)
    output.meshRenderingLayers = EncodeMeshRenderingLayer();
#endif
    return output;
}

#endif // HUSKYLIBS_MESHLET_LIT_GBUFFER_PASS_INCLUDED
