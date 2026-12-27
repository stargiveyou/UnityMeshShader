// UnityMeshShader — Unity Mesh 에서 변환한 meshlet 렌더링 (AS → MS → PS) + 디버그 뷰 + 머티리얼(Lit) 셰이딩
//                  + GPU 인스턴싱 (Direct: DispatchMesh Y = 인스턴스 / Indirect: CSCullInstances → ExecuteIndirect)
//
// 데이터 (C# MeshletAsset → GraphicsBuffer → t0..t4 root SRV, t5..t12 드로우 슬롯 SRV 테이블 — UnityMeshShader.cpp kLayoutMasks):
//   t0 Vertices         : 압축 정점 20 bytes (PackedVertex, 2026-12-23 — 비트 배치는 C# MeshletVertexPacking.cs). HMS_FULL_VERTEX 로 컴파일한 MS 는
//                         예전 배치 {float3 position, float3 normal, float4 tangent, float2 uv} 48 bytes (object space). 읽기는 LoadVertex 로만
//   t1 Meshlets         : {vertexOffset, triangleOffset, 개수 | 플래그, vertexBase} (16 bytes, C# MeshletDescGpu). 읽기는 LoadMeshlet 으로만
//   t2 MeshletVertices  : meshlet 로컬 정점 → 전역 정점 인덱스. meshlet 마다 16 비트 (vertexBase 를 더한다) 또는 32 비트 (MeshletVertexIndex)
//   t3 MeshletTriangles : uint, 로컬 인덱스 3개를 8bit 씩 패킹 (i0 | i1<<8 | i2<<16)
//   t4 Bounds           : {center, radius, coneApex, coneCutoff, coneAxis, submesh} (object space, 48 bytes)
//   u0 Stats            : uint[8] 컬링/출력 통계 (root UAV, FLAG_STATS 일 때만 접근)
//   t5..t9              : 머티리얼 텍스처 Base / Normal / MetallicGloss / Occlusion / Emission (없으면 null SRV)
//                         (+ t13..t15 디테일, t19 패럴랙스 높이, t20..t22 커스텀 셰이더 슬롯 9..11 — 머티리얼 텍스처 12 칸, 2026-12-02)
//   t10 Instances       : 인스턴스 변환 (렌더러 로컬 공간, 112 bytes) + 숨김/틴트 (2026-11-26 7번, 플러그인 소유 동적 버퍼).
//                         FLAG_INSTANCED 일 때만 접근 (없으면 null SRV)
//   t11 CullIn / u1 CullOut : 플러그인 소유 컬링 버퍼 (같은 리소스, CS 는 root UAV 로 쓰고 AS 는 테이블 SRV 로 읽는다)
//   테이블 SRV 는 구조화 버퍼 stride 가 아래 구조체 크기와 같아야 한다 (UnityMeshShader.cpp kBufferStrides / kInstanceStride).
//                         [0, CULL_BATCHES)           배치별 보이는 인스턴스 수 (= ExecuteIndirect 인자 Y 로 복사)
//                         [CULL_BATCHES, CULL_HEADER) 배치별 HiZ 보류 인스턴스 수 (2026-11-27 HiZ 1차 → 2차)
//                         [CULL_HEADER + 2 × instanceOffset, + instanceCount) 배치의 보이는 인스턴스 인덱스 (압축), 바로 뒤 instanceCount 칸 = 보류 목록
//                         모아서 준비한 패스 (2026-12-25) 는 패스마다 버퍼 1개를 드로우들이 나눠 쓴다 — 목록의 시작은 D.cullListBase
//   t12 MainShadowmap   : URP 메인 라이트 섀도 아틀라스 (D16 → R16_UNORM SRV). 그림자 받기 (S.cascadeCount > 0) 일 때만 접근
//   t17 HiZ             : 플러그인 소유 HiZ (R32_FLOAT mip 피라미드, 역Z 최솟값 = 가장 먼 깊이). D.hizInfo 에 HIZ_TEST 가 있을 때만 접근
//   s0 / s1 (정적)      : 이방성 Wrap / Clamp
//   s2 / s3 (정적)      : 섀도맵 비교 샘플러 (선형, Clamp) — s2 GREATER_EQUAL (역Z), s3 LESS_EQUAL
// 상수:
//   b0 root constants 40 dword : 디스패치(서브메시/배치)마다 바뀌는 값 (C# MeshletConstants)
//   b1 root CBV               : 컬링/조명/머티리얼 (C# MeshletDrawData, 플러그인 업로드 링에 복사)
//   b2 root CBV               : 그림자 받기 상수 (C# MeshletShadowReceiver, URP SetupMainLightShadowReceiverConstants 와 같은 값).
//                               받지 않는 드로우는 플러그인이 cascadeCount = 0 을 쓴다
// 서브메시마다 DispatchMesh 한 번: meshletOffset/meshletCount = 그 서브메시의 meshlet 범위
// 인스턴싱: 디스패치 X = meshlet 그룹 (32 개씩), Y = 인스턴스 (Direct: instanceOffset + Y, Indirect: 보이는 목록[Y])
// M8-4 계층 컬링 (2026-11-27, Indirect + LOD, 색 / 모션 벡터 패스): CSCullLodChunks 가 (보이는 인스턴스, LOD 청크) 를 청크 단위로 먼저
//   걸러 작업 목록을 만들고 (CSLodChunkArgs → ExecuteIndirect), AS 그룹 1개가 작업 1개 (청크의 meshlet ≤ 32 개) 를 같은 meshlet 판정으로 처리
//   (D.lodFlags LOD_FLAG_CHUNKS). 작업 영역은 컬링 버퍼의 인스턴스 목록 뒤 [D.lodWorkBase ...].
// LOD 크로스페이드 (2026-12-01, D.lodFadeScale > 0): 컷 경계 τ 를 픽셀마다 [τ_e·2^−w, τ_e] 안에서 다르게 (R2 디더) → 경계의 두 레벨이 디더로 섞인다.
//   τ_e = lodScale 이 나타내는 τ (C# 이 구간 위치를 정한다 — 기본 τ_e = τ·2^w → 구간 [τ, τ·2^w], Unity LODGroup 처럼 거친 레벨이 섞여 든다).
//   AS 가 구간과 겹치는 meshlet 을 모두 내보내고 페이드 정보 (LodFadePack) 를 페이로드 → 삼각형 속성으로 넘기면 알파 테스트 PSO 의 PS 가 discard
//   (C# 이 크로스페이드 렌더러의 모든 패스를 알파 테스트 PSO 로 — 머티리얼 클립은 MAT_ALPHA_CLIP 일 때만).
// HiZ 오클루전 컬링 (2026-11-27, Indirect 색 패스 2 단계 + 모션 벡터 패스): CSCullInstances 가 인스턴스 구를 HiZ 로 판정.
//   1차 (HIZ_DEFER): 이전 프레임 HiZ + 그때의 viewProj (D.nonJitteredViewProj 자리에 플러그인이 넣음) 로 가려진 인스턴스를 보류 목록에 →
//   플러그인이 1차 깊이 (URP 불투명 + 1차 meshlet) 로 HiZ 를 다시 만듦 → 2차 (HIZ_POST): 보류 목록만 이번 HiZ (C.viewProj) 로 다시 판정해 그린다.
//   2차 / 모션 벡터 (HIZ_TEST 만) 는 이번 프레임 HiZ 라 AS 도 meshlet 구를 판정한다. 판정은 보수적 (가려졌다고 하면 실제로 다 가려짐).
//   Meshlet 단위 1차 (2026-12-24, HIZ_DEFER_MESHLET — Indirect / Direct / 인스턴싱 끔): 1차 AS 도 이전 프레임 HiZ 로 meshlet 을 판정해 가려진 것을
//   AS 그룹마다 항목 1개 {인스턴스, 그룹의 첫 meshlet, 32비트 마스크} 로 보류 meshlet 목록 (플러그인 버퍼, 그래픽스 u1) 에 넣고 그리지 않는다.
//   2차 (HIZ_LIST): CSHiZListArgs 가 개수를 인자로 바꾸고 AS 그룹 1개가 항목 1개를 이번 프레임 HiZ 로 다시 판정해 그린다.
//   목록이 가득 차면 그 그룹의 가려진 meshlet 은 1차가 바로 그린다 (그림은 같고 덜 걸러질 뿐).
// 모션 벡터: ASMeshlet → MSMeshletMotion → PSMeshletMotion(AlphaTest) 가 URP 모션 벡터 텍스처의 meshlet 픽셀을 덮어쓴다
// 그림자: ASMeshlet → MSMeshletShadow → (PS 없음 | PSMeshletShadowAlphaTest) 가 URP 메인 라이트 섀도 아틀라스 타일에 깊이를 쓴다
//         C.viewProj = 캐스케이드 슬라이스 GPU viewProj, D.cullPlanes = 슬라이스 측면 평면, D.shadowBias = URP _ShadowBias.xy
// 그림자 받기 (2026-11-26 M3-2): Lit / MainLightShadow 뷰의 PS 가 URP Shadows.hlsl MainLightShadow 와 같은 식으로 아틀라스를 샘플링
//         (캐스케이드 선택 → 소프트 섀도 품질별 필터 → 강도 → 섀도 거리 페이드). 메인 라이트 직접광에만 곱한다 (URP 와 같음).

#define AS_GROUP_SIZE   32
#define MS_GROUP_SIZE   128
#ifndef MAX_VERTS
#define MAX_VERTS       128   // MS 마다 64 선언 변형도 (드로우의 meshlet 이 모두 정점 64 이하일 때 — 2026-12-03 정점 출력 줄이기, 그림자 / 모션은 2026-12-03 2 단계)
#endif
// HMS_LEAN (2026-12-03 2 단계): 불투명 PSO 의 PS 가 읽지 않는 MS 출력을 뺀 변형 (MS / PS 를 함께 이 정의로 컴파일).
//   색 / 깊이-노멀 = 삼각형 속성 없음 (번호도 없음 → HMS_NO_IDS 포함), 그림자 = 위치만, 모션 벡터 = uv · 삼각형 속성 없음.
//   알파 테스트 PSO 는 uv 를 읽고, 크로스페이드가 켜진 드로우는 삼각형 속성도 읽는다 → 아래 두 정의.
// HMS_NO_FADE (2026-12-26): 크로스페이드가 꺼진 알파 클립 그림자 / 모션 벡터 — uv 는 남기고 삼각형 속성만 뺀 변형.
//   알파 클립 색 / 깊이-노멀은 uv 가 정점 속성에 있으므로 불투명과 같은 HMS_LEAN MS 를 쓴다 (PS 만 HMS_LEAN 으로 따로 컴파일).
// HMS_NO_TANGENT (2026-12-26, HMS_LEAN 포함): 색 / 깊이-노멀의 탄젠트도 뺀 변형. 노멀맵 / 디테일 / 패럴랙스가 없는 표준 머티리얼만 (C# k_DrawFlagNoTangent).
#if defined(HMS_NO_TANGENT) && !defined(HMS_LEAN)
#define HMS_LEAN 1
#endif
#if defined(HMS_LEAN) && !defined(HMS_NO_FADE)
#define HMS_NO_FADE 1
#endif
#if defined(HMS_LEAN) && !defined(HMS_NO_IDS)
#define HMS_NO_IDS 1
#endif
#define MAX_PRIMS       128
#define CULL_GROUP_SIZE 64
#define CULL_BATCHES    256   // 배치 카운터 수 (C# MeshletRenderer.k_MaxBatches 와 동일)
#define CULL_HEADER     512   // 컬링 버퍼 앞부분: 보이는 수 [0, 256) + HiZ 보류 수 [256, 512) (2026-11-27 HiZ: 256 → 512)

// C.flags bit0-7
#define FLAG_FRUSTUM_CULL   0x01
#define FLAG_CONE_CULL      0x02
#define FLAG_WIREFRAME      0x04
#define FLAG_HIGHLIGHT      0x08
#define FLAG_STATS          0x10
#define FLAG_INSTANCED      0x20  // 변환을 Instances[] 에서 (없으면 C.objectToWorld 하나)
#define FLAG_INDIRECT       0x40  // AS 의 Y = 보이는 인스턴스 목록 인덱스 (CSCullInstances 결과)
#define FLAG_INSTANCE_STATS 0x80  // Direct: 이 디스패치가 인스턴스 통계(Stats[6..7])를 센다 (배치의 첫 서브메시만)

// C.passFlags
#define PASS_FLAG_LIGHT_CONE_CULL 0x1 // 그림자 패스: 빛 방향(-D.mainLightDir) 기준 노멀 콘 컬링 (단면 캐스터 — 빛을 등진 meshlet 은
                                      // 하드웨어 뒷면 컬링으로 어차피 안 그려진다). 방향광 = 정사영이라 위치 대신 방향으로 판정
#define PASS_FLAG_MAX_DEPTH       0x2 // SSAO 프리패스 (2026-11-27): 선형 깊이 (원근 C.viewProj 의 w 행 = 카메라 앞 방향) 가
                                      // PrepassMaxDepth() 보다 먼 구는 프러스텀 밖으로 (URP SSAO 는 Falloff 너머 픽셀을 건너뛴다)
#define PASS_FLAG_PUNCTUAL_SHADOW 0x4 // 그림자 패스: 점 / 스폿 라이트 슬라이스 (URP _CASTING_PUNCTUAL_LIGHT_SHADOW, 2026-11-27) —
                                      // D.mainLightDir = 라이트 위치 (빛 방향 = normalize(위치 − 정점)), 근평면 클램프 없음

#define MODE_LIT            0
#define MODE_MESHLET        1
#define MODE_TRIANGLE       2
#define MODE_NORMAL         3
#define MODE_VERTEX_FILL    4
#define MODE_TRIANGLE_FILL  5
#define MODE_CONE           6
#define MODE_SUBMESH        7
#define MODE_INSTANCE       8
#define MODE_SHADOW         9   // 메인 라이트 그림자 감쇠 (URP MainLightShadow, 1 = 빛, 0 = 그림자)
#define MODE_LOD_LEVEL      10  // Meshlet LOD 레벨 색 (2026-11-26 M8-2, C# MeshletDebugColors.LodLevel 과 같은 팔레트)

// Meshlet LOD (2026-11-26 M8-2). D.lodFlags
#define LOD_FLAG_FORCE_LEVEL 0x80000000u // 디버그: 레벨 (lodFlags & 0xFF) 고정 컷 (그 레벨, 거기까지 못 간 영역은 말단 meshlet)
#define LOD_FLAG_ORTHO       0x40000000u // 정사영 카메라: 투영 오차 = error × lodScale (거리 무관)
#define LOD_FLAG_CHUNKS      0x20000000u // M8-4 계층 컬링 (Indirect): CSCullLodChunks 가 고른 (인스턴스, 청크) 작업 목록을 AS 가 하나씩 처리
#define LOD_TERMINAL_ERROR   3.0e38      // parentError 가 이 이상이면 더 거친 버전 없음 (C# float.MaxValue)
#define LOD_CHUNK_MARGIN     1e-4        // 청크 판정 여유 (상대) — 청크 판정은 meshlet 판정보다 항상 관대해야 한다 (부동소수 반올림)
#define DISPATCH_ROW         65535       // 1D 작업 인덱스 = gid.y × 65535 + gid.x (X 가 한도를 넘으면 Y 로 접는다)

// HiZ 오클루전 (2026-11-27). D.hizInfo.y >> 8 (플러그인이 채움 — C# 은 0)
#define HIZ_TEST  0x1   // HiZ 판정 (유효한 HiZ 가 바인딩됨)
#define HIZ_DEFER 0x2   // 1차: 이전 프레임 HiZ (viewProj = D.nonJitteredViewProj 자리) — 가려진 인스턴스는 버리지 않고 보류 목록으로
#define HIZ_POST  0x4   // 2차: 입력 = 1차의 보류 목록 (프러스텀은 1차가 이미 통과), 이번 프레임 HiZ (C.viewProj)
#define HIZ_DEFER_MESHLET 0x8  // 1차 AS: 이전 프레임 HiZ 에 가려진 meshlet 을 보류 meshlet 목록 (CullOut) 으로
#define HIZ_LIST          0x10 // 2차 AS: 입력 = 보류 meshlet 목록 (CullIn). LOD / 프러스텀 / 콘은 1차가 이미 통과
// 보류 meshlet 목록 영역 (uint 인덱스, HizListBase()): [+0..2] DispatchMesh 인자, [+3] 개수 (용량을 넘을 수 있다), [+4 + 3i] 항목
#define HIZ_LIST_ITEM 3

// 머티리얼 플래그 (D.materialFlags, C# MeshletMaterialFlags) / 텍스처 슬롯 (TEX_*) — Unity 셰이더 "HuskyWork/Meshlet Lit" 과 같이 쓰는 한 벌
// (2026-12-01, Shaders/MeshletLit/MeshletLitDefines.hlsl — 이 파일 기준 상대 경로)
#include "../../Shaders/MeshletLit/MeshletLitDefines.hlsl"

struct Constants
{
    float4x4 viewProj;          // 16  GPU projection(지터 포함) * view
    float4   objectToWorld[3];  // 12  행(row) 3개 (렌더러). 인스턴스는 이 공간 안에서 다시 변환된다
    uint     meshletCount;      //  1  이번 디스패치(서브메시)의 meshlet 수
    uint     meshletOffset;     //  1  이번 디스패치의 첫 meshlet (전역 인덱스)
    uint     flags;             //  1  bit0-7 플래그, bit8-15 maxVertices, bit16-23 maxTriangles, bit24-31 debugMode
    uint     selectedMeshlet;   //  1
    uint     instanceOffset;    //  1  배치의 첫 인스턴스 (Instances[] 인덱스, 컬링 버퍼 목록 시작도 같은 값)
    uint     instanceCount;     //  1  배치의 인스턴스 수 (CSCullInstances 스레드 수)
    uint     cullBatch;         //  1  컬링 버퍼 카운터 인덱스 (< CULL_HEADER)
    uint     passFlags;         //  1  PASS_FLAG_* (2026-11-26 M3-3, 예전 constantsPad)
    float4   assetSphere;       //  4  에셋 전체 바운딩 구 (object space, xyz 중심 / w 반지름) — 인스턴스 컬링용
};
ConstantBuffer<Constants> C : register(b0);

