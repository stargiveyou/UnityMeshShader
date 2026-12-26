#ifndef HUSKYLIBS_MESHLET_LIT_FORWARD_PASS_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_FORWARD_PASS_INCLUDED

// "HuskyWork/Meshlet Lit" UniversalForward 패스 — 네이티브 PS (Source~/Shaders/MeshletUrpLit.hlsl MeshletUrpLitShade) 와 같은 순서:
//   표면 (MeshletLitSurface) → 픽셀 노멀 / InputData (MeshletLitInputData) → 데칼 + SH + UniversalFragmentPBR + 포그 (MeshletLitLighting) → 알파 출력
// 정점 단계는 URP Lit 과 같다 (네이티브 MS 와 같은 월드 위치 / 노멀 / 탄젠트, 바이탄젠트 부호 = tangent.w × 음수 스케일).
// 네이티브 전용인 것 (LOD 크로스페이드 디더, 인스턴스 틴트, 레이트레이싱 그림자, 디버그 오버레이) 은 여기에 없다.

// Unity 7 URP 의 수신 노멀 바이어스 (새 프로젝트의 기본값, 2026-12-23): 네이티브 PS 처럼 늘 켠다 (캐스터 방식이면 URP 가 값을 0 으로 둔다 → 변형을 늘리지 않음)
#ifndef _SHADOW_RECEIVER_NORMAL_BIAS
#define _SHADOW_RECEIVER_NORMAL_BIAS 1
#endif
#include "MeshletLitInput.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "MeshletLitShared.hlsl"   // + DBuffer 데칼 텍스처 수 MESHLET_LIT_DBUFFER_MRT (URP 전역 키워드 → 컴파일 상수)

struct MeshletLitAttributes
{
    float4 positionOS : POSITION;
    float3 normalOS   : NORMAL;
    float4 tangentOS  : TANGENT;
    float2 uv         : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct MeshletLitVaryings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    float3 normalWS   : TEXCOORD1;
    float4 tangentWS  : TEXCOORD2;   // w = 바이탄젠트 부호
    float2 uv         : TEXCOORD3;   // UV0 (타일링 전 — 네이티브와 같이 픽셀에서 _BaseMap_ST 적용)
#if defined(_PARALLAXMAP) && !defined(_PARALLAX_OCCLUSION)
    half3 viewDirTS   : TEXCOORD4;   // 탄젠트 공간 뷰 방향 (URP Lit REQUIRES_TANGENT_SPACE_VIEW_DIR_INTERPOLATOR 와 같이 정점에서 — 네이티브는 픽셀에서)
#endif
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

MeshletLitVaryings MeshletLitForwardVertex(MeshletLitAttributes input)
{
    MeshletLitVaryings output = (MeshletLitVaryings)0;
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    VertexPositionInputs vertexInput = GetVertexPositionInputs(input.positionOS.xyz);
    VertexNormalInputs normalInput = GetVertexNormalInputs(input.normalOS, input.tangentOS);
    output.positionCS = vertexInput.positionCS;
    output.positionWS = vertexInput.positionWS;
    output.normalWS = normalInput.normalWS;
    output.tangentWS = float4(normalInput.tangentWS, input.tangentOS.w * GetOddNegativeScale());
    output.uv = input.uv;
#if defined(_PARALLAXMAP) && !defined(_PARALLAX_OCCLUSION)
    // LitForwardPass.hlsl LitPassVertex 와 같음 (정규화한 정점 뷰 방향 → 탄젠트 공간)
    half3 viewDirWS = GetWorldSpaceNormalizeViewDir(vertexInput.positionWS);
    output.viewDirTS = GetViewDirectionTangentSpace(half4(output.tangentWS), half3(output.normalWS), viewDirWS);
#endif
    return output;
}

// 패럴랙스 (LitPassFragment / DepthNormalsFragment 의 ApplyPerPixelDisplacement): 표면 계산 전에 uv 를 옮긴다
float2 MeshletLitForwardParallaxUV(MeshletLitMaterial mat, MeshletLitVaryings input, float2 uv)
{
#if defined(_PARALLAXMAP) && defined(_PARALLAX_OCCLUSION)
    // Parallax Occlusion Mapping (2026-12-26): 뷰 방향은 픽셀에서 (네이티브와 같음 — 정점에서 보간하면 큰 삼각형에서 깊이가 휜다)
    float2 uvDdx = ddx(uv), uvDdy = ddy(uv);
    MeshletSetUvGradient(uvDdx, uvDdy);
    float3 viewDirTS = MeshletParallaxViewDirTS(input.normalWS, input.tangentWS, GetWorldSpaceNormalizeViewDir(input.positionWS));
    return MeshletParallaxOcclusionUV(uv, uvDdx, uvDdy, viewDirTS, mat.parallax, mat.parallaxSteps, _GlobalMipBias.x);
#elif defined(_PARALLAXMAP)
    return MeshletLitParallaxUV(mat, input.viewDirTS, uv);
#else
    return uv;
#endif
}

half4 MeshletLitForwardFragment(MeshletLitVaryings input) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

    MeshletLitMaterial mat = MeshletLitGetMaterial();
    float2 uv = input.uv * mat.baseMapST.xy + mat.baseMapST.zw;   // TRANSFORM_TEX(_BaseMap)
    uv = MeshletLitForwardParallaxUV(mat, input, uv);
    const bool materialClip = (mat.flags & MAT_ALPHA_CLIP) != 0;
    SurfaceData surfaceData = MeshletLitSurface(mat, uv, materialClip);

    MeshletLitPixel px;
    px.positionCS = input.positionCS;
    px.positionWS = input.positionWS;
    px.normalWS = input.normalWS;
    px.tangentWS = input.tangentWS;
    bool tangentFrame = (mat.flags & (MAT_NORMAL_MAP | MAT_DETAIL)) != 0;
#if defined(MAIN_LIGHT_CALCULATE_SHADOWS) && defined(SOFT_SHADOW_QUALITY_PCSS)
    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS, (mat.flags & MAT_TRANSPARENT) != 0, input.normalWS);   // Unity 7 URP
#elif defined(MAIN_LIGHT_CALCULATE_SHADOWS)
    float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);   // _RECEIVE_SHADOWS_OFF / 그림자 없음이면 URP 가 감쇠 1
#else
    float4 shadowCoord = float4(0, 0, 0, 0);
#endif
    InputData inputData = MeshletLitInputData(px, surfaceData.normalTS, tangentFrame, false, shadowCoord);
    MESHLET_LIGHT4 color = MeshletLitLighting(inputData, surfaceData, mat.flags, MESHLET_LIT_DBUFFER_MRT);
    // URP OutputAlpha: 투명 = 알파, 불투명 = 알파 투 커버리지면 선명화한 알파 (커버리지 마스크), 아니면 1 — 네이티브와 같음
    return half4(color.rgb, MeshletLitOutputAlpha(mat.flags, color.a, materialClip));
}

#endif // HUSKYLIBS_MESHLET_LIT_FORWARD_PASS_INCLUDED
