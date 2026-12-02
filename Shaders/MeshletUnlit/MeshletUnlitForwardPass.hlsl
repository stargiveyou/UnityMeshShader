#ifndef HUSKYLIBS_MESHLET_UNLIT_FORWARD_PASS_INCLUDED
#define HUSKYLIBS_MESHLET_UNLIT_FORWARD_PASS_INCLUDED

// "HuskyWork/Meshlet Unlit" 색 패스 (2026-12-02) — 네이티브 PS 의 Unlit 분기 (Source~/Shaders/MeshletUrpLit.hlsl MeshletUrpLitShade) 와 같은 순서:
//   표면 (MeshletUnlitSurface: 베이스 색, 알파 클립) → 데칼 (베이스 색) + SSAO + 포그 (MeshletUnlitShade) → 알파 출력
// = URP 17.6 UnlitForwardPass.hlsl UnlitPassFragment (디버그 뷰 / LOD 크로스페이드 / 투명 제외).
// 네이티브 전용인 것 (인스턴스 틴트, LOD 크로스페이드 디더, 디버그 오버레이) 은 여기에 없다.

#include "MeshletUnlitInput.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"   // SSAO / DBuffer / 포그 선언 + 공유 파일의 타입
#include "../MeshletLit/MeshletLitShared.hlsl"

struct MeshletUnlitAttributes
{
    float4 positionOS : POSITION;
    float2 uv         : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct MeshletUnlitVaryings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;   // 픽셀 포그 (네이티브와 같이 월드 위치에서 뷰 Z)
    float2 uv         : TEXCOORD1;   // UV0 (타일링 전 — 네이티브와 같이 픽셀에서 _BaseMap_ST 적용)
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

MeshletUnlitVaryings MeshletUnlitForwardVertex(MeshletUnlitAttributes input)
{
    MeshletUnlitVaryings output = (MeshletUnlitVaryings)0;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
    output.positionCS = vertexInput.positionCS;
    output.positionWS = vertexInput.positionWS;
    output.uv = input.uv;
    return output;
}

half4 MeshletUnlitForwardFragment(MeshletUnlitVaryings input) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

    MeshletLitMaterial mat = MeshletUnlitGetMaterial();
    float2 uv = input.uv * mat.baseMapST.xy + mat.baseMapST.zw;   // TRANSFORM_TEX(_BaseMap)
    const bool materialClip = (mat.flags & MAT_ALPHA_CLIP) != 0;
    half4 surface = MeshletUnlitSurface(mat, uv, materialClip);
    half3 color = MeshletUnlitShade(surface.rgb, input.positionCS, input.positionWS, MESHLET_LIT_DBUFFER_MRT);
    // URP OutputAlpha (불투명): 알파 투 커버리지면 선명화한 알파 (커버리지 마스크), 아니면 1 — 네이티브와 같음
    return half4(color, materialClip && (mat.flags & MAT_ALPHA_TO_COVERAGE) != 0 ? surface.a : half(1.0));
}

#endif // HUSKYLIBS_MESHLET_UNLIT_FORWARD_PASS_INCLUDED