// 704 bytes. C# MeshletDrawData 와 같은 순서 (16 byte 경계에 맞춰 배치). 240 까지는 색 패스, 뒤는 모션 벡터 / URP Lit / LOD /
// HiZ / 커스텀 셰이더 / 인스턴스 거리 컬링 / 머티리얼 확장 / 정점 압축 상수 (UnityMeshShader.cpp kDrawDataSize).
struct DrawData
{
    float4 cullPlanes[4];       // 월드 공간 측면 평면 (xyz·p + w >= 0 이면 안쪽)
    float3 cullCameraPos;       // 콘 컬링용 카메라 위치 (Freeze 시 고정값)
    float  maxScale;            // 바운딩 반지름 스케일 (lossyScale 최대 성분)
    float3 cameraPos;           // 셰이딩용 카메라 위치
    uint   materialFlags;
    float3 mainLightDir;        // 빛을 향하는 방향 (URP _MainLightPosition.xyz)
    float  alphaCutoff;
    float3 mainLightColor;      // URP VisibleLight.finalColor
    float  bumpScale;
    float4 shR, shG, shB;       // 앰비언트 SH L0/L1 (xyz = L1, w = L0)
    float4 baseColor;           // 선형
    float4 baseMapST;           // xy 스케일, zw 오프셋
    float3 emissionColor;       // 선형 HDR
    float  metallic;
    float  smoothness;
    float  occlusionStrength;
    float2 shadowBias;          // 그림자 패스: URP _ShadowBias.xy (빛 방향 깊이 바이어스, 노멀 바이어스 — 월드 단위, 음수)
    // ---- 모션 벡터 (URP MotionVectorsPersistentData 와 같은 값) ----
    float4x4 nonJitteredViewProj; // GPU projection(지터 없음) * view (URP _NonJitteredViewProjMatrix)
    float4x4 prevViewProj;        // 이전 프레임의 위 값 (URP _PrevViewProjMatrix)
    float4   prevObjectToWorld[3];// 이전 프레임 렌더러 localToWorld 행 3개
    // ---- URP Lit 셰이딩 (2026-11-26, MeshletUrpLit.hlsl — URP 17.6 라이팅 코드를 그대로 컴파일) ----
    float4 specColor;             // _SpecColor (스페큘러 워크플로)
    float4 detailAlbedoMapST;     // _DetailAlbedoMap_ST
    float  detailAlbedoMapScale;  // _DetailAlbedoMapScale (_DETAIL_SCALED)
    float  detailNormalMapScale;  // _DetailNormalMapScale
    uint   fogMode;               // 0 없음, 1 Linear, 2 Exp, 3 Exp2 (URP FOG_* 키워드 대신 런타임 분기)
    uint   urpFlags;              // bit4 = 메인 라이트 그림자를 레이트레이싱 텍스처에서 (MeshletUrpLit.hlsl URP_FLAG_RT_SHADOW). bit0-2 메인 라이트 캐스케이드 수 (0 = 그림자 받지 않음), bit3 이 카메라에 추가 라이트가 있다 (2026-11-27). 나머지는 C# MeshletDrawData.k_UrpFlag*
    // ---- Meshlet LOD (2026-11-26 M8-2). lodScale == 0 이면 LOD 선택 없음 (디스패치 범위가 레벨 0 뿐) ----
    float3 lodCameraPos;          // LOD 기준 카메라 위치 (월드). 색 / 모션 벡터 / 그림자 패스 모두 그 카메라의 값 → 같은 컷
    float  lodScale;              // 화면 높이 × P[1][1] / 2 / τ(픽셀) — 투영 오차(픽셀) / τ = error × lodScale / 거리
    float  lodNear;               // 거리 하한 (카메라 near)
    uint   lodFlags;              // LOD_FLAG_*
    // ---- M8-4 계층 컬링 (2026-11-27, LOD_FLAG_CHUNKS). 청크 = 같은 LOD 그룹의 연속 meshlet ≤ 32 개 (Lods[] 뒤쪽에 MeshletLodData 로 저장) ----
    uint   lodChunkOffset;        // 이 서브메시 첫 청크의 Lods[] 인덱스
    uint   lodChunkCount;         // 이 서브메시 청크 수
    uint   lodWorkBase;           // 컬링 버퍼 안 작업 영역 (uint 인덱스): [+0..2] DispatchMesh 인자, [+3] 개수, [+4 + 2i] (보이는 인스턴스 슬롯, 청크)
    uint   lodWorkCapacity;       // 작업 항목 최대 개수 (플러그인이 채움)
    // ---- HiZ (2026-11-27, 플러그인이 채움): x = HiZ 를 만든 깊이 너비 | 높이 << 16, y = mip 수 | HIZ_* << 8 (예전 lodPad) ----
    uint2  hizInfo;
    // ---- 커스텀 셰이더 파라미터 (2026-11-27): 의미는 셰이더마다 (C# MeshletShaderDefinition.read 가 채우고 Custom/<이름>.hlsl 이 읽는다) ----
    float4 shaderParams[8];
    // ---- 인스턴스 거리 컬링 (2026-12-01, InstanceWithinCullDistance). 0 = 끔. C# 은 인스턴싱 (Direct / Indirect) 렌더러에만 채운다 ----
    float  instanceCullDistance;  // 월드 단위. cullCameraPos 에서 인스턴스 바운딩 구의 가장 가까운 점까지가 이보다 멀면 버림
    // ---- LOD 크로스페이드 (2026-12-01, LodFadeK). lodFadeScale == 0 이면 끔 (컷 판정이 예전과 같은 식). 예전 distanceCullPad 자리 ----
    float  lodFadeScale;          // LOD_FADE_LEVELS / 페이드 폭 w (옥타브) — 픽셀 디더 k 의 임계 τ_k = τ_e · 2^(−w·(k+0.5)/N) (τ_e = lodScale 의 τ)
    float  lodFadeMin;            // 2^(−w): 페이드 구간 아래 끝 (τ_e 단위). 청크 컬링의 parent 판정 (LodChunkKeep)
    uint   lodFadeDither;         // 디버그 (테스트): 0 = 픽셀 디더 (R2), k + 1 = 모든 픽셀이 디더 값 k
    // ---- 머티리얼 확장 (2026-12-02): 텍스처 12 칸 + 패럴랙스 ----
    uint   textureClampMask;      // bit i: 텍스처 슬롯 i (TEX_*, 0..11) 를 Clamp 샘플러로 (예전 materialFlags bit 16..23 — 8 칸뿐이라 옮김)
    float  parallax;              // URP Lit _Parallax (MAT_PARALLAX)
    uint   renderingLayers;       // SSAO / 데칼 프리패스 (2026-12-02): URP 렌더링 레이어 텍스처에 쓸 값 (= 렌더러 레이어 & _RenderingLayerMaxInt, PSMeshletDepthNormalsLayers)
    float  mipBias;               // 이 카메라의 URP _GlobalMipBias.x (2026-12-02, C# MeshletUrpLighting.GlobalMipBias): SampleMaterialTexture 가 URP SAMPLE_TEXTURE2D 처럼 더한다
    // ---- 정점 압축 상수 (2026-12-23, 에셋마다): 값 = origin + 정수 × step (step 은 2 의 거듭제곱) ----
    float3 positionOrigin;
    float  positionStep;
    float2 uvOrigin;
    float  uvStep;
    uint   cullListBase;          // 컬링 버퍼 안 이 배치의 보이는 목록 시작 (uint 인덱스, 플러그인이 채움 — 2026-12-25)
};
ConstantBuffer<DrawData> D : register(b1);

struct Vertex        { float3 position; float3 normal; float4 tangent; float2 uv; };
// 압축 정점 / 헤더는 uint4 로 묶어 둔다 — 칸마다 따로면 DXC 가 읽기를 하나씩 낸다 (정점 5 번 → 2 번, 헤더 4 번 → 1 번)
struct PackedVertex  { uint4 w; uint w4; };                                     // C# MeshletPackedVertex {w0, w1, w2, w3, w4}
struct MeshletHeader { uint4 data; };                                           // C# MeshletDescGpu {vertexOffset, triangleOffset, counts, vertexBase}
// LoadMeshlet 이 푼 헤더 (버퍼 배치 아님). vertexOffset 은 16 비트 단위 — 정점 번호는 MeshletVertexIndex 로 읽는다
struct Meshlet       { uint vertexOffset; uint vertexCount; uint triangleOffset; uint triangleCount; uint vertexBase; bool index16; };
struct MeshletBounds { float3 center; float radius; float3 coneApex; float coneCutoff; float3 coneAxis; uint submesh; };

#if defined(HMS_FULL_VERTEX)
StructuredBuffer<Vertex>        Vertices         : register(t0);
#else
StructuredBuffer<PackedVertex>  Vertices         : register(t0);
#endif
StructuredBuffer<MeshletHeader> Meshlets         : register(t1);
StructuredBuffer<uint>          MeshletVertices  : register(t2);
StructuredBuffer<uint>          MeshletTriangles : register(t3);
StructuredBuffer<MeshletBounds> Bounds           : register(t4);
// Meshlet LOD (2026-11-26 M8-2): meshlet 마다 오차 구 2개. 그린다 ⇔ 투영(self) ≤ τ < 투영(parent). 48 bytes (C# MeshletLodGpu)
struct MeshletLodData { float4 self; float4 parent; float selfError; float parentError; uint level; uint pad; };
StructuredBuffer<MeshletLodData> Lods            : register(t16);
RWStructuredBuffer<uint>        Stats            : register(u0); // 0 tested, 1 frustum culled, 2 cone culled, 3 drawn, 4 triangles, 5 vertices,
                                                                 // 6 instances tested, 7 instances culled (최종), 8 HiZ 에 가려진 인스턴스 (1차 보류 / 판정만 모드),
                                                                 // 9 2차에서 되살린 인스턴스, 10 HiZ 에 가려진 meshlet (AS),
                                                                 // 11 거리 컬링된 인스턴스 (2026-12-01, 7 에 포함), 12..15 예약 (uint[16], 2026-11-27)
Texture2D<float>                HiZ              : register(t17); // HiZ 오클루전 (2026-11-27)

Texture2D    BaseMap          : register(t5);
Texture2D    NormalMap        : register(t6);
Texture2D    MetallicGlossMap : register(t7);
Texture2D    OcclusionMap     : register(t8);
Texture2D    EmissionMap      : register(t9);
Texture2D    DetailMask       : register(t13);  // URP Lit 디테일 (MeshletUrpLit.hlsl 만 읽음)
Texture2D    DetailAlbedoMap  : register(t14);
Texture2D    DetailNormalMap  : register(t15);
Texture2D    ParallaxMap      : register(t19);  // URP Lit _ParallaxMap (TEX_PARALLAX, 2026-12-02)
Texture2D    MaterialTex9     : register(t20);  // 슬롯 9..11: 커스텀 셰이더 전용 (MESHLET_TEX9..11)
Texture2D    MaterialTex10    : register(t21);
Texture2D    MaterialTex11    : register(t22);
SamplerState SamplerWrap      : register(s0);
SamplerState SamplerClamp     : register(s1);
// 정점 색 (2026-11-27): 정점마다 RGBA8 (r | g << 8 | b << 16 | a << 24, Unity Color32). 에셋에 정점 색이 있고 셰이더가 쓸 때만 바인딩
// (MAT_VERTEX_COLOR). MS 출력에 넣지 않고 PS 가 삼각형의 세 정점을 직접 읽어 무게중심으로 보간한다 (MeshletVertexColor) —
// 정점 색을 쓰지 않는 드로우의 MS 출력 크기 / 비용이 그대로다.
StructuredBuffer<uint> VertexColors : register(t18);

// ---------------------------------------------------------------------------
// 정점 데이터 읽기 (2026-12-23 압축). 식은 C# MeshletVertexPacking.Unpack 과 같다.
// ---------------------------------------------------------------------------
#define MESHLET_INDEX16 0x10000u // MeshletHeader.data.z (counts): 정점 번호가 16 비트 (C# MeshletDescGpu.k_Index16)

Meshlet LoadMeshlet(uint m)
{
    uint4 h = Meshlets[m].data;
    Meshlet ml;
    ml.vertexOffset = h.x;
    ml.vertexCount = h.z & 0xFFu;
    ml.triangleOffset = h.y;
    ml.triangleCount = (h.z >> 8) & 0xFFu;
    ml.vertexBase = h.w;
    ml.index16 = (h.z & MESHLET_INDEX16) != 0;
    return ml;
}

// meshlet 로컬 정점 i → 전역 정점 번호
uint MeshletVertexIndex(Meshlet ml, uint i)
{
    uint at = ml.vertexOffset + i;
    uint word = MeshletVertices[ml.index16 ? at >> 1 : (ml.vertexOffset >> 1) + i];
    return ml.index16 ? ml.vertexBase + ((word >> ((at & 1u) * 16u)) & 0xFFFFu) : word;
}

// 팔면체 → 방향 (정규화하지 않음 — 쓰는 곳이 모두 변환 뒤 정규화한다). 격자 0..maxValue, maxValue + 1 = 0 벡터
float3 DecodeOctahedral(uint2 q, uint maxValue)
{
    float2 e = float2(q) * (2.0 / float(maxValue)) - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = max(-n.z, 0.0);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return q.x > maxValue ? float3(0.0, 0.0, 0.0) : n;
}

// meshlet 로컬 정점 i 를 읽어 푼다. 쓰지 않는 성분의 읽기 / 계산은 컴파일러가 지운다 (그림자 HMS_LEAN = 위치 + 노멀)
Vertex LoadVertex(Meshlet ml, uint i)
{
#if defined(HMS_FULL_VERTEX)
    return Vertices[MeshletVertexIndex(ml, i)];
#else
    PackedVertex p = Vertices[MeshletVertexIndex(ml, i)];
    Vertex v;
    uint3 q = uint3(p.w.x & 0x1FFFFFu, (p.w.x >> 21) | ((p.w.y & 0x3FFu) << 11), (p.w.y >> 10) & 0x1FFFFFu);
    // step 이 2 의 거듭제곱, origin 이 step 의 배수 → 반올림이 없다 (모든 패스의 위치가 비트 단위로 같다)
    precise float3 position = D.positionOrigin + float3(q) * D.positionStep;
    v.position = position;
    v.normal = DecodeOctahedral(uint2(p.w.z & 0x3FFFu, (p.w.z >> 14) & 0x3FFFu), 16382u);
    v.tangent = float4(DecodeOctahedral(uint2(p.w.w & 0xFFFu, (p.w.w >> 12) & 0xFFFu), 4094u), (p.w.y & 0x80000000u) != 0 ? -1.0 : 1.0);
    v.uv = D.uvOrigin + float2(uint2((p.w.z >> 28) | ((p.w.w >> 24) << 4) | ((p.w4 & 0x3FFu) << 12), p.w4 >> 10)) * D.uvStep;
    return v;
#endif
}

// 인스턴스: 렌더러 로컬 공간 안의 3x4 변환 (C# MeshletInstance, 112 bytes). maxScale = 3x3 열 길이의 최댓값.
// prevRow* = 이전 프레임 변환 (움직이지 않으면 row* 와 같음) — 모션 벡터용
// flags (2026-11-26 7번 동적 인스턴스): INST_HIDDEN = AS / 컬링 CS 가 건너뜀 (화면·통계·모션 벡터·그림자에서 빠짐),
//   INST_TINTED = tintRG/tintBA (half4: r | g << 16, b | a << 16) 를 Lit 베이스 색(RGB)에 곱함
#define INST_HIDDEN 0x1
#define INST_TINTED 0x2
struct Instance
{
    float4 row0; float4 row1; float4 row2;
    float  maxScale; uint flags; uint tintRG; uint tintBA;
    float4 prevRow0; float4 prevRow1; float4 prevRow2;
};
StructuredBuffer<Instance> Instances : register(t10);
StructuredBuffer<uint>     CullIn    : register(t11);
RWStructuredBuffer<uint>   CullOut   : register(u1);

// 최종 object → world 변환 (렌더러 × 인스턴스)
struct Xform
{
    float4 r0, r1, r2;
    float  maxScale;   // 바운딩 반지름 스케일 상한 (렌더러 lossyScale 최대 × 인스턴스 최대)
    uint   flags;      // 인스턴스 INST_* (인스턴싱이 아니면 0)
};

Xform LoadXform(uint instance)
{
    Xform x;
    x.r0 = C.objectToWorld[0];
    x.r1 = C.objectToWorld[1];
    x.r2 = C.objectToWorld[2];
    x.maxScale = D.maxScale;
    x.flags = 0;
    if ((C.flags & FLAG_INSTANCED) != 0)
    {
        // world = R * L : 행 k = Σ_j R[k][j] * L.row_j + (0, 0, 0, R[k].w)
        // precise: 색 패스와 모션 벡터 패스의 래스터 위치(깊이)가 비트 단위로 같아야 한다 (RasterPosition 참고)
        Instance i = Instances[instance];
        float4 R0 = x.r0, R1 = x.r1, R2 = x.r2;
        precise float4 r0 = R0.x * i.row0 + R0.y * i.row1 + R0.z * i.row2 + float4(0, 0, 0, R0.w);
        precise float4 r1 = R1.x * i.row0 + R1.y * i.row1 + R1.z * i.row2 + float4(0, 0, 0, R1.w);
        precise float4 r2 = R2.x * i.row0 + R2.y * i.row1 + R2.z * i.row2 + float4(0, 0, 0, R2.w);
        x.r0 = r0;
        x.r1 = r1;
        x.r2 = r2;
        x.maxScale *= i.maxScale;
        x.flags = i.flags;
    }
    return x;
}

