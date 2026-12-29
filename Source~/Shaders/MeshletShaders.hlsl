// UnityMeshShader — 커스텀 셰이더 목록 (2026-11-27)
//
// Unity 셰이더(Shader Graph 포함)마다 다른 "표면 계산"을 meshlet 에서 재현하기 위한 등록 파일.
// 조명 / 그림자 / 포그 / SSAO / 패스 구성 / PSO 는 표준 Lit 과 공통이고, 셰이더 ID (D.materialFlags 의 bit 26..31) 로 표면 함수만 고른다.
//
// 프로젝트의 셰이더는 여기에 넣지 않는다 (2026-12-29): 에디터 메뉴 Tools > HuskyWork > Meshlet > Create Meshlet Shader 가 프로젝트 폴더
// (기본 Assets/MeshletShaders) 에 파일을 만들고, build.bat 이 그 목록을 MeshletProjectShaders.hlsl 로 넘긴다. ID 는 32..63.
//
// 모듈에 함께 배포할 셰이더 하나를 추가하는 순서
//   1) Custom/<이름>.hlsl 을 만든다 (Custom/_Template.hlsl 복사). 함수 3개:
//        float       <이름>_Alpha(float2 uv)            알파 클립 전 알파 (색 / 그림자 / 모션 벡터 / SSAO 프리패스 공통)
//        float3      <이름>_NormalTS(MeshletPixel i)    탄젠트 공간 노멀 (색 / SSAO 프리패스 공통)
//        SurfaceData <이름>_Surface(MeshletPixel i)     URP SurfaceData (색 패스. URP ShaderLibrary 사용 가능)
//   2) 아래 #include 와 MESHLET_SHADER_LIST 에 한 줄씩 추가한다 (ID 는 1..31, 한 번 정하면 바꾸지 않는다).
//   3) C#: Runtime/CustomShaders/<이름>.cs 에 MeshletShaderDefinition (Unity 셰이더 이름 → 텍스처 슬롯 / 파라미터 읽기) 을 만들고
//      MeshletShaderRegistry 의 목록에 추가한다. ID 는 build.bat 이 이 파일에서 만드는 MeshletShaderIds.<이름> 을 쓴다.
//   4) build.bat 을 돌린다 (에디터가 열려 있으면 build.bat UnityMeshShader_2 처럼 새 이름으로).
//
// 이 파일은 두 번 include 된다:
//   MESHLET_SHADER_COMMON  : MeshletRender.hlsl (모든 패스) — _Alpha / _NormalTS
//   MESHLET_SHADER_SURFACE : MeshletUrpLit.hlsl (URP ShaderLibrary 뒤) — _Surface

#include "Custom/VegetationSSS.hlsl"

// 프로젝트 셰이더 (Tools/shader_ids.py 가 Build/project 에 만든다). build.bat 없이 컴파일하면 없다
#if __has_include("MeshletProjectShaders.hlsl")
#include "MeshletProjectShaders.hlsl"
#else
#undef MESHLET_PROJECT_SHADER_LIST
#define MESHLET_PROJECT_SHADER_LIST(X)
#endif

#undef MESHLET_SHADER_LIST
#define MESHLET_SHADER_LIST(X) \
    X(1, VegetationSSS) \
    MESHLET_PROJECT_SHADER_LIST(X)

#if defined(MESHLET_SHADER_COMMON)

#define MESHLET_SHADER_ALPHA_CASE(id, name) case id: return name##_Alpha(uv);
float MeshletCustomAlpha(uint id, float2 uv)
{
    switch (id)
    {
    MESHLET_SHADER_LIST(MESHLET_SHADER_ALPHA_CASE)
    default: break;
    }
    return 1.0;
}

#define MESHLET_SHADER_NORMAL_CASE(id, name) case id: return name##_NormalTS(i);
float3 MeshletCustomNormalTS(uint id, MeshletPixel i)
{
    switch (id)
    {
    MESHLET_SHADER_LIST(MESHLET_SHADER_NORMAL_CASE)
    default: break;
    }
    return float3(0.0, 0.0, 1.0);
}

#elif defined(MESHLET_SHADER_SURFACE)

#define MESHLET_SHADER_SURFACE_CASE(id, name) case id: return name##_Surface(i);
SurfaceData MeshletCustomSurface(uint id, MeshletPixel i)
{
    switch (id)
    {
    MESHLET_SHADER_LIST(MESHLET_SHADER_SURFACE_CASE)
    default: break;
    }
    return MeshletStandardSurface(i);
}

#endif
