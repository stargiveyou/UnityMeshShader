// 모듈에 함께 배포할 커스텀 셰이더의 템플릿 — 복사해서 "MyShader" 를 셰이더 이름으로 바꾼다 (이 파일 자체는 어디에도 include 되지 않는다).
// 등록 순서는 ../MeshletShaders.hlsl 머리말. 프로젝트의 셰이더는 에디터 메뉴 Tools > HuskyWork > Meshlet > Create Meshlet Shader 로 만든다.
//
// 텍스처 슬롯 / 파라미터의 의미는 셰이더마다 자유롭게 정하고 여기 머리말에 적어 둔다 (C# 의 read 함수와 같아야 한다).
//   텍스처 : MESHLET_TEX0(uv) .. MESHLET_TEX11(uv)  ← C# info.SetTexture(슬롯, 텍스처)  (Wrap / Clamp 는 텍스처 설정을 따른다, 2026-12-02 8 → 12 칸)
//   파라미터: MESHLET_PARAM(0) .. MESHLET_PARAM(7)   ← C# info.SetParam(인덱스, Vector4)  (float4 8개)
//   표준 값 : D.baseColor, D.baseMapST, D.alphaCutoff, D.bumpScale, D.metallic, D.smoothness, D.occlusionStrength, D.emissionColor
//             ← C# 공통 리더가 표준 이름 (_BaseColor, _BaseMap_ST, _Cutoff ...) 으로 읽은 값. read 함수에서 덮어쓸 수 있다.
//   픽셀    : MeshletPixel { uv, positionWS, positionCS, normalWS, tangentWS, frontFace, ... }
//   정점 색 : MeshletVertexColor(i)   (C# 정의에 usesVertexColor = true, 에셋에 정점 색이 있어야 한다 — 없으면 흰색)

#if defined(MESHLET_SHADER_COMMON)
// ---- 모든 패스 공통. URP ShaderLibrary 는 쓸 수 없다 (MeshletRender.hlsl 의 함수만) ----

// 알파 클립 전 알파. 알파 클립을 쓰지 않는 셰이더는 1 을 돌려준다.
float MyShader_Alpha(float2 uv)
{
    return MESHLET_TEX0(uv * D.baseMapST.xy + D.baseMapST.zw).a * D.baseColor.a;
}

// 탄젠트 공간 노멀. 노멀맵이 없으면 float3(0, 0, 1). 양면 머티리얼의 뒷면 처리도 여기서 한다 (i.frontFace).
float3 MyShader_NormalTS(MeshletPixel i)
{
    return MeshletUnpackNormalRGorAG(MESHLET_TEX1(i.uv * D.baseMapST.xy + D.baseMapST.zw), D.bumpScale);
}

#elif defined(MESHLET_SHADER_SURFACE)
// ---- 색 패스 (MeshletUrpLit.hlsl). URP ShaderLibrary (Lighting.hlsl) 의 함수 / 타입을 쓸 수 있다 ----

// URP SurfaceData. 이 뒤의 조명 (UniversalFragmentPBR), 그림자, 포그, 알파 클립은 공통 코드가 한다.
// 표준 Lit 표면에서 일부만 바꾸려면 MeshletStandardSurface(i) 로 시작한다.
SurfaceData MyShader_Surface(MeshletPixel i)
{
    SurfaceData s = MeshletStandardSurface(i);
    s.alpha = half(MyShader_Alpha(i.uv));
    s.normalTS = half3(MyShader_NormalTS(i));
    // 예: s.albedo *= half3(MESHLET_PARAM(0).rgb);
    return s;
}

#endif