// 인스턴스 틴트 (Lit 베이스 색에 곱함). 인스턴싱이 아니거나 틴트가 없으면 1
float3 InstanceTint(uint instance)
{
#if !defined(HMS_NO_IDS) // 번호 없는 PSO 는 틴트를 쓴 적 없는 인스턴스 버퍼에만 (플러그인이 고른다) → 1
    if ((C.flags & FLAG_INSTANCED) != 0)
    {
        Instance i = Instances[instance];
        if ((i.flags & INST_TINTED) != 0)
            return float3(f16tof32(i.tintRG), f16tof32(i.tintRG >> 16), f16tof32(i.tintBA));
    }
#endif
    return float3(1.0, 1.0, 1.0);
}

// 이전 프레임 변환 (이전 렌더러 × 이전 인스턴스). 모션 벡터 패스 전용 — 정밀도 고정 불필요.
Xform LoadPrevXform(uint instance)
{
    Xform x;
    x.r0 = D.prevObjectToWorld[0];
    x.r1 = D.prevObjectToWorld[1];
    x.r2 = D.prevObjectToWorld[2];
    x.maxScale = D.maxScale;
    x.flags = 0;
    if ((C.flags & FLAG_INSTANCED) != 0)
    {
        Instance i = Instances[instance];
        float4 R0 = x.r0, R1 = x.r1, R2 = x.r2;
        x.r0 = R0.x * i.prevRow0 + R0.y * i.prevRow1 + R0.z * i.prevRow2 + float4(0, 0, 0, R0.w);
        x.r1 = R1.x * i.prevRow0 + R1.y * i.prevRow1 + R1.z * i.prevRow2 + float4(0, 0, 0, R1.w);
        x.r2 = R2.x * i.prevRow0 + R2.y * i.prevRow1 + R2.z * i.prevRow2 + float4(0, 0, 0, R2.w);
    }
    return x;
}

float3 ToWorld(Xform x, float3 p)
{
    float4 p4 = float4(p, 1.0);
    return float3(dot(x.r0, p4), dot(x.r1, p4), dot(x.r2, p4));
}

// 래스터 위치 (지터 포함 viewProj). 모션 벡터 패스는 색 패스가 쓴 깊이에 LESS_EQUAL 로 테스트하므로 두 메시 셰이더가
// 같은 값을 내야 한다 → precise 로 연산 순서와 FMA 축약을 고정 (LoadXform 의 합성도 precise).
float4 RasterPosition(Xform x, float3 p)
{
    precise float4 p4 = float4(p, 1.0);
    precise float3 wp = float3(dot(x.r0, p4), dot(x.r1, p4), dot(x.r2, p4));
    precise float4 pos = mul(C.viewProj, float4(wp, 1.0));
    return pos;
}

float3 ToWorldDir(Xform x, float3 d)
{
    return float3(dot(x.r0.xyz, d), dot(x.r1.xyz, d), dot(x.r2.xyz, d));
}

// 노멀 변환 = (M^-1)^T ∝ cofactor(M). 비균등 스케일에서도 정확하고, 음수 행렬식이면 방향을 되돌린다.
float3 ToWorldNormal(Xform x, float3 n)
{
    float3 c0 = float3(x.r0.x, x.r1.x, x.r2.x);
    float3 c1 = float3(x.r0.y, x.r1.y, x.r2.y);
    float3 c2 = float3(x.r0.z, x.r1.z, x.r2.z);
    float3 r = cross(c1, c2) * n.x + cross(c2, c0) * n.y + cross(c0, c1) * n.z;
    return dot(c0, cross(c1, c2)) < 0.0 ? -r : r;
}

float Determinant(Xform x)
{
    float3 c0 = float3(x.r0.x, x.r1.x, x.r2.x);
    float3 c1 = float3(x.r0.y, x.r1.y, x.r2.y);
    float3 c2 = float3(x.r0.z, x.r1.z, x.r2.z);
    return dot(c0, cross(c1, c2));
}

// SSAO 프리패스의 최대 선형 깊이 (PASS_FLAG_MAX_DEPTH). 그림자 패스 전용 shadowBias.x 자리를 프리패스에서 빌려 쓴다
float PrepassMaxDepth() { return D.shadowBias.x; }

bool SphereInFrustum(float3 c, float r)
{
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        if (dot(D.cullPlanes[i].xyz, c) + D.cullPlanes[i].w < -r)
            return false;
    }
    if ((C.passFlags & PASS_FLAG_MAX_DEPTH) != 0 && dot(C.viewProj[3].xyz, c) + C.viewProj[3].w - r > PrepassMaxDepth())
        return false;
    return true;
}

// 인스턴스 거리 컬링 (2026-12-01): 카메라 (D.cullCameraPos — 컬링 고정이면 고정한 위치) 에서 인스턴스 바운딩 구의 가장 가까운 점까지가
// D.instanceCullDistance 보다 멀면 (구 전체가 거리 밖) 버린다 → 거리 안에 걸친 형상은 잘리지 않는다. 카메라 회전과 무관 (구면 거리).
// 모든 패스 (색 / 모션 벡터 / SSAO 프리패스 / 그림자) 가 같은 카메라 위치로 판정 → 그려지지 않은 인스턴스는 그림자도 없다.
// frustumCulling 스위치와 별개. 0 = 끔 (인스턴싱이 아니거나 배칭 그룹이면 C# 이 0).
bool InstanceWithinCullDistance(float3 c, float r)
{
    if (D.instanceCullDistance <= 0.0)
        return true;
    float3 v = c - D.cullCameraPos;
    float limit = D.instanceCullDistance + r;
    return dot(v, v) <= limit * limit;
}

// 컬링 버퍼 안 배치의 목록: 보이는 인스턴스 instanceCount 칸, 바로 뒤 보류 instanceCount 칸. 시작은 플러그인이 정한다
// (렌더러의 컬링 버퍼 = CULL_HEADER + 2 × instanceOffset, 모아서 준비한 패스 = 그 패스의 버퍼 안 자리)
uint VisibleListBase()  { return D.cullListBase; }
uint DeferredListBase() { return D.cullListBase + C.instanceCount; }

// 2차 컬링 CS 의 입력 (1차의 보류 목록). 모아서 준비하면 (HMS_CULL_SOURCE_SRV) 2차가 따로 버퍼를 쓰므로 1차의 버퍼를 t11 로 읽는다 —
// 개수 / 목록의 위치는 컬링 CS 가 쓰지 않는 상수 두 칸에
#if defined(HMS_CULL_SOURCE_SRV)
uint DeferredCount()            { return CullIn[C.selectedMeshlet]; }
uint DeferredInstance(uint i)   { return CullIn[C.meshletOffset + i]; }
#else
uint DeferredCount()            { return CullOut[CULL_BATCHES + C.cullBatch]; }
uint DeferredInstance(uint i)   { return CullOut[DeferredListBase() + i]; }
#endif

// ---------------------------------------------------------------------------
// HiZ 오클루전 판정 (2026-11-27). HiZ mip0 = ceil(W/2) × ceil(H/2), 텍셀 = 깊이 2×2 픽셀의 최솟값 (역Z → 가장 먼 깊이),
// mip L 텍셀 = 2^(L+1) 픽셀 블록, 크기 max(1, mip0 >> L) — 남는 홀수 줄은 마지막 텍셀이 맡으므로 텍셀 좌표를 크기 − 1 로 자른다
// (MeshletHiZ.hlsl). 구 → 감싸는 AABB 8 꼭짓점 투영 → 화면 사각형 + 가장 가까운 깊이 (역Z 최댓값).
// 사각형이 2×2 텍셀 안에 드는 mip 에서 4 텍셀 최솟값 (블록의 가장 먼 가림막) 보다 더 멀면 (작으면) 완전히 가려짐 → 보수적.
// 꼭짓점이 카메라 뒤 / 근평면 근처 (w ≤ 0) 이거나 그 시점 화면 밖이면 판정하지 않는다 (보임).
// viewProj = HiZ 를 만든 깊이의 viewProj (1차 = 이전 프레임, 2차 / 판정만 = 이번 프레임 C.viewProj). 뷰포트 = 깊이 전체 (D3D: y 아래로).
// ---------------------------------------------------------------------------
bool HiZOccluded(float3 c, float r, float4x4 viewProj)
{
    const float width = float(D.hizInfo.x & 0xFFFFu), height = float(D.hizInfo.x >> 16);
    const uint mips = D.hizInfo.y & 0xFFu;
    float2 lo = float2(1e30, 1e30), hi = float2(-1e30, -1e30);
    float nearZ = 0.0;
    [unroll]
    for (uint i = 0; i < 8; ++i)
    {
        float3 p = c + r * float3((i & 1) != 0 ? 1.0 : -1.0, (i & 2) != 0 ? 1.0 : -1.0, (i & 4) != 0 ? 1.0 : -1.0);
        float4 q = mul(viewProj, float4(p, 1.0));
        if (q.w <= 1e-5)
            return false;
        float3 n = q.xyz / q.w;
        lo = min(lo, n.xy);
        hi = max(hi, n.xy);
        nearZ = max(nearZ, n.z);
    }
    // NDC → 픽셀 (연속 좌표). 화면으로 자른 뒤 비면 그 시점 화면 밖
    float2 pmin = clamp(float2(lo.x * 0.5 + 0.5, 0.5 - hi.y * 0.5) * float2(width, height), 0.0, float2(width, height));
    float2 pmax = clamp(float2(hi.x * 0.5 + 0.5, 0.5 - lo.y * 0.5) * float2(width, height), 0.0, float2(width, height));
    if (pmin.x >= pmax.x || pmin.y >= pmax.y || mips == 0)
        return false;
    // 닿는 픽셀 범위 (정수, 경계에 걸치면 다음 픽셀까지 — 보수적) → 그 폭 e 가 텍셀 2 개 안에 드는 가장 작은 mip: 2^(L+1) ≥ e
    uint2 p0 = uint2(pmin);
    uint2 p1 = min(uint2(pmax), uint2(width, height) - 1);
    uint e = max(p1.x - p0.x, p1.y - p0.y) + 1;
    uint level = e <= 2 ? 0 : firstbithigh(e - 1);
    level = min(level, mips - 1);
    uint shift = level + 1;
    uint2 last = max(((uint2(width, height) + 1) >> 1) >> level, 1u) - 1; // 이 mip 의 마지막 텍셀
    uint2 t0 = min(p0 >> shift, last), t1 = min(p1 >> shift, last);
    float occluderZ = min(min(HiZ.Load(int3(t0, level)), HiZ.Load(int3(t1.x, t0.y, level))),
                          min(HiZ.Load(int3(t0.x, t1.y, level)), HiZ.Load(int3(t1, level))));
    return nearZ < occluderZ;
}

uint HiZFlags() { return D.hizInfo.y >> 8; }

// 보류 meshlet 목록 영역의 시작과 항목 용량: AS / MS / PS 가 안 읽는 컬링 CS 용 상수 두 칸에 플러그인이 넣는다
// (1차는 그래픽스 바인딩에만, 2차는 CSHiZListArgs 에도)
uint HizListBase()     { return C.cullBatch; }
uint HizListCapacity() { return C.instanceCount; }

// ---------------------------------------------------------------------------
// Instance cull (Indirect 모드, compute): 스레드 1개 = 인스턴스 1개. 에셋 바운딩 구로 프러스텀 컬링 (+ HiZ) →
// 보이는 인스턴스 인덱스를 CullOut[VisibleListBase() + ...] 에 압축, 개수는 CullOut[cullBatch].
// 플러그인이 그 개수를 ExecuteIndirect 인자 {meshletGroups, 개수, 1} 의 Y 로 복사한다.
// HiZ (2026-11-27): 1차 (HIZ_DEFER) 는 이전 프레임 HiZ 에 가려진 인스턴스를 보류 목록 (DeferredListBase, 개수 CullOut[CULL_BATCHES + cullBatch])
// 으로, 2차 (HIZ_POST) 는 보류 목록만 이번 프레임 HiZ 로 다시 판정 (HiZ 가 무효면 전부 그린다), 판정만 (HIZ_TEST) 은 가려지면 버린다.
// ---------------------------------------------------------------------------
[numthreads(CULL_GROUP_SIZE, 1, 1)]
void CSCullInstances(uint tid : SV_DispatchThreadID)
{
    const uint hiz = HiZFlags();
    const bool post = (hiz & HIZ_POST) != 0;
    const bool defer = (hiz & HIZ_DEFER) != 0;
    const uint count = post ? min(DeferredCount(), C.instanceCount) : C.instanceCount;
    bool valid = tid < count;
    bool visible = false;
    bool occluded = false;
    bool distanceCulled = false;
    uint instance = 0;
    if (valid)
    {
        instance = post ? DeferredInstance(tid) : C.instanceOffset + tid;
        Xform x = LoadXform(instance);
        valid = (x.flags & INST_HIDDEN) == 0; // 숨긴 인스턴스는 검사 수에도 넣지 않는다 (없는 것과 같게)
        float3 c = ToWorld(x, C.assetSphere.xyz);
        float r = C.assetSphere.w * x.maxScale;
        // 거리 → 프러스텀 순 (2차 입력 = 1차가 둘 다 통과시킨 보류 목록)
        distanceCulled = valid && !post && !InstanceWithinCullDistance(c, r);
        visible = valid && !distanceCulled && (post || (C.flags & FLAG_FRUSTUM_CULL) == 0 || SphereInFrustum(c, r));
        if (visible && (hiz & HIZ_TEST) != 0 && HiZOccluded(c, r, defer ? D.nonJitteredViewProj : C.viewProj))
        {
            visible = false;
            occluded = true;
        }
    }

    // 웨이브 단위 압축: 웨이브마다 원자 연산 1회
    uint waveVisible = WaveActiveCountBits(visible);
    uint base = 0;
    if (WaveIsFirstLane() && waveVisible > 0)
        InterlockedAdd(CullOut[C.cullBatch], waveVisible, base);
    base = WaveReadLaneFirst(base);
    if (visible)
        CullOut[VisibleListBase() + base + WavePrefixCountBits(visible)] = instance;

    // 1차: 가려진 인스턴스 → 보류 목록 (2차가 이번 프레임 HiZ 로 다시 본다)
    uint waveOccluded = WaveActiveCountBits(occluded);
    if (defer && waveOccluded > 0)
    {
        uint dbase = 0;
        if (WaveIsFirstLane())
            InterlockedAdd(CullOut[CULL_BATCHES + C.cullBatch], waveOccluded, dbase);
        dbase = WaveReadLaneFirst(dbase);
        if (occluded)
            CullOut[DeferredListBase() + dbase + WavePrefixCountBits(occluded)] = instance;
    }

    uint waveTested = WaveActiveCountBits(valid); // 웨이브 연산은 분기 밖에서 (첫 레인만 활성인 분기 안이면 1 개만 센다)
    uint waveDistance = WaveActiveCountBits(distanceCulled);
    if ((C.flags & FLAG_STATS) != 0 && WaveIsFirstLane())
    {
        if (post)
        {
            // 되살린 인스턴스: 1차가 컬링으로 센 것에서 뺀다 (uint 모듈러 합 — 최종 값은 음수가 아님)
            if (waveVisible > 0)
            {
                InterlockedAdd(Stats[9], waveVisible);
                InterlockedAdd(Stats[7], 0u - waveVisible);
            }
        }
        else
        {
            if (waveTested > 0)
            {
                InterlockedAdd(Stats[6], waveTested);
                InterlockedAdd(Stats[7], waveTested - waveVisible);
            }
            if (waveOccluded > 0)
                InterlockedAdd(Stats[8], waveOccluded);
            if (waveDistance > 0)
                InterlockedAdd(Stats[11], waveDistance);
        }
    }
}

// ---------------------------------------------------------------------------
// Amplification: 스레드 1개 = meshlet 1개. 프러스텀 → 노멀 콘(백페이스) 컬링 후 보이는 것만 MS 로.
// 웨이브 크기에 의존하지 않도록 groupshared 원자 카운터로 압축한다.
// 양면 머티리얼 서브메시는 C# 이 FLAG_CONE_CULL 을 끈다.
// 그룹 = (meshlet 그룹 gid.x, 인스턴스 gid.y). Direct 모드는 인스턴스 구 컬링도 여기서 (컬링되면 그룹 전체가 0 개 출력).
// ---------------------------------------------------------------------------
// 투영 오차 / τ (1 이하 = 충분히 정밀). 오차 구를 인스턴스 변환으로 월드로 (반지름·오차 × 최대 축 스케일 — 비균등 스케일이면 보수적).
// 자식의 parent 와 부모의 self 는 같은 값이 저장되어 있으므로 precise 로 같은 연산 순서를 강제해 한쪽만 참이 되게 한다.
float LodProject(Xform x, float4 sphere, float error)
{
    if (error >= LOD_TERMINAL_ERROR)
        return LOD_TERMINAL_ERROR;
    precise float3 c = ToWorld(x, sphere.xyz);
    precise float r = sphere.w * x.maxScale;
    precise float d = (D.lodFlags & LOD_FLAG_ORTHO) != 0 ? 1.0 : max(length(c - D.lodCameraPos) - r, D.lodNear);
    precise float e = error * x.maxScale * D.lodScale / d;
    return e;
}

bool LodSelected(Xform x, uint m)
{
    MeshletLodData l = Lods[m];
    if ((D.lodFlags & LOD_FLAG_FORCE_LEVEL) != 0)
    {
        uint level = D.lodFlags & 0xFFu;
        return l.level == level || (l.level < level && l.parentError >= LOD_TERMINAL_ERROR);
    }
    return LodProject(x, l.self, l.selfError) <= 1.0 && LodProject(x, l.parent, l.parentError) > 1.0;
}

