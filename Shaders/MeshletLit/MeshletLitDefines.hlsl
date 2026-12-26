#ifndef HUSKYLIBS_MESHLET_LIT_DEFINES_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_DEFINES_INCLUDED

// UnityMeshShader 머티리얼 플래그 / 텍스처 슬롯 (2026-12-01 Source~/Shaders/MeshletRender.hlsl 에서 옮김) + 공유 머티리얼 / 픽셀 구조체.
// 한 벌을 둘이 같이 쓴다:
//   - UnityMeshShader 네이티브 셰이더 (MeshletRender.hlsl / MeshletUrpLit.hlsl): DrawData.materialFlags (C# MeshletMaterialFlags 가 채움)
//   - Unity 셰이더 "HuskyWork/Meshlet Lit" (MeshletLit.shader): 머티리얼 키워드 → 같은 비트 (MeshletLitInput.hlsl MeshletLitGetMaterial)
//   - Unity 셰이더 "HuskyWork/Meshlet Unlit" (../MeshletUnlit/MeshletUnlit.shader, 2026-12-02): MeshletUnlitInput.hlsl MeshletUnlitGetMaterial
// 값은 C# MeshletMaterialFlags 와 같아야 한다.

// D.materialFlags (C# MeshletMaterialFlags)
#define MAT_BASE_MAP          0x001
#define MAT_NORMAL_MAP        0x002
#define MAT_METALLIC_MAP      0x004
#define MAT_OCCLUSION_MAP     0x008
#define MAT_EMISSION_MAP      0x010
#define MAT_EMISSION          0x020
#define MAT_ALPHA_CLIP        0x040
#define MAT_DOUBLE_SIDED      0x080
#define MAT_UNLIT             0x100   // Unlit (셰이더 이름에 "Unlit" / Meshlet Unlit): MeshletUnlitSurface / MeshletUnlitShade (2026-12-02)
#define MAT_SMOOTHNESS_ALBEDO 0x200   // 스무스니스 = 베이스 맵 알파
#define MAT_FLIP_FACING       0x400   // Unity 앞면 = !SV_IsFrontFace (GPU 투영 Y 뒤집힘 / 음수 스케일 / 와인딩)
#define MAT_REVERSED_Z        0x800   // 그림자 패스: 역Z (근평면 클램프 방향, URP ApplyShadowClamping)
#define MAT_SPECULAR_SETUP    0x1000  // URP Lit _SPECULAR_SETUP (스페큘러 워크플로)
#define MAT_DETAIL            0x2000  // URP Lit _DETAIL_MULX2 / _DETAIL_SCALED
#define MAT_DETAIL_SCALED     0x4000  // _DETAIL_SCALED (아니면 _DETAIL_MULX2)
#define MAT_URP_LIT_SHADER    0x8000  // 원본 셰이더가 URP Lit / Unlit · Meshlet Lit / Unlit (양면 뒷면 노멀을 뒤집지 않음 — Shader Graph 는 뒤집음)
#define MAT_PARALLAX          0x10000 // URP Lit _PARALLAXMAP: _ParallaxMap (TEX_PARALLAX) G 높이로 UV 를 옮긴다 (2026-12-02)
// bit 17..23 (2026-12-02 URP Lit 머티리얼 옵션 — 예전 텍스처 Clamp 비트 자리. 네이티브는 런타임 분기, Unity 셰이더는 키워드라 컴파일 상수):
#define MAT_SPECULAR_HIGHLIGHTS_OFF 0x20000  // _SPECULARHIGHLIGHTS_OFF: 직접광 스페큘러 없음
#define MAT_ENV_REFLECTIONS_OFF     0x40000  // _ENVIRONMENTREFLECTIONS_OFF: 반사 프로브 대신 _GlossyEnvironmentColor
#define MAT_CLEARCOAT               0x80000  // _CLEARCOAT (URP Complex Lit): 클리어코트 층 (마스크 / 스무스니스)
#define MAT_CLEARCOAT_MAP           0x100000 // _CLEARCOATMAP: 위 값 × _ClearCoatMap.rg (TEX_CLEARCOAT)
#define MAT_TRANSPARENT             0x200000 // _SURFACE_TYPE_TRANSPARENT: 블렌드 출력 (알파), SSAO / DBuffer 데칼 없음
#define MAT_ALPHA_PREMULTIPLY       0x400000 // _ALPHAPREMULTIPLY_ON (Preserve Specular): 확산만 알파를 곱함 (블렌드 One, 1 − SrcAlpha)
#define MAT_ALPHA_MODULATE          0x800000 // _ALPHAMODULATE_ON (Multiply 블렌드): 알베도 = lerp(1, 알베도, 알파)
#define MAT_ALPHA_TO_COVERAGE 0x1000000 // 알파 투 커버리지 (네이티브: 플러그인이 MSAA 타깃일 때 채움 / Unity 셰이더: _AlphaToMaskAvailable && _AlphaToMask)
#define MAT_VERTEX_COLOR      0x2000000 // 정점 색 버퍼 (VertexColors, t18) 가 바인딩돼 있다 — 꺼져 있으면 MeshletVertexColor = 흰색 (2026-11-27)
#define MAT_SHADER_ID_SHIFT   26        // bit 26..31: 커스텀 셰이더 ID (0 = 표준 Lit). MeshletShaders.hlsl 의 목록 = C# MeshletShaderIds