// ---------------------------------------------------------------------------
// LOD 크로스페이드 (2026-12-01). 픽셀 디더 k (0..N−1) 마다 임계 τ_k = τ_e · 2^(−w·(k+0.5)/N) (τ_e ~ τ_e·2^−w. τ_e = lodScale 이 나타내는
// τ — C# 이 구간 위치를 정한다, 기본 τ_e = τ·2^w).
// 픽셀 k 에서 meshlet 이 보인다 ⇔ 투영(self) ≤ τ_k < 투영(parent) → 픽셀마다 하나의 크랙 없는 컷 (자식의 parent 와 부모의 self 가 같은 값이라
// 같은 픽셀에서 정확히 한쪽만). 정수로 바꾼 판정: K(E) = τ_k ≥ E 인 가장 큰 k = clamp(floor(−log2(E/τ)·N/w − 0.5), −1, N−1),
// 보인다 ⇔ K(parent) < k ≤ K(self). AS 는 K(parent) < K(self) 인 meshlet (구간과 겹치는 것) 을 모두 내보낸다.
// 구간이 [0, N−1] 전체 (페이드 중이 아님) 면 페이드 정보 0 → PS 가 디더 없이 그린다.
// ---------------------------------------------------------------------------
#define LOD_FADE_LEVELS 2048u   // 디더 단계 (11 bit) — LodFadeDither 의 >> 21 과 같아야 한다

int LodFadeK(float projected) // projected = 투영 오차 / τ (LodProject)
{
    if (projected <= 0.0)
        return int(LOD_FADE_LEVELS) - 1;   // 원본 meshlet (self 오차 0): 모든 k 에서 self 조건 참
    if (projected >= LOD_TERMINAL_ERROR)
        return -1;                         // 말단 (더 거친 버전 없음): 모든 k 에서 parent 조건 참
    precise float k = floor(-log2(projected) * D.lodFadeScale - 0.5);
    return int(clamp(k, -1.0, float(LOD_FADE_LEVELS - 1u)));
}

// 페이드 정보 24 bit: lo = K(parent) + 1 (0..N, bit 0..11), hiInv = N − 1 − K(self) (0..N−1, bit 12..23). 0 = 모든 k 에서 보임 (디더 없음)
uint LodFadePack(int kParent, int kSelf)
{
    return uint(kParent + 1) | (uint(int(LOD_FADE_LEVELS) - 1 - kSelf) << 12);
}

// 픽셀 디더 0..N−1: R2 수열 (Roberts, 플라스틱 수) frac(0.7548776662·x + 0.5698402910·y) 의 32 bit 고정소수점 — 정수 연산이라
// 색 / SSAO 프리패스 / 모션 벡터 / 그림자 PS 가 같은 픽셀에서 비트 단위로 같은 값 (패스끼리 컷이 어긋나지 않는다)
uint LodFadeDither(float2 pixel)
{
    if (D.lodFadeDither != 0u)
        return D.lodFadeDither - 1u;
    uint2 p = uint2(pixel);
    return (p.x * 3242174889u + p.y * 2447445414u) >> 21;
}

bool LodFadeVisible(uint fade, float2 pixel)
{
    if (fade == 0u)
        return true;
    uint k = LodFadeDither(pixel);
    return k >= (fade & 0xFFFu) && (LOD_FADE_LEVELS - 1u - k) >= (fade >> 12);
}

// 알파 테스트 PSO 의 PS 가 맨 앞에서 부른다 (페이드 중인 meshlet 의 이 픽셀이 다른 레벨 몫이면 버림)
void LodFadeClip(uint fade, float2 pixel)
{
    if (!LodFadeVisible(fade, pixel))
        discard;
}

// 알파 테스트 PSO 의 머티리얼 알파 클립 여부: 크로스페이드만 켠 불투명 머티리얼도 알파 테스트 PSO 를 쓰므로 C# 이 머티리얼 클립일 때만 MAT_ALPHA_CLIP
bool MaterialAlphaClip() { return (D.materialFlags & MAT_ALPHA_CLIP) != 0; }

bool LodFadeActive() { return D.lodFadeScale > 0.0 && (D.lodFlags & LOD_FLAG_FORCE_LEVEL) == 0; }

// ---------------------------------------------------------------------------
// M8-4 계층 컬링 (2026-11-27): LOD 청크 = 같은 그룹(= 같은 parent)의 연속 meshlet ≤ 32 개. Lods[lodChunkOffset + i] 에 MeshletLodData 로:
//   parent / parentError = 그룹 오차 구 (멤버 모두 같음), self = 멤버 self 중심들을 감싸는 구 (중심 C, 반지름 R = max|c_m − C|),
//   selfError = 멤버 selfError 최솟값, level = 첫 meshlet (전역 인덱스), pad = 개수 | 그룹 깊이 << 8.
// 청크를 버린다 ⇔ 어떤 멤버도 LodSelected 가 참일 수 없음:
//   (a) 투영(parent) ≤ 1 → 모든 멤버의 parent 조건 거짓 (meshlet 판정과 같은 값)
//   (b) 투영(self) 의 하한 > 1 → 모든 멤버의 self 조건 거짓. 하한 = minSelfError × s × L / max(|C − cam| + R × s, near)
//       (멤버 거리 max(|c_m − cam| − r_m s, near) ≤ max(|C − cam| + R s, near) — 변환이 회전·스케일 (열이 직교) 이라는 가정은 기존 컬링과 같음)
// 둘 다 LOD_CHUNK_MARGIN 만큼 관대하게 → 청크를 남겼는데 멤버가 다 떨어지는 것은 괜찮지만 그 반대 (크랙) 는 없다.
// ---------------------------------------------------------------------------
bool LodChunkKeep(Xform x, MeshletLodData ch)
{
    const uint depth = (ch.pad >> 8) & 0xFFu;
    if ((D.lodFlags & LOD_FLAG_FORCE_LEVEL) != 0)
    {
        uint level = D.lodFlags & 0xFFu;
        return depth == level || (depth < level && ch.parentError >= LOD_TERMINAL_ERROR);
    }
    // 크로스페이드: 멤버가 그려지려면 K(parent) ≤ N−2 ⇒ 투영(parent) > 2^−w (= lodFadeMin) — 구간 아래 끝까지 남긴다 (self 판정은 그대로: K(self) ≥ 0 ⇒ ≤ 1)
    const float parentLimit = LodFadeActive() ? D.lodFadeMin * (1.0 - LOD_CHUNK_MARGIN) : 1.0 - LOD_CHUNK_MARGIN;
    if (LodProject(x, ch.parent, ch.parentError) <= parentLimit)
        return false;
    if (ch.selfError > 0.0)
    {
        float3 c = ToWorld(x, ch.self.xyz);
        float d = (D.lodFlags & LOD_FLAG_ORTHO) != 0 ? 1.0 : max(length(c - D.lodCameraPos) + ch.self.w * x.maxScale, D.lodNear);
        float lowerBound = ch.selfError * x.maxScale * D.lodScale / d;
        if (lowerBound > 1.0 + LOD_CHUNK_MARGIN)
            return false;
    }
    return true;
}

// 청크 컬링 (compute, Indirect 배치의 서브메시마다): 그룹 1개 = 보이는 인스턴스 슬롯 1개, 64 청크씩 돌며 남는 청크를 작업 목록에.
// 한 인스턴스의 청크는 청크 순서 (= meshlet 순서) 대로 기록한다 (64 개 단위로 원자 예약 + 그룹 안 비트마스크 접두합) →
// AS 그룹 순서 = 평평한 판정과 같은 meshlet 순서 → 같은 깊이로 겹치는 삼각형도 같은 결과 (원자 순서에 맡기면 실행마다 1 px 씩 달랐다).
// 디스패치 = (instanceCount, 1, 1). 보이는 인스턴스 수는 CSCullInstances 의 카운터.
groupshared uint gs_ChunkMask[2];
groupshared uint gs_ChunkBase;
[numthreads(CULL_GROUP_SIZE, 1, 1)]
void CSCullLodChunks(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    const uint slot = gid.y * DISPATCH_ROW + gid.x;
    if (slot >= CullOut[C.cullBatch])
        return; // 그룹 전체가 같은 값 → 아래 배리어 전에 함께 나간다
    const uint instance = CullOut[VisibleListBase() + slot];
    const Xform x = LoadXform(instance);
    for (uint first = 0; first < D.lodChunkCount; first += CULL_GROUP_SIZE)
    {
        uint chunk = first + gtid;
        bool keep = chunk < D.lodChunkCount && LodChunkKeep(x, Lods[D.lodChunkOffset + chunk]);
        if (gtid < 2)
            gs_ChunkMask[gtid] = 0;
        GroupMemoryBarrierWithGroupSync();
        if (keep)
            InterlockedOr(gs_ChunkMask[gtid >> 5], 1u << (gtid & 31));
        GroupMemoryBarrierWithGroupSync();
        uint lo = gs_ChunkMask[0], hi = gs_ChunkMask[1];
        uint total = countbits(lo) + countbits(hi);
        if (gtid == 0)
        {
            uint base = 0;
            if (total > 0)
                InterlockedAdd(CullOut[D.lodWorkBase + 3], total, base);
            gs_ChunkBase = base;
        }
        GroupMemoryBarrierWithGroupSync();
        if (keep)
        {
            uint prefix = gtid < 32 ? countbits(lo & ((1u << gtid) - 1u)) : countbits(lo) + countbits(hi & ((1u << (gtid - 32)) - 1u));
            uint index = gs_ChunkBase + prefix;
            if (index < D.lodWorkCapacity)
            {
                CullOut[D.lodWorkBase + 4 + 2 * index] = slot;
                CullOut[D.lodWorkBase + 5 + 2 * index] = D.lodChunkOffset + chunk;
            }
        }
        GroupMemoryBarrierWithGroupSync(); // 다음 반복이 마스크 / 기준을 덮어쓰기 전에
    }
}

// 청크 작업 개수 → ExecuteIndirect(DISPATCH_MESH) 인자 {min(n, 65535), ceil(n / 65535), 1}
[numthreads(1, 1, 1)]
void CSLodChunkArgs()
{
    uint n = min(CullOut[D.lodWorkBase + 3], D.lodWorkCapacity);
    CullOut[D.lodWorkBase + 0] = min(n, (uint)DISPATCH_ROW);
    CullOut[D.lodWorkBase + 1] = (n + DISPATCH_ROW - 1) / DISPATCH_ROW;
    CullOut[D.lodWorkBase + 2] = 1;
}

// 보류 meshlet 목록의 항목 수 → ExecuteIndirect(DISPATCH_MESH) 인자 (CSLodChunkArgs 와 같은 접기)
[numthreads(1, 1, 1)]
void CSHiZListArgs()
{
    uint n = min(CullOut[HizListBase() + 3], HizListCapacity());
    CullOut[HizListBase() + 0] = min(n, (uint)DISPATCH_ROW);
    CullOut[HizListBase() + 1] = (n + DISPATCH_ROW - 1) / DISPATCH_ROW;
    CullOut[HizListBase() + 2] = 1;
}

// ---------------------------------------------------------------------------
// 모아서 준비 (2026-12-25, UnityMeshShader.cpp PrepareDraws): 한 패스의 Indirect 드로우를 그리기 전에 한꺼번에 컬링한다.
//   0 으로 (CSPrepareClear) → 인스턴스 컬링 (CSCullInstances) → 청크 컬링 (CSCullLodChunks) → 인자 (CSPrepareArgs), 단계 사이에만 배리어.
// t11 = 드로우 표 (업로드 버퍼), 드로우마다 uint 4 개:
//   [0] 인자 위치 (CullOut 안: 인자 3 칸 + 개수 1 칸 + 항목들)   [1] 보이는 인스턴스 수의 위치
//   [2] 평평한 판정의 X (meshlet 그룹 수), 0 = 보류 meshlet 목록   [3] 항목 용량 (0 = 청크 작업 목록 없음)
// 상수: instanceOffset = 표에서 이 디스패치의 첫 칸, instanceCount = 드로우 수, cullBatch = 0 으로 지울 앞부분 카운터 수
// ---------------------------------------------------------------------------
uint PrepareEntry(uint i, uint field) { return CullIn[C.instanceOffset + 4 * i + field]; }

[numthreads(CULL_GROUP_SIZE, 1, 1)]
void CSPrepareClear(uint tid : SV_DispatchThreadID)
{
    if (tid < C.cullBatch)
        CullOut[tid] = 0;
    if (tid < C.instanceCount)
        CullOut[PrepareEntry(tid, 0) + 3] = 0;
}

[numthreads(CULL_GROUP_SIZE, 1, 1)]
void CSPrepareArgs(uint tid : SV_DispatchThreadID)
{
    if (tid >= C.instanceCount)
        return;
    const uint at = PrepareEntry(tid, 0), groups = PrepareEntry(tid, 2), capacity = PrepareEntry(tid, 3);
    uint n = CullOut[at + 3];
    uint3 args;
    if (groups != 0 && (capacity == 0 || n > capacity))
        args = uint3(groups, CullOut[PrepareEntry(tid, 1)], 1); // 청크 작업 목록이 없거나 넘쳤다 → 모든 meshlet 을 AS 가 판정 (ASMeshlet 도 같은 조건)
    else
    {
        n = min(n, capacity);
        args = uint3(min(n, (uint)DISPATCH_ROW), (n + DISPATCH_ROW - 1) / DISPATCH_ROW, 1); // CSLodChunkArgs 와 같은 접기
    }
    CullOut[at + 0] = args.x;
    CullOut[at + 1] = args.y;
    CullOut[at + 2] = args.z;
}

struct Payload
{
    uint instance;
    uint meshlets[AS_GROUP_SIZE];
    uint fade[AS_GROUP_SIZE];      // LOD 크로스페이드 정보 (LodFadePack, 0 = 디더 없음 / 크로스페이드 끔) — MS 가 삼각형 속성으로
};

groupshared Payload s_Payload;
groupshared uint s_Visible;
groupshared uint s_FrustumCulled;
groupshared uint s_ConeCulled;
groupshared uint s_LodSelected; // LOD 켬: 이 그룹에서 LOD 판정을 통과한 meshlet 수 (통계 tested)
groupshared uint s_OccCulled;   // HiZ 에 가려진 meshlet 수 (2026-11-27)
groupshared uint s_DeferMask;   // 1차에서 보류할 meshlet (bit = 그룹 안 번호)
groupshared uint s_DeferFull;   // 보류 meshlet 목록이 가득 찼다 → 이 그룹은 바로 그린다

void EmitMeshlet(uint meshlet, uint fadeBits)
{
    uint slot;
    InterlockedAdd(s_Visible, 1, slot);
    s_Payload.meshlets[slot] = meshlet;
    s_Payload.fade[slot] = fadeBits;
}

[numthreads(AS_GROUP_SIZE, 1, 1)]
void ASMeshlet(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    if (gtid == 0)
    {
        s_Visible = 0;
        s_FrustumCulled = 0;
        s_ConeCulled = 0;
        s_LodSelected = 0;
        s_OccCulled = 0;
        s_DeferMask = 0;
        s_DeferFull = 0;
    }
    GroupMemoryBarrierWithGroupSync();
    const bool lod = D.lodScale > 0.0 || (D.lodFlags & LOD_FLAG_FORCE_LEVEL) != 0;

    const bool instanced = (C.flags & FLAG_INSTANCED) != 0;
    const bool indirect = instanced && (C.flags & FLAG_INDIRECT) != 0;
    // HiZ meshlet 판정: 이번 프레임 HiZ (2차 / 판정만) 면 가려진 것을 버리고, 이전 프레임 HiZ (1차) 면 보류 meshlet 목록이 있을 때만 판정한다
    const uint hiz = HiZFlags();
    const bool hizList = (hiz & HIZ_LIST) != 0;
    const bool hizDefer = (hiz & HIZ_DEFER_MESHLET) != 0;
    const bool hizMeshlet = hizDefer || (hiz & (HIZ_TEST | HIZ_DEFER)) == HIZ_TEST;
    // M8-4: 청크 작업 목록 모드 — 그룹 1개 = 작업 1개 (보이는 인스턴스 슬롯, 청크) → 청크의 meshlet ≤ 32 개
    // 작업 목록이 용량을 넘었으면 인자가 평평한 디스패치다 (모아서 준비한 패스만 — CSPrepareArgs) → 모든 meshlet 을 여기서 판정
    const bool chunkList = !hizList && indirect && lod && (D.lodFlags & LOD_FLAG_CHUNKS) != 0;
    const uint chunkItems = chunkList ? CullIn[D.lodWorkBase + 3] : 0;
    const bool chunked = chunkList && chunkItems <= D.lodWorkCapacity;
    uint instance = 0;
    uint meshletIndex = 0;  // 이 스레드의 meshlet (전역)
    bool inRange = false;   // 디스패치 범위 안의 meshlet 인가
    uint groupMeshlets = 0; // 이 그룹이 맡은 meshlet 수 (LOD 끔일 때 통계 tested)
    if (hizList)
    {
        uint item = gid.y * DISPATCH_ROW + gid.x;
        bool itemValid = item < min(CullIn[HizListBase() + 3], HizListCapacity());
        uint at = HizListBase() + 4 + HIZ_LIST_ITEM * item;
        uint mask = 0;
        if (itemValid)
        {
            instance = CullIn[at];
            meshletIndex = CullIn[at + 1] + gtid;
            mask = CullIn[at + 2];
        }
        inRange = (mask >> gtid) & 1u;
    }
    else if (chunked)
    {
        uint item = gid.y * DISPATCH_ROW + gid.x;
        bool itemValid = item < chunkItems;
        uint slot = itemValid ? CullIn[D.lodWorkBase + 4 + 2 * item] : 0;
        uint chunk = itemValid ? CullIn[D.lodWorkBase + 5 + 2 * item] : 0;
        instance = CullIn[VisibleListBase() + slot];
        MeshletLodData ch = Lods[chunk];
        groupMeshlets = itemValid ? (ch.pad & 0xFFu) : 0;
        meshletIndex = ch.level + gtid;
        inRange = gtid < groupMeshlets;
    }
    else
    {
        if (indirect)
            instance = CullIn[VisibleListBase() + gid.y];
        else if (instanced)
            instance = C.instanceOffset + gid.y;
        uint local = gid.x * AS_GROUP_SIZE + gtid;
        meshletIndex = C.meshletOffset + local;
        inRange = local < C.meshletCount;
        groupMeshlets = min(AS_GROUP_SIZE, C.meshletCount - gid.x * AS_GROUP_SIZE);
    }
    Xform x = LoadXform(instance);

    // Direct 모드 인스턴스 컬링 (그룹 내 모든 스레드가 같은 결과): 거리 → 프러스텀 (CSCullInstances 와 같은 판정).
    // Indirect 는 CSCullInstances 가 이미 걸렀다. 숨긴 인스턴스 (INST_HIDDEN) 는 그룹 전체가 0 개 출력, 통계에도 넣지 않는다.
    const bool hidden = (x.flags & INST_HIDDEN) != 0;
    bool instanceVisible = !hidden;
    bool distanceCulled = false;
    if (instanceVisible && instanced && !indirect && !hizList)
    {
        float3 ic = ToWorld(x, C.assetSphere.xyz);
        float ir = C.assetSphere.w * x.maxScale;
        distanceCulled = !InstanceWithinCullDistance(ic, ir);
        instanceVisible = !distanceCulled && ((C.flags & FLAG_FRUSTUM_CULL) == 0 || SphereInFrustum(ic, ir));
    }

    // LOD (M8-2): 서브메시의 모든 레벨 meshlet 을 평평하게 검사 (청크 모드면 청크 컬링을 통과한 청크의 멤버만) —
    // 이 시점의 컷에 든 meshlet 만 컬링 단계로. 크로스페이드 (2026-12-01): 페이드 구간과 겹치는 meshlet 모두 + 페이드 정보
    bool lodOk;
    uint fadeBits = 0;
    if (lod && LodFadeActive())
    {
        lodOk = false;
        if (instanceVisible && inRange)
        {
            MeshletLodData l = Lods[meshletIndex];
            int kSelf = LodFadeK(LodProject(x, l.self, l.selfError));
            int kParent = LodFadeK(LodProject(x, l.parent, l.parentError));
            lodOk = kParent < kSelf;
            fadeBits = LodFadePack(kParent, kSelf);
        }
    }
    else
        lodOk = instanceVisible && inRange && (!lod || hizList || LodSelected(x, meshletIndex));
    if (lod && lodOk)
        InterlockedAdd(s_LodSelected, 1);
    bool deferred = false;
    if (lodOk)
    {
        uint m = meshletIndex;
        MeshletBounds b = Bounds[m];
        float3 center = ToWorld(x, b.center);
        float radius = b.radius * x.maxScale;

        bool inFrustum = hizList || (C.flags & FLAG_FRUSTUM_CULL) == 0 || SphereInFrustum(center, radius);
        bool frontFacing = true;
        if (!hizList && inFrustum && (C.flags & FLAG_CONE_CULL) != 0 && b.coneCutoff < 1.0)
        {
            // meshoptimizer 와 같은 판정: dot(normalize(apex - camera), axis) >= cutoff 이면 전부 뒷면
            float3 apex = ToWorld(x, b.coneApex);
            float3 axis = normalize(ToWorldDir(x, b.coneAxis));
            frontFacing = dot(normalize(apex - D.cullCameraPos), axis) < b.coneCutoff;
        }
        else if (!hizList && inFrustum && (C.passFlags & PASS_FLAG_LIGHT_CONE_CULL) != 0 && b.coneCutoff < 1.0)
        {
            // 정사영(방향광)판: 보는 방향 = 빛이 진행하는 방향 -L. meshoptimizer 의 정사영 판정 dot(view, axis) >= cutoff
            float3 axis = normalize(ToWorldDir(x, b.coneAxis));
            frontFacing = dot(-D.mainLightDir, axis) < b.coneCutoff;
        }

        if (!inFrustum)
            InterlockedAdd(s_FrustumCulled, 1);
        else if (!frontFacing)
            InterlockedAdd(s_ConeCulled, 1);
        else
        {
            bool occluded = hizMeshlet && HiZOccluded(center, radius, hizDefer ? D.nonJitteredViewProj : C.viewProj);
            if (!occluded)
                EmitMeshlet(m, fadeBits);
            else
            {
                InterlockedAdd(s_OccCulled, 1);
                deferred = hizDefer;
                if (deferred)
                    InterlockedOr(s_DeferMask, 1u << gtid);
            }
        }
    }
    if (gtid == 0)
        s_Payload.instance = instance;
    GroupMemoryBarrierWithGroupSync();

    if (hizDefer)
    {
        if (gtid == 0 && s_DeferMask != 0)
        {
            uint item;
            InterlockedAdd(CullOut[HizListBase() + 3], 1, item);
            if (item < HizListCapacity())
            {
                uint at = HizListBase() + 4 + HIZ_LIST_ITEM * item;
                CullOut[at] = instance;
                CullOut[at + 1] = meshletIndex; // 스레드 0 = 그룹의 첫 meshlet
                CullOut[at + 2] = s_DeferMask;
            }
            else
            {
                s_DeferFull = 1;
                s_OccCulled = 0;
            }
        }
        GroupMemoryBarrierWithGroupSync();
        if (deferred && s_DeferFull != 0)
            EmitMeshlet(meshletIndex, fadeBits);
        GroupMemoryBarrierWithGroupSync();
    }

    if (gtid == 0 && (C.flags & FLAG_STATS) != 0)
    {
        // 보류 meshlet 목록 (2차): 1차가 이미 센 것이라 되살린 만큼 "가려짐" 에서 그림으로 옮긴다 (uint 모듈러 합 — 최종 값은 음수가 아님)
        if (hizList)
        {
            InterlockedAdd(Stats[3], s_Visible);
            InterlockedAdd(Stats[10], 0u - s_Visible);
        }
        // meshlet 통계는 인스턴스 컬링을 통과한 것만 센다 (Direct/Indirect 결과가 같도록)
        else if (instanceVisible)
        {
            // LOD 켬: tested = 이 시점의 컷에 든 meshlet 수 (레벨 전체가 아니라)
            uint tested = lod ? s_LodSelected : groupMeshlets;
            InterlockedAdd(Stats[0], tested);
            InterlockedAdd(Stats[1], s_FrustumCulled);
            InterlockedAdd(Stats[2], s_ConeCulled);
            InterlockedAdd(Stats[3], s_Visible);
            if (s_OccCulled > 0)
                InterlockedAdd(Stats[10], s_OccCulled);
        }
        if (instanced && !indirect && !hizList && !hidden && gid.x == 0 && (C.flags & FLAG_INSTANCE_STATS) != 0)
        {
            InterlockedAdd(Stats[6], 1);
            if (!instanceVisible)
                InterlockedAdd(Stats[7], 1);
            if (distanceCulled)
                InterlockedAdd(Stats[11], 1);
        }
    }
#if defined(HMS_DIAG_AS_NO_MESH)
    // 처리량 진단 (2026-12-02, MeshletPerfDiag.hlsl): AS 와 컬링만 돌리고 MS 그룹은 띄우지 않는다
    DispatchMesh(0, 1, 1, s_Payload);
#else
    DispatchMesh(s_Visible, 1, 1, s_Payload);
#endif
}

// ---------------------------------------------------------------------------
// Mesh: 그룹 1개 = meshlet 1개 (최대 128 정점 / 128 삼각형)
// ---------------------------------------------------------------------------
// MS → PS 정점 속성 (2026-12-03 정점 출력 줄이기): 위치 + 3 행. 색 패스 시간의 약 2/3 가 MS 정점 출력이라
// (Docs/CG-DEV-Study/Meshlet/ms-throughput-diagnosis.md) 예전 6 행 (uv 한 행, meshlet / 인스턴스 번호 한 행) 을 줄였다:
// uv 는 노멀 / 월드 위치의 w 로, 번호는 삼각형 속성 (PrimitiveOut — 삼각형 번호와 같은 행이라 행 수는 그대로) 으로.
// 보간 방식이 같은 성분끼리라 PS 가 받는 값은 예전과 같다. PS 는 UnpackVaryings 로 VertexOut 을 만들어 쓴다.
// HMS_NO_IDS (MS / PS 를 함께 그 정의로 컴파일한 PSO, 2026-12-03): 번호를 아예 내보내지 않는다 (삼각형 속성 = 삼각형 번호만).
// 삼각형 속성은 MAX_PRIMS (128) 칸이라 번호 두 개가 정점 출력 한 행보다 비싸다 — 측정: Gate 2,500 overview 128 선언 13.9 → 11.9 ms.
// 플러그인은 PS 가 번호를 쓰지 않는 드로우 (C# k_DrawFlagNoIds: 표준 셰이더 Lit 색 / SSAO 프리패스, 정점 색 · 하이라이트 없음,
// 인스턴스 틴트를 쓴 적 없는 버퍼) 의 URP Lit / 깊이-노멀 PSO 에만 쓴다. 이때 VertexOut.meshlet / instance = 0, 인스턴스 틴트 = 1.
struct MeshletVaryings
{
    float4 pos       : SV_Position;
    float4 normalU   : NORMAL;      // xyz 월드 노멀, w = uv.x
#if !defined(HMS_NO_TANGENT)
    float4 tangent   : TANGENT;     // xyz 월드, w 부호 (unity_WorldTransformParams.w 반영)
#endif
    float4 worldPosV : WORLDPOS;    // xyz 월드 위치, w = uv.y
};

// PS 안의 정점 값 (MeshletVaryings + 삼각형 속성의 번호를 푼 것 — 셰이더 입출력 아님)
struct VertexOut
{
    float4 pos;
    float3 normal;
    float4 tangent;
    float3 worldPos;
    float2 uv;
    uint meshlet;
    uint instance;
};

struct PrimitiveOut
{
    uint triIndex : TRIANGLE_ID;   // bit 0..7 meshlet 안 삼각형 번호 (PrimTriangle), bit 8..31 LOD 크로스페이드 정보 (PrimLodFade, 2026-12-01)
#if !defined(HMS_NO_IDS)
    uint meshlet  : MESHLET_ID;    // 2026-12-03 정점 속성에서 옮김 (삼각형 속성 한 행에 셋)
    uint instance : INSTANCE_ID;
#endif
};

VertexOut UnpackVaryings(MeshletVaryings a, PrimitiveOut prim)
{
    VertexOut v;
    v.pos = a.pos;
    v.normal = a.normalU.xyz;
#if defined(HMS_NO_TANGENT)
    v.tangent = float4(0.0, 0.0, 0.0, 1.0); // 이 PSO 의 머티리얼은 탄젠트를 쓰지 않는다 (MESHLET_SURFACE_FLAGS)
#else
    v.tangent = a.tangent;
#endif
    v.worldPos = a.worldPosV.xyz;
    v.uv = float2(a.normalU.w, a.worldPosV.w);
#if defined(HMS_NO_IDS)
    v.meshlet = 0;
    v.instance = 0;
#else
    v.meshlet = prim.meshlet;
    v.instance = prim.instance;
#endif
    return v;
}

uint PrimTriangle(PrimitiveOut prim) { return prim.triIndex & 0xFFu; }
uint PrimLodFade(PrimitiveOut prim)  { return prim.triIndex >> 8; }

// PS 진입점의 삼각형 속성 입력: HMS_LEAN 이면 입력이 없고 (MS 도 내보내지 않는다) prim = 0 → LodFadeClip 은 아무것도 버리지 않는다
// (크로스페이드가 켜진 드로우와, 삼각형 번호를 읽는 커스텀 셰이더 / 정점 색 / 디버그 뷰는 HMS_LEAN PSO 를 쓰지 않는다)
#if defined(HMS_LEAN)
#define MESHLET_PRIM_INPUT
#define MESHLET_PRIM_DEFAULT PrimitiveOut prim = (PrimitiveOut)0;
#else
#define MESHLET_PRIM_INPUT PrimitiveOut prim,
#define MESHLET_PRIM_DEFAULT
#endif

// 모션 벡터 / 그림자 MS 의 삼각형 속성 (2026-12-01): LOD 크로스페이드 정보만 (알파 테스트 PS 가 LodFadeClip)
struct LodFadePrimitive
{
    uint lodFade : LOD_FADE;
};
// 그 PS 들의 입력 / 판정. HMS_NO_FADE 면 삼각형 속성이 없다 (크로스페이드가 꺼진 드로우의 페이드 정보는 늘 0 = 모두 보임)
#if defined(HMS_NO_FADE)
#define MESHLET_FADE_INPUT
#define MESHLET_FADE_CLIP(pixel)
#else
#define MESHLET_FADE_INPUT , LodFadePrimitive prim
#define MESHLET_FADE_CLIP(pixel) LodFadeClip(prim.lodFade, pixel);
#endif

// 정점 하나의 MS 출력 (MSMeshlet 과 진단 MS 공통)
MeshletVaryings MeshletVertexVaryings(Xform x, Vertex v)
{
    float3 n = ToWorldNormal(x, v.normal);
    float len = length(n);
#if !defined(HMS_NO_TANGENT)
    float3 t = ToWorldDir(x, v.tangent.xyz);
    float tlen = length(t);
#endif
    float3 wp = ToWorld(x, v.position);
#if !defined(HMS_NO_TANGENT)
    // 음수 스케일이면 바이탄젠트 방향이 뒤집힌다 (URP GetOddNegativeScale)
    float oddNegative = Determinant(x) < 0.0 ? -1.0 : 1.0;
#endif

    MeshletVaryings o;
    o.pos = RasterPosition(x, v.position);
    o.normalU = float4(len > 1e-8 ? n / len : float3(0, 1, 0), v.uv.x);
#if !defined(HMS_NO_TANGENT)
    o.tangent = float4(tlen > 1e-8 ? t / tlen : float3(0, 0, 0), (v.tangent.w < 0.0 ? -1.0 : 1.0) * oddNegative);
#endif
    o.worldPosV = float4(wp, v.uv.y);
    return o;
}

// 삼각형 하나의 MS 출력 (인덱스 + 삼각형 속성)
PrimitiveOut MeshletPrimitive(uint gtid, uint fade, uint m, uint instance)
{
    PrimitiveOut po;
    po.triIndex = gtid | (fade << 8);
#if !defined(HMS_NO_IDS)
    po.meshlet = m;
    po.instance = instance;
#endif
    return po;
}

uint3 MeshletTriangle(Meshlet ml, uint gtid)
{
    uint packed = MeshletTriangles[ml.triangleOffset + gtid];
    return uint3(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF);
}

// MS 의 출력 수 (정점, 삼각형). 64 선언 변형 (MAX_VERTS 64) 은 C# 이 드로우의 meshlet 이 모두 정점 64 이하일 때만 고른다
// (k_DrawFlagSmallMeshlets — 색 / 깊이-노멀 2026-12-03, 그림자 / 모션 같은 날 2 단계). 어긋나면 범위 밖 출력 대신 그리지 않는다
uint2 MeshletOutputCounts(Meshlet ml)
{
#if MAX_VERTS < 128
    if (ml.vertexCount > MAX_VERTS)
        return uint2(0, 0);
#endif
    return uint2(ml.vertexCount, ml.triangleCount);
}

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSMeshlet(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
               in payload Payload p,
               out vertices MeshletVaryings verts[MAX_VERTS],
               out indices uint3 tris[MAX_PRIMS]
#if !defined(HMS_LEAN)
               , out primitives PrimitiveOut prims[MAX_PRIMS]
#endif
               )
{
    uint m = p.meshlets[gid];
    Meshlet ml = LoadMeshlet(m);
    uint2 counts = MeshletOutputCounts(ml);
    SetMeshOutputCounts(counts.x, counts.y);

    if (gtid < counts.x)
        verts[gtid] = MeshletVertexVaryings(LoadXform(p.instance), LoadVertex(ml, gtid));
    if (gtid < counts.y)
    {
        tris[gtid] = MeshletTriangle(ml, gtid);
#if !defined(HMS_LEAN)
        prims[gtid] = MeshletPrimitive(gtid, p.fade[gid], m, p.instance);
#endif
    }
    if (gtid == 0 && (C.flags & FLAG_STATS) != 0)
    {
        InterlockedAdd(Stats[4], ml.triangleCount);
        InterlockedAdd(Stats[5], ml.vertexCount);
    }
}