// 머티리얼 텍스처 슬롯 (C# MeshletTextureSlot). 네이티브: t5..t9, t13..t15, t19..t22 / Unity 셰이더: 아래 이름의 텍스처
// (2026-12-02: 8 → 12 칸. 9..11 은 표준 Lit 이 쓰지 않는다 — 커스텀 셰이더 MESHLET_TEX9..11)
#define TEX_BASE          0   // _BaseMap
#define TEX_NORMAL        1   // _BumpMap
#define TEX_METALLIC      2   // _MetallicGlossMap (스페큘러 워크플로: _SpecGlossMap)
#define TEX_OCCLUSION     3   // _OcclusionMap
#define TEX_EMISSION      4   // _EmissionMap
#define TEX_DETAIL_MASK   5   // _DetailMask       (t13)
#define TEX_DETAIL_ALBEDO 6   // _DetailAlbedoMap  (t14)
#define TEX_DETAIL_NORMAL 7   // _DetailNormalMap  (t15)
#define TEX_PARALLAX      8   // _ParallaxMap      (t19, 2026-12-02)
#define TEX_CLEARCOAT     9   // _ClearCoatMap     (t20, 2026-12-02 — 표준 Lit 의 클리어코트. 커스텀 셰이더는 그대로 MESHLET_TEX9 로 쓸 수 있다)
#define TEX_SLOT_COUNT    12  // t20..t22 = 슬롯 9..11 (커스텀 셰이더용, 9 는 표준 Lit 클리어코트 맵도)

// ---- 공유 타입 (MeshletLitShared.hlsl 의 함수 입력. Unity 셰이더의 그림자 / 깊이 패스처럼 URP 라이팅 없이 머티리얼만 읽는 곳도 쓴다) ----
// 머티리얼 값 (URP Lit 프로퍼티와 1:1 — 이름은 MeshletLit.shader / C# MeshletDrawData 필드)
struct MeshletLitMaterial
{
    uint   flags;                 // MAT_*
    half4  baseColor;             // _BaseColor (선형)
    float4 baseMapST;             // _BaseMap_ST
    half   alphaCutoff;           // _Cutoff
    half   smoothness;            // _Smoothness
    half   metallic;              // _Metallic
    half4  specColor;             // _SpecColor (스페큘러 워크플로)
    half   bumpScale;             // _BumpScale
    half   occlusionStrength;     // _OcclusionStrength
    half3  emissionColor;         // _EmissionColor (선형 HDR)
    float4 detailAlbedoMapST;     // _DetailAlbedoMap_ST
    half   detailAlbedoMapScale;  // _DetailAlbedoMapScale (_DETAIL_SCALED)
    half   detailNormalMapScale;  // _DetailNormalMapScale
    half   parallax;              // _Parallax (_PARALLAXMAP, 2026-12-02)
    half   parallaxSteps;         // _ParallaxSteps (_PARALLAX_OCCLUSION, 2026-12-26): POM 의 최대 걸음 수, 0 = 끔 (URP Lit 의 1 스텝). 네이티브: shaderParams[6].x
    half   clearCoatMask;         // _ClearCoatMask (MAT_CLEARCOAT / MAT_CLEARCOAT_MAP, 2026-12-02 — 네이티브: DrawData.shaderParams[7].x)
    half   clearCoatSmoothness;   // _ClearCoatSmoothness (네이티브: shaderParams[7].y)
};

// 픽셀 입력 (보간 값 그대로)
struct MeshletLitPixel
{
    float4 positionCS;   // SV_Position
    float3 positionWS;
    float3 normalWS;     // 보간된 정점 노멀 (정규화 전)
    float4 tangentWS;    // xyz 보간된 탄젠트, w = 바이탄젠트 부호 (음수 스케일 반영)
};

#endif // HUSKYLIBS_MESHLET_LIT_DEFINES_INCLUDED