// ---------------------------------------------------------------------------
// Pixel: 디버그 뷰. HashColor 는 C# MeshletDebugColors.Hash 와 동일해야 한다 (CPU 디버그 메시와 비교용).
// ---------------------------------------------------------------------------
float3 HashColor(uint id)
{
    uint h = id * 2654435761u;
    h ^= h >> 16;
    float hue = float(h & 0xFFFFu) / 65535.0;
    float3 rgb = saturate(abs(frac(hue + float3(1.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0) - 1.0);
    return lerp(float3(1, 1, 1), rgb, 0.65) * 0.9;
}

// LOD 레벨 색: C# MeshletDebugColors.LodLevel 과 동일 (L0 파랑, L1 초록, L2 노랑, L3 주황, L4 빨강, L5 보라, L6 하늘, L7 흰색, 반복)
float3 LodLevelColor(uint level)
{
    static const float3 palette[8] = {
        float3(0.25, 0.55, 1.0), float3(0.3, 0.85, 0.4), float3(1.0, 0.85, 0.2), float3(1.0, 0.5, 0.15),
        float3(0.95, 0.25, 0.25), float3(0.8, 0.3, 0.9), float3(0.4, 0.9, 0.9), float3(0.9, 0.9, 0.9) };
    return palette[level & 7u];
}

// 서브메시 색: C# MeshletDebugColors.Submesh 와 동일
float3 SubmeshColor(uint submesh)
{
    return HashColor(submesh ^ 0x9E3779B9u);
}

float3 Heat(float t)
{
    t = saturate(t);
    return saturate(float3(1.5 - abs(4.0 * t - 3.0), 1.5 - abs(4.0 * t - 2.0), 1.5 - abs(4.0 * t - 1.0)));
}

// ---------------------------------------------------------------------------
// 그림자 받기 (URP 17.6 Shadows.hlsl / ShadowSamplingTent.hlsl 이식). C# MeshletShadows.TryGetReceiver 가 URP
// MainLightShadowCasterPass.SetupMainLightShadowReceiverConstants 와 같은 값을 채운다 (480 bytes, C# MeshletShadowReceiver).
// ---------------------------------------------------------------------------
#define SHADOW_RECEIVER_REVERSED_Z 0x1   // S.receiverFlags: 비교 GREATER_EQUAL (s2), 아니면 LESS_EQUAL (s3)

struct ShadowReceiver
{
    uint     cascadeCount;      // 0 = 받지 않음 (플러그인이 받지 않는 드로우에 0 을 쓴다), 1 = _MAIN_LIGHT_SHADOWS, 2~4 = _CASCADE
    uint     receiverFlags;
    uint2    receiverPad;
    float4x4 worldToShadow[5];  // URP _MainLightWorldToShadow (캐스케이드 수 이후는 no-op 행렬)
    float4   splitSpheres[4];   // URP _CascadeShadowSplitSpheres0..3 (xyz 중심, w 반지름)
    float4   splitSphereRadii;  // URP _CascadeShadowSplitSphereRadii (반지름²)
    float4   shadowOffset0;     // URP _MainLightShadowOffset0/1 (소프트 Low 4탭 오프셋, UV)
    float4   shadowOffset1;
    float4   shadowParams;      // URP _MainLightShadowParams (x 강도, y 소프트 품질 0/1/2/3, z/w 거리 페이드 scale/bias)
    float4   shadowmapSize;     // URP _MainLightShadowmapSize (1/w, 1/h, w, h)
};
ConstantBuffer<ShadowReceiver> S : register(b2);
Texture2D<float>       MainShadowmap         : register(t12);
SamplerComparisonState SamplerShadowGreater  : register(s2);
SamplerComparisonState SamplerShadowLess     : register(s3);

float SampleShadowCmp(float2 uv, float z)
{
    // URP SAMPLE_TEXTURE2D_SHADOW = SampleCmpLevelZero (sampler_LinearClampCompare)
    if ((S.receiverFlags & SHADOW_RECEIVER_REVERSED_Z) != 0)
        return MainShadowmap.SampleCmpLevelZero(SamplerShadowGreater, uv, z);
    return MainShadowmap.SampleCmpLevelZero(SamplerShadowLess, uv, z);
}

// ShadowSamplingTent.hlsl SampleShadow_GetTexelAreas_Tent_3x3
void TentAreas3x3(float offset, out float4 area, out float4 areaUncut)
{
    float offset01SquaredHalved = (offset + 0.5) * (offset + 0.5) * 0.5;
    areaUncut.x = area.x = offset01SquaredHalved - offset;
    areaUncut.w = area.w = offset01SquaredHalved;
    areaUncut.y = (1.5 - offset) - 0.5;
    float clampedOffsetLeft = min(offset, 0);
    area.y = areaUncut.y - clampedOffsetLeft * clampedOffsetLeft;
    areaUncut.z = (1.5 + offset) - 0.5;
    float clampedOffsetRight = max(offset, 0);
    area.z = areaUncut.z - clampedOffsetRight * clampedOffsetRight;
}

// SampleShadow_GetTexelWeights_Tent_5x5
void TentWeights5x5(float offset, out float3 a, out float3 b)
{
    float4 area, uncut;
    TentAreas3x3(offset, area, uncut);
    a.x = 0.16 * (area.x);
    a.y = 0.16 * (uncut.y);
    a.z = 0.16 * (area.y + 1);
    b.x = 0.16 * (area.z + 1);
    b.y = 0.16 * (uncut.z);
    b.z = 0.16 * (area.w);
}

// SampleShadow_GetTexelWeights_Tent_7x7
void TentWeights7x7(float offset, out float4 a, out float4 b)
{
    float4 area, uncut;
    TentAreas3x3(offset, area, uncut);
    a.x = 0.081632 * (area.x);
    a.y = 0.081632 * (uncut.y);
    a.z = 0.081632 * (uncut.y + 1);
    a.w = 0.081632 * (area.y + 2);
    b.x = 0.081632 * (area.z + 2);
    b.y = 0.081632 * (uncut.z + 1);
    b.z = 0.081632 * (uncut.z);
    b.w = 0.081632 * (area.w);
}

// URP SampleShadowmapFilteredLowQuality: 하드웨어 비교 4탭
float SampleShadowLow(float3 coord)
{
    float4 a;
    a.x = SampleShadowCmp(coord.xy + S.shadowOffset0.xy, coord.z);
    a.y = SampleShadowCmp(coord.xy + S.shadowOffset0.zw, coord.z);
    a.z = SampleShadowCmp(coord.xy + S.shadowOffset1.xy, coord.z);
    a.w = SampleShadowCmp(coord.xy + S.shadowOffset1.zw, coord.z);
    return dot(a, 0.25);
}

// URP SampleShadowmapFilteredMediumQuality: 5x5 텐트 = 쌍선형 비교 9탭
float SampleShadowMedium(float3 coord)
{
    float4 texelSize = S.shadowmapSize;
    float2 tentCenter = coord.xy * texelSize.zw;
    float2 centerOfFetches = floor(tentCenter + 0.5);
    float2 offset = tentCenter - centerOfFetches;
    float3 uA, uB, vA, vB;
    TentWeights5x5(offset.x, uA, uB);
    TentWeights5x5(offset.y, vA, vB);
    float3 wU = float3(uA.xz, uB.y) + float3(uA.y, uB.xz);
    float3 wV = float3(vA.xz, vB.y) + float3(vA.y, vB.xz);
    float3 oU = (float3(uA.y, uB.xz) / wU + float3(-2.5, -0.5, 1.5)) * texelSize.xxx;
    float3 oV = (float3(vA.y, vB.xz) / wV + float3(-2.5, -0.5, 1.5)) * texelSize.yyy;
    float2 origin = centerOfFetches * texelSize.xy;
    float sum = 0;
    [unroll] for (int y = 0; y < 3; ++y)
        [unroll] for (int x = 0; x < 3; ++x)
            sum += wU[x] * wV[y] * SampleShadowCmp(origin + float2(oU[x], oV[y]), coord.z);
    return sum;
}

// URP SampleShadowmapFilteredHighQuality: 7x7 텐트 = 쌍선형 비교 16탭
float SampleShadowHigh(float3 coord)
{
    float4 texelSize = S.shadowmapSize;
    float2 tentCenter = coord.xy * texelSize.zw;
    float2 centerOfFetches = floor(tentCenter + 0.5);
    float2 offset = tentCenter - centerOfFetches;
    float4 uA, uB, vA, vB;
    TentWeights7x7(offset.x, uA, uB);
    TentWeights7x7(offset.y, vA, vB);
    float4 wU = float4(uA.xz, uB.xz) + float4(uA.yw, uB.yw);
    float4 wV = float4(vA.xz, vB.xz) + float4(vA.yw, vB.yw);
    float4 oU = (float4(uA.yw, uB.yw) / wU + float4(-3.5, -1.5, 0.5, 2.5)) * texelSize.xxxx;
    float4 oV = (float4(vA.yw, vB.yw) / wV + float4(-3.5, -1.5, 0.5, 2.5)) * texelSize.yyyy;
    float2 origin = centerOfFetches * texelSize.xy;
    float sum = 0;
    [unroll] for (int y = 0; y < 4; ++y)
        [unroll] for (int x = 0; x < 4; ++x)
            sum += wU[x] * wV[y] * SampleShadowCmp(origin + float2(oU[x], oV[y]), coord.z);
    return sum;
}

// URP ComputeCascadeIndex: 포함하는 첫 분할 구. 어느 구에도 없으면 4 (no-op 행렬)
uint MeshletCascadeIndex(float3 positionWS)
{
    float3 d0 = positionWS - S.splitSpheres[0].xyz;
    float3 d1 = positionWS - S.splitSpheres[1].xyz;
    float3 d2 = positionWS - S.splitSpheres[2].xyz;
    float3 d3 = positionWS - S.splitSpheres[3].xyz;
    float4 distances2 = float4(dot(d0, d0), dot(d1, d1), dot(d2, d2), dot(d3, d3));
    float4 weights = float4(distances2 < S.splitSphereRadii);
    weights.yzw = saturate(weights.yzw - weights.xyz);
    return uint(4.0 - dot(weights, float4(4, 3, 2, 1)));
}

// URP MainLightShadow (실시간 그림자만, 베이크 섀도마스크 없음): 1 = 빛, 0 = 그림자
float MainLightShadowAttenuation(float3 positionWS)
{
    if (S.cascadeCount == 0)
        return 1.0;
    // TransformWorldToShadowCoord: 캐스케이드 1개면 _MAIN_LIGHT_SHADOWS (인덱스 0), 여러 개면 _MAIN_LIGHT_SHADOWS_CASCADE
    uint cascade = S.cascadeCount > 1 ? MeshletCascadeIndex(positionWS) : 0;
    float3 coord = mul(S.worldToShadow[cascade], float4(positionWS, 1.0)).xyz;

    // SampleShadowmap (isPerspectiveProjection = false): _SHADOWS_SOFT 에서 품질 > 0 이면 필터, 아니면 1탭
    float quality = S.shadowParams.y;
    float attenuation;
    if (quality <= 0.0)
        attenuation = SampleShadowCmp(coord.xy, coord.z);
    else if (quality == 1.0)
        attenuation = SampleShadowLow(coord);
    else if (quality == 2.0)
        attenuation = SampleShadowMedium(coord);
    else
        attenuation = SampleShadowHigh(coord);
    float strength = S.shadowParams.x;
    attenuation = (1.0 - strength) + attenuation * strength; // LerpWhiteTo
    if (coord.z <= 0.0 || coord.z >= 1.0)                    // BEYOND_SHADOW_FAR
        attenuation = 1.0;

    // GetMainLightShadowFade + MixRealtimeAndBakedShadows (baked = 1)
    float3 camToPixel = positionWS - D.cameraPos;
    float fade = saturate(dot(camToPixel, camToPixel) * S.shadowParams.z + S.shadowParams.w);
    return lerp(attenuation, 1.0, fade);
}

// ---------------------------------------------------------------------------
// 머티리얼 (URP Lit 근사): 메인 라이트(+ 그림자 받기) + SH L0/L1 앰비언트 + 앰비언트로 근사한 환경 반사
// ---------------------------------------------------------------------------
// Parallax Occlusion Mapping (2026-12-26): Unity 셰이더 "HuskyWork/Meshlet Lit" 과 같은 파일. 색 / G 버퍼 PS 는 MeshletUrpLit.hlsl, 프리패스는 DepthNormalsShade
#include "../../Shaders/MeshletLit/MeshletLitParallax.hlsl"
float MeshletParallaxHeight(float2 uv, float lod)
{
    if ((D.textureClampMask & (1u << TEX_PARALLAX)) != 0)
        return ParallaxMap.SampleLevel(SamplerClamp, uv, lod).g;
    return ParallaxMap.SampleLevel(SamplerWrap, uv, lod).g;
}
float2 MeshletParallaxMapSize()
{
    uint w, h;
    ParallaxMap.GetDimensions(w, h);
    return float2(w, h);
}
// 디테일 맵은 자기 타일링을 곱한 UV 로 읽는다 → 그래디언트도 같은 배율
float2 MeshletUvGradientScale(uint index)
{
    return index == TEX_DETAIL_ALBEDO || index == TEX_DETAIL_NORMAL ? D.detailAlbedoMapST.xy : float2(1.0, 1.0);
}

// URP SAMPLE_TEXTURE2D 와 같이 카메라의 전역 밉 바이어스 (_GlobalMipBias.x = D.mipBias) 를 더한다 (2026-12-02).
// URP 는 업스케일 중 (렌더 스케일 < 1, DLSS 같은 시간 업스케일러 — 후처리를 끈 카메라도 업스케일 모드가 된다) 음수 바이어스로 텍스처를
// 출력 해상도 기준 밉으로 읽는다. URP Lit 색 PS 는 URP 매크로라 이미 같았고, 이 함수를 쓰는 그림자 / SSAO·데칼 프리패스 / 모션 벡터 /
// 근사 Lit PS 의 알파 클립 · 노멀만 바이어스 없이 읽어 URP ShadowCaster / DepthNormals 와 알파 경계가 달랐다 (DLSS 에서 나무 알파 클립 29 dB).
float4 SampleMaterialTexture(Texture2D tex, uint index, float2 uv)
{
    if (s_MeshletUvGradient)   // Parallax Occlusion Mapping: 옮기기 전 UV 의 그래디언트 (URP SAMPLE_TEXTURE2D_GRAD 와 같이 밉 바이어스를 곱한다)
    {
        float2 scale = exp2(D.mipBias) * MeshletUvGradientScale(index);
        if ((D.textureClampMask & (1u << index)) != 0)
            return tex.SampleGrad(SamplerClamp, uv, s_MeshletUvDdx * scale, s_MeshletUvDdy * scale);
        return tex.SampleGrad(SamplerWrap, uv, s_MeshletUvDdx * scale, s_MeshletUvDdy * scale);
    }
    return (D.textureClampMask & (1u << index)) != 0
        ? tex.SampleBias(SamplerClamp, uv, D.mipBias)
        : tex.SampleBias(SamplerWrap, uv, D.mipBias);
}

// Unity UnpackNormalmapRGorAG: BC5(RG) 와 DXT5nm(AG) 모두 처리
float3 MeshletUnpackNormalRGorAG(float4 packed, float scale)
{
    packed.a *= packed.r;
    float3 n;
    n.xy = packed.ag * 2.0 - 1.0;
    n.z = max(1.0e-16, sqrt(1.0 - saturate(dot(n.xy, n.xy))));
    n.xy *= scale;
    return n;
}

float3 SampleAmbient(float3 n)
{
    float4 n4 = float4(n, 1.0);
    return max(float3(dot(D.shR, n4), dot(D.shG, n4), dot(D.shB, n4)), 0.0);
}

struct MaterialSample
{
    float3 albedo;
    float  alpha;
};

MaterialSample SampleBase(float2 uv)
{
    MaterialSample s;
    float4 base = D.baseColor;
    if ((D.materialFlags & MAT_BASE_MAP) != 0)
        base *= SampleMaterialTexture(BaseMap, TEX_BASE, uv);
    s.albedo = base.rgb;
    s.alpha = base.a;
    return s;
}

// ---------------------------------------------------------------------------
// 커스텀 셰이더 (2026-11-27): Unity 셰이더마다 다른 표면 계산을 셰이더 ID 로 고른다. PSO 는 늘리지 않는다 (조명은 URP Lit PS 공통).
//   등록 = MeshletShaders.hlsl 의 목록 한 줄 + Custom/<이름>.hlsl (함수 3개) + C# MeshletShaderDefinition (머티리얼 읽기).
//   <이름>_Alpha(uv)        : 알파 클립 전 알파 — 색 / 그림자 / 모션 벡터 / SSAO 프리패스가 모두 같은 함수를 쓴다 → 구멍이 어긋나지 않는다
//   <이름>_NormalTS(pixel)  : 탄젠트 공간 노멀 — 색 / SSAO 프리패스 공통
//   <이름>_Surface(pixel)   : URP SurfaceData (색 패스, MeshletUrpLit.hlsl 안에서 URP ShaderLibrary 를 쓸 수 있다)
// ---------------------------------------------------------------------------
struct MeshletPixel
{
    float2 uv;          // 정점 UV0 (타일링 전)
    float3 positionWS;
    float4 positionCS;  // SV_Position
    float3 normalWS;    // 보간된 정점 노멀 (정규화 전)
    float4 tangentWS;   // xyz 보간된 탄젠트, w = 바이탄젠트 부호 (음수 스케일 반영)
    bool   frontFace;   // Unity 기준 앞면
    uint   meshlet;     // 정점 속성 조회용 (MeshletVertexColor)
    uint   triIndex;
    float3 bary;
    uint   instance;
};

MeshletPixel MakeMeshletPixel(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace)
{
    MeshletPixel i;
    i.uv = v.uv;
    i.positionWS = v.worldPos;
    i.positionCS = v.pos;
    i.normalWS = v.normal;
    i.tangentWS = v.tangent;
    i.frontFace = (D.materialFlags & MAT_FLIP_FACING) != 0 ? !isFrontFace : isFrontFace;
    i.meshlet = v.meshlet;
    i.triIndex = PrimTriangle(prim);
    i.bary = bary;
    i.instance = v.instance;
    return i;
}

uint MeshletShaderId() { return D.materialFlags >> MAT_SHADER_ID_SHIFT; }

// 표면 계산이 보는 머티리얼 플래그. 탄젠트가 없는 PSO (HMS_NO_TANGENT) 는 탄젠트 프레임을 쓰는 기능이 모두 꺼진 드로우만 그리므로 (C# MeshletMaterialFlags 의
// NeedsTangent 와 같은 비트) 그 분기를 컴파일에서 뺀다. 탄젠트를 쓰는 기능을 더하면 두 곳에 비트를 더한다
#define MAT_NEEDS_TANGENT (MAT_NORMAL_MAP | MAT_DETAIL | MAT_PARALLAX)
#if defined(HMS_NO_TANGENT)
#define MESHLET_SURFACE_FLAGS (D.materialFlags & ~uint(MAT_NEEDS_TANGENT))
#else
#define MESHLET_SURFACE_FLAGS D.materialFlags
#endif

// 이 카메라에 추가 라이트 (메인 라이트 외) 가 하나라도 있는가 (색 패스). 추가 라이트 루프를 직접 도는 커스텀 셰이더가
// 라이트가 없을 때 루프 / 관련 샘플을 통째로 건너뛰는 데 쓴다 (결과는 같다).
bool MeshletHasAdditionalLights() { return (D.urpFlags & 8u) != 0u; }

float4 MeshletUnpackColor(uint c)
{
    return float4(c & 0xFFu, (c >> 8) & 0xFFu, (c >> 16) & 0xFFu, c >> 24) * (1.0 / 255.0);
}

// 픽셀의 정점 색 (Unity 의 COLOR 보간과 같은 값). 삼각형의 세 정점 색을 읽어 원근 보정 무게중심 (SV_Barycentrics) 으로 보간한다.
// 정점 색이 없는 에셋 / 정점 색을 쓰지 않는 셰이더는 흰색 (Unity 가 정점 색 없는 메시에 주는 값).
float4 MeshletVertexColor(MeshletPixel i)
{
    if ((D.materialFlags & MAT_VERTEX_COLOR) == 0)
        return float4(1.0, 1.0, 1.0, 1.0);
    Meshlet ml = LoadMeshlet(i.meshlet);
    uint packed = MeshletTriangles[ml.triangleOffset + i.triIndex];
    float4 c0 = MeshletUnpackColor(VertexColors[MeshletVertexIndex(ml, packed & 0xFF)]);
    float4 c1 = MeshletUnpackColor(VertexColors[MeshletVertexIndex(ml, (packed >> 8) & 0xFF)]);
    float4 c2 = MeshletUnpackColor(VertexColors[MeshletVertexIndex(ml, (packed >> 16) & 0xFF)]);
    return c0 * i.bary.x + c1 * i.bary.y + c2 * i.bary.z;
}

// 커스텀 셰이더의 텍스처 샘플. URP Lit PS (MeshletUrpLit.hlsl) 에서는 URP 전역 밉 바이어스를 포함한 정의로 바뀐다.
float4 MeshletTex(Texture2D tex, uint index, float2 uv);
#ifndef MESHLET_URP_LIT
float4 MeshletTex(Texture2D tex, uint index, float2 uv) { return SampleMaterialTexture(tex, index, uv); }
#endif
// 텍스처 슬롯 0..11 (C# MeshletMaterialInfo.SetTexture(slot, ...), 2026-12-02 8 → 12) 과 파라미터 (C# MeshletMaterialInfo.SetParam(index, ...))
#define MESHLET_TEX0(uv) MeshletTex(BaseMap, 0, uv)
#define MESHLET_TEX1(uv) MeshletTex(NormalMap, 1, uv)
#define MESHLET_TEX2(uv) MeshletTex(MetallicGlossMap, 2, uv)
#define MESHLET_TEX3(uv) MeshletTex(OcclusionMap, 3, uv)
#define MESHLET_TEX4(uv) MeshletTex(EmissionMap, 4, uv)
#define MESHLET_TEX5(uv) MeshletTex(DetailMask, 5, uv)
#define MESHLET_TEX6(uv) MeshletTex(DetailAlbedoMap, 6, uv)
#define MESHLET_TEX7(uv) MeshletTex(DetailNormalMap, 7, uv)
#define MESHLET_TEX8(uv) MeshletTex(ParallaxMap, 8, uv)
#define MESHLET_TEX9(uv) MeshletTex(MaterialTex9, 9, uv)
#define MESHLET_TEX10(uv) MeshletTex(MaterialTex10, 10, uv)
#define MESHLET_TEX11(uv) MeshletTex(MaterialTex11, 11, uv)
#define MESHLET_PARAM(index) (D.shaderParams[index])

#define MESHLET_SHADER_COMMON 1
#include "MeshletShaders.hlsl"   // MeshletCustomAlpha / MeshletCustomNormalTS
#undef MESHLET_SHADER_COMMON

// 알파 클립에 쓰는 알파 (모든 패스 공통): 표준 = 베이스 맵 알파 × 베이스 색 알파, 커스텀 셰이더 = <이름>_Alpha
float MeshletAlpha(float2 uv0)
{
    uint sid = MeshletShaderId();
    if (sid != 0u)
        return MeshletCustomAlpha(sid, uv0);
    return SampleBase(uv0 * D.baseMapST.xy + D.baseMapST.zw).alpha;
}

float3 ShadeMaterial(VertexOut v, MaterialSample s, float2 uv, bool unityFront)
{
    uint mf = D.materialFlags;
    float3 emission = 0.0;
    if ((mf & MAT_EMISSION) != 0)
    {
        emission = D.emissionColor;
        if ((mf & MAT_EMISSION_MAP) != 0)
            emission *= SampleMaterialTexture(EmissionMap, TEX_EMISSION, uv).rgb;
    }
    if ((mf & MAT_UNLIT) != 0)
        return s.albedo + emission;

    float3 n = normalize(v.normal);
    float3 t = v.tangent.xyz;
    if ((mf & MAT_NORMAL_MAP) != 0 && dot(t, t) > 1e-6)
    {
        t = normalize(t - n * dot(t, n));
        float3 b = cross(n, t) * v.tangent.w;
        float3 nts = MeshletUnpackNormalRGorAG(SampleMaterialTexture(NormalMap, TEX_NORMAL, uv), D.bumpScale);
        n = normalize(nts.x * t + nts.y * b + nts.z * n);
    }
    if ((mf & MAT_DOUBLE_SIDED) != 0 && !unityFront)
        n = -n; // 양면 뒷면: 노멀을 통째로 뒤집는다 (HDRP Double-Sided "Flip" 과 같음)

    float metallic = D.metallic;
    float smoothness = D.smoothness;
    if ((mf & MAT_METALLIC_MAP) != 0)
    {
        float4 mg = SampleMaterialTexture(MetallicGlossMap, TEX_METALLIC, uv);
        metallic = mg.r;
        smoothness *= (mf & MAT_SMOOTHNESS_ALBEDO) != 0 ? s.alpha : mg.a;
    }
    else if ((mf & MAT_SMOOTHNESS_ALBEDO) != 0)
        smoothness *= s.alpha;

    float occlusion = 1.0;
    if ((mf & MAT_OCCLUSION_MAP) != 0)
        occlusion = lerp(1.0, SampleMaterialTexture(OcclusionMap, TEX_OCCLUSION, uv).g, D.occlusionStrength);

    // URP InitializeBRDFData
    const float dielectricSpec = 0.04;
    float oneMinusReflectivity = (1.0 - dielectricSpec) * (1.0 - metallic);
    float3 diffuse = s.albedo * oneMinusReflectivity;
    float3 specular = lerp(float3(dielectricSpec, dielectricSpec, dielectricSpec), s.albedo, metallic);
    float perceptualRoughness = 1.0 - smoothness;
    float roughness = max(perceptualRoughness * perceptualRoughness, 0.0078125);
    float roughness2 = max(roughness * roughness, 6.103515625e-5);
    float grazing = saturate(smoothness + 1.0 - oneMinusReflectivity);

    float3 V = normalize(D.cameraPos - v.worldPos);
    float NoV = saturate(dot(n, V));

    // 직접광 (URP DirectBRDF). radiance = lightColor * (shadowAttenuation * NdotL) — URP LightingPhysicallyBased 와 같음
    float3 L = D.mainLightDir;
    float NoL = saturate(dot(n, L));
    float3 H = normalize(L + V);
    float NoH = saturate(dot(n, H));
    float LoH = saturate(dot(L, H));
    float d = NoH * NoH * (roughness2 - 1.0) + 1.00001;
    float specTerm = roughness2 / ((d * d) * max(0.1, LoH * LoH) * (roughness * 4.0 + 2.0));
    float shadow = MainLightShadowAttenuation(v.worldPos);
    float3 direct = (diffuse + specular * specTerm) * D.mainLightColor * (shadow * NoL);

    // 간접광: SH 확산 + 반사 방향 SH 로 근사한 환경 반사 (URP EnvironmentBRDF)
    float3 indirectDiffuse = SampleAmbient(n) * diffuse;
    float fresnel = pow(1.0 - NoV, 4.0);
    float3 indirectSpecular = SampleAmbient(reflect(-V, n)) * lerp(specular, grazing, fresnel) / (roughness2 + 1.0);
    return direct + (indirectDiffuse + indirectSpecular) * occlusion + emission;
}

float4 ShadeMeshlet(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace, bool alphaTest)
{
    if (alphaTest)
        LodFadeClip(PrimLodFade(prim), v.pos.xy); // LOD 크로스페이드 (모든 뷰 — LodLevel 뷰에서 섞이는 모습이 보인다)
    uint mode = (C.flags >> 24) & 0xFFu;
    float3 n = normalize(v.normal);
    float lighting = 0.35 + 0.65 * saturate(dot(n, normalize(float3(0.4, 0.8, 0.3))));
    uint maxV = max((C.flags >> 8) & 0xFFu, 1u);
    uint maxT = max((C.flags >> 16) & 0xFFu, 1u);

    float3 c;
    float outAlpha = 1.0; // 투명 머티리얼 (MAT_TRANSPARENT, 2026-12-02) 의 Lit 뷰만 표면 알파 (블렌드 PSO)
    switch (mode)
    {
    case MODE_MESHLET:
        c = HashColor(v.meshlet) * lighting;
        break;
    case MODE_TRIANGLE:
        c = HashColor(v.meshlet * 131u + PrimTriangle(prim)) * lighting;
        break;
    case MODE_NORMAL:
        c = n * 0.5 + 0.5;
        break;
    case MODE_VERTEX_FILL:
        c = Heat(LoadMeshlet(v.meshlet).vertexCount / float(maxV)) * lighting;
        break;
    case MODE_TRIANGLE_FILL:
        c = Heat(LoadMeshlet(v.meshlet).triangleCount / float(maxT)) * lighting;
        break;
    case MODE_CONE:
    {
        float cutoff = Bounds[v.meshlet].coneCutoff; // 작을수록 노멀이 모여 있어 콘 컬링이 잘 됨
        c = (cutoff >= 1.0 ? float3(0.25, 0.25, 0.25) : Heat(1.0 - cutoff)) * lighting;
        break;
    }
    case MODE_SUBMESH:
        c = SubmeshColor(Bounds[v.meshlet].submesh) * lighting;
        break;
    case MODE_INSTANCE:
        c = HashColor(v.instance ^ 0x5BD1E995u) * lighting;
        break;
    case MODE_LOD_LEVEL:
        c = LodLevelColor(Lods[v.meshlet].level) * lighting;
        break;
    case MODE_SHADOW:
    {
        // 그림자 감쇠만 (회색). 알파 클립 / 래스터 컬링은 C# 이 Lit 과 같게 맞춘다
        if (alphaTest && MaterialAlphaClip())
            clip(MeshletAlpha(v.uv) - D.alphaCutoff);
        c = MainLightShadowAttenuation(v.worldPos).xxx;
        break;
    }
    default:
    {
        // MODE_LIT: 머티리얼 셰이딩 (머티리얼이 없으면 C# 이 회색 기본값을 넣는다)
        float2 uv = v.uv * D.baseMapST.xy + D.baseMapST.zw;
        MaterialSample s = SampleBase(uv);
        if (alphaTest && MaterialAlphaClip())
            clip((MeshletShaderId() != 0u ? MeshletCustomAlpha(MeshletShaderId(), v.uv) : s.alpha) - D.alphaCutoff);
        s.albedo *= InstanceTint(v.instance); // 인스턴스 틴트 (없으면 1 — 정확히 같은 값)
        bool unityFront = (D.materialFlags & MAT_FLIP_FACING) != 0 ? !isFrontFace : isFrontFace;
        c = ShadeMaterial(v, s, uv, unityFront);
        if ((D.materialFlags & MAT_TRANSPARENT) != 0)
            outAlpha = s.alpha;
        break;
    }
    }

    if ((C.flags & FLAG_HIGHLIGHT) != 0 && v.meshlet != C.selectedMeshlet)
        c *= 0.15;

    if ((C.flags & FLAG_WIREFRAME) != 0)
    {
        float3 d = fwidth(bary);
        float3 a = smoothstep(float3(0, 0, 0), d * 1.2, bary);
        float edge = 1.0 - min(a.x, min(a.y, a.z));
        c = lerp(c, float3(0.02, 0.02, 0.02), edge * 0.85);
    }
    return float4(c, outAlpha);
}

// discard 가 있으면 early-Z 가 꺼질 수 있으므로 알파 클립은 별도 PSO(PSMeshletAlphaTest)로 분리한다.
float4 PSMeshlet(MeshletVaryings a, PrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    return ShadeMeshlet(UnpackVaryings(a, prim), prim, bary, isFrontFace, false);
}

float4 PSMeshletAlphaTest(MeshletVaryings a, PrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    return ShadeMeshlet(UnpackVaryings(a, prim), prim, bary, isFrontFace, true);
}

// ---------------------------------------------------------------------------
// SSAO 프리패스 (2026-11-27, passKind = DepthNormals): URP DepthNormals 프리패스와 같은 출력을 meshlet 이 URP 의
// _CameraNormalsTexture (SNorm, 월드 노멀) 와 깊이에 더한다 → URP SSAO 가 meshlet 을 가리개 / 받는 면으로 본다.
// MS = MSMeshlet (색 패스와 같은 precise RasterPosition → 깊이가 비트 단위로 같다). 노멀 = URP LitDepthNormalsPass 와 같은 식
// (노멀맵 + 디테일 노멀, TransformTangentToWorld, NormalizeNormalPerPixel), 양면 Shader Graph 머티리얼은 뒷면에서 뒤집는다
// (Lit 색 PS 와 같은 규칙 — URP Lit 은 뒤집지 않음). 노멀 타깃이 없으면 (SSAO 소스 = 깊이) PSO 에 RTV 가 없어 출력은 버려진다.
// ---------------------------------------------------------------------------
float3 BlendNormalRNMMeshlet(float3 n1, float3 n2) // SRP Core CommonMaterial.hlsl BlendNormalRNM
{
    float3 t = n1 + float3(0.0, 0.0, 1.0);
    float3 u = n2 * float3(-1.0, -1.0, 1.0);
    return (t / t.z) * dot(t, u) - u;
}

float3 MeshletSurfaceNormalWS(VertexOut v, PrimitiveOut prim, float3 bary, float2 uv, bool isFrontFace)
{
    uint mf = MESHLET_SURFACE_FLAGS;
    float3 n = v.normal;
    bool unityFront = (mf & MAT_FLIP_FACING) != 0 ? !isFrontFace : isFrontFace;
    uint sid = MeshletShaderId();
    if (sid != 0u)
    {
        // 커스텀 셰이더: <이름>_NormalTS (색 패스와 같은 함수). 뒷면 처리는 셰이더가 직접 한다 (Shader Graph DepthNormalsOnlyPass 와 같은 식)
        float3 nts = MeshletCustomNormalTS(sid, MakeMeshletPixel(v, prim, bary, isFrontFace));
        float3 b = v.tangent.w * cross(n, v.tangent.xyz);
        n = nts.x * v.tangent.xyz + nts.y * b + nts.z * n;
    }
    else if ((mf & MAT_DOUBLE_SIDED) != 0 && (mf & MAT_URP_LIT_SHADER) == 0 && !unityFront)
        n = -n;
    if (sid == 0u && (mf & (MAT_NORMAL_MAP | MAT_DETAIL)) != 0)
    {
        float3 nts = (mf & MAT_NORMAL_MAP) != 0
            ? MeshletUnpackNormalRGorAG(SampleMaterialTexture(NormalMap, TEX_NORMAL, uv), D.bumpScale) : float3(0.0, 0.0, 1.0);
        if ((mf & MAT_DETAIL) != 0) // URP LitInput ApplyDetailNormal
        {
            float detailMask = SampleMaterialTexture(DetailMask, TEX_DETAIL_MASK, uv).a;
            float2 detailUv = uv * D.detailAlbedoMapST.xy + D.detailAlbedoMapST.zw;
            float3 detailTS = normalize(MeshletUnpackNormalRGorAG(SampleMaterialTexture(DetailNormalMap, TEX_DETAIL_NORMAL, detailUv), D.detailNormalMapScale));
            nts = lerp(nts, BlendNormalRNMMeshlet(nts, detailTS), detailMask);
        }
        float3 b = v.tangent.w * cross(n, v.tangent.xyz);
        n = nts.x * v.tangent.xyz + nts.y * b + nts.z * n;
    }
    float len2 = dot(n, n);
    return len2 > 1e-12 ? n * rsqrt(len2) : float3(0.0, 1.0, 0.0);
}

// 패럴랙스 (2026-12-02, URP LitDepthNormalsPass _PARALLAXMAP: 노멀 / 알파 전에 ApplyPerPixelDisplacement). 색 패스와 같은 식
// (MeshletLitParallaxUV: core ParallaxMapping.hlsl GetViewDirectionTangentSpace + ParallaxOffset1Step) 을 URP 라이브러리 없이 — 표준 Lit 만.
// 뷰 방향 = 원근 카메라 식 (GetWorldSpaceNormalizeViewDir 의 원근 경로).
float2 MeshletParallaxUV(VertexOut v, float2 uv)
{
    if (MeshletShaderId() != 0u || (MESHLET_SURFACE_FLAGS & MAT_PARALLAX) == 0)
        return uv;
    float3 viewDirWS = normalize(D.cameraPos - v.worldPos);
    float renorm = 1.0 / length(v.normal);
    float crossSign = v.tangent.w > 0.0 ? 1.0 : -1.0;
    float3 bitangent = crossSign * cross(v.normal, v.tangent.xyz);
    float3 viewDirTS = float3(dot(v.tangent.xyz, viewDirWS), dot(bitangent, viewDirWS), dot(v.normal, viewDirWS)) * renorm;
    float height = SampleMaterialTexture(ParallaxMap, TEX_PARALLAX, uv).g * D.parallax - D.parallax / 2.0;
    float3 vt = normalize(viewDirTS);
    vt.z += 0.42;
    return uv + height * (vt.xy / vt.z);
}

// 깊이-노멀 프리패스의 출력 (2026-12-24): 노멀 그대로 (SNorm 텍스처). Deferred 렌더러의 Accurate G-buffer Normals 면 (D.urpFlags bit9 =
// MeshletUrpLit.hlsl URP_FLAG_GBUFFER_NORMALS_OCT) 노멀 텍스처가 UNorm 이라 URP 의 옥타헤드럴 인코딩 (core Packing.hlsl 의 PackNormalOctQuadEncode →
// PackFloat2To888) 과 같은 값으로 쓴다. 이 파일은 URP 셰이더를 include 하지 않으므로 식을 옮겼다.
float4 DepthNormalsOutput(float3 normalWS, float smoothness)
{
    if ((D.urpFlags & 512u) == 0u)
        return float4(normalWS, smoothness);
    float3 n = normalWS * rcp(max(dot(abs(normalWS), 1.0), 1e-6));
    float t = saturate(-n.z);
    float2 oct = n.xy + float2(n.x >= 0.0 ? t : -t, n.y >= 0.0 ? t : -t);
    uint2 i = (uint2)(saturate(oct * 0.5 + 0.5) * 4095.5);
    uint2 hi = i >> 8;
    uint2 lo = i & 255u;
    return float4(float3(lo, hi.x | (hi.y << 4)) / 255.0, smoothness);
}

// 노멀 텍스처의 알파 (2026-12-25): SSR 이 켜진 카메라 (D.urpFlags bit13 = URP _WRITE_SMOOTHNESS) 는 URP SSR 이 읽는 스무스니스, 아니면 0.
// 식 = URP LitDepthNormalsPass.hlsl. 머티리얼이 SSR 을 껐으면 (bit12 = _SCREENSPACEREFLECTIONS_OFF) 와 Unlit 은 URP 처럼 0 (반사 없음).
// 커스텀 셰이더는 슬롯의 의미가 셰이더마다 다르므로 머티리얼의 _Smoothness 값을 쓴다. uv = 타일링 (+ 패럴랙스) 을 적용한 UV
float MeshletPrepassSmoothness(float2 uv)
{
    uint mf = D.materialFlags;
    if ((D.urpFlags & (4096u | 8192u)) != 8192u || (mf & MAT_UNLIT) != 0)
        return 0.0;
    float smoothness = D.smoothness;
    if (MeshletShaderId() != 0u)
        return smoothness;
    if ((mf & MAT_SMOOTHNESS_ALBEDO) != 0)   // 베이스 맵의 알파 (_BaseColor 의 알파는 곱하지 않는다)
        return smoothness * ((mf & MAT_BASE_MAP) != 0 ? SampleMaterialTexture(BaseMap, TEX_BASE, uv).a : 1.0);
    if ((mf & MAT_METALLIC_MAP) != 0)        // 메탈릭 / 스페큘러 맵의 알파
        smoothness *= SampleMaterialTexture(MetallicGlossMap, TEX_METALLIC, uv).a;
    return smoothness;
}

// 이 드로우의 최대 걸음 수 (0 = 끔). 표준 Lit 은 커스텀 셰이더 파라미터를 쓰지 않으므로 그 칸에 둔다 (C# MeshletMaterialInfo.ApplyTo, 클리어코트와 같은 방식)
float MeshletParallaxSteps()
{
    return MeshletShaderId() == 0u && (D.materialFlags & MAT_PARALLAX) != 0 ? D.shaderParams[6].x : 0.0;
}

// Parallax Occlusion Mapping 드로우 (2026-12-26): 색 패스 (MeshletUrpLitSurface) 와 같은 함수 / 같은 값 → 알파 클립의 구멍이 같은 자리에 난다.
// 직교 카메라 (viewProj 의 마지막 행이 0, 0, 0, 1) 는 URP GetWorldSpaceNormalizeViewDir 처럼 카메라 축 방향을 쓴다
float2 MeshletPrepassOcclusionUV(VertexOut v, float2 uv, float steps)
{
    float2 uvDdx = ddx(uv), uvDdy = ddy(uv);
    MeshletSetUvGradient(uvDdx, uvDdy);
    bool ortho = all(C.viewProj[3].xyz == float3(0.0, 0.0, 0.0));
    float3 viewDirWS = normalize(ortho ? C.viewProj[2].xyz : D.cameraPos - v.worldPos);
    return MeshletParallaxOcclusionUV(uv, uvDdx, uvDdy, MeshletParallaxViewDirTS(v.normal, v.tangent, viewDirWS), D.parallax, steps, D.mipBias);
}

float4 DepthNormalsShade(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace)
{
    float2 uv = v.uv * D.baseMapST.xy + D.baseMapST.zw;
    float steps = MeshletParallaxSteps();
    [branch]
    if (steps > 0.0)   // 표면 코드를 나눠 둔다 → 켜지 않은 드로우는 예전과 같은 명령만 실행한다
    {
        uv = MeshletPrepassOcclusionUV(v, uv, steps);
        return DepthNormalsOutput(MeshletSurfaceNormalWS(v, prim, bary, uv, isFrontFace), MeshletPrepassSmoothness(uv));
    }
    uv = MeshletParallaxUV(v, uv);
    return DepthNormalsOutput(MeshletSurfaceNormalWS(v, prim, bary, uv, isFrontFace), MeshletPrepassSmoothness(uv));
}

float4 DepthNormalsShadeAlphaTest(VertexOut v, PrimitiveOut prim, float3 bary, bool isFrontFace)
{
    LodFadeClip(PrimLodFade(prim), v.pos.xy); // 색 패스와 같은 픽셀 디더 → 같은 깊이
    float2 uv = v.uv * D.baseMapST.xy + D.baseMapST.zw;
    float steps = MeshletParallaxSteps();
    [branch]
    if (steps > 0.0)
    {
        uv = MeshletPrepassOcclusionUV(v, uv, steps);
        if (MaterialAlphaClip())
            clip(SampleBase(uv).alpha - D.alphaCutoff);
        return DepthNormalsOutput(MeshletSurfaceNormalWS(v, prim, bary, uv, isFrontFace), MeshletPrepassSmoothness(uv));
    }
    uv = MeshletParallaxUV(v, uv);
    if (MaterialAlphaClip())
    {
        // 패럴랙스면 옮긴 uv 의 알파 (URP DepthNormals / 색 패스와 같음). 아니면 모든 패스 공통 MeshletAlpha
        bool parallax = MeshletShaderId() == 0u && (MESHLET_SURFACE_FLAGS & MAT_PARALLAX) != 0;
        clip((parallax ? SampleBase(uv).alpha : MeshletAlpha(v.uv)) - D.alphaCutoff);
    }
    return DepthNormalsOutput(MeshletSurfaceNormalWS(v, prim, bary, uv, isFrontFace), MeshletPrepassSmoothness(uv));
}

float4 PSMeshletDepthNormals(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    MESHLET_PRIM_DEFAULT
    return DepthNormalsShade(UnpackVaryings(a, prim), prim, bary, isFrontFace);
}

float4 PSMeshletDepthNormalsAlphaTest(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    MESHLET_PRIM_DEFAULT
    return DepthNormalsShadeAlphaTest(UnpackVaryings(a, prim), prim, bary, isFrontFace);
}

// 렌더링 레이어 (2026-12-02, 데칼 레이어): URP 깊이-노멀 프리패스가 렌더링 레이어 텍스처 (R8/16/32_UInt) 를 두 번째 타깃으로 쓰는 구성
// (DBuffer 데칼 + Decal Layers) 에서는 URP LitDepthNormalsPass 의 _WRITE_RENDERING_LAYERS 처럼 SV_Target1 에 렌더러 레이어를 쓴다
// → URP 데칼 투영기가 meshlet 픽셀의 레이어를 보고 걸러낸다. 값 = D.renderingLayers (C# 이 _RenderingLayerMaxInt 로 자른 값).
struct DepthNormalsLayersOut
{
    float4 normal : SV_Target0;
    uint   layers : SV_Target1;
};

DepthNormalsLayersOut PSMeshletDepthNormalsLayers(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace)
{
    MESHLET_PRIM_DEFAULT
    DepthNormalsLayersOut o;
    o.normal = DepthNormalsShade(UnpackVaryings(a, prim), prim, bary, isFrontFace);
    o.layers = D.renderingLayers;
    return o;
}

DepthNormalsLayersOut PSMeshletDepthNormalsLayersAlphaTest(MeshletVaryings a, MESHLET_PRIM_INPUT float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace)
{
    MESHLET_PRIM_DEFAULT
    DepthNormalsLayersOut o;
    o.normal = DepthNormalsShadeAlphaTest(UnpackVaryings(a, prim), prim, bary, isFrontFace);
    o.layers = D.renderingLayers;
    return o;
}

// ---------------------------------------------------------------------------
// G 버퍼 타깃 진단 (2026-12-23, passKind = GBuffer + kGBufferTestPattern): 플러그인의 색 타깃 7 개 + 스텐실 바인딩만 확인한다 (평소 렌더링에는 쓰지 않음).
// 타깃마다 다른 상수를 써서 번호가 밀리거나 뷰 포맷 (sRGB / SNorm / UInt) 이 틀리면 값이 달라진다. 기대값은 Tests/gbufferTargetsTest.cs 와 같아야 한다.
// 번호의 뜻 = C# MeshletGBufferTarget (0 알베도, 1 스페큘러 + AO, 2 노멀 + 스무스니스, 3 라이팅, 4 깊이, 5 렌더링 레이어, 6 섀도 마스크).
// ---------------------------------------------------------------------------
struct GBufferTestOut
{
    float4 albedo          : SV_Target0;
    float4 specular        : SV_Target1;
    float4 normal          : SV_Target2;
    float4 lighting        : SV_Target3;
    float  depth           : SV_Target4;
    uint   renderingLayers : SV_Target5;
    float4 shadowMask      : SV_Target6;
};

GBufferTestOut PSMeshletGBufferTest(MeshletVaryings a, PrimitiveOut prim)
{
    GBufferTestOut o;
    o.albedo = float4(0.25, 0.5, 0.75, 0.2);
    o.specular = float4(0.2, 0.4, 0.6, 0.8);
    o.normal = float4(-0.6, 0.2, -1.0, 0.8);
    o.lighting = float4(2.5, 0.125, 4.0, 1.0);
    o.depth = a.pos.z;
    o.renderingLayers = D.renderingLayers;
    o.shadowMask = float4(0.8, 0.6, 0.4, 0.2);
    return o;
}

// ---------------------------------------------------------------------------
// 모션 벡터 패스 (AS 는 ASMeshlet 재사용): URP 모션 벡터 텍스처(R16G16_SFloat)의 meshlet 픽셀을 덮어쓴다.
// 깊이: 카메라 깊이에 LESS_EQUAL(역Z 는 GREATER_EQUAL) 테스트, 쓰기 없음 → 색 패스에서 보였던 픽셀만 기록.
// 래스터 컬링 / 알파 클립은 C# 이 색 패스와 같게 맞춘다 (뒷면·구멍에 모션 벡터가 새지 않도록).
// ---------------------------------------------------------------------------
struct MotionVertexOut
{
    float4 pos    : SV_Position; // 지터 포함 (색 패스와 같은 RasterPosition)
    float4 curCS  : CUR_CS;      // 지터 없는 현재 클립 위치
    float4 prevCS : PREV_CS;     // 지터 없는 이전 클립 위치 (이전 viewProj × 이전 렌더러 × 이전 인스턴스)
#if !defined(HMS_LEAN)
    float2 uv     : TEXCOORD0;   // 알파 클립용 (불투명 PSO 는 HMS_LEAN 으로 뺀다)
#endif
};

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSMeshletMotion(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                     in payload Payload p,
                     out vertices MotionVertexOut verts[MAX_VERTS],
                     out indices uint3 tris[MAX_PRIMS]
#if !defined(HMS_NO_FADE)
                     , out primitives LodFadePrimitive prims[MAX_PRIMS]
#endif
                     )
{
    uint m = p.meshlets[gid];
    Meshlet ml = LoadMeshlet(m);
    uint2 counts = MeshletOutputCounts(ml);
    SetMeshOutputCounts(counts.x, counts.y);

    if (gtid < counts.x)
    {
        Xform x = LoadXform(p.instance);
        Xform px = LoadPrevXform(p.instance);
        Vertex v = LoadVertex(ml, gtid);
        MotionVertexOut o;
        o.pos = RasterPosition(x, v.position);
        o.curCS = mul(D.nonJitteredViewProj, float4(ToWorld(x, v.position), 1.0));
        o.prevCS = mul(D.prevViewProj, float4(ToWorld(px, v.position), 1.0));
#if !defined(HMS_LEAN)
        o.uv = v.uv;
#endif
        verts[gtid] = o;
    }
    if (gtid < counts.y)
    {
        tris[gtid] = MeshletTriangle(ml, gtid);
#if !defined(HMS_NO_FADE)
        LodFadePrimitive fp;
        fp.lodFade = p.fade[gid];
        prims[gtid] = fp;
#endif
    }
}

// URP MotionVectorsCommon.hlsl CalcNdcMotionVectorFromCsPositions 와 같은 규약:
// (현재 NDC − 이전 NDC), D3D(UNITY_UV_STARTS_AT_TOP) 에서 y 반전, × 0.5 (NDC → UV 단위)
float2 MotionVectorNdc(float4 curCS, float4 prevCS)
{
    float2 velocity = curCS.xy * rcp(curCS.w) - prevCS.xy * rcp(prevCS.w);
    velocity.y = -velocity.y;
    return velocity * 0.5;
}

// 입력 시그니처는 MS 출력과 같게. 불투명 PS 는 uv / 삼각형 속성을 읽지 않는다 → 플러그인은 HMS_LEAN 변형 (MS 도 내보내지 않음) 을 쓴다
float4 PSMeshletMotion(MotionVertexOut v MESHLET_FADE_INPUT) : SV_Target
{
    return float4(MotionVectorNdc(v.curCS, v.prevCS), 0, 0);
}

#if !defined(HMS_LEAN) // 알파 테스트는 uv 가 있는 MS 와만 (크로스페이드가 꺼져 있으면 HMS_NO_FADE)
float4 PSMeshletMotionAlphaTest(MotionVertexOut v MESHLET_FADE_INPUT) : SV_Target
{
    MESHLET_FADE_CLIP(v.pos.xy) // 색 패스와 같은 픽셀 디더 → 보이는 레벨의 모션 벡터만
    if (MaterialAlphaClip())
        clip(MeshletAlpha(v.uv) - D.alphaCutoff);
    return float4(MotionVectorNdc(v.curCS, v.prevCS), 0, 0);
}
#endif

// ---------------------------------------------------------------------------
// 그림자 캐스터 패스 (AS 는 ASMeshlet 재사용, 카메라 콘 컬링은 C# 이 끄고 단면 캐스터는 빛 방향 콘 컬링 PASS_FLAG_LIGHT_CONE_CULL):
// URP ShadowCasterPass.hlsl GetShadowPositionHClip 과 같은 식.
//   positionWS += lightDir * bias.x                       (빛 방향 깊이 바이어스)
//   positionWS += normalWS * (1 - saturate(N·L)) * bias.y  (노멀 바이어스, 안쪽으로)
//   positionCS = viewProj * positionWS, z 를 근평면에 클램프 (방향광: 근평면 앞 캐스터를 납작하게)
// 하드웨어 깊이 바이어스(Unity SetGlobalDepthBias(1, 2.5) 대응)는 PSO 래스터라이저 상태.
// ---------------------------------------------------------------------------
struct ShadowVertexOut
{
    float4 pos : SV_Position;
#if !defined(HMS_LEAN)
    float2 uv  : TEXCOORD0; // 알파 클립용 (PS 없는 불투명 캐스터는 HMS_LEAN 으로 위치만)
#endif
};

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSMeshletShadow(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                     in payload Payload p,
                     out vertices ShadowVertexOut verts[MAX_VERTS],
                     out indices uint3 tris[MAX_PRIMS]
#if !defined(HMS_NO_FADE)
                     , out primitives LodFadePrimitive prims[MAX_PRIMS]
#endif
                     )
{
    uint m = p.meshlets[gid];
    Meshlet ml = LoadMeshlet(m);
    uint2 counts = MeshletOutputCounts(ml);
    SetMeshOutputCounts(counts.x, counts.y);

    if (gtid < counts.x)
    {
        Xform x = LoadXform(p.instance);
        Vertex v = LoadVertex(ml, gtid);
        float3 positionWS = ToWorld(x, v.position);
        float3 n = ToWorldNormal(x, v.normal);
        float len = length(n);
        float3 normalWS = len > 1e-8 ? n / len : float3(0, 1, 0);

        // 점 / 스폿 라이트: 빛 방향이 정점마다 다르다 (URP _LightPosition, D.mainLightDir 자리에 위치가 온다)
        bool punctual = (C.passFlags & PASS_FLAG_PUNCTUAL_SHADOW) != 0;
        float3 lightDir = punctual ? normalize(D.mainLightDir - positionWS) : D.mainLightDir;
        float invNdotL = 1.0 - saturate(dot(lightDir, normalWS));
        float scale = invNdotL * D.shadowBias.y;
        positionWS = lightDir * D.shadowBias.xxx + positionWS;
        positionWS = normalWS * scale.xxx + positionWS;

        float4 positionCS = mul(C.viewProj, float4(positionWS, 1.0));
        // URP ApplyShadowClamping (방향광만): 역Z 면 UNITY_NEAR_CLIP_VALUE = 1, 아니면 0 (D3D)
        if (!punctual)
        {
            if ((D.materialFlags & MAT_REVERSED_Z) != 0)
                positionCS.z = min(positionCS.z, positionCS.w);
            else
                positionCS.z = max(positionCS.z, 0.0);
        }

        ShadowVertexOut o;
        o.pos = positionCS;
#if !defined(HMS_LEAN)
        o.uv = v.uv;
#endif
        verts[gtid] = o;
    }
    if (gtid < counts.y)
    {
        tris[gtid] = MeshletTriangle(ml, gtid);
#if !defined(HMS_NO_FADE)
        LodFadePrimitive fp;
        fp.lodFade = p.fade[gid];
        prims[gtid] = fp;
#endif
    }
}

// 불투명 캐스터는 PS 없이 깊이만 (PSO 에 PS 를 넣지 않는다). 알파 클립 캐스터만 이 PS (URP ShadowPassFragment 의 Alpha 클립).
// LOD 크로스페이드 캐스터도 이 PS: 섀도맵 텍셀 좌표로 디더 (URP LOD_FADE_CROSSFADE 의 그림자 캐스터와 같은 방식 — 섀도 필터가 섞는다)
#if !defined(HMS_LEAN) // 불투명 캐스터의 HMS_LEAN MS (위치만) 에는 PS 가 없다
void PSMeshletShadowAlphaTest(ShadowVertexOut v MESHLET_FADE_INPUT)
{
    MESHLET_FADE_CLIP(v.pos.xy)
    if (MaterialAlphaClip())
        clip(MeshletAlpha(v.uv) - D.alphaCutoff);
}
#endif
