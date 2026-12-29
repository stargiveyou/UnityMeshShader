// UnityMeshShader — Unity D3D12 네이티브 플러그인 (Mesh Shader)
//
// Unity 가 녹화 중인 D3D12 커맨드 리스트(IUnityGraphicsD3D12v8::CommandRecordingState)에
// Amplification/Mesh/Pixel 파이프라인을 바인딩하고 DispatchMesh 를 직접 기록한다.
//  - 이벤트 설정: DontCare(렌더 스레드에서 호출, CommandRecordingState 사용) + ModifiesCommandBuffersState
//    (이벤트 후 Unity 가 PSO/루트 시그니처/RT 바인딩을 다시 설정하도록 알림)
//  - 렌더 타깃: C# 이 넘긴 UnityRenderBuffer → TextureFromRenderBuffer 로 ID3D12Resource 획득
//  - 버퍼: C# GraphicsBuffer.GetNativeBufferPtr() (ID3D12Resource*) → 에셋 버퍼 t0..t4 는 root SRV (GPU VA),
//    인스턴스 t10 / 컬링 목록 t11 은 드로우 슬롯 SRV 테이블의 구조화 버퍼 SRV (kLayoutMasks)
//  - 리소스 상태: RequestResourceState / NotifyResourceState 로 Unity 상태 추적과 동기화
//  - 드로우 슬롯: 드로우마다 플러그인 소유 링에서 슬롯 1개를 잡아 DrawData(업로드 힙 → root CBV b1)와
//    SRV 테이블 t0..t12 (셰이더 가시 디스크립터 힙: 에셋 버퍼 5 + 텍스처 5 + 인스턴스 + 컬링 목록 + 섀도맵)을 기록한다.
//    디스크립터는 프레임마다 머티리얼 / 카메라 / 버퍼별로 CPU 전용 힙에 한 번만 만들고 테이블은 복사로 만든다 (2026-12-25, DrawScratch).
//    슬롯은 Unity 프레임 펜스로 GPU 사용이 끝난 뒤에만 재사용한다. SetDescriptorHeaps 는 ModifiesCommandBuffersState 로 Unity 가 복구.
//    루트 시그니처 = 상수 40 + 테이블 1 + u0/b1/u1/b2 8 + 에셋 root SRV 10 = 59 DWORD (2026-11-26 M3-2 그림자 받기 b2, P0 57, 이전 61).
//  - 드로우 묶음 (2026-12-25, kEventList → DrawMeshletList): 한 패스의 드로우를 이벤트 하나로 받아 상태 요청 / 알림을 리소스마다 한 번만 하고,
//    타깃 / PSO / 테이블 / 루트 뷰는 앞 드로우와 달라진 것만 다시 묶는다. 예전 이벤트 (kEventMeshlet) 는 드로우 하나짜리 묶음이다.
//  - GPU 인스턴싱 (MeshletDrawParams.instancingMode):
//      Direct   : DispatchMesh(meshletGroups, instanceCount, 1). AS 가 인스턴스 구 → meshlet 컬링.
//      Indirect : 배치의 첫 서브메시 이벤트에서 CSCullInstances (같은 루트 시그니처, 컴퓨트) 가 보이는 인스턴스를
//                 플러그인 소유 컬링 버퍼에 압축 → 카운터를 args Y 로 복사 → ExecuteIndirect(DISPATCH_MESH).
//                 LOD 청크 모드 (M8-4, 2026-11-27, DrawData lodFlags LOD_FLAG_CHUNKS): 서브메시마다 CSCullLodChunks → CSLodChunkArgs 가
//                 컬링 버퍼의 작업 영역 (인스턴스 목록 뒤) 에 (인스턴스 슬롯, 청크) 목록과 인자를 쓰고 그 인자로 ExecuteIndirect.
//      모아서 준비 (2026-12-25, kEventPrepare): 위의 컬링을 드로우마다 하지 않고, 같은 단계의 렌더러들 것을 첫 드로우 앞에서 한꺼번에 한다 (PrepareDraws).
//      GPU 가 쓰는 버퍼(컬링/args)는 플러그인 소유 (Unity 버퍼에 쓰기 + 상태 요청을 섞으면 크래시했던 2026-11-25 교훈).
//  - 동적 인스턴스 버퍼 (2026-11-26 7번, kEventInstances): 인스턴스 버퍼도 플러그인 소유 (drawFlags kDrawFlagInstanceHandle → instances = 핸들).
//      메인 스레드 미러 (Auto: 사용자 인덱스 → 행렬식 부호 정렬 슬롯 + 이전 변환 자동 / Explicit: 배칭 그룹) → HMS_FlushInstances 가
//      바뀐 64 슬롯 덩어리를 대기 업로드로 → 패스가 드로우 앞에 넣는 Upload 이벤트가 업로드 링(펜스로 재사용) → CopyBufferRegion.
//      Instance.flags: 숨김 (AS / 컬링 CS 가 건너뜀), 틴트 (half4, Lit 베이스 색에 곱함). Unity GraphicsBuffer 리소스 경로도 남아 있다.
//  - 모션 벡터 (passKind = kPassMotion): 같은 AS + MSMeshletMotion/PSMeshletMotion 으로 URP 모션 벡터 텍스처(RG16F)에
//    카메라 깊이 테스트(쓰기 없음)로 그린다. DrawData 뒤쪽에 지터 없는 현재/이전 viewProj 와 이전 렌더러 행렬.
//  - 그림자 (passKind = kPassShadow, 2026-11-26 M3-1): 같은 AS + MSMeshletShadow (+ 알파 클립이면 PSMeshletShadowAlphaTest) 로
//    URP 메인 라이트 섀도 아틀라스(D16)의 캐스케이드 타일(MeshletDrawParams.viewport*)에 깊이만 쓴다. RTV 0개,
//    하드웨어 깊이 바이어스 = Unity SetGlobalDepthBias(1, 2.5) 대응 (HMS_SetShadowDepthBias 로 측정용 변경).
//  - 그림자 받기 (색 패스, 2026-11-26 M3-2): MeshletDrawParams.shadowReceiver (C# MeshletShadowReceiver: 섀도맵 UnityRenderBuffer +
//    URP 수신 상수 480 B) 가 있고 drawFlags bit0 이면 섀도맵 SRV 를 테이블 t12 에, 상수를 슬롯 +512 (root CBV b2) 에 쓴다.
//    받지 않는 드로우는 b2 의 cascadeCount = 0 (셰이더가 섀도맵에 접근하지 않음). 비교 샘플러 s2/s3 는 정적.
//  - HiZ 오클루전 컬링 (2026-11-27, Indirect): 카메라마다 플러그인 소유 HiZ (R32_FLOAT mip 피라미드, 쉬는 상태 kHiZRestState).
//    색 패스 1차 (hizMode Main): CSCullInstances 가 이전 프레임 HiZ + 그 viewProj (DrawData +240 에 넣음) 로 가려진 인스턴스를 보류 목록에 →
//    kEventHiZ 가 지금 깊이 (URP 불투명 + 1차 meshlet) 로 HiZ 를 다시 만듦 → 2차 (Post): 보류 목록을 이번 HiZ 로 다시 판정해 그린다.
//    Meshlet 단위 (2026-12-24, 모든 드로우): 1차 AS 가 이전 HiZ 에 가려진 meshlet 을 카메라의 보류 meshlet 목록에 → 2차 (List) 가 이번 HiZ 로 다시 판정.
//    모션 벡터 패스 (Test): 이번 HiZ 로 판정만. HiZ 가 무효 (첫 프레임 / 빌드 실패 / 번호 불일치) 면 판정 없이 그린다 (2차는 보류 전부).
//  - SSAO 프리패스 (passKind = kPassDepthNormals, 2026-11-27): 같은 AS + MSMeshlet + PSMeshletDepthNormals(AlphaTest) 로
//    URP _CameraNormalsTexture (R8G8B8A8_SNorm, drawFlags kDrawFlagColorSNorm) 에 월드 노멀, 깊이 버퍼에 깊이를 쓴다 (색 타깃 없으면 깊이만).
//    깊이 버퍼 = 프라이밍이면 카메라 깊이 첨부 (C# 이 뒤에 _CameraDepthTexture 로 복사), 아니면 깊이 포맷 _CameraDepthTexture.
//    2026-12-02 DBuffer 데칼: 같은 프리패스가 URP 데칼 투영기가 읽을 깊이 / 노멀도 채운다. colorBuffer1 (URP 렌더링 레이어 텍스처, UInt) 이 있으면
//    MRT 2 개 + PSMeshletDepthNormalsLayers(AlphaTest) 로 렌더러 레이어 (DrawData.renderingLayers) 를 쓴다 (데칼 레이어).
//    색 패스는 URP _DBufferTexture0..2 를 space1 SRV 로 읽는다 (0 = sRGB 뷰, srvKind 의 kUrpSrvSrgb).
//  - G 버퍼 (passKind = kPassGBuffer, 2026-12-23): 색 타깃 최대 7 개 (GBufferParams, colorBuffer1 칸이 가리킴) + 깊이 + 스텐실 쓰기.
//    타깃 번호의 뜻은 고정이고 URP 구성에 없는 타깃은 null (RTV 도 null). PS = PSMeshletUrpGBuffer(AlphaTest) (URP Lit 머티리얼 / 커스텀 셰이더,
//    URP LitGBufferPass 와 같은 값) — URP 리소스는 URP Lit 색 패스와 같은 카메라 스냅샷 + UnityPerDraw 를 쓰고 space1 테이블의 순서만 다르다
//    (kUrpGBufferCbvs / kUrpGBufferSrvs). 진단 PS (PSMeshletGBufferTest) 는 타깃 / 스텐실이 맞게 쓰이는지만 본다.
// 자체 Agility SDK 를 포함하지 않는다 (Unity/UnityRHI 가 만든 디바이스를 그대로 사용).
//
// 이벤트
//  kEventCubes   : 절차적 큐브 그리드 PoC (DrawParams)
//  kEventMeshlet : Unity Mesh → meshlet 렌더링 + 디버그 뷰 + 머티리얼 + 인스턴싱 (MeshletDrawParams)
//  kEventInstances : 동적 인스턴스 버퍼 업로드 / 해제 (InstanceEventParams)
//  kEventHiZ     : 카메라 깊이 → HiZ (HiZEventParams)
//  kEventPrepare : 한 단계의 Indirect 드로우를 한꺼번에 컬링 (MeshletDrawParams 사본의 연결 리스트)
//  kEventList    : 위의 일들 (인스턴스 업로드 / 모아서 준비 / 드로우 여러 개) 을 이벤트 하나로 (EventBlock 의 연결 리스트, 2026-12-25)

#ifndef NOMINMAX
#define NOMINMAX // windows.h 의 min/max 매크로가 std::min/std::max 를 가리지 않게
#endif
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>

#include <DirectXPackedVector.h> // XMConvertFloatToHalf (인스턴스 틴트 half4)

#include <atomic>
#include <cfloat>
#include <climits>
#include <cmath>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <iterator>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <tuple>
#include <type_traits>
#include <unordered_map>
#include <vector>
#include <algorithm>

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsD3D12.h"
#include "IUnityLog.h"

#include "ShadersGenerated.h" // g_ASMain/g_MSMain/g_PSMain, g_ASMeshlet/g_MSMeshlet/g_PSMeshlet/g_PSMeshletAlphaTest, g_CSCullInstances,
                              // g_MSMeshletMotion/g_PSMeshletMotion/g_PSMeshletMotionAlphaTest,
                              // g_MSMeshletShadow/g_PSMeshletShadowAlphaTest, g_PSMeshletUrpLit(Spec)(AlphaTest) (signed DXIL)
#include "ShadersFullVertexGenerated.h" // 위 MS 중 정점을 읽는 것의 48 B 정점 변형 g_...Full (HMS_FULL_VERTEX, 2026-12-23)
#include "ShadersReducedOutputGenerated.h" // 남는 출력 더 빼기 (2026-12-26): g_...NoFade, 알파 클립 g_...Lean, g_...NoTangent 와 그 MS 의 g_...Full
#include "UrpBindingsGenerated.h" // URP Lit PS 의 URP cbuffer / 텍스처 / 샘플러 레지스터 (Tools/urp_bindings.py, 2026-11-26)
#include "ShaderNamesGenerated.h" // g_CustomShaderNames[64]: 이 DLL 에 컴파일된 커스텀 셰이더 (Tools/shader_ids.py, 2026-12-29)

using Microsoft::WRL::ComPtr;

namespace
{
constexpr int kEventCubes = 0x48530001;   // 'HS' + 1
constexpr int kEventMeshlet = 0x48530002; // 'HS' + 2
constexpr int kEventInstances = 0x48530003; // 'HS' + 3: 동적 인스턴스 버퍼 업로드 / 해제 (InstanceEventParams, 2026-11-26 7번)
constexpr int kEventHiZ = 0x48530004;       // 'HS' + 4: 카메라 깊이 → HiZ (HiZEventParams, 2026-11-27)
constexpr int kEventPrepare = 0x48530005;   // 'HS' + 5: 한 패스의 Indirect 드로우를 모아서 컬링 (이어진 MeshletDrawParams 사본들, 2026-12-25)
constexpr int kEventList = 0x48530006;      // 'HS' + 6: 업로드 / 준비 / 드로우의 묶음 (EventBlock, 2026-12-25)

constexpr UINT kCubeConstantCount = 28;
constexpr UINT kMeshletConstantCount = 40;   // MeshletRender.hlsl Constants (b0)
constexpr UINT kMeshletSrvCount = 5;         // 에셋 버퍼 t0..t4 (MeshletDrawParams.buffers)
constexpr UINT kMeshletTextureCount = 5;     // t5..t9 (Base, Normal, MetallicGloss, Occlusion, Emission)
// 드로우 슬롯 SRV 테이블 (셰이더 가시 힙, t0..t12 연속 1 범위). 2026-11-26 P0: 루트 SRV 7개 + 텍스처 테이블 → 테이블 1개.
constexpr UINT kTableTextures = kMeshletSrvCount;            // t5
constexpr UINT kTableInstances = kTableTextures + kMeshletTextureCount; // t10
constexpr UINT kTableCullIn = kTableInstances + 1;           // t11
constexpr UINT kTableShadowMap = kTableCullIn + 1;           // t12 URP 메인 라이트 섀도 아틀라스 (그림자 받기, 2026-11-26 M3-2)
constexpr UINT kTableDetail = kTableShadowMap + 1;           // t13..t15 URP Lit 디테일 (마스크 / 알베도 / 노멀, 2026-11-26)
constexpr UINT kDetailTextureCount = 3;
constexpr UINT kTableLod = kTableDetail + kDetailTextureCount; // t16 Meshlet LOD 데이터 (MeshletLodData 48 B, 2026-11-26 M8-2)
constexpr UINT kTableHiZ = kTableLod + 1;                    // t17 HiZ (R32_FLOAT mip 피라미드, 2026-11-27)
constexpr UINT kTableVertexColors = kTableHiZ + 1;           // t18 정점 색 (uint RGBA8, 2026-11-27 커스텀 셰이더 — PS 가 삼각형의 정점 색을 읽어 보간)
constexpr UINT kTableExtraTextures = kTableVertexColors + 1; // t19..t22 머티리얼 텍스처 슬롯 8..11 (t19 = URP Lit _ParallaxMap, 9..11 커스텀 셰이더, 2026-12-02)
constexpr UINT kExtraTextureCount = 4;
constexpr UINT kMaterialTextureCount = kMeshletTextureCount + kDetailTextureCount + kExtraTextureCount; // 12 (MeshletDrawParams.textures + texturesExtra)
constexpr UINT kTableSrvCount = kTableExtraTextures + kExtraTextureCount; // 23 (space0 범위 크기)
// 슬롯 = space0 SRV t0..t22 | space1 URP CBV (b0..) | space1 URP SRV (t0..). URP 쪽은 URP Lit PS 만 읽는다 (Tools/urp_bindings.py)
constexpr UINT kSlotUrpCbvBase = kTableSrvCount;
constexpr UINT kSlotUrpSrvBase = kSlotUrpCbvBase + kUrpCbvCount;
constexpr UINT kSlotDescriptors = 48;        // 슬롯당 디스크립터 간격 (2026-12-23: 40 → 48, URP 17.7 은 노출 텍스처까지 41 칸)
constexpr uint32_t kTextureRegisterMask = 0x3E0u | (1u << kTableShadowMap) | (7u << kTableDetail) | (1u << kTableHiZ) |
                                          (0xFu << kTableExtraTextures); // 루트 SRV 가 될 수 없는 레지스터 (텍스처)
// 머티리얼 텍스처 슬롯 i (C# MeshletTextureSlot, MeshletLitDefines.hlsl TEX_*) → space0 레지스터
constexpr UINT MaterialTextureRegister(UINT i)
{
    return i < kMeshletTextureCount ? kTableTextures + i
         : i < kMeshletTextureCount + kDetailTextureCount ? kTableDetail + (i - kMeshletTextureCount)
         : kTableExtraTextures + (i - kMeshletTextureCount - kDetailTextureCount);
}
static_assert(MaterialTextureRegister(8) == 19 && MaterialTextureRegister(11) == 22, "TEX_PARALLAX = t19, 슬롯 11 = t22 (MeshletRender.hlsl)");
static_assert(kSlotUrpSrvBase + kUrpSrvCount <= kSlotDescriptors, "SRV/CBV table must fit in a draw slot");
// URP $Globals 는 space0 의 빈 b 레지스터에 자동 배치된다 (URP Lit PS 는 그림자 받기 S(b2) 를 쓰지 않는다) → 루트 CBV b2 에 스냅샷 $Globals
static_assert(kUrpGlobalsRegister == 2 && kUrpGlobalsSpace == 0, "URP $Globals must land on b2 (root CBV kRootShadowReceiver) - check urp_lit_bindings.txt");
// 구조화 버퍼 SRV 의 요소 크기 (MeshletRender.hlsl 구조체 = C# Marshal.SizeOf). 테이블 SRV 는 stride 가 셰이더와 같아야 한다.
constexpr UINT kBufferStrides[kMeshletSrvCount] = {
    20, // t0 PackedVertex (C# MeshletPackedVertex, 2026-12-23). kDrawFlagPackedVertices 가 없으면 kFullVertexStride
    16, // t1 MeshletHeader {vertexOffset, triangleOffset, counts, vertexBase} (C# MeshletDescGpu)
    4,  // t2 MeshletVertices uint (16 비트 번호 2 개 또는 32 비트 번호 1 개)
    4,  // t3 MeshletTriangles uint (8bit × 3 패킹)
    48, // t4 MeshletBounds {center, radius, coneApex, coneCutoff, coneAxis, submesh}
};
constexpr UINT kFullVertexStride = 48;       // t0 압축하지 않은 Vertex {position, normal, tangent, uv} (HMS_FULL_VERTEX MS)
constexpr UINT kLodStride = 48;              // t16 MeshletLodData {self, parent, selfError, parentError, level, pad} (C# MeshletLodGpu)
constexpr UINT kVertexColorStride = 4;       // t18 uint (Unity Color32)
constexpr UINT kInstanceStride = 112;        // t10 Instance (C# MeshletInstance)
constexpr UINT kCullStride = 4;              // t11 uint
constexpr UINT kDrawDataSize = 704;          // MeshletRender.hlsl DrawData (b1): 색 패스 240 + 모션 벡터 176 + URP Lit 48 + LOD 48 (2026-11-27 M8-4: +16)
                                             // + 커스텀 셰이더 파라미터 128 (float4 × 8, 2026-11-27) + 인스턴스 거리 컬링 16 (2026-12-01)
                                             // + 머티리얼 확장 16 (textureClampMask / parallax, 2026-12-02) + 정점 압축 상수 32 (2026-12-23)
// DrawData 안의 LOD 필드 (플러그인이 슬롯 복사본을 고친다, 2026-11-27 M8-4 계층 컬링)
constexpr UINT kDrawDataLodFlagsOffset = 484;
constexpr UINT kDrawDataLodChunkCountOffset = 492;
constexpr UINT kDrawDataLodWorkBaseOffset = 496;
constexpr UINT kDrawDataLodWorkCapacityOffset = 500;
constexpr uint32_t kLodFlagChunks = 0x20000000u; // MeshletRender.hlsl LOD_FLAG_CHUNKS
// HiZ (2026-11-27): 플러그인이 슬롯 복사본에 쓴다. +240 = nonJitteredViewProj 자리 (색 패스는 안 씀) ← 1차의 이전 프레임 HiZ viewProj,
// +504 = hizInfo {깊이 너비 | 높이 << 16, mip 수 | HIZ_* << 8}
// 알파 투 커버리지 (2026-11-27): 플러그인이 PSO 에 켜면 슬롯 복사본의 materialFlags (+92) 에 MAT_ALPHA_TO_COVERAGE 를 세운다
constexpr UINT kDrawDataMaterialFlagsOffset = 92;
constexpr uint32_t kMatAlphaToCoverage = 0x1000000u; // MeshletRender.hlsl MAT_ALPHA_TO_COVERAGE
constexpr UINT kDrawDataHiZViewProjOffset = 240;
constexpr UINT kDrawDataHiZInfoOffset = 504;
constexpr UINT kDrawDataCullListBaseOffset = 700;   // 컬링 버퍼 안 이 배치의 보이는 목록 시작 (2026-12-25)
static_assert(kDrawDataCullListBaseOffset + 4 == kDrawDataSize, "cullListBase is the last DrawData field");
constexpr uint32_t kHiZTest = 1;   // MeshletRender.hlsl HIZ_TEST
constexpr uint32_t kHiZDefer = 2;  // HIZ_DEFER
constexpr uint32_t kHiZPost = 4;   // HIZ_POST
constexpr uint32_t kHiZDeferMeshlet = 8; // HIZ_DEFER_MESHLET
constexpr uint32_t kHiZList = 16;        // HIZ_LIST
// MeshletDrawParams.hizMode (C# MeshletDrawParams.k_HiZMode*): bit0-7 모드, bit8-31 보류 meshlet 목록 번호 (Main / List, 카메라 안에서 1 부터, 0 = 없음)
constexpr uint32_t kHiZModeMask = 0xFF;
constexpr uint32_t kHiZListIdShift = 8;
constexpr uint32_t kHiZModeNone = 0;
constexpr uint32_t kHiZModeMain = 1; // 색 패스 1차: 이전 HiZ 로 보류 (HiZ 가 무효면 판정 없음). 보류 카운터를 0 으로
constexpr uint32_t kHiZModePost = 2; // 색 패스 2차: 보류 목록 → 이번 HiZ (hizSeq 일치) 로 판정 (불일치면 전부 그림)
constexpr uint32_t kHiZModeTest = 3; // 판정만 (모션 벡터 패스): 이번 HiZ (hizSeq 일치) 에 가려지면 버림
constexpr uint32_t kHiZModeList = 4; // 색 패스 2차: 보류 meshlet 목록 → 이번 HiZ (hizSeq 일치) 로 판정 (불일치면 전부 그림). 1차가 목록을 안 만들었으면 건너뜀
// 보류 meshlet 목록 (카메라마다 버퍼 1개, 1차 드로우마다 영역 1개): 영역 = [인자 3 + 개수 1 + 항목 3 × 용량] uint (MeshletRender.hlsl HIZ_LIST_ITEM)
constexpr UINT kHiZListHeader = 4;
constexpr UINT kHiZListItem = 3;
constexpr UINT kHiZListMaxItems = 131072;            // 드로우마다 (1.5 MB). 넘친 그룹은 1차가 바로 그린다
constexpr UINT64 kHiZListMaxSize = 16u * 1024 * 1024; // 카메라마다 (uint 개수 = 64 MB). 자리가 없는 드로우는 meshlet 판정 없이 그린다
constexpr UINT kHiZGroupSize = 8;    // MeshletHiZ.hlsl numthreads(8, 8, 1)
// HiZ 텍스처의 쉬는 상태: 드로우의 디스크립터 테이블은 픽셀 셰이더에도 보이므로 (읽지 않아도) 두 상태가 모두 필요하다
constexpr D3D12_RESOURCE_STATES kHiZRestState = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
constexpr UINT kHiZConstantCount = 8;
// 슬롯 = [0, 704) DrawData (b1) | [768, 1248) 그림자 받기 상수 (b2) | [1248, 1260) Indirect 인자 초기값 | [1280, 2016) URP UnityPerDraw (space1).
// CBV 주소는 256 정렬. (2026-11-27 커스텀 셰이더: DrawData 512 → 640 이라 b2 / UnityPerDraw 를 256 씩 뒤로)
constexpr UINT kShadowReceiverOffset = 768;
constexpr UINT kShadowReceiverCbvSize = 480; // MeshletRender.hlsl ShadowReceiver (b2) = C# MeshletShadowReceiver 의 CBV 부분
constexpr UINT kDrawDataSlotSize = 2048;     // 2026-11-26 M3-2: 512 → 1024 (b2 추가), URP Lit: 2048 (UnityPerDraw)
constexpr UINT kUrpPerDrawOffset = 1280;
static_assert(kUrpPerDrawOffset + kUrpPerDrawSize <= kDrawDataSlotSize, "UnityPerDraw must fit in the slot");
static_assert(kShadowReceiverOffset % D3D12_CONSTANT_BUFFER_DATA_PLACEMENT_ALIGNMENT == 0, "b2 must be 256-aligned");
static_assert(kShadowReceiverOffset + kShadowReceiverCbvSize <= kDrawDataSlotSize, "shadow receiver must fit in the slot");
// 슬롯의 남는 공간 (b2 뒤) = Indirect 인자 초기값 {meshletGroups, 0, 1}. 드로우마다 args 링으로 복사한 뒤
// Y 를 컬링 버퍼의 배치 카운터(보이는 인스턴스 수)로 덮어쓴다. (2026-11-27: DrawData 가 512 가 되어 b2 앞에서 뒤로 옮김)
constexpr UINT kArgsInitOffset = kShadowReceiverOffset + kShadowReceiverCbvSize;
constexpr UINT kArgsSlotSize = 16;           // D3D12_DISPATCH_MESH_ARGUMENTS (12) → 16 정렬
static_assert(kDrawDataSize <= kShadowReceiverOffset, "DrawData must fit before b2");
static_assert(kArgsInitOffset + sizeof(D3D12_DISPATCH_MESH_ARGUMENTS) <= kUrpPerDrawOffset, "args init must fit between b2 and UnityPerDraw");
// MeshletDrawParams.drawFlags
constexpr uint32_t kDrawFlagReceiveShadows = 1; // 색 패스: shadowReceiver 가 있으면 그림자를 받는다 (머티리얼/렌더러 설정)
constexpr uint32_t kDrawFlagInstanceHandle = 2; // instances = 플러그인 인스턴스 버퍼 핸들 (HMS_CreateInstanceBuffer), 아니면 ID3D12Resource*
constexpr uint32_t kDrawFlagUrpLit = 4;         // 색 패스: URP Lit PS (urpFrame / urpPerDraw 필요, 2026-11-26). G 버퍼 패스는 늘 URP PS 라 보지 않는다
constexpr uint32_t kDrawFlagUrpSpecular = 8;    //   + _SPECULAR_SETUP 변형 (G 버퍼 패스도)
constexpr uint32_t kDrawFlagColorSNorm = 16;    // 색 타깃이 SNorm (SSAO 프리패스: URP _CameraNormalsTexture R8G8B8A8_SNorm) — typeless 면 SNORM 뷰로
constexpr uint32_t kDrawFlagAlphaToCoverage = 32; // URP Lit 색 패스 + 알파 클립: 머티리얼의 AlphaToMask 가 켜져 있다 → MSAA 타깃이면 알파 투 커버리지 PSO
constexpr uint32_t kDrawFlagSmallMeshlets = 64; // 드로우가 디스패치하는 meshlet 이 모두 정점 64 이하 → MS 를 출력 정점 64 선언 (g_MSMeshlet64 등, 2026-12-03 — 그림자 / 모션은 2 단계)
constexpr uint32_t kDrawFlagNoIds = 128;        // PS 가 meshlet / 인스턴스 번호를 쓰지 않는다 (C# 판단: 표준 셰이더, 정점 색 / 하이라이트 없음) → URP Lit / 깊이-노멀 PSO 를
                                                // 번호 없는 MS 출력 (HMS_NO_IDS) 으로. 플러그인이 더 따진다: 인스턴스 틴트를 쓴 적 없는 버퍼만 (2026-12-03)
constexpr uint32_t kDrawFlagPackedVertices = 256; // vertices = 압축 정점 20 B. 없으면 48 B 정점 → MS 를 HMS_FULL_VERTEX 변형 (g_...Full) 으로 (2026-12-23)
constexpr uint32_t kDrawFlagNoLodFade = 512;    // LOD 크로스페이드가 꺼진 드로우 (2026-12-26) → 알파 클립 PSO 도 삼각형 속성 없는 변형으로 (HMS_NO_FADE / HMS_LEAN)
constexpr uint32_t kDrawFlagNoTangent = 1024;   // 머티리얼이 탄젠트를 쓰지 않는다 (C# 판단: 표준 셰이더, 노멀맵 / 디테일 / 패럴랙스 없음) → 번호 없는 색 / G 버퍼 / 깊이-노멀 PSO 를
                                                // 탄젠트 없는 변형 (HMS_NO_TANGENT) 으로 (2026-12-26)

// 동적 인스턴스 버퍼 (2026-11-26 7번). Instance.flags 비트 (MeshletRender.hlsl INST_*)
constexpr uint32_t kInstanceHidden = 1;      // AS / 컬링 CS 가 건너뛴다 (화면·통계·모션 벡터·그림자 모두에서 빠짐)
constexpr uint32_t kInstanceTinted = 2;      // tintRG/tintBA (half4) 를 Lit 베이스 색에 곱한다
constexpr uint32_t kInstanceModeAuto = 0;    // 사용자 인덱스 → 슬롯 (행렬식 양수 먼저, 플러그인이 정렬), 이전 변환 = 프레임 규칙 (아래)
constexpr uint32_t kInstanceModeExplicit = 1; // 슬롯 = 인덱스, 순서·이전 변환은 호출자가 준다 (배칭 그룹)
constexpr UINT kInstanceChunk = 64;          // 더티 추적 단위 (슬롯 64개 = 7 KB)
constexpr UINT64 kUploadRingSize = 32ull << 20; // 업로드 링 (프레임 펜스로 재사용). 넘치면 그 업로드만 임시 업로드 버퍼
constexpr uint32_t kInstanceOpUpload = 1;
constexpr uint32_t kInstanceOpRelease = 2;

// GPU 인스턴싱 (MeshletDrawParams.instancingMode)
constexpr uint32_t kInstancingOff = 0;
constexpr uint32_t kInstancingDirect = 1;    // DispatchMesh(meshletGroups, instanceCount, 1), AS 가 인스턴스 구 컬링
constexpr uint32_t kInstancingIndirect = 2;  // CSCullInstances → ExecuteIndirect(DISPATCH_MESH)
// 진단 플래그 (HMS_SetDebugFlags, 2026-12-01 Indirect frames-in-flight 버그 원인 나누기)
constexpr uint32_t kDbgIndirectAsDirect = 1; // Indirect 드로우를 Direct 경로로 (컴퓨트 / ExecuteIndirect 없음, FLAG_INDIRECT 끔)
constexpr uint32_t kDbgDummyCompute = 2;     // Indirect 가 아닌 드로우에서도 컴퓨트 루트 시그니처 / 인자 / 컬링 PSO 를 바인딩 (디스패치 없음)
constexpr uint32_t kDbgGlobalBarrier = 4;    // 이벤트 앞뒤에 전역 UAV + aliasing 배리어
constexpr uint32_t kDbgDrawBarriers = 16;    // 통계 버퍼 (통계를 안 모아도) 와 인스턴스 버퍼를 드로우마다 전환 (2026-12-24 전의 방식, 비교용 — 인스턴스 업로드가 없는 프레임에서만)
constexpr uint32_t kDbgCullEveryDraw = 8;    // Indirect 의 모든 서브메시 드로우에서 컬링 CS 실행 (결과 재사용 없음)
constexpr uint32_t kDbgCpuTiming = 32;      // 이벤트의 CPU 시간을 구간별로 센다 (HMS_GetCpuTimes, 2026-12-25). 그리는 방식은 바꾸지 않으므로 kDbgAny 에 넣지 않는다
constexpr uint32_t kDbgAny = kDbgIndirectAsDirect | kDbgDummyCompute | kDbgGlobalBarrier | kDbgDrawBarriers | kDbgCullEveryDraw; // 하나라도 켜면 모아서 준비하지 않는다
constexpr uint32_t kCullFlagRunCull = 1;     // 이 이벤트에서 배치의 인스턴스 컬링 CS 를 먼저 실행 (배치의 첫 서브메시)
constexpr uint32_t kCullFlagIdShift = 8;     // cullFlags bit8-31 = 모아서 준비한 드로우의 번호 (C# MeshletPrepare, 0 = 드로우가 스스로 컬링)
// 모아서 준비 (kEventPrepare): 패스마다 버퍼 1개를 그 패스의 드로우들이 나눠 쓴다
constexpr UINT64 kPrepareWorkBudget = 1u << 22;     // 패스마다 LOD 청크 작업 항목 수 합 (32 MB). 넘으면 드로우마다 비율대로 줄이고, 그래도 넘친 드로우는 평평한 LOD 판정으로
constexpr UINT64 kPrepareMaxSize = 1ull << 28;      // 패스마다 uint 개수 (1 GB) — 넘으면 준비하지 않고 드로우마다 컬링한다
constexpr UINT64 kPrepareArenaAlign = 16384;        // uint 개수 (64 KB = 커밋 리소스 단위)
constexpr UINT64 kPrepareArenaIdleFrames = 120;     // 이만큼 쓰지 않은 버퍼는 해제
constexpr UINT kPrepareEntryUints = 4;              // MeshletRender.hlsl CSPrepareClear / CSPrepareArgs 의 표 항목
// 색 패스 처리량 진단 (HMS_SetPerfDiag, 2026-12-02, Shaders/MeshletPerfDiag.hlsl — Tests/msBottleneckDiag.cs). 색 종류 PSO 의 셰이더만 바꾼다
constexpr int kPerfDiagNone = 0;
constexpr int kPerfDiagCheapPs = 1;          // MS 그대로, PS 는 입력을 전부 읽고 거의 상수 색
constexpr int kPerfDiagPosFull = 2;          // MS 출력 = 위치만 (정점 페치 / 변환은 그대로), PS 상수
constexpr int kPerfDiagPosMin = 3;           // MS 가 위치만 읽고 위치만 출력, PS 상수
constexpr int kPerfDiagEmptyMs = 4;          // MS 그룹은 뜨지만 출력 0, PS 상수
constexpr int kPerfDiagAsOnly = 5;           // AS + 컬링만 (MS 그룹 없음)
constexpr int kPerfDiagTriStats = 6;         // 색 패스 그대로 + 삼각형 분류 통계 (Stats[12..15])
// 정점 출력 줄이기 비교 (2026-12-03) — PS 는 모두 kPerfDiagCheapPs 처럼 입력을 전부 읽고 거의 상수 색
constexpr int kPerfDiagLegacyOut = 7;        // 1.0.1 정점 출력 (6 행, 번호 정점마다, 128 선언)
constexpr int kPerfDiagOut128 = 8;           // 지금 정점 출력 (4 행 + 번호는 삼각형 속성) 을 128 선언으로 (kDrawFlagSmallMeshlets 무시)
constexpr int kPerfDiagNoIds = 9;            // 8 에서 meshlet / 인스턴스 번호를 뺀 것 (g_MSMeshletNoIds, 128 선언)
constexpr int kPerfDiagForceIds = 10;        // 평소 셰이더 그대로, kDrawFlagNoIds 무시 (번호 있는 PSO — 0 과 비교)
// 출력 줄이기 2 단계 비교 (2026-12-03) — 평소 셰이더, 그림 그대로. 이 셋은 색 패스만이 아니라 모든 패스에 (출력 구성만 바꾼다)
constexpr int kPerfDiagNoLean = 11;          // HMS_LEAN 끔 (모든 패스): 색 / 깊이-노멀 = 1 단계 그대로 (삼각형 속성 있음), 그림자 / 모션 = 전체 출력 (64 선언은 그대로)
constexpr int kPerfDiagShadowMotion128 = 12; // 그림자 / 모션 MS 를 128 선언으로 (HMS_LEAN 은 그대로)
constexpr int kPerfDiagShadowMotionOld = 13; // 그림자 / 모션 MS 를 1 단계 그대로 (128 선언 + 전체 출력). 색 / 깊이-노멀은 평소
// 남는 출력 더 빼기 비교 (2026-12-26) — 위 셋처럼 평소 셰이더, 그림 그대로, 모든 패스
constexpr int kPerfDiagKeepOutputs = 14;     // 2 단계 그대로: kDrawFlagNoLodFade / kDrawFlagNoTangent 무시
constexpr int kPerfDiagKeepTangent = 15;     // 크로스페이드 출력만 빼고 탄젠트는 그대로 (kDrawFlagNoTangent 무시)
constexpr int kPerfDiagCount = 16;
constexpr UINT kConstSelectedMeshlet = 31;   // Constants.selectedMeshlet — kPerfDiagTriStats 는 뷰포트 크기 / 래스터 컬 모드를 여기에
// MeshletDrawParams.passKind
constexpr uint32_t kPassColor = 0;           // 색 + 깊이 (AS → MSMeshlet → PSMeshlet)
constexpr uint32_t kPassMotion = 1;          // URP 모션 벡터 텍스처 (AS → MSMeshletMotion → PSMeshletMotion), 깊이 테스트만
constexpr uint32_t kPassShadow = 2;          // URP 메인 라이트 섀도 아틀라스 (AS → MSMeshletShadow [→ PSMeshletShadowAlphaTest]), 깊이만
constexpr uint32_t kPassDepthNormals = 3;    // SSAO 프리패스 (2026-11-27): URP 노멀 텍스처 (색, 없으면 생략) + 깊이 (AS → MSMeshlet → PSMeshletDepthNormals)
constexpr uint32_t kPassGBuffer = 4;         // G 버퍼 (2026-12-23): 색 타깃 여러 개 + 깊이 + 스텐실 쓰기. 타깃은 colorBuffer1 이 가리키는 GBufferParams 로 받는다
// G 버퍼 색 타깃 수. 번호 = PS 의 SV_Target 번호이고 뜻이 고정이다 (C# MeshletGBufferTarget): 0 알베도 + 플래그, 1 스페큘러 + AO, 2 노멀 + 스무스니스,
// 3 라이팅 (이미션 / GI), 4 깊이 (R32F), 5 렌더링 레이어 (UInt), 6 섀도 마스크. 쓰지 않는 타깃은 null (중간이 비어도 된다)
constexpr UINT kGBufferTargetCount = 7;
// 그림자 패스 하드웨어 깊이 바이어스 (Unity 규약 값: URP ShadowUtils.RenderShadowSlice 의 SetGlobalDepthBias(1.0, 2.5)).
// 역Z 면 부호를 뒤집어 D3D12 DepthBias / SlopeScaledDepthBias 로 넣는다. 단위 대응은 2026-11-26 M3-1 V2 측정으로 확인.
constexpr int kDefaultShadowDepthBias = 1;
constexpr float kDefaultShadowSlopeBias = 2.5f;
constexpr float kShadowSlopeUnit = 64.0f;    // MeshletDrawParams.blendState (그림자 패스) = 경사 바이어스 × 64 (C# k_ShadowSlopeUnit)
constexpr UINT kCullBatches = 256;           // 배치 카운터 수 (MeshletRender.hlsl CULL_BATCHES = C# k_MaxBatches)
// 컬링 버퍼 앞부분 uint 개수 (MeshletRender.hlsl CULL_HEADER): 보이는 수 [0, 256) + HiZ 보류 수 [256, 512) (2026-11-27: 256 → 512).
// 그 뒤 인스턴스마다 2 칸 (배치의 보이는 목록 + 보류 목록), 그 뒤 LOD 청크 작업 영역.
constexpr UINT kCullHeader = 2 * kCullBatches;
constexpr UINT kCullGroupSize = 64;          // MeshletRender.hlsl CULL_GROUP_SIZE
// DispatchMesh 한도 (D3D12 명세): 차원마다 65535, 곱 2^22. C# 이 배치를 이 안으로 나눈다 (여기서도 검사).
constexpr UINT kMaxDispatchDim = 65535;
constexpr UINT64 kMaxDispatchGroups = 1ull << 22;
constexpr UINT kRingSlots = 4096;            // 드로우 슬롯 (프레임당 드로우 수 × 진행 중 프레임 수보다 충분히 크게)
// RTV/DSV CPU 디스크립터 링. 네이티브 그래픽스 잡(Split)에서는 플러그인 이벤트가 여러 워커 스레드에서
// 동시에 실행될 수 있어, 디스크립터 1개를 공유하면 Create*View 와 OMSetRenderTargets 사이에 다른 스레드가
// 덮어써 깨진 디스크립터가 기록된다 (2026-11-25 크래시: "failed to Close a command list (80070057)" 의 유력 원인).
// OMSetRenderTargets 가 호출 시점에 내용을 복사하므로, 동시에 진행 중인 이벤트 수보다 크기만 하면 된다.
constexpr UINT kTargetDescriptors = 1024;
// 드로우 테이블을 복사해 올 디스크립터를 만들어 두는 CPU 전용 힙 (MaterialTable / CameraTable / BufferSrv). 프레임마다 처음부터 다시 쓴다
constexpr UINT kTemplateDescriptors = 32768;
constexpr UINT kTemplateMaxPerDraw = kTableSrvCount + (1 + kUrpCbvCount + kUrpSrvCount) + 3; // 드로우 하나가 새로 만들 수 있는 수
constexpr DWORD kSlotWaitTimeoutMs = 2000;   // 드로우 슬롯이 모두 GPU 에 있을 때 가장 오래된 프레임을 기다리는 시간의 상한

// 통계 버퍼 (플러그인 소유). 예전에는 C# GraphicsBuffer 를 쓰고 Unity 가 같은 커맨드 버퍼에서 SetBufferData/AsyncReadback 으로
// 함께 다뤘는데, 버퍼 생성 직후 첫 드로우에서 RequestResourceState(stats) 가 Unity D3D12Object::GetOrCreate → D3D12Core 에서
// 죽었다 (2026-11-25, 재시작 후 첫 드로우 6/6 크래시, collectStats 를 끄면 2/2 정상). Unity 가 전혀 모르는 버퍼로 바꾼다.
constexpr UINT kStatsSlots = 256;            // 슬롯 0 = 통계를 안 모음 (statsDummy 를 묶는다)
constexpr UINT kStatsSlotBytes = 64;         // uint[16] (2026-11-27 HiZ: 32 → 64, [8] 가려진 인스턴스 [9] 되살린 인스턴스 [10] 가려진 meshlet,
                                             // 2026-12-01 [11] 거리 컬링된 인스턴스)
constexpr UINT kStatsReadbackEntries = 4096; // readback 링 (복사 1회 = 엔트리 1개)
constexpr UINT kStatsHistory = 4;            // 슬롯마다 최근 복사 기록 (펜스가 지난 것 중 최신을 읽는다)
constexpr uint32_t kStatsBegin = 1;
constexpr uint32_t kStatsEnd = 2;

// ---- 스레드 안전 수정 스위치 ----
// 2026-11-25 크래시: 새로 만든 stats 버퍼에 대한 첫 RequestResourceState 가 Unity D3D12Object::GetOrCreate →
// D3D12Core 안에서 null 읽기로 죽었다 (10:18, 11:01, 11:05 모두 동일, 버퍼 생성 직후 첫 드로우에서만).
// 같은 커맨드 버퍼에서 Unity 도 그 버퍼를 건드리고(SetBufferData/AsyncReadback) 그래픽스 잡 워커가 이를 병렬로 기록하므로,
// 새 리소스의 Unity 추적 객체를 두 스레드가 동시에 처음 만들며 충돌한 것으로 판단 (디버그 레이어에서는 타이밍이 바뀌어 재현 안 됨).
// → 원인은 스레드 경합이 아니었다 (측정: 모든 이벤트가 UnityGfxDeviceWorker 한 스레드, 동시 실행 0회, SyncWorkerThreads 로도 6/6 크래시).
//   실제 원인은 Unity 가 함께 다루던 stats GraphicsBuffer → 플러그인 소유 통계 버퍼로 교체 (kStatsSlots 참고).
// SyncWorkerThreads: 이벤트 실행 전 Unity 그래픽스 잡 워커가 끝나기를 기다린다. 효과가 없었고 이벤트마다 동기화 비용이 있어 끈다.
constexpr bool kSyncWorkerThreads = false;
// 플러그인 이벤트끼리 직렬화 (동시에 두 개가 Unity 상태/우리 링을 건드리지 않게)
constexpr bool kSerializeEvents = true;
// UnityRHI D3D12HeapHook 이 있으면 우리 SetDescriptorHeaps 를 BeginPluginDispatch/EndPluginDispatch 로 감싸
// "Unity 힙" 으로 캡처되지 않게 하고, 끝나면 RestoreUnityHeaps(cl) 로 Unity 힙을 되돌린다 (UnityRHI 자신과 같은 패턴)
constexpr bool kHeapHookBracket = true;

// root parameter 인덱스 (meshlet 루트 시그니처, 모든 바인딩 레이아웃 공통)
constexpr UINT kRootConstants = 0; // b0 root constants (40 DWORD)
constexpr UINT kRootTable = 1;     // SRV 테이블 (레이아웃에서 루트 SRV 가 아닌 t0..t12) (1 DWORD)
constexpr UINT kRootStats = 2;     // u0 root UAV (2 DWORD)
constexpr UINT kRootDrawData = 3;  // b1 root CBV (2 DWORD)
constexpr UINT kRootCullOut = 4;   // u1 root UAV (2 DWORD)
constexpr UINT kRootShadowReceiver = 5; // b2 root CBV (2 DWORD) 그림자 받기 상수 (2026-11-26 M3-2)
constexpr UINT kRootParamCount = 6; // 공통 파라미터 수. 루트 SRV 는 그 뒤에 레지스터 순서로 붙는다
constexpr UINT kNoRootParam = ~0u;

// 모아서 준비하는 컴퓨트 루트 시그니처 (53 DWORD)
constexpr UINT kPrepareRootConstants = 0; // b0 (40)
constexpr UINT kPrepareRootDrawData = 1;  // b1
constexpr UINT kPrepareRootInstances = 2; // t10
constexpr UINT kPrepareRootInput = 3;     // t11: 표 (CSPrepare*) 또는 1차의 보류 목록 (2차 컬링)
constexpr UINT kPrepareRootLods = 4;      // t16
constexpr UINT kPrepareRootStats = 5;     // u0
constexpr UINT kPrepareRootOut = 6;       // u1
constexpr UINT kPrepareRootHiZ = 7;       // t17 테이블
constexpr UINT kPrepareRootCount = 8;

// 바인딩 레이아웃: bit i = t(i) 를 루트 SRV 로 바인딩 (나머지는 SRV 테이블의 같은 오프셋 칸). 테이블 내용은 레이아웃과 무관하게
// 항상 t0..t12 전부 기록한다. 텍스처 t5..t9, t12 는 루트 SRV 가 될 수 없다. 진단용 HMS_SetBindingLayout 으로 실행 중 전환해
// 같은 세션에서 번갈아 GPU 시간을 잴 수 있다 (세션 간 GPU 클럭/온도 차이가 1~2% 차이보다 커서 재시작 비교는 판정 불가).
// 2026-11-26 측정 (Gate × 1만 인스턴스, 4천만 삼각형, MS 병목, RTX 3070 Ti, 번갈아 6회 × 2):
//   테이블만 (47 DW) +1.1 ms (+4%) / t0,t2,t3 루트 (53 DW) +0.45 ms / t0,t2,t3,t4 (55 DW) +0.3 ms /
//   t0..t4 루트 (57 DW) = t0..t4,t10 (59 DW) = P0 이전 (61 DW) (차이 ±0.2 ms, 잡음 수준)
//   → 에셋 버퍼(meshlet·정점·삼각형마다 읽음)만 루트 SRV 로, 인스턴스/컬링 목록/텍스처는 테이블 (비용 없음).
// 2026-11-26 M3-2: 공통 파라미터에 b2 (그림자 받기 CBV, 2 DWORD) 추가 → 각 레이아웃 +2 DWORD.
constexpr uint32_t kLayoutMasks[] = {
    0x01F, // 0 (기본): 에셋 버퍼 t0..t4 루트 SRV + 텍스처 t5..t9 / 인스턴스 t10 / 컬링 목록 t11 / 섀도맵 t12 테이블 (59 DWORD)
    0x000, // 1 (비교용): 테이블만 (49 DWORD)
    0xC1F, // 2 (비교용): P0 이전 배치 — t0..t4, t10, t11 루트 SRV + 텍스처 테이블 (63 DWORD)
    0x01F, // 3 (진단): 0 과 같은 배치, 2026-12-01 수정 전처럼 그래픽스 데이터 전부 STATIC (Indirect frames-in-flight 버그 재현용)
};
// 그래픽스 루트 시그니처에서 DATA_VOLATILE 로 둘 묶음 (레이아웃마다). 컴퓨트 RS 는 항상 전부 volatile.
constexpr uint32_t kVolRootCbv = 1;   // b1 DrawData / b2 그림자 받기 (루트 CBV)
constexpr uint32_t kVolTable = 2;     // space0 테이블 (t12 제외: 텍스처 t5..t9, t13..t15, t19..t22, 인스턴스 t10, LOD t16, HiZ t17, 정점 색 t18)
constexpr uint32_t kVolShadowMap = 4; // t12 URP 메인 라이트 섀도맵 (테이블)
constexpr uint32_t kVolUrpCbv = 8;    // space1 CBV (URP 스냅샷 / UnityPerDraw)
constexpr uint32_t kVolUrpSrv = 16;   // space1 SRV (섀도맵 / SSAO / 환경 / 프로브 아틀라스 / 추가 라이트 섀도맵)
constexpr uint32_t kVolRootSrv = 32;  // 루트 SRV (에셋 버퍼 t0..t4)
constexpr uint32_t kVolAll = 63;
// 2026-12-01 Indirect frames-in-flight 버그 수정: Unity 가 매 프레임 다시 쓰는 입력 (섀도맵 t12, URP 스냅샷 / UnityPerDraw CBV,
// URP SRV) 을 DATA_VOLATILE 로. 전부 STATIC (레이아웃 3) 이면 같은 이벤트에서 컴퓨트를 바인딩한 드로우 (Indirect 컬링) 가
// 프레임이 겹칠 때 (maxQueuedFrames 2) 그림자 / 추가 라이트를 오래된 값으로 읽었다 (RTX 3070 Ti). GPU 비용 +0.4 % (잡음 수준).
// 원인 메커니즘은 확정하지 못했다: 진단에서 그래픽스 RS 의 어느 묶음 하나만 바꿔도 (루트 CBV, 테이블, t12 하나, 다른 배치) 고쳐졌다.
constexpr uint32_t kVolUnityInputs = kVolShadowMap | kVolUrpCbv | kVolUrpSrv;
constexpr uint32_t kLayoutVolatile[] = {kVolUnityInputs, kVolUnityInputs, kVolUnityInputs, 0};
static_assert(std::size(kLayoutVolatile) == std::size(kLayoutMasks), "kLayoutVolatile 은 레이아웃마다 하나");
constexpr int kLayoutCount = int(std::size(kLayoutMasks));
constexpr int kDefaultLayout = 0;
constexpr UINT LayoutDwords(uint32_t mask)
{
    UINT n = 0;
    for (; mask; mask &= mask - 1)
        ++n;
    return kMeshletConstantCount + 1 + 2 * 4 + 2 * n; // 상수 + 테이블 + u0/b1/u1/b2 + 루트 SRV
}
constexpr bool LayoutsValid()
{
    for (uint32_t m : kLayoutMasks)
        if ((m & kTextureRegisterMask) != 0 || m >= (1u << kTableSrvCount) || LayoutDwords(m) > 64)
            return false;
    return true;
}
static_assert(LayoutsValid(), "binding layout: textures must stay in the table and the root signature must fit 64 DWORDs");

// C# MeshShaderDrawParams 와 바이트 단위로 일치 (128 bytes)
struct DrawParams
{
    void*    colorBuffer;
    void*    depthBuffer;
    float    viewProj[16];  // ── 여기부터 28 dword 가 root constants (b0)
    float    gridOrigin[3];
    float    time;
    float    spacing;
    float    cubeSize;
    float    waveAmp;
    uint32_t gridX;
    uint32_t gridY;
    uint32_t cubeCount;
    uint32_t colorSRGB;
    uint32_t reversedZ;
};
static_assert(sizeof(DrawParams) == 128, "DrawParams layout must match C#");
static_assert(offsetof(DrawParams, viewProj) + kCubeConstantCount * 4 == sizeof(DrawParams), "cube root constants span");

// C# MeshletDrawParams 와 바이트 단위로 일치 (1160 bytes)
struct MeshletDrawParams
{
    void*    colorBuffer;      // UnityRenderBuffer
    void*    depthBuffer;      // UnityRenderBuffer (0 = 깊이 없음)
    void*    buffers[kMeshletSrvCount]; // ID3D12Resource*: vertices, meshlets, meshletVertices, meshletTriangles, bounds
    void*    shadowReceiver;   // const ShadowReceiverParams* (색 패스, 카메라마다 1개 — C# 이벤트 링). null = 받지 않음.
                               // (2026-11-26 M3-2 전에는 사용하지 않던 stats 포인터 자리 — 크기 그대로)
    void*    textures[kMeshletTextureCount + kDetailTextureCount]; // ID3D12Resource* (Texture.GetNativeTexturePtr), null = 없음. [0..4] → t5..t9, [5..7] → t13..t15
                               // (슬롯 8..11 은 구조체 끝의 texturesExtra — 2026-12-02, 앞쪽 필드 오프셋을 바꾸지 않으려고 뒤에 붙임)
    void*    instances;        // ID3D12Resource* (Unity GraphicsBuffer, StructuredBuffer<Instance>), instancingMode != 0 일 때
    void*    urpFrame;         // const UrpFrameParams* (URP Lit 색 패스, 카메라마다 1개)
    void*    urpPerDraw;       // UnityPerDraw 바이트 (kUrpPerDrawSize, 렌더러 / 배칭 그룹마다)
    uint32_t colorSRGB;
    uint32_t reversedZ;
    uint32_t dispatchGroups;   // ceil(meshletCount / 32)
    uint32_t textureSRGBMask;  // bit i: textures[i] 가 typeless 면 sRGB 뷰로
    uint32_t alphaTest;        // 1 = PSMeshletAlphaTest PSO
    uint32_t rasterCull;       // 0 = 컬링 없음, 1 = SV_IsFrontFace 면 컬링(D3D FRONT), 2 = 뒷면 컬링(D3D BACK). 단면 머티리얼(Lit)용
    uint32_t statsSlot;        // 플러그인 소유 통계 버퍼 슬롯 (0 = 더미, 읽지 않음)
    uint32_t statsFlags;       // bit0 = 이번 이벤트 전에 슬롯을 0 으로, bit1 = 이번 이벤트 후 readback 으로 복사
    uint32_t instancingMode;   // kInstancingOff / Direct / Indirect
    uint32_t instanceCount;    // 배치의 인스턴스 수 (Direct: DispatchMesh Y, Indirect: 컬링 CS 스레드 수)
    uint32_t cullHandle;       // Indirect: HMS_CreateCullBuffer 핸들
    uint32_t cullFlags;        // kCullFlagRunCull | 모아서 준비한 드로우의 번호 << kCullFlagIdShift
    uint32_t passKind;         // kPassColor / kPassMotion / kPassShadow / kPassDepthNormals / kPassGBuffer
    uint32_t drawFlags;        // kDrawFlagReceiveShadows (예전 paramsPad)
    uint32_t constants[kMeshletConstantCount]; // MeshletRender.hlsl Constants (b0)
    uint8_t  drawData[kDrawDataSize];          // MeshletRender.hlsl DrawData (b1)
    uint32_t viewportX;        // 뷰포트/시저 (픽셀, D3D 좌상단 원점). viewportWidth == 0 이면 타깃 전체
    uint32_t viewportY;        //   그림자 패스: 캐스케이드 타일 (URP ShadowSliceData offsetX/offsetY/resolution)
    uint32_t viewportWidth;
    uint32_t viewportHeight;
    void*    lods;             // ID3D12Resource* (Unity GraphicsBuffer, StructuredBuffer<MeshletLodData>) — LOD 에셋 + LOD 켬, 아니면 null (2026-11-26 M8-2)
    void*    vertexColors;     // ID3D12Resource* (Unity GraphicsBuffer, StructuredBuffer<uint>) — MAT_VERTEX_COLOR 일 때만, 아니면 null (2026-11-27)
    uint32_t hizHandle;        // HiZ 오클루전 (2026-11-27, Indirect 색 / 모션 벡터 패스): HMS_CreateHiZ 핸들 (카메라마다)
    uint32_t hizMode;          // kHiZModeNone / Main / Post / Test / List | 보류 meshlet 목록 번호 << kHiZListIdShift
    uint32_t hizSeq;           // 이번 프레임 HiZ 빌드 번호 (HiZEventParams.seq). Post / Test / List: 같아야 판정, Main / List: 목록의 프레임 구분
    uint32_t blendState;       // 색 패스의 블렌드 / 깊이 쓰기 (2026-12-02 투명 머티리얼, 예전 hizPad 자리 — 0 = 불투명 One Zero + 깊이 씀).
                               // kBlendState* 비트: Unity BlendMode / BlendOp 값 (C# MeshletMaterialInfo.blendState)
                               // 그림자 패스에서는 경사 바이어스 × kShadowSlopeUnit (0 = 기본 2.5, 2026-12-23)
    void*    texturesExtra[kExtraTextureCount]; // 머티리얼 텍스처 슬롯 8..11 → t19..t22 (8 = URP Lit _ParallaxMap, 2026-12-02)
    void*    colorBuffer1;     // 두 번째 색 타깃 (UnityRenderBuffer, null = 없음). SSAO / 데칼 프리패스 (kPassDepthNormals) 의 URP 렌더링 레이어
                               // 텍스처 (R8/16/32 UInt, 2026-12-02 데칼 레이어) → PSMeshletDepthNormalsLayers(AlphaTest).
                               // kPassGBuffer 는 const GBufferParams* (2026-12-23, 이 구조체 크기를 늘리지 않으려고 같은 칸을 쓴다). 다른 패스는 무시
};
static_assert(sizeof(MeshletDrawParams) == 1160, "MeshletDrawParams layout must match C#"); // 2026-11-27 커스텀 셰이더: 920 → 1056 (DrawData +128, 정점 색 +8)
                                                                                             // 2026-12-01 인스턴스 거리 컬링: 1056 → 1072 (DrawData +16)
                                                                                             // 2026-12-02 텍스처 12 칸 + 패럴랙스: 1072 → 1120 (DrawData +16, texturesExtra +32)
                                                                                             // 2026-12-02 데칼 레이어: 1120 → 1128 (colorBuffer1)
                                                                                             // 2026-12-23 정점 압축: 1128 → 1160 (DrawData +32)

// G 버퍼 패스의 타깃 / 스텐실 (C# MeshletGBufferParams, 64 bytes, 2026-12-23). MeshletDrawParams.colorBuffer1 이 가리킨다 (C# 이벤트 링)
constexpr uint32_t kTargetViewDefault = 0; // typeless 리소스를 UNORM / FLOAT 뷰로
constexpr uint32_t kTargetViewSrgb = 1;    // sRGB 뷰로 (URP _GBuffer0, Linear 색 공간)
constexpr uint32_t kTargetViewSnorm = 2;   // SNORM 뷰로 (URP _GBuffer2, _CameraNormalsTexture)
constexpr uint32_t kTargetViewUint = 3;    // UINT 뷰로 (URP 렌더링 레이어)
constexpr uint16_t kGBufferTestPattern = 1; // flags: 타깃마다 정해진 값을 쓰는 진단 PS (PSMeshletGBufferTest, Tests/gbufferTargetsTest.cs)
struct GBufferParams
{
    void*    targets[kGBufferTargetCount]; // UnityRenderBuffer, null = 그 타깃 없음
    uint32_t viewKinds;        // 타깃마다 4 비트 kTargetView*
    uint8_t  stencilRef;       // OMSetStencilRef
    uint8_t  stencilWriteMask; // 0 = 스텐실을 쓰지 않음. 아니면 깊이 테스트를 통과한 픽셀에 stencilRef 를 이 비트만 쓴다 (Always / Replace / Keep / Keep)
    uint16_t flags;            // kGBuffer*
};
static_assert(sizeof(GBufferParams) == 64, "GBufferParams layout must match C#");

// kEventList 데이터 (C# MeshletEventList): 블록의 연결 리스트. 같은 종류가 이어진 블록들은 한 묶음이고, 묶음은 순서대로 실행한다
enum EventBlockKind : uint32_t
{
    kBlockDraws = 0,           // items = const MeshletDrawParams*. 묶음 = DrawMeshletList 한 번
    kBlockPrepare = 1,         // items = const MeshletDrawParams*. 묶음 = PrepareDraws 한 번 (뒤 패스의 드로우는 대상 / 그림자 / URP 포인터가 아직 비어 있을 수 있다)
    kBlockUploads = 2,         // items = (인스턴스 버퍼 핸들, 업로드 번호) 쌍
};
struct EventBlock
{
    const EventBlock* next;
    uint32_t count;            // items 의 수 (업로드는 쌍마다 2)
    uint32_t kind;
    const uint64_t* Items() const { return reinterpret_cast<const uint64_t*>(this + 1); }
};
static_assert(sizeof(EventBlock) == 16, "EventBlock layout must match C#");

// kEventHiZ 데이터 (C# MeshletHiZEvent, 80 bytes, 카메라당 프레임마다 1개)
struct HiZEventParams
{
    void*    depthBuffer;      // UnityRenderBuffer (카메라 깊이 = 1차 meshlet 까지 그린 activeDepthTexture)
    int32_t  handle;           // HMS_CreateHiZ
    uint32_t seq;              // 빌드 번호 (C# 카메라마다 증가) — 2차 / 판정만 드로우가 같은 번호를 들고 온다
    float    viewProj[16];     // 그 깊이를 그린 GPU viewProj (지터 포함, column-major) — 다음 프레임 1차가 이 행렬로 판정
};
static_assert(sizeof(HiZEventParams) == 80, "HiZEventParams layout must match C#");

// URP Lit 색 패스의 카메라 데이터 (C# MeshletUrpLighting.WriteFrame). 스냅샷 = Unity 컴퓨트가 URP 전역 값을 복사한 버퍼.
// SRV 는 생성된 kUrpSrvs 순서 (섀도맵 / SSAO / 환경 큐브맵 / 반사 프로브 아틀라스 / 추가 라이트 섀도맵 ...)
constexpr uint32_t kUrpSrvNone = 0;
constexpr uint32_t kUrpSrvRenderBuffer = 1; // UnityRenderBuffer (RTHandle 색 / 깊이)
constexpr uint32_t kUrpSrvResource = 2;     // ID3D12Resource* (Texture.GetNativeTexturePtr)
constexpr uint32_t kUrpSrvKindMask = 0xFF;
constexpr uint32_t kUrpSrvSrgb = 0x100;     // srvKind 비트: typeless 리소스를 sRGB 뷰로 (2026-12-02 데칼: URP _DBufferTexture0 = R8G8B8A8_SRGB —
                                            // Unity 가 sRGB 렌더 텍스처를 셰이더에 묶을 때처럼 읽을 때 선형으로)
struct UrpFrameParams
{
    void*    snapshot;                  // ID3D12Resource* (GraphicsBuffer Raw, kUrpSnapshotSize)
    void*    srv[kUrpSrvCount];
    uint32_t srvKind[kUrpSrvCount];
};

// C# MeshletShadowReceiver 와 바이트 단위로 일치 (496 bytes). 색 패스의 드로우들이 같은 블록을 가리킨다.
struct ShadowReceiverParams
{
    void*    shadowMap;        // UnityRenderBuffer (URP mainShadowsTexture 의 depthBuffer)
    uint32_t headerFlags;      // 예약
    uint32_t headerPad;
    uint8_t  cbv[kShadowReceiverCbvSize]; // MeshletRender.hlsl ShadowReceiver (b2). 첫 uint = cascadeCount
};
static_assert(sizeof(ShadowReceiverParams) == 496, "ShadowReceiverParams layout must match C#");

// 인스턴스 하나 (MeshletRender.hlsl Instance = C# MeshletInstance, 112 bytes). 렌더러 로컬(배칭 그룹은 월드) 3x4 행 + 이전 프레임 행.
// tint 는 half4 (r | g << 16, b | a << 16) — 예전 pad 8 B 자리라 크기가 그대로다.
struct GpuInstance
{
    float    row[3][4];
    float    maxScale;         // 3x3 열 길이 최댓값 (바운딩 구 반지름 스케일)
    uint32_t flags;            // kInstanceHidden | kInstanceTinted
    uint32_t tintRG;
    uint32_t tintBA;
    float    prevRow[3][4];
};
static_assert(sizeof(GpuInstance) == 112, "GpuInstance must match the shader Instance (kInstanceStride)");

// kEventInstances 데이터 (C# MeshletInstanceEvent, 16 bytes)
struct InstanceEventParams
{
    uint32_t op;               // kInstanceOpUpload / kInstanceOpRelease
    int32_t  handle;
    uint64_t seq;              // Upload: 이 번호까지의 대기 업로드를 적용
};
static_assert(sizeof(InstanceEventParams) == 16, "InstanceEventParams layout must match C#");

// HMS_FlushInstances 결과 (C# MeshletInstanceBufferInfo, 48 bytes)
struct InstanceBufferInfo
{
    uint32_t count;            // 인스턴스 수 (슬롯 [0, count))
    uint32_t positive;         // 행렬식 양수 슬롯 수 (앞쪽)
    uint32_t visible;          // 숨기지 않은 인스턴스 수
    uint32_t capacity;         // 요청한 GPU 용량 (인스턴스)
    uint64_t seq;              // 마지막으로 제출한 업로드 번호
    float    boundsMin[3];     // 숨기지 않은 인스턴스의 에셋 구를 감싸는 AABB (인스턴스 공간). visible == 0 이면 의미 없음
    float    boundsMax[3];
};
static_assert(sizeof(InstanceBufferInfo) == 48, "InstanceBufferInfo layout must match C#");
// Constants 안의 위치 (dword): instanceOffset 32, instanceCount 33, cullBatch 34
constexpr UINT kConstInstanceOffset = 32;
constexpr UINT kConstInstanceCount = 33;
constexpr UINT kConstCullBatch = 34;
constexpr UINT kConstMeshletOffset = 29;    // Constants.meshletOffset
constexpr UINT kConstFlags = 30;            // Constants.flags
constexpr uint32_t kShaderFlagIndirect = 0x40; // MeshletRender.hlsl FLAG_INDIRECT

enum class PipelineKind : int
{
    Cubes = 0, Meshlet = 1, MeshletAlphaTest = 2, MeshletMotion = 3, MeshletMotionAlphaTest = 4,
    MeshletShadow = 5, MeshletShadowAlphaTest = 6,
    MeshletUrpLit = 7, MeshletUrpLitAlphaTest = 8, MeshletUrpLitSpec = 9, MeshletUrpLitSpecAlphaTest = 10,
    MeshletDepthNormals = 11, MeshletDepthNormalsAlphaTest = 12,
    MeshletGBufferTest = 13, // 진단: 타깃마다 정해진 값 (kGBufferTestPattern, 2026-12-23)
    MeshletUrpGBuffer = 14, MeshletUrpGBufferAlphaTest = 15, MeshletUrpGBufferSpec = 16, MeshletUrpGBufferSpecAlphaTest = 17, // 2026-12-23
};
constexpr int kPipelineKindCount = int(PipelineKind::MeshletUrpGBufferSpecAlphaTest) + 1;

bool IsMotionKind(PipelineKind k) { return k == PipelineKind::MeshletMotion || k == PipelineKind::MeshletMotionAlphaTest; }
bool IsShadowKind(PipelineKind k) { return k == PipelineKind::MeshletShadow || k == PipelineKind::MeshletShadowAlphaTest; }
bool IsDepthNormalsKind(PipelineKind k) { return k == PipelineKind::MeshletDepthNormals || k == PipelineKind::MeshletDepthNormalsAlphaTest; }
bool IsUrpLitKind(PipelineKind k)
{
    return k == PipelineKind::MeshletUrpLit || k == PipelineKind::MeshletUrpLitAlphaTest || k == PipelineKind::MeshletUrpLitSpec ||
           k == PipelineKind::MeshletUrpLitSpecAlphaTest;
}
bool IsUrpGBufferKind(PipelineKind k)
{
    return k == PipelineKind::MeshletUrpGBuffer || k == PipelineKind::MeshletUrpGBufferAlphaTest || k == PipelineKind::MeshletUrpGBufferSpec ||
           k == PipelineKind::MeshletUrpGBufferSpecAlphaTest;
}
bool IsGBufferKind(PipelineKind k) { return k == PipelineKind::MeshletGBufferTest || IsUrpGBufferKind(k); }
bool IsAlphaTestKind(PipelineKind k)
{
    return k == PipelineKind::MeshletAlphaTest || k == PipelineKind::MeshletMotionAlphaTest || k == PipelineKind::MeshletShadowAlphaTest ||
           k == PipelineKind::MeshletUrpLitAlphaTest || k == PipelineKind::MeshletUrpLitSpecAlphaTest || k == PipelineKind::MeshletDepthNormalsAlphaTest ||
           k == PipelineKind::MeshletUrpGBufferAlphaTest || k == PipelineKind::MeshletUrpGBufferSpecAlphaTest;
}
bool IsColorKind(PipelineKind k) { return k == PipelineKind::Meshlet || k == PipelineKind::MeshletAlphaTest || IsUrpLitKind(k); }

// MeshletDrawParams.blendState (2026-12-02 투명): bit0 블렌드 켬, bit1 깊이 쓰기 끔, 4..7 SrcBlend, 8..11 DstBlend, 12..15 SrcBlendAlpha,
// 16..19 DstBlendAlpha (UnityEngine.Rendering.BlendMode), 20..23 BlendOp (UnityEngine.Rendering.BlendOp 0..4). 색 패스 PSO 만 쓴다
constexpr uint32_t kBlendStateEnable = 1u;
constexpr uint32_t kBlendStateNoDepthWrite = 2u;

// UnityEngine.Rendering.BlendMode → D3D12. 알파 채널 인자에는 *_COLOR 를 쓸 수 없으므로 같은 뜻의 *_ALPHA 로
D3D12_BLEND ToD3D12Blend(uint32_t unityBlend, bool alpha)
{
    switch (unityBlend)
    {
    case 0:  return D3D12_BLEND_ZERO;
    case 1:  return D3D12_BLEND_ONE;
    case 2:  return alpha ? D3D12_BLEND_DEST_ALPHA : D3D12_BLEND_DEST_COLOR;          // DstColor
    case 3:  return alpha ? D3D12_BLEND_SRC_ALPHA : D3D12_BLEND_SRC_COLOR;            // SrcColor
    case 4:  return alpha ? D3D12_BLEND_INV_DEST_ALPHA : D3D12_BLEND_INV_DEST_COLOR;  // OneMinusDstColor
    case 5:  return D3D12_BLEND_SRC_ALPHA;
    case 6:  return alpha ? D3D12_BLEND_INV_SRC_ALPHA : D3D12_BLEND_INV_SRC_COLOR;    // OneMinusSrcColor
    case 7:  return D3D12_BLEND_DEST_ALPHA;
    case 8:  return D3D12_BLEND_INV_DEST_ALPHA;
    case 9:  return D3D12_BLEND_SRC_ALPHA_SAT;
    case 10: return D3D12_BLEND_INV_SRC_ALPHA;
    default: return D3D12_BLEND_ONE;
    }
}

// UnityEngine.Rendering.BlendOp (Add / Subtract / ReverseSubtract / Min / Max) → D3D12. 논리 / 고급 연산은 Add
D3D12_BLEND_OP ToD3D12BlendOp(uint32_t unityOp)
{
    switch (unityOp)
    {
    case 1:  return D3D12_BLEND_OP_SUBTRACT;
    case 2:  return D3D12_BLEND_OP_REV_SUBTRACT;
    case 3:  return D3D12_BLEND_OP_MIN;
    case 4:  return D3D12_BLEND_OP_MAX;
    default: return D3D12_BLEND_OP_ADD;
    }
}

// 보류 meshlet 목록 버퍼 안 드로우 하나의 영역
struct HiZListRegion { UINT base = 0, capacity = 0; };

// 드로우가 HiZ 를 쓰는 방법 (ResolveHiZ)
struct HiZUse
{
    uint32_t flags = 0;            // kHiZ* (셰이더 플래그)
    uint32_t info[2] = {0, 0};     // DrawData.hizInfo
    float    viewProj[16] = {};    // texture 를 만든 깊이의 viewProj
    ComPtr<ID3D12Resource> texture; // kHiZTest 일 때만
};

// 모아서 준비 (2026-12-25, PrepareDraws). 패스마다 DEFAULT 버퍼 1개: 인스턴스 목록 / 개수 / 청크 작업 목록 / 인자, 또는 보류 meshlet 목록들.
// 마지막으로 쓴 프레임이 지나고 (ExecuteCommandLists 가 끝나 COMMON 으로 decay) 아무도 들고 있지 않으면 다시 쓴다
struct PrepareArena
{
    ComPtr<ID3D12Resource> resource;
    UINT64 size = 0;               // uint 개수
    UINT64 usedFence = 0;          // 마지막으로 쓴 프레임의 펜스 값
};

// PrepareDraws 가 드로우에 넘기는 것 (번호 = MeshletDrawParams.cullFlags >> kCullFlagIdShift)
struct PreparedDraw
{
    std::shared_ptr<PrepareArena> arena;   // 컬링 결과 + 인자 (Indirect). null = 인스턴스 컬링이 없는 드로우
    std::shared_ptr<PrepareArena> list;    // 보류 meshlet 목록 (1차: AS 가 쓴다, 2차: 인자 + 항목)
    HiZListRegion region;                  // list 안의 영역
    HiZUse   hiz;
    uint32_t args = 0;                     // arena 안 [인자 3, 개수 1, 청크 작업 항목] 의 시작 (uint)
    uint32_t listBase = 0;                 // arena 안 보이는 인스턴스 목록의 시작
    uint32_t workCapacity = 0;             // 청크 작업 항목 수 (0 = 청크 모드 아님)
    bool     statsBegun = false;           // 통계 슬롯을 이미 0 으로 지웠다
    UINT64   fence = 0;                    // 준비한 프레임
};

// 렌더 스레드 CPU 시간의 구간 (HMS_GetCpuTimes 의 순서)
enum CpuPhase : int
{
    kCpuEvents,       // 이벤트 전체 (아래 구간 + 이벤트 앞뒤)
    kCpuDrawLookup,   // DrawMeshletList: 검사, 버퍼 / 타깃 찾기
    kCpuDrawPipeline, //   PSO 찾기
    kCpuDrawTable,    //   드로우 슬롯의 상수와 디스크립터
    kCpuDrawStates,   //   Unity 리소스 상태 요청
    kCpuDrawRecord,   //   바인딩, 배리어, 디스패치
    kCpuDrawNotify,   //   Unity 에 상태 알리기
    kCpuPrepare,      // PrepareDraws 전체
    kCpuWait,         // 드로우 슬롯이 비기를 (GPU 를) 기다린 시간. 위 구간들에서는 뺀다
    kCpuPhaseCount
};

struct State
{
    IUnityInterfaces*      interfaces = nullptr;
    IUnityGraphics*        graphics = nullptr;
    IUnityGraphicsD3D12v8* d3d12 = nullptr;
    IUnityLog*             log = nullptr;

    ComPtr<ID3D12Device2>        device;
    ComPtr<ID3D12RootSignature>  cubeRootSignature;
    // meshlet 바인딩 레이아웃별 루트 시그니처 + 컬링 CS PSO (그래픽스 PSO 는 psoCache 에 레이아웃 키로)
    struct BindingLayout
    {
        ComPtr<ID3D12RootSignature> rootSignature;        // 그래픽스 (AS/MS/PS)
        ComPtr<ID3D12RootSignature> computeRootSignature; // 컴퓨트 (컬링 CS): 같은 배치, 모든 데이터 DATA_VOLATILE (아래 CreateMeshletRootSignature 설명)
        ComPtr<ID3D12PipelineState> cullPso;
        ComPtr<ID3D12PipelineState> chunkPso;     // CSCullLodChunks (M8-4 계층 컬링, 2026-11-27)
        ComPtr<ID3D12PipelineState> chunkArgsPso; // CSLodChunkArgs
        ComPtr<ID3D12PipelineState> hizListArgsPso; // CSHiZListArgs (보류 meshlet 목록)
        UINT                        srvParam[kTableSrvCount]; // 레지스터 → 루트 SRV 파라미터 인덱스 (kNoRootParam = 테이블)
    };
    BindingLayout                layouts[kLayoutCount];
    std::atomic<int>             layout{kDefaultLayout};
    std::atomic<uint32_t>        debugFlags{0}; // kDbg* (진단)
    std::atomic<int>             perfDiag{0};   // kPerfDiag* (진단, 색 패스만)
    std::atomic<uint32_t>        hizListLimit{kHiZListMaxItems}; // 드로우마다 보류 meshlet 목록 항목 수 상한 (진단: HMS_SetHiZListLimit)
    ComPtr<ID3D12DescriptorHeap> rtvHeap;   // kTargetDescriptors × kGBufferTargetCount 개 (이벤트마다 색 타깃 수만큼, BindTargets)
    ComPtr<ID3D12DescriptorHeap> dsvHeap;   // kTargetDescriptors 개
    UINT                         rtvIncrement = 0;
    UINT                         dsvIncrement = 0;
    std::atomic<uint32_t>        targetCursor{0};
    std::mutex                   psoMutex;  // psoCache 는 여러 워커 스레드에서 동시에 조회/삽입될 수 있다
    std::map<std::tuple<int, DXGI_FORMAT, DXGI_FORMAT, UINT, UINT, UINT, DXGI_FORMAT, UINT, UINT64>, ComPtr<ID3D12PipelineState>> psoCache; // 끝 두 칸 = blendState, GBufferState::Key
    // 그림자 PSO 깊이 바이어스 (Unity 규약 값, psoMutex 안에서 읽고 쓴다). 세대가 바뀌면 그림자 PSO 를 새로 만든다 (키에 포함).
    int                          shadowDepthBias = kDefaultShadowDepthBias;
    float                        shadowSlopeBias = kDefaultShadowSlopeBias;
    int                          shadowBiasGeneration = 0;

    // 드로우 슬롯 링: DrawData(업로드 힙) + 텍스처 SRV(셰이더 가시 힙). slotFence 가 완료되기 전에는 재사용하지 않는다.
    ComPtr<ID3D12Resource>       drawDataRing;
    uint8_t*                     drawDataMapped = nullptr;

    // 통계 (플러그인 소유, Unity 상태 추적 밖). 이벤트마다 COMMON 에서 시작해 COMMON 으로 끝낸다.
    ComPtr<ID3D12Resource>       statsBuffer;      // DEFAULT, UAV, kStatsSlots × 32 B
    ComPtr<ID3D12Resource>       statsDummy;       // DEFAULT, UAV, 64 B: 통계를 안 모으는 드로우의 u0 / 안 쓰는 u1. 셰이더가 읽고 쓰지 않는다 → 배리어 없음
    ComPtr<ID3D12Resource>       statsZero;        // UPLOAD, 32 B 의 0
    ComPtr<ID3D12Resource>       statsReadback;    // READBACK, kStatsReadbackEntries × 32 B (영구 매핑)
    const uint8_t*               statsReadbackMapped = nullptr;
    std::mutex                   statsMutex;
    std::vector<uint8_t>         statsSlotUsed;    // 할당 여부
    struct StatsCopy { UINT entry; UINT64 fence; };
    std::vector<std::vector<StatsCopy>> statsHistory; // 슬롯 → 최근 복사 (최대 kStatsHistory)
    UINT                         statsReadbackCursor = 0;
    ComPtr<ID3D12DescriptorHeap> srvHeap;
    UINT                         srvIncrement = 0;
    std::vector<UINT64>          slotFence;
    UINT                         ringCursor = 0;
    std::mutex                   ringMutex;
    HANDLE                       slotEvent = nullptr;     // 가장 오래된 슬롯의 프레임을 기다린다 (AllocateSlot)
    bool                         slotWaitFailed = false;  // 기다려도 끝나지 않았다 → 더 기다리지 않는다
    // 드로우 테이블의 원본 디스크립터 (CPU 전용 힙, 렌더 스레드 이벤트만). tablesFence 가 이번 프레임이 아니면 처음부터 다시 쓴다
    ComPtr<ID3D12DescriptorHeap> templateHeap;
    UINT                         templateCursor = 0;
    UINT64                       tablesFence = 0;

    // GPU 인스턴싱 (Indirect). 모두 플러그인 소유 (Unity 상태 추적 밖) — 이벤트마다 COMMON 에서 시작해 COMMON 으로 끝낸다.
    // 컬링 CS PSO 는 layouts[].cullPso (meshlet 루트 시그니처 공유)
    ComPtr<ID3D12CommandSignature>  dispatchMeshSig;  // {DISPATCH_MESH}
    ComPtr<ID3D12Resource>          argsBuffer;       // DEFAULT, kRingSlots × 16 B (드로우 슬롯과 같은 인덱스)
    // workCapacity (M8-4): 인스턴스 목록 뒤의 LOD 청크 작업 영역 [인자 3 + 개수 1 + 항목 2 × workCapacity] (0 = 없음)
    // resource 는 드로우가 스스로 컬링할 때 (모아서 준비하지 않은 드로우) 처음 만든다
    struct CullBuffer { ComPtr<ID3D12Resource> resource; UINT capacity = 0; UINT workCapacity = 0; };
    std::mutex                      cullMutex;
    std::map<int, CullBuffer>       cullBuffers;      // 핸들 → 버퍼 ((kCullHeader + capacity + 4 + 2 × workCapacity) × 4 B, UAV)
    struct PendingRelease { ComPtr<ID3D12Resource> resource; UINT64 fence; };
    std::vector<PendingRelease>     cullReleases;     // 프레임 펜스가 지나면 해제
    int                             nextCullHandle = 1;

    // 모아서 준비 (2026-12-25, kEventPrepare). 자체 컴퓨트 루트 시그니처 (kPrepareRoot*), PSO 는 없으면 드로우마다 컬링한다
    ComPtr<ID3D12RootSignature>     prepareRootSignature;
    ComPtr<ID3D12PipelineState>     prepareClearPso, prepareCullPso, prepareCullSourcePso, prepareChunkPso, prepareArgsPso;
    std::vector<std::shared_ptr<PrepareArena>> prepareArenas; // cullMutex
    std::unordered_map<uint32_t, PreparedDraw> preparedDraws; // 번호 → 준비된 드로우 (cullMutex, 드로우가 꺼내 간다)

    // 동적 인스턴스 버퍼 (2026-11-26 7번). 메인 스레드 미러(설정·정렬·더티 추적) → Flush 가 바뀐 범위를 대기 업로드로 복사 →
    // 렌더 스레드 kEventInstances 가 업로드 링에 쓰고 CopyBufferRegion. GPU 버퍼는 플러그인 소유 (COMMON 에서 시작해 COMMON 으로 끝낸다).
    struct InstanceMirror
    {
        uint32_t mode = kInstanceModeAuto;
        uint32_t count = 0, positive = 0;
        std::vector<GpuInstance> data;      // 슬롯 순서 = GPU 버퍼 내용
        std::vector<uint32_t>    slotOf;    // Auto: 사용자 인덱스 → 슬롯
        std::vector<uint32_t>    userOf;    // Auto: 슬롯 → 사용자 인덱스
        std::vector<int>         setFrame;  // Auto: 사용자 인덱스별 마지막 변환 설정 프레임 (이전 변환 규칙)
        std::vector<uint32_t>    userFlags; // 사용자 인덱스별 kInstanceHidden / kInstanceTinted
        std::vector<uint32_t>    userTint;  // 사용자 인덱스별 half4 (2 uint)
        std::vector<uint8_t>     dirtyChunks;
        bool     anyDirty = false;
        uint32_t motionLo = 0, motionHi = 0; // prev != row 일 수 있는 슬롯 범위 (Auto, 프레임이 바뀌면 멈춘 것을 prev = row 로)
        int      lastFlushFrame = INT_MIN;
        bool     boundsDirty = true;
        float    sphere[4] = {};
        float    boundsMin[3] = {}, boundsMax[3] = {};
        uint32_t visible = 0;
        uint32_t requestedCapacity = 0;
        uint64_t seq = 0;
    };
    struct PendingUpload
    {
        uint64_t seq = 0;
        uint32_t capacity = 0;                            // 이 업로드가 요구하는 GPU 용량 (인스턴스)
        std::vector<std::pair<UINT64, UINT64>> ranges;    // (버퍼 오프셋, 바이트) — bytes 에 순서대로 이어 붙어 있다
        std::vector<uint8_t> bytes;
    };
    struct InstanceGpu
    {
        ComPtr<ID3D12Resource>    resource;
        UINT                      capacity = 0;
        UINT64                    usedFence = 0;          // 마지막으로 쓴 (드로우 / 업로드) 프레임의 펜스 값
        bool                      everTinted = false;     // 틴트를 한 번이라도 켰다 (HMS_SetInstanceTints) → 번호 없는 PSO 를 쓰지 않는다 (2026-12-03, 되돌리지 않음)
        std::vector<PendingUpload> pending;               // seq 오름차순
    };
    std::mutex                      instanceMirrorMutex;  // 메인 스레드 API (단일 스레드지만 안전하게)
    std::map<int, InstanceMirror>   instanceMirrors;
    std::mutex                      instanceGpuMutex;     // Flush (메인) ↔ 이벤트 / 드로우 (렌더 스레드)
    std::map<int, InstanceGpu>      instanceGpu;
    std::vector<PendingRelease>     instanceReleases;     // 크기가 바뀐 옛 버퍼 / 해제된 버퍼 / 임시 업로드 버퍼 (펜스 후 해제)
    int                             nextInstanceHandle = 1;
    // 업로드 링 (UPLOAD, 영구 매핑, 렌더 스레드만). 단조 증가 오프셋 + 펜스별 할당 기록
    struct UploadAlloc { UINT64 begin, end, fence; };
    ComPtr<ID3D12Resource>          uploadRing;
    uint8_t*                        uploadMapped = nullptr;
    UINT64                          uploadHead = 0;
    std::vector<UploadAlloc>        uploadLive;           // 오래된 순
    std::atomic<uint64_t>           instanceUploadBytes{0};
    std::atomic<uint64_t>           instanceUploadCount{0};

    // HiZ 오클루전 (2026-11-27). 카메라마다 텍스처 1개 (플러그인 소유, Unity 상태 추적 밖). 쉬는 상태 = kHiZRestState:
    // 빌드 이벤트만 UAV 로 바꿨다가 되돌리고, 컬링 CS / AS 는 그 상태로 읽는다 (어떤 커맨드 리스트 순서로 실행돼도 상태가 맞는다).
    struct HiZ
    {
        ComPtr<ID3D12Resource> texture;   // R32_FLOAT, width0 × height0, mips
        UINT     width = 0, height = 0;   // 마지막으로 빌드한 깊이 크기 (픽셀)
        UINT     width0 = 0, height0 = 0, mips = 0;
        uint32_t seq = 0;                 // 마지막 빌드 번호
        bool     valid = false;           // 한 번이라도 빌드했고 텍스처가 그 결과
        float    viewProj[16] = {};       // 마지막 빌드 깊이의 viewProj
        uint64_t builds = 0;
        // 보류 meshlet 목록 (렌더 스레드 드로우만). 이벤트마다 COMMON → ... → COMMON
        using ListRegion = HiZListRegion;
        ComPtr<ID3D12Resource> list;
        UINT64   listSize = 0;            // uint 개수
        UINT64   listUsed = 0;            // listSeq 에서 나눠 준 양
        UINT64   listWanted = 0;          // listSeq 에서 요청한 양 (다음 프레임의 크기)
        uint32_t listSeq = 0;             // 아래 영역들의 프레임 (MeshletDrawParams.hizSeq)
        std::map<uint32_t, ListRegion> listRegions; // 목록 번호 → 영역
        // 모아서 준비한 1차 (2026-12-25): 2차가 찾아 쓴다
        struct PreparedList { std::shared_ptr<PrepareArena> arena; ListRegion region; };
        struct Deferral { std::shared_ptr<PrepareArena> arena; uint32_t counter = 0, listBase = 0; }; // 보류 인스턴스 수 / 목록의 위치
        uint32_t preparedSeq = 0;         // 아래 둘의 프레임 (MeshletDrawParams.hizSeq)
        UINT64   preparedFence = 0;
        std::map<uint32_t, PreparedList> preparedLists;                       // 목록 번호 →
        std::map<std::pair<uint32_t, uint32_t>, Deferral> preparedDeferrals;  // (cullHandle, cullBatch) →
    };
    std::mutex                      hizMutex;
    std::map<int, HiZ>              hizs;
    std::vector<PendingRelease>     hizReleases;          // 크기가 바뀐 / 해제된 텍스처 (펜스 후 해제)
    int                             nextHiZHandle = 1;
    ComPtr<ID3D12RootSignature>     hizRootSignature;     // b0 상수 8 + 테이블 t0 + 테이블 u0..u1 (컴퓨트)
    ComPtr<ID3D12PipelineState>     hizDepthPso, hizDepthMsPso, hizReducePso;

    int meshShaderTier = -1;
    int highestShaderModel = 0;
    bool relaxedFormatCasting = false; // D3D12_OPTIONS12 (섀도맵 D16_UNORM → R16_UNORM SRV)
    std::atomic<bool>     ready{false};
    std::atomic<uint64_t> drawCount{0};
    std::atomic<uint64_t> meshletDrawCount{0};
    std::atomic<uint64_t> preparedCount{0}, preparedConsumed{0}; // HMS_GetPrepareInfo
    std::atomic<uint64_t> failCount{0};
    std::atomic<uint64_t> cpuTicks[kCpuPhaseCount]{}, cpuCalls[kCpuPhaseCount]{}; // HMS_GetCpuTimes (kDbgCpuTiming)

    // 스레드 진단 (HMS_GetThreadStats)
    std::atomic<int>      inFlight{0};
    std::atomic<int>      maxInFlight{0};
    std::atomic<uint64_t> eventCount{0};
    std::atomic<const void*> lastEventData{nullptr}; // 마지막으로 실행이 끝난 이벤트의 데이터 (C# NativeEventRing 이 칸을 다시 써도 되는지 본다)
    std::atomic<uint64_t> overlapCount{0};      // 다른 이벤트가 실행 중일 때 시작된 이벤트 수
    std::atomic<uint64_t> sameListOverlap{0};   // 같은 커맨드 리스트를 쓰는 이벤트가 동시에 실행된 횟수
    std::mutex            threadMutex;
    std::map<DWORD, std::pair<uint64_t, std::string>> threads; // tid → (이벤트 수, 스레드 이름)
    std::vector<void*>    activeLists;          // 실행 중인 이벤트의 커맨드 리스트 (threadMutex)
    std::mutex            serializeMutex;       // kSerializeEvents

    // UnityRHI D3D12HeapHook (있으면)
    using HookFn = void (*)();
    using RestoreFn = void (*)(ID3D12GraphicsCommandList*);
    std::once_flag hookOnce;
    HookFn         hookBegin = nullptr;
    HookFn         hookEnd = nullptr;
    RestoreFn      hookRestore = nullptr;

    std::mutex  errorMutex;
    std::string lastError;
    std::string info;
};
State g;

// 구간의 CPU 시간 (kDbgCpuTiming 일 때만 센다). Next 로 다음 구간으로 넘어간다
struct CpuTimer
{
    int phase;
    LARGE_INTEGER start{};
    uint64_t waited = 0;       // start 때까지 기다린 시간의 합 (kCpuWait)
    explicit CpuTimer(CpuPhase p) : phase((g.debugFlags.load(std::memory_order_relaxed) & kDbgCpuTiming) != 0 ? int(p) : -1)
    {
        if (phase < 0)
            return;
        waited = g.cpuTicks[kCpuWait].load(std::memory_order_relaxed);
        QueryPerformanceCounter(&start);
    }
    ~CpuTimer() { Next(kCpuPhaseCount); }
    CpuTimer(const CpuTimer&) = delete;
    CpuTimer& operator=(const CpuTimer&) = delete;
    void Next(CpuPhase next)
    {
        if (phase < 0)
            return;
        LARGE_INTEGER now;
        QueryPerformanceCounter(&now);
        const uint64_t waitedNow = g.cpuTicks[kCpuWait].load(std::memory_order_relaxed);
        g.cpuTicks[phase].fetch_add(uint64_t(now.QuadPart - start.QuadPart) - (waitedNow - waited), std::memory_order_relaxed);
        g.cpuCalls[phase].fetch_add(1, std::memory_order_relaxed);
        start = now;
        waited = waitedNow;
        phase = next < kCpuPhaseCount ? int(next) : -1;
    }
};

void Log(UnityLogType type, const char* fmt, ...)
{
    char buffer[1024];
    va_list args;
    va_start(args, fmt);
    vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);
    if (g.log)
        g.log->Log(type, buffer, "UnityMeshShader.cpp", 0);
}

void SetError(const char* fmt, ...)
{
    char buffer[512];
    va_list args;
    va_start(args, fmt);
    vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);
    bool changed;
    {
        std::lock_guard<std::mutex> lock(g.errorMutex);
        changed = g.lastError != buffer;
        g.lastError = buffer;
    }
    g.failCount.fetch_add(1, std::memory_order_relaxed);
    if (changed)
        Log(kUnityLogTypeWarning, "[UnityMeshShader] %s", buffer);
}

// Pipeline state stream 서브오브젝트 (d3dx12 의 CD3DX12_PIPELINE_STATE_STREAM_SUBOBJECT 와 같은 정렬 규칙)
template <typename T, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE Type>
struct alignas(void*) Subobject
{
    D3D12_PIPELINE_STATE_SUBOBJECT_TYPE type = Type;
    T value{};
};

struct MeshPipelineStream
{
    Subobject<ID3D12RootSignature*, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_ROOT_SIGNATURE>         rootSignature;
    Subobject<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_AS>                    as;
    Subobject<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_MS>                    ms;
    Subobject<D3D12_SHADER_BYTECODE, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_PS>                    ps;
    Subobject<D3D12_BLEND_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_BLEND>                      blend;
    Subobject<UINT, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_MASK>                            sampleMask;
    Subobject<D3D12_RASTERIZER_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RASTERIZER>            rasterizer;
    Subobject<D3D12_DEPTH_STENCIL_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL>      depthStencil;
    Subobject<DXGI_FORMAT, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_DEPTH_STENCIL_FORMAT>            dsvFormat;
    Subobject<D3D12_RT_FORMAT_ARRAY, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_RENDER_TARGET_FORMATS> rtvFormats;
    Subobject<DXGI_SAMPLE_DESC, D3D12_PIPELINE_STATE_SUBOBJECT_TYPE_SAMPLE_DESC>                sampleDesc;
};

DXGI_FORMAT ToRtvFormat(DXGI_FORMAT f, bool srgb, bool snorm = false)
{
    switch (f)
    {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS:     return snorm ? DXGI_FORMAT_R8G8B8A8_SNORM : srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return snorm ? DXGI_FORMAT_R16G16B16A16_SNORM : DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS:     return srgb ? DXGI_FORMAT_B8G8R8A8_UNORM_SRGB : DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS:  return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R16G16_TYPELESS:       return DXGI_FORMAT_R16G16_FLOAT; // URP 모션 벡터 (R16G16_SFloat)
    default:                                return f;
    }
}

DXGI_FORMAT ToDsvFormat(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R32G8X24_TYPELESS:
    case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: return DXGI_FORMAT_D32_FLOAT_S8X24_UINT;
    case DXGI_FORMAT_R24G8_TYPELESS:
    case DXGI_FORMAT_D24_UNORM_S8_UINT:    return DXGI_FORMAT_D24_UNORM_S8_UINT;
    case DXGI_FORMAT_R32_TYPELESS:
    case DXGI_FORMAT_D32_FLOAT:            return DXGI_FORMAT_D32_FLOAT;
    case DXGI_FORMAT_R16_TYPELESS:
    case DXGI_FORMAT_D16_UNORM:            return DXGI_FORMAT_D16_UNORM;
    default:                               return DXGI_FORMAT_UNKNOWN;
    }
}

// G 버퍼 PSO 를 정하는 타깃 포맷 + 스텐실 쓰기 마스크 (2026-12-23). 스텐실 값은 PSO 가 아니라 OMSetStencilRef 라 키에 없다
struct GBufferState
{
    DXGI_FORMAT formats[kGBufferTargetCount]{}; // UNKNOWN = 그 타깃 없음 (PS 가 쓴 값은 버려진다)
    UINT        count = 0;                      // 마지막 타깃 번호 + 1
    uint8_t     stencilWriteMask = 0;

    // 포맷 8 비트 × 7 + 스텐실 마스크 8 비트 (색 타깃이 될 수 있는 DXGI_FORMAT 은 모두 255 이하)
    UINT64 Key() const
    {
        UINT64 key = UINT64(stencilWriteMask) << 56;
        for (UINT i = 0; i < kGBufferTargetCount; ++i)
            key |= (UINT64(formats[i]) & 0xFFu) << (8 * i);
        return key;
    }
};
static_assert(kGBufferTargetCount == 7, "GBufferState::Key packs 7 formats and the stencil mask into 64 bits");

// rtv1 = 두 번째 색 타깃 포맷 (SSAO / 데칼 프리패스의 URP 렌더링 레이어 텍스처, 2026-12-02). 깊이-노멀 종류에서만 쓰고 나머지는 무시
// blendState = MeshletDrawParams.blendState (투명 머티리얼의 블렌드 / 깊이 쓰기, 2026-12-02). 색 종류에서만 쓰고 나머지는 무시
// perfDiag = kPerfDiag* (처리량 진단, 색 종류에서만 — 나머지는 무시)
// smallMeshlets = kDrawFlagSmallMeshlets (MS 를 출력 정점 64 선언으로 — 색 / 깊이-노멀 2026-12-03, 모션 벡터 / 그림자 같은 날 2 단계)
// noIds = meshlet / 인스턴스 번호 없는 MS 출력 + PS (HMS_NO_IDS, 2026-12-03). URP Lit / URP G 버퍼 / 깊이-노멀 종류만, 진단 변형 (perfDiag) 과는 함께 쓰지 않는다
// lean = PS 가 읽지 않는 MS 출력을 뺀 변형 (HMS_LEAN, 2026-12-03 2 단계): URP Lit / URP G 버퍼 / 깊이-노멀 + noIds = 삼각형 속성 없음,
//        불투명 그림자 (PS 없음) = 위치만, 불투명 모션 벡터 = uv / 삼각형 속성 없음. 나머지 종류는 무시
//        알파 테스트 종류는 noFade 일 때만 (2026-12-26): 색 / 깊이-노멀 = 불투명과 같은 MS, 그림자 / 모션 벡터 = uv 는 남긴다 (HMS_NO_FADE)
// noFade = 크로스페이드가 꺼진 드로우 (kDrawFlagNoLodFade). 알파 테스트 PS 가 삼각형 속성을 읽는 것은 크로스페이드뿐이다
// noTangent = 탄젠트를 쓰지 않는 머티리얼 (kDrawFlagNoTangent, HMS_NO_TANGENT, 2026-12-26). lean 인 색 / G 버퍼 / 깊이-노멀만, 나머지는 무시
// fullVertex = 정점 버퍼가 압축되지 않은 48 B 배치 (kDrawFlagPackedVertices 없음, 2026-12-23): 정점을 읽는 MS 를 HMS_FULL_VERTEX 변형으로
// shadowSlope = 그림자 종류의 경사 바이어스 (kShadowSlopeUnit 배 정수, 0 = 기본 2.5). Unity 7 URP 는 라이트마다 다르다 (2026-12-23)
// gbuffer = G 버퍼 종류의 타깃 포맷 / 스텐실 (2026-12-23). G 버퍼 종류에서는 반드시 있어야 하고 (rtv 는 쓰지 않음), 나머지 종류는 무시
ID3D12PipelineState* GetPipeline(PipelineKind kind, DXGI_FORMAT rtv, DXGI_FORMAT dsv, UINT samples, UINT reversedZ, UINT rasterCull = 0, int layout = 0,
    bool alphaToCoverage = false, DXGI_FORMAT rtv1 = DXGI_FORMAT_UNKNOWN, uint32_t blendState = 0, int perfDiag = kPerfDiagNone, bool smallMeshlets = false,
    bool noIds = false, bool lean = false, bool fullVertex = false, uint32_t shadowSlope = 0, const GBufferState* gbuffer = nullptr,
    bool noFade = false, bool noTangent = false)
{
    if (rasterCull > 2)
        rasterCull = 0;
    if (!IsGBufferKind(kind))
        gbuffer = nullptr;
    else if (!gbuffer || gbuffer->count == 0)
    {
        SetError("GetPipeline: G-buffer pipeline without targets");
        return nullptr;
    }
    if (kind == PipelineKind::Cubes || layout < 0 || layout >= kLayoutCount)
        layout = 0;
    const bool shadow = IsShadowKind(kind);
    if (!IsDepthNormalsKind(kind) || rtv == DXGI_FORMAT_UNKNOWN)
        rtv1 = DXGI_FORMAT_UNKNOWN;
    const bool layers = rtv1 != DXGI_FORMAT_UNKNOWN;
    if (!IsColorKind(kind) || rtv == DXGI_FORMAT_UNKNOWN)
        blendState = 0;
    const bool blend = (blendState & kBlendStateEnable) != 0;
    if (!IsColorKind(kind) || perfDiag < 0 || perfDiag >= kPerfDiagCount)
        perfDiag = kPerfDiagNone;
    if (kind == PipelineKind::Cubes)
        smallMeshlets = fullVertex = false;
    if (perfDiag != kPerfDiagNone || !(IsDepthNormalsKind(kind) || IsUrpLitKind(kind) || IsUrpGBufferKind(kind)))
        noIds = false;
    // HMS_LEAN: 그림자 / 모션 벡터와 번호 없는 색 / G 버퍼 / 깊이-노멀. 알파 테스트 종류는 크로스페이드가 꺼져 있을 때만 (켜져 있으면 PS 가 삼각형 속성을 읽는다)
    if (!(shadow || IsMotionKind(kind) || noIds) || (IsAlphaTestKind(kind) && !noFade))
        lean = false;
    if (!lean || !noIds)
        noTangent = false;
    std::lock_guard<std::mutex> lock(g.psoMutex); // 생성은 포맷 조합마다 한 번뿐이라 잠금 안에서 해도 된다
    // 그림자 PSO 는 깊이 바이어스 세대도 키에 (HMS_SetShadowDepthBias 로 바꾸면 새 PSO). 알파 투 커버리지는 rasterCull 칸의 bit 8
    const int generation = shadow ? (g.shadowBiasGeneration & 0x7FFF) : 0;
    // 드로우의 경사 바이어스. 진단용 HMS_SetShadowDepthBias 로 기본값을 바꿔 두었으면 그 값이 우선
    if (!shadow || g.shadowDepthBias != kDefaultShadowDepthBias || g.shadowSlopeBias != kDefaultShadowSlopeBias)
        shadowSlope = 0;
    shadowSlope = std::min(shadowSlope, 0xFFFFFFu);
    auto key = std::make_tuple(int(kind) | (layout << 8) | (generation << 16), rtv, dsv, samples, reversedZ,
                               rasterCull | (alphaToCoverage ? 0x100u : 0u) | (smallMeshlets ? 0x200u : 0u) | (noIds ? 0x400u : 0u) | (lean ? 0x800u : 0u) |
                                   (fullVertex ? 0x1000u : 0u) | (noTangent ? 0x2000u : 0u), rtv1,
                               UINT(shadow ? shadowSlope : blendState) | (UINT(perfDiag) << 24), // blendState / shadowSlope 는 bit 0..23
                               gbuffer ? gbuffer->Key() : UINT64(0));
    auto it = g.psoCache.find(key);
    if (it != g.psoCache.end())
        return it->second.Get();

    MeshPipelineStream s{};
    if (kind == PipelineKind::Cubes)
    {
        s.rootSignature.value = g.cubeRootSignature.Get();
        s.as.value = {g_ASMain, sizeof(g_ASMain)};
        s.ms.value = {g_MSMain, sizeof(g_MSMain)};
        s.ps.value = {g_PSMain, sizeof(g_PSMain)};
    }
    else
    {
        s.rootSignature.value = g.layouts[layout].rootSignature.Get();
        s.as.value = {g_ASMeshlet, sizeof(g_ASMeshlet)};
        switch (kind)
        {
        case PipelineKind::MeshletAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletAlphaTest, sizeof(g_PSMeshletAlphaTest)};
            break;
        case PipelineKind::MeshletMotion:
            s.ms.value = {g_MSMeshletMotion, sizeof(g_MSMeshletMotion)};
            s.ps.value = {g_PSMeshletMotion, sizeof(g_PSMeshletMotion)};
            break;
        case PipelineKind::MeshletMotionAlphaTest:
            s.ms.value = {g_MSMeshletMotion, sizeof(g_MSMeshletMotion)};
            s.ps.value = {g_PSMeshletMotionAlphaTest, sizeof(g_PSMeshletMotionAlphaTest)};
            break;
        case PipelineKind::MeshletShadow:
            s.ms.value = {g_MSMeshletShadow, sizeof(g_MSMeshletShadow)};
            s.ps.value = {nullptr, 0}; // 깊이만 (PS 없음)
            break;
        case PipelineKind::MeshletShadowAlphaTest:
            s.ms.value = {g_MSMeshletShadow, sizeof(g_MSMeshletShadow)};
            s.ps.value = {g_PSMeshletShadowAlphaTest, sizeof(g_PSMeshletShadowAlphaTest)};
            break;
        case PipelineKind::MeshletUrpLit:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpLit, sizeof(g_PSMeshletUrpLit)};
            break;
        case PipelineKind::MeshletUrpLitAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpLitAlphaTest, sizeof(g_PSMeshletUrpLitAlphaTest)};
            break;
        case PipelineKind::MeshletUrpLitSpec:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpLitSpec, sizeof(g_PSMeshletUrpLitSpec)};
            break;
        case PipelineKind::MeshletUrpLitSpecAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpLitSpecAlphaTest, sizeof(g_PSMeshletUrpLitSpecAlphaTest)};
            break;
        case PipelineKind::MeshletDepthNormals:
            // SSAO 프리패스: 노멀 타깃이 없으면 (깊이 전용) PS 도 없음. 렌더링 레이어 타깃이 있으면 MRT 변형 (2026-12-02)
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = layers ? D3D12_SHADER_BYTECODE{g_PSMeshletDepthNormalsLayers, sizeof(g_PSMeshletDepthNormalsLayers)}
                       : rtv != DXGI_FORMAT_UNKNOWN ? D3D12_SHADER_BYTECODE{g_PSMeshletDepthNormals, sizeof(g_PSMeshletDepthNormals)}
                                                    : D3D12_SHADER_BYTECODE{nullptr, 0};
            break;
        case PipelineKind::MeshletDepthNormalsAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = layers ? D3D12_SHADER_BYTECODE{g_PSMeshletDepthNormalsLayersAlphaTest, sizeof(g_PSMeshletDepthNormalsLayersAlphaTest)}
                                : D3D12_SHADER_BYTECODE{g_PSMeshletDepthNormalsAlphaTest, sizeof(g_PSMeshletDepthNormalsAlphaTest)};
            break;
        case PipelineKind::MeshletGBufferTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletGBufferTest, sizeof(g_PSMeshletGBufferTest)};
            break;
        case PipelineKind::MeshletUrpGBuffer:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpGBuffer, sizeof(g_PSMeshletUrpGBuffer)};
            break;
        case PipelineKind::MeshletUrpGBufferAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpGBufferAlphaTest, sizeof(g_PSMeshletUrpGBufferAlphaTest)};
            break;
        case PipelineKind::MeshletUrpGBufferSpec:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpGBufferSpec, sizeof(g_PSMeshletUrpGBufferSpec)};
            break;
        case PipelineKind::MeshletUrpGBufferSpecAlphaTest:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshletUrpGBufferSpecAlphaTest, sizeof(g_PSMeshletUrpGBufferSpecAlphaTest)};
            break;
        default:
            s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
            s.ps.value = {g_PSMeshlet, sizeof(g_PSMeshlet)};
            break;
        }
    }
    // 번호 없는 출력 (2026-12-03): MS 와 PS 를 HMS_NO_IDS 변형으로 함께 (입출력 시그니처가 맞아야 한다). 깊이 전용 깊이-노멀 (PS 없음) 은 MS 만
    if (noIds && s.ms.value.pShaderBytecode == g_MSMeshlet)
    {
        struct PsPair { const void* ids; D3D12_SHADER_BYTECODE noIds; };
        const PsPair pairs[] = {
            {g_PSMeshletUrpLit, {g_PSMeshletUrpLitNoIds, sizeof(g_PSMeshletUrpLitNoIds)}},
            {g_PSMeshletUrpLitAlphaTest, {g_PSMeshletUrpLitAlphaTestNoIds, sizeof(g_PSMeshletUrpLitAlphaTestNoIds)}},
            {g_PSMeshletUrpLitSpec, {g_PSMeshletUrpLitSpecNoIds, sizeof(g_PSMeshletUrpLitSpecNoIds)}},
            {g_PSMeshletUrpLitSpecAlphaTest, {g_PSMeshletUrpLitSpecAlphaTestNoIds, sizeof(g_PSMeshletUrpLitSpecAlphaTestNoIds)}},
            {g_PSMeshletUrpGBuffer, {g_PSMeshletUrpGBufferNoIds, sizeof(g_PSMeshletUrpGBufferNoIds)}},
            {g_PSMeshletUrpGBufferAlphaTest, {g_PSMeshletUrpGBufferAlphaTestNoIds, sizeof(g_PSMeshletUrpGBufferAlphaTestNoIds)}},
            {g_PSMeshletUrpGBufferSpec, {g_PSMeshletUrpGBufferSpecNoIds, sizeof(g_PSMeshletUrpGBufferSpecNoIds)}},
            {g_PSMeshletUrpGBufferSpecAlphaTest, {g_PSMeshletUrpGBufferSpecAlphaTestNoIds, sizeof(g_PSMeshletUrpGBufferSpecAlphaTestNoIds)}},
            {g_PSMeshletDepthNormals, {g_PSMeshletDepthNormalsNoIds, sizeof(g_PSMeshletDepthNormalsNoIds)}},
            {g_PSMeshletDepthNormalsAlphaTest, {g_PSMeshletDepthNormalsAlphaTestNoIds, sizeof(g_PSMeshletDepthNormalsAlphaTestNoIds)}},
            {g_PSMeshletDepthNormalsLayers, {g_PSMeshletDepthNormalsLayersNoIds, sizeof(g_PSMeshletDepthNormalsLayersNoIds)}},
            {g_PSMeshletDepthNormalsLayersAlphaTest, {g_PSMeshletDepthNormalsLayersAlphaTestNoIds, sizeof(g_PSMeshletDepthNormalsLayersAlphaTestNoIds)}},
        };
        bool mapped = s.ps.value.pShaderBytecode == nullptr;
        for (const PsPair& pair : pairs)
            if (s.ps.value.pShaderBytecode == pair.ids)
            {
                s.ps.value = pair.noIds;
                mapped = true;
                break;
            }
        if (mapped)
            s.ms.value = {g_MSMeshletNoIds, sizeof(g_MSMeshletNoIds)};
        else
            noIds = false; // 번호 없는 PS 가 없는 조합 — 번호 있는 PSO 그대로 (로그에도)
    }
    // PS 가 읽지 않는 출력 빼기 (HMS_LEAN, 2026-12-03 2 단계): 출력 시간은 선언한 출력 성분 수를 따른다 (삼각형 속성 = MAX_PRIMS 128 칸)
    // 여기 온 알파 테스트 종류는 모두 크로스페이드가 꺼져 있다 (2026-12-26)
    if (lean)
    {
        lean = false;
        if (s.ms.value.pShaderBytecode == g_MSMeshletNoIds)
        {
            // URP Lit / URP G 버퍼 / 깊이-노멀: 삼각형 속성 없음 (깊이 전용 깊이-노멀 = PS 없음 → MS 만)
            struct PsPair { const void* noIds; D3D12_SHADER_BYTECODE lean; };
            const PsPair pairs[] = {
                {g_PSMeshletUrpLitNoIds, {g_PSMeshletUrpLitLean, sizeof(g_PSMeshletUrpLitLean)}},
                {g_PSMeshletUrpLitSpecNoIds, {g_PSMeshletUrpLitSpecLean, sizeof(g_PSMeshletUrpLitSpecLean)}},
                {g_PSMeshletUrpGBufferNoIds, {g_PSMeshletUrpGBufferLean, sizeof(g_PSMeshletUrpGBufferLean)}},
                {g_PSMeshletUrpGBufferSpecNoIds, {g_PSMeshletUrpGBufferSpecLean, sizeof(g_PSMeshletUrpGBufferSpecLean)}},
                {g_PSMeshletDepthNormalsNoIds, {g_PSMeshletDepthNormalsLean, sizeof(g_PSMeshletDepthNormalsLean)}},
                {g_PSMeshletDepthNormalsLayersNoIds, {g_PSMeshletDepthNormalsLayersLean, sizeof(g_PSMeshletDepthNormalsLayersLean)}},
                {g_PSMeshletUrpLitAlphaTestNoIds, {g_PSMeshletUrpLitAlphaTestLean, sizeof(g_PSMeshletUrpLitAlphaTestLean)}},
                {g_PSMeshletUrpLitSpecAlphaTestNoIds, {g_PSMeshletUrpLitSpecAlphaTestLean, sizeof(g_PSMeshletUrpLitSpecAlphaTestLean)}},
                {g_PSMeshletUrpGBufferAlphaTestNoIds, {g_PSMeshletUrpGBufferAlphaTestLean, sizeof(g_PSMeshletUrpGBufferAlphaTestLean)}},
                {g_PSMeshletUrpGBufferSpecAlphaTestNoIds, {g_PSMeshletUrpGBufferSpecAlphaTestLean, sizeof(g_PSMeshletUrpGBufferSpecAlphaTestLean)}},
                {g_PSMeshletDepthNormalsAlphaTestNoIds, {g_PSMeshletDepthNormalsAlphaTestLean, sizeof(g_PSMeshletDepthNormalsAlphaTestLean)}},
                {g_PSMeshletDepthNormalsLayersAlphaTestNoIds, {g_PSMeshletDepthNormalsLayersAlphaTestLean, sizeof(g_PSMeshletDepthNormalsLayersAlphaTestLean)}},
            };
            lean = s.ps.value.pShaderBytecode == nullptr;
            for (const PsPair& pair : pairs)
                if (s.ps.value.pShaderBytecode == pair.noIds)
                {
                    s.ps.value = pair.lean;
                    lean = true;
                    break;
                }
            if (lean)
                s.ms.value = {g_MSMeshletLean, sizeof(g_MSMeshletLean)};
        }
        else if (kind == PipelineKind::MeshletShadow && s.ps.value.pShaderBytecode == nullptr)
        {
            s.ms.value = {g_MSMeshletShadowLean, sizeof(g_MSMeshletShadowLean)}; // 위치만
            lean = true;
        }
        else if (kind == PipelineKind::MeshletMotion)
        {
            s.ms.value = {g_MSMeshletMotionLean, sizeof(g_MSMeshletMotionLean)}; // uv / 삼각형 속성 없음
            s.ps.value = {g_PSMeshletMotionLean, sizeof(g_PSMeshletMotionLean)};
            lean = true;
        }
        else if (kind == PipelineKind::MeshletShadowAlphaTest)
        {
            s.ms.value = {g_MSMeshletShadowNoFade, sizeof(g_MSMeshletShadowNoFade)}; // 위치 + uv
            s.ps.value = {g_PSMeshletShadowAlphaTestNoFade, sizeof(g_PSMeshletShadowAlphaTestNoFade)};
            lean = true;
        }
        else if (kind == PipelineKind::MeshletMotionAlphaTest)
        {
            s.ms.value = {g_MSMeshletMotionNoFade, sizeof(g_MSMeshletMotionNoFade)}; // 삼각형 속성 없음 (uv 는 남긴다)
            s.ps.value = {g_PSMeshletMotionAlphaTestNoFade, sizeof(g_PSMeshletMotionAlphaTestNoFade)};
            lean = true;
        }
    }
    // 탄젠트 빼기 (HMS_NO_TANGENT, 2026-12-26): 정점마다 4 성분. 위에서 lean 으로 바꾼 색 / G 버퍼 / 깊이-노멀만
    if (noTangent)
    {
        struct PsPair { const void* lean; D3D12_SHADER_BYTECODE noTangent; };
        const PsPair pairs[] = {
            {g_PSMeshletUrpLitLean, {g_PSMeshletUrpLitNoTangent, sizeof(g_PSMeshletUrpLitNoTangent)}},
            {g_PSMeshletUrpLitAlphaTestLean, {g_PSMeshletUrpLitAlphaTestNoTangent, sizeof(g_PSMeshletUrpLitAlphaTestNoTangent)}},
            {g_PSMeshletUrpLitSpecLean, {g_PSMeshletUrpLitSpecNoTangent, sizeof(g_PSMeshletUrpLitSpecNoTangent)}},
            {g_PSMeshletUrpLitSpecAlphaTestLean, {g_PSMeshletUrpLitSpecAlphaTestNoTangent, sizeof(g_PSMeshletUrpLitSpecAlphaTestNoTangent)}},
            {g_PSMeshletUrpGBufferLean, {g_PSMeshletUrpGBufferNoTangent, sizeof(g_PSMeshletUrpGBufferNoTangent)}},
            {g_PSMeshletUrpGBufferAlphaTestLean, {g_PSMeshletUrpGBufferAlphaTestNoTangent, sizeof(g_PSMeshletUrpGBufferAlphaTestNoTangent)}},
            {g_PSMeshletUrpGBufferSpecLean, {g_PSMeshletUrpGBufferSpecNoTangent, sizeof(g_PSMeshletUrpGBufferSpecNoTangent)}},
            {g_PSMeshletUrpGBufferSpecAlphaTestLean, {g_PSMeshletUrpGBufferSpecAlphaTestNoTangent, sizeof(g_PSMeshletUrpGBufferSpecAlphaTestNoTangent)}},
            {g_PSMeshletDepthNormalsLean, {g_PSMeshletDepthNormalsNoTangent, sizeof(g_PSMeshletDepthNormalsNoTangent)}},
            {g_PSMeshletDepthNormalsAlphaTestLean, {g_PSMeshletDepthNormalsAlphaTestNoTangent, sizeof(g_PSMeshletDepthNormalsAlphaTestNoTangent)}},
            {g_PSMeshletDepthNormalsLayersLean, {g_PSMeshletDepthNormalsLayersNoTangent, sizeof(g_PSMeshletDepthNormalsLayersNoTangent)}},
            {g_PSMeshletDepthNormalsLayersAlphaTestLean, {g_PSMeshletDepthNormalsLayersAlphaTestNoTangent, sizeof(g_PSMeshletDepthNormalsLayersAlphaTestNoTangent)}},
        };
        noTangent = false;
        if (s.ms.value.pShaderBytecode == g_MSMeshletLean)
        {
            noTangent = s.ps.value.pShaderBytecode == nullptr;
            for (const PsPair& pair : pairs)
                if (s.ps.value.pShaderBytecode == pair.lean)
                {
                    s.ps.value = pair.noTangent;
                    noTangent = true;
                    break;
                }
            if (noTangent)
                s.ms.value = {g_MSMeshletNoTangent, sizeof(g_MSMeshletNoTangent)};
        }
    }
    // 출력 정점 64 선언 (2026-12-03): 출력 메모리가 절반이라 MS 그룹이 더 많이 뜬다. 색 / 깊이-노멀, 2 단계에서 모션 벡터 / 그림자도
    if (smallMeshlets)
    {
        struct MsPair { const void* ms128; D3D12_SHADER_BYTECODE ms64; };
        const MsPair pairs[] = {
            {g_MSMeshlet, {g_MSMeshlet64, sizeof(g_MSMeshlet64)}},
            {g_MSMeshletNoIds, {g_MSMeshlet64NoIds, sizeof(g_MSMeshlet64NoIds)}},
            {g_MSMeshletLean, {g_MSMeshlet64Lean, sizeof(g_MSMeshlet64Lean)}},
            {g_MSMeshletMotion, {g_MSMeshletMotion64, sizeof(g_MSMeshletMotion64)}},
            {g_MSMeshletMotionLean, {g_MSMeshletMotion64Lean, sizeof(g_MSMeshletMotion64Lean)}},
            {g_MSMeshletShadow, {g_MSMeshletShadow64, sizeof(g_MSMeshletShadow64)}},
            {g_MSMeshletShadowLean, {g_MSMeshletShadow64Lean, sizeof(g_MSMeshletShadow64Lean)}},
            {g_MSMeshletNoTangent, {g_MSMeshlet64NoTangent, sizeof(g_MSMeshlet64NoTangent)}},
            {g_MSMeshletMotionNoFade, {g_MSMeshletMotion64NoFade, sizeof(g_MSMeshletMotion64NoFade)}},
            {g_MSMeshletShadowNoFade, {g_MSMeshletShadow64NoFade, sizeof(g_MSMeshletShadow64NoFade)}},
        };
        smallMeshlets = false;
        for (const MsPair& pair : pairs)
            if (s.ms.value.pShaderBytecode == pair.ms128)
            {
                s.ms.value = pair.ms64;
                smallMeshlets = true;
                break;
            }
    }
    // 처리량 진단 (HMS_SetPerfDiag): 색 종류의 셰이더 바꾸기 (Shaders/MeshletPerfDiag.hlsl)
    switch (perfDiag)
    {
    case kPerfDiagCheapPs:
        s.ps.value = {g_PSDiagCheap, sizeof(g_PSDiagCheap)};
        break;
    case kPerfDiagLegacyOut:
        s.ms.value = {g_MSDiagLegacy, sizeof(g_MSDiagLegacy)};
        s.ps.value = {g_PSDiagCheapLegacy, sizeof(g_PSDiagCheapLegacy)};
        break;
    case kPerfDiagOut128:
        s.ms.value = {g_MSMeshlet, sizeof(g_MSMeshlet)};
        s.ps.value = {g_PSDiagCheap, sizeof(g_PSDiagCheap)};
        break;
    case kPerfDiagNoIds:
        s.ms.value = {g_MSMeshletNoIds, sizeof(g_MSMeshletNoIds)};
        s.ps.value = {g_PSDiagCheapNoIds, sizeof(g_PSDiagCheapNoIds)};
        break;
    case kPerfDiagPosFull:
        s.ms.value = {g_MSDiagPosFull, sizeof(g_MSDiagPosFull)};
        s.ps.value = {g_PSDiagConst, sizeof(g_PSDiagConst)};
        break;
    case kPerfDiagPosMin:
        s.ms.value = {g_MSDiagPosMin, sizeof(g_MSDiagPosMin)};
        s.ps.value = {g_PSDiagConst, sizeof(g_PSDiagConst)};
        break;
    case kPerfDiagEmptyMs:
        s.ms.value = {g_MSDiagEmpty, sizeof(g_MSDiagEmpty)};
        s.ps.value = {g_PSDiagConst, sizeof(g_PSDiagConst)};
        break;
    case kPerfDiagAsOnly:
        s.as.value = {g_ASMeshletDiagNoMesh, sizeof(g_ASMeshletDiagNoMesh)};
        break;
    case kPerfDiagTriStats:
        s.ms.value = {g_MSDiagTriStats, sizeof(g_MSDiagTriStats)};
        break;
    default:
        break;
    }
    // 압축하지 않은 정점 (2026-12-23): 위에서 고른 MS 의 48 B 정점 변형. 정점을 읽지 않는 MS (g_MSDiagEmpty) 만 그대로 쓴다
    if (fullVertex)
    {
        struct MsPair { const void* packed; D3D12_SHADER_BYTECODE full; };
        const MsPair pairs[] = {
            {g_MSMeshlet, {g_MSMeshletFull, sizeof(g_MSMeshletFull)}},
            {g_MSMeshlet64, {g_MSMeshlet64Full, sizeof(g_MSMeshlet64Full)}},
            {g_MSMeshletNoIds, {g_MSMeshletNoIdsFull, sizeof(g_MSMeshletNoIdsFull)}},
            {g_MSMeshlet64NoIds, {g_MSMeshlet64NoIdsFull, sizeof(g_MSMeshlet64NoIdsFull)}},
            {g_MSMeshletLean, {g_MSMeshletLeanFull, sizeof(g_MSMeshletLeanFull)}},
            {g_MSMeshlet64Lean, {g_MSMeshlet64LeanFull, sizeof(g_MSMeshlet64LeanFull)}},
            {g_MSMeshletMotion, {g_MSMeshletMotionFull, sizeof(g_MSMeshletMotionFull)}},
            {g_MSMeshletMotion64, {g_MSMeshletMotion64Full, sizeof(g_MSMeshletMotion64Full)}},
            {g_MSMeshletMotionLean, {g_MSMeshletMotionLeanFull, sizeof(g_MSMeshletMotionLeanFull)}},
            {g_MSMeshletMotion64Lean, {g_MSMeshletMotion64LeanFull, sizeof(g_MSMeshletMotion64LeanFull)}},
            {g_MSMeshletShadow, {g_MSMeshletShadowFull, sizeof(g_MSMeshletShadowFull)}},
            {g_MSMeshletShadow64, {g_MSMeshletShadow64Full, sizeof(g_MSMeshletShadow64Full)}},
            {g_MSMeshletShadowLean, {g_MSMeshletShadowLeanFull, sizeof(g_MSMeshletShadowLeanFull)}},
            {g_MSMeshletShadow64Lean, {g_MSMeshletShadow64LeanFull, sizeof(g_MSMeshletShadow64LeanFull)}},
            {g_MSMeshletNoTangent, {g_MSMeshletNoTangentFull, sizeof(g_MSMeshletNoTangentFull)}},
            {g_MSMeshlet64NoTangent, {g_MSMeshlet64NoTangentFull, sizeof(g_MSMeshlet64NoTangentFull)}},
            {g_MSMeshletMotionNoFade, {g_MSMeshletMotionNoFadeFull, sizeof(g_MSMeshletMotionNoFadeFull)}},
            {g_MSMeshletMotion64NoFade, {g_MSMeshletMotion64NoFadeFull, sizeof(g_MSMeshletMotion64NoFadeFull)}},
            {g_MSMeshletShadowNoFade, {g_MSMeshletShadowNoFadeFull, sizeof(g_MSMeshletShadowNoFadeFull)}},
            {g_MSMeshletShadow64NoFade, {g_MSMeshletShadow64NoFadeFull, sizeof(g_MSMeshletShadow64NoFadeFull)}},
            {g_MSDiagPosFull, {g_MSDiagPosFullFull, sizeof(g_MSDiagPosFullFull)}},
            {g_MSDiagPosMin, {g_MSDiagPosMinFull, sizeof(g_MSDiagPosMinFull)}},
            {g_MSDiagTriStats, {g_MSDiagTriStatsFull, sizeof(g_MSDiagTriStatsFull)}},
            {g_MSDiagLegacy, {g_MSDiagLegacyFull, sizeof(g_MSDiagLegacyFull)}},
        };
        for (const MsPair& pair : pairs)
            if (s.ms.value.pShaderBytecode == pair.packed)
            {
                s.ms.value = pair.full;
                break;
            }
    }

    D3D12_BLEND_DESC& b = s.blend.value;
    b.AlphaToCoverageEnable = alphaToCoverage ? TRUE : FALSE; // Unity 렌더 상태 AlphaToMask On (URP Lit 알파 클립 + MSAA)
    b.RenderTarget[0].SrcBlend = D3D12_BLEND_ONE;
    b.RenderTarget[0].DestBlend = D3D12_BLEND_ZERO;
    b.RenderTarget[0].BlendOp = D3D12_BLEND_OP_ADD;
    b.RenderTarget[0].SrcBlendAlpha = D3D12_BLEND_ONE;
    b.RenderTarget[0].DestBlendAlpha = D3D12_BLEND_ZERO;
    b.RenderTarget[0].BlendOpAlpha = D3D12_BLEND_OP_ADD;
    b.RenderTarget[0].LogicOp = D3D12_LOGIC_OP_NOOP;
    b.RenderTarget[0].RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
    if (blend)
    {
        // 투명 머티리얼 (2026-12-02): Unity 렌더 상태 Blend [_SrcBlend][_DstBlend], [_SrcBlendAlpha][_DstBlendAlpha] / BlendOp [_BlendOp]
        b.RenderTarget[0].BlendEnable = TRUE;
        b.RenderTarget[0].SrcBlend = ToD3D12Blend((blendState >> 4) & 0xFu, false);
        b.RenderTarget[0].DestBlend = ToD3D12Blend((blendState >> 8) & 0xFu, false);
        b.RenderTarget[0].SrcBlendAlpha = ToD3D12Blend((blendState >> 12) & 0xFu, true);
        b.RenderTarget[0].DestBlendAlpha = ToD3D12Blend((blendState >> 16) & 0xFu, true);
        b.RenderTarget[0].BlendOp = ToD3D12BlendOp((blendState >> 20) & 0xFu);
        b.RenderTarget[0].BlendOpAlpha = b.RenderTarget[0].BlendOp;
    }
    s.sampleMask.value = UINT_MAX;

    D3D12_RASTERIZER_DESC& r = s.rasterizer.value;
    r.FillMode = D3D12_FILL_MODE_SOLID;
    // 기본은 하드웨어 컬링 없음 (디버그 뷰/양면 머티리얼, 뒷면은 AS 콘 컬링). 단면 머티리얼은 C# 이 와인딩
    // (GPU 투영 Y 뒤집힘 / 음수 스케일 / 노멀 반대 와인딩)을 따져 어느 쪽(SV_IsFrontFace 기준)을 컬링할지 넘긴다.
    r.CullMode = rasterCull == 1 ? D3D12_CULL_MODE_FRONT : rasterCull == 2 ? D3D12_CULL_MODE_BACK : D3D12_CULL_MODE_NONE;
    r.DepthClipEnable = TRUE;
    if (shadow)
    {
        // Unity 규약 (bias, slope) → D3D12. 역Z 에서는 "빛에서 멀어지는" 쪽이 작은 깊이라 부호를 뒤집는다.
        const float sign = reversedZ ? -1.0f : 1.0f;
        r.DepthBias = INT(sign * float(g.shadowDepthBias));
        r.SlopeScaledDepthBias = sign * (shadowSlope != 0 ? float(shadowSlope) / kShadowSlopeUnit : g.shadowSlopeBias);
        r.DepthBiasClamp = 0.0f;
    }

    D3D12_DEPTH_STENCIL_DESC& d = s.depthStencil.value;
    d.DepthEnable = dsv != DXGI_FORMAT_UNKNOWN;
    // 모션 벡터 패스: 색 패스가 쓴 깊이에 테스트만 (같은 RasterPosition → 보였던 픽셀만 통과)
    d.DepthWriteMask = IsMotionKind(kind) || (blendState & kBlendStateNoDepthWrite) != 0 ? D3D12_DEPTH_WRITE_MASK_ZERO : D3D12_DEPTH_WRITE_MASK_ALL;
    d.DepthFunc = reversedZ ? D3D12_COMPARISON_FUNC_GREATER_EQUAL : D3D12_COMPARISON_FUNC_LESS_EQUAL;
    d.StencilEnable = FALSE;
    if (gbuffer && gbuffer->stencilWriteMask != 0)
    {
        // URP 디퍼드의 머티리얼 종류 표시 (G 버퍼 패스 스텐실 상태): 깊이 테스트를 통과하면 스텐실 값을 쓰기 마스크 비트만 바꾼다
        d.StencilEnable = TRUE;
        d.StencilReadMask = 0;
        d.StencilWriteMask = gbuffer->stencilWriteMask;
        d.FrontFace = {D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_REPLACE, D3D12_COMPARISON_FUNC_ALWAYS}; // 스텐실 실패, 깊이 실패, 통과, 비교
        d.BackFace = d.FrontFace;
    }

    s.dsvFormat.value = dsv;
    // 그림자: 깊이 전용 (RTV 없음). SSAO 프리패스는 노멀 타깃이 없으면 (SSAO 소스 = 깊이) 깊이 전용
    const bool noColor = shadow || rtv == DXGI_FORMAT_UNKNOWN;
    s.rtvFormats.value.NumRenderTargets = noColor ? 0 : layers ? 2 : 1;
    s.rtvFormats.value.RTFormats[0] = noColor ? DXGI_FORMAT_UNKNOWN : rtv;
    s.rtvFormats.value.RTFormats[1] = layers ? rtv1 : DXGI_FORMAT_UNKNOWN; // 정수 포맷: 블렌드 없음 (BlendEnable 기본 FALSE, IndependentBlend 없이 RT0 설정)
    if (gbuffer)
    {
        s.rtvFormats.value.NumRenderTargets = gbuffer->count;
        std::copy(std::begin(gbuffer->formats), std::end(gbuffer->formats), s.rtvFormats.value.RTFormats);
    }
    s.sampleDesc.value = {samples, 0};

    // PipelineKind 마다 하나 (새 종류를 더하면 여기도 — 2026-11-26 URP Lit 종류를 빠뜨려 배열 밖을 읽어 에디터가 시작하자마자 죽었다)
    static const char* const kNames[] = {"Cubes", "Meshlet", "Meshlet AlphaTest", "Meshlet Motion", "Meshlet Motion AlphaTest",
                                         "Meshlet Shadow", "Meshlet Shadow AlphaTest",
                                         "Meshlet URP Lit", "Meshlet URP Lit AlphaTest", "Meshlet URP Lit Specular", "Meshlet URP Lit Specular AlphaTest",
                                         "Meshlet DepthNormals", "Meshlet DepthNormals AlphaTest", "Meshlet GBuffer Test",
                                         "Meshlet URP GBuffer", "Meshlet URP GBuffer AlphaTest", "Meshlet URP GBuffer Specular",
                                         "Meshlet URP GBuffer Specular AlphaTest"};
    static const wchar_t* const kDebugNames[] = {L"UnityMeshShader Cubes PSO", L"UnityMeshShader Meshlet PSO", L"UnityMeshShader Meshlet AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet Motion PSO", L"UnityMeshShader Meshlet Motion AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet Shadow PSO", L"UnityMeshShader Meshlet Shadow AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet URP Lit PSO", L"UnityMeshShader Meshlet URP Lit AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet URP Lit Specular PSO", L"UnityMeshShader Meshlet URP Lit Specular AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet DepthNormals PSO", L"UnityMeshShader Meshlet DepthNormals AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet GBuffer Test PSO",
                                                 L"UnityMeshShader Meshlet URP GBuffer PSO", L"UnityMeshShader Meshlet URP GBuffer AlphaTest PSO",
                                                 L"UnityMeshShader Meshlet URP GBuffer Specular PSO", L"UnityMeshShader Meshlet URP GBuffer Specular AlphaTest PSO"};
    constexpr int kKindCount = kPipelineKindCount;
    static_assert(std::size(kNames) == kKindCount && std::size(kDebugNames) == kKindCount, "PSO names must cover every PipelineKind");
    if (int(kind) < 0 || int(kind) >= kKindCount)
    {
        SetError("GetPipeline: unknown pipeline kind %d", int(kind));
        return nullptr;
    }
    D3D12_PIPELINE_STATE_STREAM_DESC streamDesc{sizeof(s), &s};
    ComPtr<ID3D12PipelineState> pso;
    HRESULT hr = g.device->CreatePipelineState(&streamDesc, IID_PPV_ARGS(&pso));
    if (FAILED(hr))
    {
        SetError("CreatePipelineState(%s) failed hr=0x%08X (rtv=%d dsv=%d samples=%u)",
            kNames[int(kind)], unsigned(hr), int(rtv), int(dsv), samples);
        return nullptr;
    }
    pso->SetName(kDebugNames[int(kind)]);
    if (shadow)
        Log(kUnityLogTypeLog, "[UnityMeshShader] %s pipeline created (DSV fmt %d, reversedZ %u, cull %u, layout %d, depth bias %d slope %.3f%s%s%s).",
            kNames[int(kind)], int(dsv), reversedZ, rasterCull, layout, r.DepthBias, r.SlopeScaledDepthBias,
            smallMeshlets ? ", 64 output vertices" : "", lean ? ", lean" : "", fullVertex ? ", full vertices" : "");
    else if (gbuffer)
        Log(kUnityLogTypeLog, "[UnityMeshShader] %s pipeline created (RTV fmts %d %d %d %d %d %d %d, DSV fmt %d, stencil write 0x%02X, %u samples, reversedZ %u, cull %u, layout %d%s%s%s%s%s).",
            kNames[int(kind)], int(gbuffer->formats[0]), int(gbuffer->formats[1]), int(gbuffer->formats[2]), int(gbuffer->formats[3]), int(gbuffer->formats[4]),
            int(gbuffer->formats[5]), int(gbuffer->formats[6]), int(dsv), unsigned(gbuffer->stencilWriteMask), samples, reversedZ, rasterCull, layout,
            smallMeshlets ? ", 64 output vertices" : "", noIds ? ", no ids" : "", lean ? ", lean" : "", noTangent ? ", no tangent" : "",
            fullVertex ? ", full vertices" : "");
    else
    {
        char layersText[32] = "";
        if (layers)
            std::snprintf(layersText, sizeof(layersText), " + layers fmt %d", int(rtv1));
        char blendText[48] = "";
        if (blendState != 0)
            std::snprintf(blendText, sizeof(blendText), ", blend 0x%06X", unsigned(blendState));
        char diagText[24] = "";
        if (perfDiag != kPerfDiagNone)
            std::snprintf(diagText, sizeof(diagText), ", perf diag %d", perfDiag);
        Log(kUnityLogTypeLog, "[UnityMeshShader] %s pipeline created (RTV fmt %d%s, DSV fmt %d, %u samples, reversedZ %u, cull %u, layout %d%s%s%s%s%s%s%s).",
            kNames[int(kind)], int(rtv), layersText, int(dsv), samples, reversedZ, rasterCull, layout, blendText, diagText,
            smallMeshlets ? ", 64 output vertices" : "", noIds ? ", no ids" : "", lean ? ", lean" : "", noTangent ? ", no tangent" : "",
            fullVertex ? ", full vertices" : "");
    }
    g.psoCache.emplace(key, pso);
    return pso.Get();
}

bool CreateRootSignature(const D3D12_ROOT_PARAMETER* params, UINT count, ComPtr<ID3D12RootSignature>& out, const char* name,
    const D3D12_STATIC_SAMPLER_DESC* samplers = nullptr, UINT samplerCount = 0)
{
    D3D12_ROOT_SIGNATURE_DESC rsDesc{count, params, samplerCount, samplers,
        D3D12_ROOT_SIGNATURE_FLAG_DENY_HULL_SHADER_ROOT_ACCESS |
        D3D12_ROOT_SIGNATURE_FLAG_DENY_DOMAIN_SHADER_ROOT_ACCESS |
        D3D12_ROOT_SIGNATURE_FLAG_DENY_GEOMETRY_SHADER_ROOT_ACCESS};
    ComPtr<ID3DBlob> blob, error;
    HRESULT hr = D3D12SerializeRootSignature(&rsDesc, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &error);
    if (SUCCEEDED(hr))
        hr = g.device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&out));
    if (FAILED(hr))
    {
        SetError("Root signature '%s' creation failed hr=0x%08X %s", name, unsigned(hr),
            error ? static_cast<const char*>(error->GetBufferPointer()) : "");
        return false;
    }
    return true;
}

// 루트 시그니처 1.1 (디스크립터/데이터 정적 플래그 → 드라이버 최적화 허용). meshlet 루트 시그니처용.
bool CreateRootSignature1(const D3D12_ROOT_PARAMETER1* params, UINT count, ComPtr<ID3D12RootSignature>& out, const char* name,
    const D3D12_STATIC_SAMPLER_DESC* samplers, UINT samplerCount)
{
    D3D12_VERSIONED_ROOT_SIGNATURE_DESC rsDesc{};
    rsDesc.Version = D3D_ROOT_SIGNATURE_VERSION_1_1;
    rsDesc.Desc_1_1 = {count, params, samplerCount, samplers,
        D3D12_ROOT_SIGNATURE_FLAG_DENY_HULL_SHADER_ROOT_ACCESS |
        D3D12_ROOT_SIGNATURE_FLAG_DENY_DOMAIN_SHADER_ROOT_ACCESS |
        D3D12_ROOT_SIGNATURE_FLAG_DENY_GEOMETRY_SHADER_ROOT_ACCESS};
    ComPtr<ID3DBlob> blob, error;
    HRESULT hr = D3D12SerializeVersionedRootSignature(&rsDesc, &blob, &error);
    if (SUCCEEDED(hr))
        hr = g.device->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&out));
    if (FAILED(hr))
    {
        SetError("Root signature '%s' (1.1) creation failed hr=0x%08X %s", name, unsigned(hr),
            error ? static_cast<const char*>(error->GetBufferPointer()) : "");
        return false;
    }
    return true;
}

// meshlet 루트 시그니처 (레이아웃 li): 공통 [0] 상수 [1] SRV 테이블 [2] u0 [3] b1 [4] u1 + 레이아웃의 루트 SRV (레지스터 순).
// 테이블 범위는 루트 SRV 가 아닌 연속 레지스터마다 하나, 오프셋 = 레지스터 번호 (슬롯의 t0..t12 칸을 그대로 가리킨다).
// 버전 1.1 플래그: 테이블 디스크립터는 기록 전에 쓰고 슬롯 링이 GPU 완료까지 보호하므로 DESCRIPTORS_STATIC (1.1 기본),
//   데이터는 바인딩된 동안 바뀌지 않음 (DATA_STATIC_WHILE_SET_AT_EXECUTE). 단 t11 컬링 목록은 같은 커맨드 리스트에서
//   CS 가 u1 로 쓰는 동안 컴퓨트 쪽에 바인딩돼 있으므로 DATA_VOLATILE.
// 레이아웃별 DATA_VOLATILE 묶음 = kLayoutVolatile (기본 레이아웃은 Unity 가 매 프레임 쓰는 입력만 volatile, 2026-12-01 수정).
// forCompute: 컬링 CS 용 루트 시그니처 (같은 배치, 데이터 전부 volatile — CS 는 같은 리스트에서 쓰는 버퍼를 읽고, 컴퓨트 바인딩은
//   이벤트 뒤에도 남는다). 진단 중 분리했다 (이것만으로는 버그가 고쳐지지 않았지만 의미상 맞아 유지).
bool CreateMeshletRootSignature(int li, const D3D12_STATIC_SAMPLER_DESC* samplers, UINT samplerCount, bool forCompute)
{
    const uint32_t mask = kLayoutMasks[li];
    State::BindingLayout& L = g.layouts[li];
    const uint32_t vol = forCompute ? kVolAll : kLayoutVolatile[li];
    const bool allVolatile = vol == kVolAll;
    auto rootFlag = [&](uint32_t group) { return (vol & group) != 0 ? D3D12_ROOT_DESCRIPTOR_FLAG_DATA_VOLATILE : D3D12_ROOT_DESCRIPTOR_FLAG_DATA_STATIC_WHILE_SET_AT_EXECUTE; };
    auto rangeFlag = [&](uint32_t group) { return (vol & group) != 0 ? D3D12_DESCRIPTOR_RANGE_FLAG_DATA_VOLATILE : D3D12_DESCRIPTOR_RANGE_FLAG_DATA_STATIC_WHILE_SET_AT_EXECUTE; };
    // space0 테이블 레지스터의 묶음 (t11 컬링 목록은 항상 volatile — CS 가 같은 리스트에서 u1 로 쓴다)
    auto regGroup = [&](UINT reg) { return reg == kTableShadowMap ? kVolShadowMap : kVolTable; };
    auto regRangeFlag = [&](UINT reg) { return reg == kTableCullIn ? D3D12_DESCRIPTOR_RANGE_FLAG_DATA_VOLATILE : rangeFlag(regGroup(reg)); };
    D3D12_ROOT_PARAMETER1 params[kRootParamCount + kTableSrvCount]{};
    params[kRootConstants].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
    params[kRootConstants].Constants = {0, 0, kMeshletConstantCount};
    params[kRootStats].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
    params[kRootStats].Descriptor = {0, 0, D3D12_ROOT_DESCRIPTOR_FLAG_DATA_VOLATILE};
    params[kRootDrawData].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
    params[kRootDrawData].Descriptor = {1, 0, rootFlag(kVolRootCbv)};
    params[kRootCullOut].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV;
    params[kRootCullOut].Descriptor = {1, 0, D3D12_ROOT_DESCRIPTOR_FLAG_DATA_VOLATILE};
    params[kRootShadowReceiver].ParameterType = D3D12_ROOT_PARAMETER_TYPE_CBV;
    params[kRootShadowReceiver].Descriptor = {2, 0, rootFlag(kVolRootCbv)};

    D3D12_DESCRIPTOR_RANGE1 ranges[kTableSrvCount + 2]{};
    UINT rangeCount = 0;
    UINT paramCount = kRootParamCount;
    for (UINT reg = 0; reg < kTableSrvCount;)
    {
        if ((mask >> reg) & 1u)
        {
            const auto flags = reg == kTableCullIn ? D3D12_ROOT_DESCRIPTOR_FLAG_DATA_VOLATILE : rootFlag(kVolRootSrv);
            params[paramCount].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV;
            params[paramCount].Descriptor = {reg, 0, flags};
            L.srvParam[reg] = paramCount++;
            ++reg;
            continue;
        }
        UINT end = reg + 1; // t11 은 항상 단독 범위, 그 밖은 플래그가 같은 연속 레지스터를 한 범위로
        if (reg != kTableCullIn)
        {
            const UINT limit = reg < kTableCullIn ? kTableCullIn : kTableSrvCount;
            while (end < limit && !((mask >> end) & 1u) && regRangeFlag(end) == regRangeFlag(reg))
                ++end;
        }
        const auto flags = regRangeFlag(reg);
        ranges[rangeCount++] = {D3D12_DESCRIPTOR_RANGE_TYPE_SRV, end - reg, reg, 0, flags, reg};
        for (UINT r = reg; r < end; ++r)
            L.srvParam[r] = kNoRootParam;
        reg = end;
    }
    // URP Lit PS 의 URP 리소스 (space1, 자동 배치 레지스터 0..N): CBV 스냅샷 / UnityPerDraw, SRV 섀도맵 / SSAO / 환경 / 프로브 아틀라스
    if (kUrpCbvCount > 0)
        ranges[rangeCount++] = {D3D12_DESCRIPTOR_RANGE_TYPE_CBV, kUrpCbvCount, 0, 1, rangeFlag(kVolUrpCbv), kSlotUrpCbvBase};
    if (kUrpSrvCount > 0)
        ranges[rangeCount++] = {D3D12_DESCRIPTOR_RANGE_TYPE_SRV, kUrpSrvCount, 0, 1, rangeFlag(kVolUrpSrv), kSlotUrpSrvBase};
    params[kRootTable].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
    params[kRootTable].DescriptorTable = {rangeCount, ranges};
    for (UINT i = 0; i < paramCount; ++i)
        params[i].ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;

    char name[40];
    snprintf(name, sizeof(name), forCompute ? "meshlet layout %d compute" : "meshlet layout %d", li);
    if (!CreateRootSignature1(params, paramCount, forCompute ? L.computeRootSignature : L.rootSignature, name, samplers, samplerCount))
        return false;
    if (!forCompute)
        Log(kUnityLogTypeLog, "[UnityMeshShader] Root signature layout %d: mask 0x%03X, %u DWORD, %u table ranges, %u root SRVs%s.",
            li, unsigned(mask), LayoutDwords(mask), rangeCount, paramCount - kRootParamCount, allVolatile ? ", data volatile" : vol != 0 ? ", data partly volatile" : "");
    return true;
}

void InitializeDevice()
{
    g.ready = false;
    g.meshShaderTier = -1;
    if (!g.graphics || g.graphics->GetRenderer() != kUnityGfxRendererD3D12)
    {
        g.info = "Renderer is not D3D12";
        return;
    }
    g.d3d12 = g.interfaces->Get<IUnityGraphicsD3D12v8>();
    if (!g.d3d12)
    {
        g.info = "IUnityGraphicsD3D12v8 unavailable";
        return;
    }

    UnityD3D12PluginEventConfig config{};
    config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
    config.flags = kUnityD3D12EventConfigFlag_ModifiesCommandBuffersState |
                   (kSyncWorkerThreads ? kUnityD3D12EventConfigFlag_SyncWorkerThreads : 0u);
    config.ensureActiveRenderTextureIsBound = false;
    g.d3d12->ConfigureEvent(kEventCubes, &config);
    g.d3d12->ConfigureEvent(kEventMeshlet, &config);
    g.d3d12->ConfigureEvent(kEventInstances, &config);
    g.d3d12->ConfigureEvent(kEventHiZ, &config);
    g.d3d12->ConfigureEvent(kEventPrepare, &config);
    g.d3d12->ConfigureEvent(kEventList, &config);

    ID3D12Device* device = g.d3d12->GetDevice();
    if (!device || FAILED(device->QueryInterface(IID_PPV_ARGS(&g.device))))
    {
        g.info = "ID3D12Device2 unavailable";
        return;
    }

    D3D12_FEATURE_DATA_D3D12_OPTIONS7 options7{};
    if (SUCCEEDED(g.device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS7, &options7, sizeof(options7))))
        g.meshShaderTier = int(options7.MeshShaderTier);
    else
        g.meshShaderTier = 0;

    D3D12_FEATURE_DATA_SHADER_MODEL sm{D3D_SHADER_MODEL_6_7};
    while (FAILED(g.device->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm))) && sm.HighestShaderModel > D3D_SHADER_MODEL_5_1)
        sm.HighestShaderModel = D3D_SHADER_MODEL(int(sm.HighestShaderModel) - 1);
    g.highestShaderModel = int(sm.HighestShaderModel);
    D3D12_FEATURE_DATA_D3D12_OPTIONS12 options12{};
    g.relaxedFormatCasting = SUCCEEDED(g.device->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS12, &options12, sizeof(options12))) &&
                             options12.RelaxedFormatCastingSupported;

    LUID luid = g.device->GetAdapterLuid();
    char info[256];
    snprintf(info, sizeof(info), "MeshShaderTier=%d HighestShaderModel=0x%X RelaxedFormatCasting=%d AdapterLuid=%08lX:%08lX",
        g.meshShaderTier, g.highestShaderModel, int(g.relaxedFormatCasting), luid.HighPart, luid.LowPart);
    g.info = info;

    if (g.meshShaderTier < int(D3D12_MESH_SHADER_TIER_1))
    {
        Log(kUnityLogTypeWarning, "[UnityMeshShader] Mesh shaders not supported (%s).", info);
        return;
    }

    // 큐브 PoC: b0 root constants 28 dword
    D3D12_ROOT_PARAMETER cubeParam{};
    cubeParam.ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
    cubeParam.Constants = {0, 0, kCubeConstantCount};
    cubeParam.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
    if (!CreateRootSignature(&cubeParam, 1, g.cubeRootSignature, "cubes"))
        return;

    // Meshlet: b0 root constants 40 + SRV 테이블 (1) + root UAV u0 (2) + root CBV b1 (2) + root UAV u1 컬링 출력 (2)
    //          + root CBV b2 그림자 받기 (2) + 레이아웃의 루트 SRV (각 2) — 기본 레이아웃 0 = 에셋 t0..t4 root SRV = 59 DWORD (한도 64).
    //          테이블 = 드로우 슬롯마다 셰이더 가시 힙의 연속 13칸 (레이아웃과 무관하게 전부 기록, 루트 SRV 인 칸은 안 읽힘):
    //          t0..t4 에셋 버퍼 (구조화 SRV) / t5..t9 머티리얼 텍스처 / t10 인스턴스 / t11 컬링 목록 / t12 섀도맵 (없으면 null SRV)
    // 컴퓨트(CSCullInstances)도 같은 루트 시그니처를 쓴다 (b0/b1/t10/u0/u1 만 사용).
    // (2026-11-26 P0 이전: 루트 SRV t0..t4 + t10 + t11 + 텍스처 테이블 = 61 DWORD → 섀도/LOD 바인딩을 더할 여유가 없었다)
    D3D12_FEATURE_DATA_ROOT_SIGNATURE rsFeature{D3D_ROOT_SIGNATURE_VERSION_1_1};
    if (FAILED(g.device->CheckFeatureSupport(D3D12_FEATURE_ROOT_SIGNATURE, &rsFeature, sizeof(rsFeature))) ||
        rsFeature.HighestVersion < D3D_ROOT_SIGNATURE_VERSION_1_1)
    {
        SetError("Root signature 1.1 not supported by this device/runtime");
        return;
    }
    D3D12_STATIC_SAMPLER_DESC samplers[4 + kUrpSamplerCount]{};
    for (UINT i = 0; i < 4; ++i)
    {
        D3D12_STATIC_SAMPLER_DESC& sd = samplers[i];
        sd.BorderColor = D3D12_STATIC_BORDER_COLOR_OPAQUE_BLACK;
        sd.MaxLOD = D3D12_FLOAT32_MAX;
        sd.ShaderRegister = i;
        sd.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        if (i < 2)
        {
            // s0 Wrap, s1 Clamp: 머티리얼 텍스처 (이방성)
            const D3D12_TEXTURE_ADDRESS_MODE mode = i == 0 ? D3D12_TEXTURE_ADDRESS_MODE_WRAP : D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
            sd.Filter = D3D12_FILTER_ANISOTROPIC;
            sd.AddressU = sd.AddressV = sd.AddressW = mode;
            sd.MaxAnisotropy = 8;
            sd.ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER;
        }
        else
        {
            // s2 / s3: 섀도맵 비교 (URP sampler_LinearClampCompare). 역Z 면 "수신자 깊이 >= 섀도맵" 이 빛 (s2), 아니면 <= (s3)
            sd.Filter = D3D12_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            sd.AddressU = sd.AddressV = sd.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
            sd.MaxAnisotropy = 1;
            sd.ComparisonFunc = i == 2 ? D3D12_COMPARISON_FUNC_GREATER_EQUAL : D3D12_COMPARISON_FUNC_LESS_EQUAL;
            sd.MaxLOD = 0.0f;
        }
    }
    // URP Lit PS 의 URP 샘플러 (space1): sampler_LinearClamp / sampler_LinearClampCompare / sampler_GlossyEnvironmentCubeMap ...
    for (UINT i = 0; i < kUrpSamplerCount; ++i)
    {
        D3D12_STATIC_SAMPLER_DESC& sd = samplers[4 + i];
        sd.ShaderRegister = kUrpSamplers[i].reg;
        sd.RegisterSpace = 1;
        sd.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
        sd.BorderColor = D3D12_STATIC_BORDER_COLOR_OPAQUE_BLACK;
        sd.AddressU = sd.AddressV = sd.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
        sd.MaxAnisotropy = 1;
        sd.MaxLOD = D3D12_FLOAT32_MAX;
        sd.ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER;
        switch (kUrpSamplers[i].kind)
        {
        case 2: // 섀도맵 비교 (Unity 역Z: GREATER_EQUAL)
            sd.Filter = D3D12_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            sd.ComparisonFunc = D3D12_COMPARISON_FUNC_GREATER_EQUAL;
            sd.MaxLOD = 0.0f;
            break;
        case 4: // 섀도맵 비교, PCSS 를 넣은 판 (Unity 7): 깊이가 같으면 그림자 — Unity 원본과 같다 (2026-12-24 측정: 스폿 PCSS 52 → 98 dB).
                // PCSS 필터는 추가 라이트에서 깊이를 띄우지 않아, 받는 면이 자기 깊이와 같은 단계 (D16) 로 비교되면 차이가 드러난다
            sd.Filter = D3D12_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            sd.ComparisonFunc = D3D12_COMPARISON_FUNC_GREATER;
            sd.MaxLOD = 0.0f;
            break;
        case 3:
            sd.Filter = D3D12_FILTER_MIN_MAG_MIP_POINT;
            break;
        case 1:
            sd.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
            break;
        default:
            sd.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
            break;
        }
    }
    for (int li = 0; li < kLayoutCount; ++li)
        if (!CreateMeshletRootSignature(li, samplers, UINT(std::size(samplers)), false) ||
            !CreateMeshletRootSignature(li, samplers, UINT(std::size(samplers)), true))
            return;

    D3D12_DESCRIPTOR_HEAP_DESC heapDesc{D3D12_DESCRIPTOR_HEAP_TYPE_RTV, kTargetDescriptors * kGBufferTargetCount, D3D12_DESCRIPTOR_HEAP_FLAG_NONE, 0}; // 이벤트마다 RTV 7 칸 (BindTargets)
    g.device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g.rtvHeap));
    heapDesc.Type = D3D12_DESCRIPTOR_HEAP_TYPE_DSV;
    g.device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g.dsvHeap));
    if (!g.rtvHeap || !g.dsvHeap)
    {
        SetError("Descriptor heap creation failed");
        return;
    }
    g.rtvIncrement = g.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
    g.dsvIncrement = g.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_DSV);

    // 드로우 슬롯 링: 셰이더 가시 SRV 힙 (슬롯당 kSlotDescriptors 칸, 테이블 space0 t0..t22 + URP space1) + DrawData/그림자 받기 업로드 버퍼 (슬롯당 1024 bytes, 영구 매핑)
    heapDesc = {D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, kRingSlots * kSlotDescriptors, D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE, 0};
    if (FAILED(g.device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g.srvHeap))))
    {
        SetError("Shader-visible SRV heap creation failed");
        return;
    }
    g.srvHeap->SetName(L"UnityMeshShader Draw SRV Ring");
    heapDesc = {D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, kTemplateDescriptors, D3D12_DESCRIPTOR_HEAP_FLAG_NONE, 0};
    if (FAILED(g.device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g.templateHeap))))
    {
        SetError("Template descriptor heap creation failed");
        return;
    }
    g.templateHeap->SetName(L"UnityMeshShader Descriptor Templates");
    g.tablesFence = 0;
    g.srvIncrement = g.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);

    D3D12_HEAP_PROPERTIES uploadHeap{D3D12_HEAP_TYPE_UPLOAD, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_RESOURCE_DESC bufferDesc{};
    bufferDesc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    bufferDesc.Width = UINT64(kRingSlots) * kDrawDataSlotSize;
    bufferDesc.Height = 1;
    bufferDesc.DepthOrArraySize = 1;
    bufferDesc.MipLevels = 1;
    bufferDesc.SampleDesc = {1, 0};
    bufferDesc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    HRESULT hr = g.device->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &bufferDesc,
        D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&g.drawDataRing));
    const D3D12_RANGE noRead{0, 0};
    if (SUCCEEDED(hr))
        hr = g.drawDataRing->Map(0, &noRead, reinterpret_cast<void**>(&g.drawDataMapped));
    if (FAILED(hr))
    {
        SetError("DrawData ring creation failed hr=0x%08X", unsigned(hr));
        return;
    }
    g.drawDataRing->SetName(L"UnityMeshShader DrawData Ring");
    g.slotFence.assign(kRingSlots, 0);
    g.ringCursor = 0;

    // 통계 버퍼 3개: GPU 누적(UAV) / 0 소스(UPLOAD) / readback 링(READBACK)
    D3D12_HEAP_PROPERTIES defaultHeap{D3D12_HEAP_TYPE_DEFAULT, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_HEAP_PROPERTIES readbackHeap{D3D12_HEAP_TYPE_READBACK, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_RESOURCE_DESC statsDesc = bufferDesc;
    statsDesc.Width = UINT64(kStatsSlots) * kStatsSlotBytes;
    statsDesc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    hr = g.device->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &statsDesc,
        D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&g.statsBuffer));
    if (SUCCEEDED(hr))
    {
        statsDesc.Width = kStatsSlotBytes;
        hr = g.device->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &statsDesc,
            D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&g.statsDummy));
    }
    D3D12_RESOURCE_DESC zeroDesc = bufferDesc;
    zeroDesc.Width = kStatsSlotBytes;
    if (SUCCEEDED(hr))
        hr = g.device->CreateCommittedResource(&uploadHeap, D3D12_HEAP_FLAG_NONE, &zeroDesc,
            D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&g.statsZero));
    if (SUCCEEDED(hr))
    {
        void* zero = nullptr;
        hr = g.statsZero->Map(0, &noRead, &zero);
        if (SUCCEEDED(hr))
        {
            std::memset(zero, 0, kStatsSlotBytes);
            g.statsZero->Unmap(0, nullptr);
        }
    }
    D3D12_RESOURCE_DESC readbackDesc = bufferDesc;
    readbackDesc.Width = UINT64(kStatsReadbackEntries) * kStatsSlotBytes;
    if (SUCCEEDED(hr))
        hr = g.device->CreateCommittedResource(&readbackHeap, D3D12_HEAP_FLAG_NONE, &readbackDesc,
            D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&g.statsReadback));
    if (SUCCEEDED(hr))
    {
        void* mapped = nullptr;
        hr = g.statsReadback->Map(0, nullptr, &mapped); // 영구 매핑 (펜스가 지난 엔트리만 읽는다)
        g.statsReadbackMapped = static_cast<const uint8_t*>(mapped);
    }
    if (FAILED(hr))
    {
        SetError("Stats buffers creation failed hr=0x%08X", unsigned(hr));
        return;
    }
    g.statsBuffer->SetName(L"UnityMeshShader Stats");
    g.statsDummy->SetName(L"UnityMeshShader Stats Dummy");
    g.statsZero->SetName(L"UnityMeshShader Stats Zero");
    g.statsReadback->SetName(L"UnityMeshShader Stats Readback");
    {
        std::lock_guard<std::mutex> lock(g.statsMutex);
        g.statsSlotUsed.assign(kStatsSlots, 0);
        g.statsSlotUsed[0] = 1; // 통계 없음
        g.statsHistory.assign(kStatsSlots, {});
        g.statsReadbackCursor = 0;
    }

    // GPU 인스턴싱 Indirect: 컬링 CS PSO (레이아웃마다) + DISPATCH_MESH 커맨드 시그니처 + args 링. 실패해도 Off/Direct 는 동작한다.
    {
        HRESULT chr = S_OK;
        for (int li = 0; li < kLayoutCount && SUCCEEDED(chr); ++li)
        {
            D3D12_COMPUTE_PIPELINE_STATE_DESC cs{};
            cs.pRootSignature = g.layouts[li].computeRootSignature.Get(); // 데이터 volatile 컴퓨트 RS (CreateMeshletRootSignature 설명)
            cs.CS = {g_CSCullInstances, sizeof(g_CSCullInstances)};
            chr = g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&g.layouts[li].cullPso));
            // M8-4 LOD 청크 컬링 (실패하면 청크 모드만 꺼지고 평평한 LOD 판정으로)
            cs.CS = {g_CSCullLodChunks, sizeof(g_CSCullLodChunks)};
            if (FAILED(g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&g.layouts[li].chunkPso))))
                g.layouts[li].chunkPso.Reset();
            cs.CS = {g_CSLodChunkArgs, sizeof(g_CSLodChunkArgs)};
            if (FAILED(g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&g.layouts[li].chunkArgsPso))))
                g.layouts[li].chunkArgsPso.Reset();
            // 보류 meshlet 목록 (실패하면 meshlet 단위 1차 판정만 꺼진다 — HMS_SupportsHiZMeshlets)
            cs.CS = {g_CSHiZListArgs, sizeof(g_CSHiZListArgs)};
            if (FAILED(g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&g.layouts[li].hizListArgsPso))))
                g.layouts[li].hizListArgsPso.Reset();
        }
        D3D12_INDIRECT_ARGUMENT_DESC arg{};
        arg.Type = D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH_MESH;
        // 인자가 루트 파라미터를 바꾸지 않으므로 루트 시그니처는 null
        const D3D12_COMMAND_SIGNATURE_DESC sigDesc{UINT(sizeof(D3D12_DISPATCH_MESH_ARGUMENTS)), 1, &arg, 0};
        if (SUCCEEDED(chr))
            chr = g.device->CreateCommandSignature(&sigDesc, nullptr, IID_PPV_ARGS(&g.dispatchMeshSig));
        D3D12_RESOURCE_DESC argsDesc = bufferDesc;
        argsDesc.Width = UINT64(kRingSlots) * kArgsSlotSize;
        if (SUCCEEDED(chr))
            chr = g.device->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_NONE, &argsDesc,
                D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&g.argsBuffer));
        if (FAILED(chr))
        {
            for (auto& L : g.layouts)
            {
                L.cullPso.Reset();
                L.chunkPso.Reset();
                L.chunkArgsPso.Reset();
                L.hizListArgsPso.Reset();
            }
            g.dispatchMeshSig.Reset();
            g.argsBuffer.Reset();
            SetError("Indirect instancing setup failed hr=0x%08X (Off/Direct still work)", unsigned(chr));
        }
        else
        {
            for (auto& L : g.layouts)
            {
                L.cullPso->SetName(L"UnityMeshShader CullInstances PSO");
                if (L.chunkPso)
                    L.chunkPso->SetName(L"UnityMeshShader CullLodChunks PSO");
                if (L.chunkArgsPso)
                    L.chunkArgsPso->SetName(L"UnityMeshShader LodChunkArgs PSO");
                if (L.hizListArgsPso)
                    L.hizListArgsPso->SetName(L"UnityMeshShader HiZListArgs PSO");
            }
            g.argsBuffer->SetName(L"UnityMeshShader Indirect Args Ring");
        }
    }

    // 모아서 준비 (2026-12-25). 실패하면 드로우마다 컬링한다 (HMS_SupportsPrepare = 0)
    if (g.dispatchMeshSig)
    {
        D3D12_DESCRIPTOR_RANGE hizRange{D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 1, kTableHiZ, 0, 0};
        D3D12_ROOT_PARAMETER pp[kPrepareRootCount]{};
        pp[kPrepareRootConstants].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        pp[kPrepareRootConstants].Constants = {0, 0, kMeshletConstantCount};
        auto descriptor = [&](UINT i, D3D12_ROOT_PARAMETER_TYPE type, UINT reg) {
            pp[i].ParameterType = type;
            pp[i].Descriptor = {reg, 0};
        };
        descriptor(kPrepareRootDrawData, D3D12_ROOT_PARAMETER_TYPE_CBV, 1);
        descriptor(kPrepareRootInstances, D3D12_ROOT_PARAMETER_TYPE_SRV, kTableInstances);
        descriptor(kPrepareRootInput, D3D12_ROOT_PARAMETER_TYPE_SRV, kTableCullIn);
        descriptor(kPrepareRootLods, D3D12_ROOT_PARAMETER_TYPE_SRV, kTableLod);
        descriptor(kPrepareRootStats, D3D12_ROOT_PARAMETER_TYPE_UAV, 0);
        descriptor(kPrepareRootOut, D3D12_ROOT_PARAMETER_TYPE_UAV, 1);
        pp[kPrepareRootHiZ].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        pp[kPrepareRootHiZ].DescriptorTable = {1, &hizRange};
        for (auto& prm : pp)
            prm.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        bool ok = CreateRootSignature(pp, kPrepareRootCount, g.prepareRootSignature, "prepare");
        D3D12_COMPUTE_PIPELINE_STATE_DESC cs{};
        cs.pRootSignature = g.prepareRootSignature.Get();
        auto make = [&](const void* code, size_t size, ComPtr<ID3D12PipelineState>& out, const wchar_t* name) {
            cs.CS = {code, size};
            ok = ok && SUCCEEDED(g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&out)));
            if (ok)
                out->SetName(name);
        };
        make(g_CSPrepareClear, sizeof(g_CSPrepareClear), g.prepareClearPso, L"UnityMeshShader Prepare Clear PSO");
        make(g_CSCullInstances, sizeof(g_CSCullInstances), g.prepareCullPso, L"UnityMeshShader Prepare Cull PSO");
        make(g_CSCullInstancesSource, sizeof(g_CSCullInstancesSource), g.prepareCullSourcePso, L"UnityMeshShader Prepare Cull Deferred PSO");
        make(g_CSCullLodChunks, sizeof(g_CSCullLodChunks), g.prepareChunkPso, L"UnityMeshShader Prepare LodChunks PSO");
        make(g_CSPrepareArgs, sizeof(g_CSPrepareArgs), g.prepareArgsPso, L"UnityMeshShader Prepare Args PSO"); // 마지막: 이것이 있으면 모두 있다
        if (!ok)
            g.prepareArgsPso.Reset();
    }

    // HiZ 빌드 (2026-11-27): 자체 컴퓨트 루트 시그니처 [0] b0 상수 8 DW [1] 테이블 t0 (깊이) [2] 테이블 u0..u1 (이전 mip, 이번 mip).
    // 실패해도 나머지는 동작한다 (HMS_SupportsHiZ = 0 → C# 이 HiZ 를 쓰지 않음).
    {
        D3D12_DESCRIPTOR_RANGE srvRange{D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 1, 0, 0, 0};
        D3D12_DESCRIPTOR_RANGE uavRange{D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 2, 0, 0, 0};
        D3D12_ROOT_PARAMETER hp[3]{};
        hp[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
        hp[0].Constants = {0, 0, kHiZConstantCount};
        hp[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        hp[1].DescriptorTable = {1, &srvRange};
        hp[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
        hp[2].DescriptorTable = {1, &uavRange};
        for (auto& prm : hp)
            prm.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
        bool ok = CreateRootSignature(hp, 3, g.hizRootSignature, "hiz");
        D3D12_COMPUTE_PIPELINE_STATE_DESC cs{};
        cs.pRootSignature = g.hizRootSignature.Get();
        auto make = [&](const void* code, size_t size, ComPtr<ID3D12PipelineState>& out, const wchar_t* name) {
            cs.CS = {code, size};
            if (ok && FAILED(g.device->CreateComputePipelineState(&cs, IID_PPV_ARGS(&out))))
                out.Reset();
            if (out)
                out->SetName(name);
        };
        make(g_CSHiZDepth, sizeof(g_CSHiZDepth), g.hizDepthPso, L"UnityMeshShader HiZ Depth PSO");
        make(g_CSHiZDepthMS, sizeof(g_CSHiZDepthMS), g.hizDepthMsPso, L"UnityMeshShader HiZ Depth MSAA PSO");
        make(g_CSHiZReduce, sizeof(g_CSHiZReduce), g.hizReducePso, L"UnityMeshShader HiZ Reduce PSO");
        if (!g.hizDepthPso || !g.hizReducePso)
            SetError("HiZ pipeline creation failed (occlusion culling off)");
    }

    g.ready = true;
    Log(kUnityLogTypeLog, "[UnityMeshShader] Ready on Unity D3D12 device (%s, indirect instancing %s).", info,
        g.dispatchMeshSig ? "on" : "off");
}

void ShutdownDevice()
{
    g.ready = false;
    {
        std::lock_guard<std::mutex> lock(g.psoMutex);
        g.psoCache.clear();
    }
    g.rtvHeap.Reset();
    g.dsvHeap.Reset();
    if (g.drawDataRing && g.drawDataMapped)
        g.drawDataRing->Unmap(0, nullptr);
    g.drawDataMapped = nullptr;
    g.drawDataRing.Reset();
    g.srvHeap.Reset();
    g.slotFence.clear();
    if (g.slotEvent)
        CloseHandle(g.slotEvent);
    g.slotEvent = nullptr;
    g.slotWaitFailed = false;
    g.templateHeap.Reset();
    g.tablesFence = 0; // 다음 이벤트가 디스크립터 묶음을 처음부터 다시 만든다
    if (g.statsReadback && g.statsReadbackMapped)
        g.statsReadback->Unmap(0, nullptr);
    g.statsReadbackMapped = nullptr;
    g.statsReadback.Reset();
    g.statsZero.Reset();
    g.statsBuffer.Reset();
    g.statsDummy.Reset();
    g.dispatchMeshSig.Reset();
    g.argsBuffer.Reset();
    {
        std::lock_guard<std::mutex> lock(g.cullMutex);
        g.cullBuffers.clear();
        g.cullReleases.clear();
        g.preparedDraws.clear();
        g.prepareArenas.clear();
    }
    {
        // HiZ 는 핸들을 남긴다 (C# 이 들고 있음) — 텍스처만 버리고 다음 빌드에서 새로 만든다
        std::lock_guard<std::mutex> lock(g.hizMutex);
        for (auto& kv : g.hizs)
            kv.second = State::HiZ{};
        g.hizReleases.clear();
    }
    g.prepareClearPso.Reset();
    g.prepareCullPso.Reset();
    g.prepareCullSourcePso.Reset();
    g.prepareChunkPso.Reset();
    g.prepareArgsPso.Reset();
    g.prepareRootSignature.Reset();
    g.hizDepthPso.Reset();
    g.hizDepthMsPso.Reset();
    g.hizReducePso.Reset();
    g.hizRootSignature.Reset();
    {
        // 미러도 지운다 → C# 의 Flush 가 -1 (없는 핸들) 을 받고 버퍼를 새로 만든다
        std::lock_guard<std::mutex> mlock(g.instanceMirrorMutex);
        std::lock_guard<std::mutex> glock(g.instanceGpuMutex);
        g.instanceMirrors.clear();
        g.instanceGpu.clear();
        g.instanceReleases.clear();
        if (g.uploadRing && g.uploadMapped)
            g.uploadRing->Unmap(0, nullptr);
        g.uploadMapped = nullptr;
        g.uploadRing.Reset();
        g.uploadLive.clear();
        g.uploadHead = 0;
    }
    g.cubeRootSignature.Reset();
    for (auto& L : g.layouts)
    {
        L.cullPso.Reset();
        L.chunkPso.Reset();
        L.chunkArgsPso.Reset();
        L.hizListArgsPso.Reset();
        L.rootSignature.Reset();
        L.computeRootSignature.Reset();
    }
    g.device.Reset();
    g.d3d12 = nullptr;
}

void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType type)
{
    if (type == kUnityGfxDeviceEventInitialize)
        InitializeDevice();
    else if (type == kUnityGfxDeviceEventShutdown)
        ShutdownDevice();
}

// ---------------------------------------------------------------------------
// 공통: Unity 커맨드 리스트 / 렌더 타깃
// ---------------------------------------------------------------------------
struct Targets
{
    ID3D12Resource* color = nullptr;
    ID3D12Resource* depth = nullptr;
    ID3D12Resource* color1 = nullptr;      // 두 번째 색 타깃 (SSAO / 데칼 프리패스의 렌더링 레이어, 2026-12-02). 없으면 null
    DXGI_FORMAT     rtvFormat = DXGI_FORMAT_UNKNOWN;
    DXGI_FORMAT     rtv1Format = DXGI_FORMAT_UNKNOWN;
    DXGI_FORMAT     dsvFormat = DXGI_FORMAT_UNKNOWN;
    UINT            samples = 1;
    UINT64          width = 0;
    UINT            height = 0;
    // G 버퍼 패스 (2026-12-23): color / color1 대신 이 타깃들을 묶는다 (gbufferState.count > 0)
    ID3D12Resource* gbuffer[kGBufferTargetCount]{};
    GBufferState    gbufferState;
};

ID3D12GraphicsCommandList6* AcquireCommandList(ComPtr<ID3D12GraphicsCommandList6>& holder)
{
    UnityGraphicsD3D12RecordingState recording{};
    if (!g.d3d12->CommandRecordingState(&recording) || !recording.commandList)
    {
        SetError("CommandRecordingState unavailable");
        return nullptr;
    }
    if (FAILED(recording.commandList->QueryInterface(IID_PPV_ARGS(&holder))))
    {
        SetError("ID3D12GraphicsCommandList6 unavailable on Unity's command list");
        return nullptr;
    }
    return holder.Get();
}

bool ResolveTargets(void* colorBuffer, void* depthBuffer, bool srgb, Targets& t, bool snorm = false)
{
    t.color = colorBuffer ? g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(colorBuffer)) : nullptr;
    t.depth = depthBuffer ? g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(depthBuffer)) : nullptr;
    if (!colorBuffer)
    {
        // 깊이 전용 (그림자 패스): 크기/샘플 수는 깊이 버퍼에서
        if (!t.depth)
        {
            SetError("TextureFromRenderBuffer(depth) returned null (depth-only target)");
            return false;
        }
        const D3D12_RESOURCE_DESC dd = t.depth->GetDesc();
        t.dsvFormat = ToDsvFormat(dd.Format);
        if (dd.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || dd.DepthOrArraySize != 1 || t.dsvFormat == DXGI_FORMAT_UNKNOWN)
        {
            SetError("Unsupported depth-only target (dimension %d, array %u, format %d)", int(dd.Dimension), unsigned(dd.DepthOrArraySize), int(dd.Format));
            return false;
        }
        t.rtvFormat = DXGI_FORMAT_UNKNOWN;
        t.samples = dd.SampleDesc.Count;
        t.width = dd.Width;
        t.height = dd.Height;
        return true;
    }
    if (!t.color)
    {
        SetError("TextureFromRenderBuffer(color) returned null");
        return false;
    }
    const D3D12_RESOURCE_DESC cd = t.color->GetDesc();
    if (cd.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || cd.DepthOrArraySize != 1)
    {
        SetError("Unsupported color target (dimension %d, array %u)", int(cd.Dimension), unsigned(cd.DepthOrArraySize));
        return false;
    }
    t.rtvFormat = ToRtvFormat(cd.Format, srgb, snorm);
    t.samples = cd.SampleDesc.Count;
    t.width = cd.Width;
    t.height = cd.Height;
    if (t.depth)
    {
        const D3D12_RESOURCE_DESC dd = t.depth->GetDesc();
        t.dsvFormat = ToDsvFormat(dd.Format);
        if (t.dsvFormat == DXGI_FORMAT_UNKNOWN || dd.Width != cd.Width || dd.Height != cd.Height || dd.SampleDesc.Count != cd.SampleDesc.Count)
        {
            t.depth = nullptr;
            t.dsvFormat = DXGI_FORMAT_UNKNOWN;
        }
    }
    return true;
}

// URP 렌더링 레이어 텍스처 (RenderingLayerUtils.GetFormat: R8 / R16 / R32 UInt) 의 RTV 포맷. typeless 면 UINT 로
DXGI_FORMAT ToUintRtvFormat(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R8_TYPELESS:
    case DXGI_FORMAT_R8_UINT:  return DXGI_FORMAT_R8_UINT;
    case DXGI_FORMAT_R16_TYPELESS:
    case DXGI_FORMAT_R16_UINT: return DXGI_FORMAT_R16_UINT;
    case DXGI_FORMAT_R32_TYPELESS:
    case DXGI_FORMAT_R32_UINT: return DXGI_FORMAT_R32_UINT;
    default:                   return DXGI_FORMAT_UNKNOWN;
    }
}

// 두 번째 색 타깃 (2026-12-02, 프리패스 렌더링 레이어): 첫 색 타깃과 크기 / 샘플 수가 같은 UInt 텍스처만. 아니면 쓰지 않는다 (false = 오류 기록)
bool ResolveSecondTarget(void* colorBuffer1, Targets& t)
{
    t.color1 = nullptr;
    t.rtv1Format = DXGI_FORMAT_UNKNOWN;
    if (!colorBuffer1 || !t.color)
        return true;
    ID3D12Resource* res = g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(colorBuffer1));
    if (!res)
    {
        SetError("TextureFromRenderBuffer(second color target) returned null - rendering layers not written");
        return false;
    }
    const D3D12_RESOURCE_DESC d = res->GetDesc();
    const DXGI_FORMAT f = ToUintRtvFormat(d.Format);
    if (f == DXGI_FORMAT_UNKNOWN || d.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || d.DepthOrArraySize != 1 ||
        d.Width != t.width || d.Height != t.height || d.SampleDesc.Count != t.samples)
    {
        SetError("Unsupported rendering layers target (format %d, %llux%u, %u samples; normals %llux%u, %u samples) - not written",
            int(d.Format), (unsigned long long)d.Width, d.Height, d.SampleDesc.Count, (unsigned long long)t.width, t.height, t.samples);
        return false;
    }
    t.color1 = res;
    t.rtv1Format = f;
    return true;
}

// G 버퍼 타깃 하나의 RTV 포맷 (GBufferParams.viewKinds). UNKNOWN = 색 타깃으로 쓸 수 없는 조합
DXGI_FORMAT ToGBufferRtvFormat(DXGI_FORMAT f, uint32_t viewKind)
{
    if (viewKind == kTargetViewUint)
        return ToUintRtvFormat(f);
    if (viewKind > kTargetViewUint)
        return DXGI_FORMAT_UNKNOWN;
    if (f == DXGI_FORMAT_R32_TYPELESS)
        return DXGI_FORMAT_R32_FLOAT; // URP _GBuffer4 (깊이, R32_SFloat)
    return ToRtvFormat(f, viewKind == kTargetViewSrgb, viewKind == kTargetViewSnorm);
}

// G 버퍼 패스의 타깃 (2026-12-23). 하나라도 맞지 않으면 false = 그리지 않는다: 일부 타깃만 쓴 G 버퍼는 디퍼드 조명이 이전 값과 섞어 읽는다
bool ResolveGBufferTargets(const GBufferParams& params, void* depthBuffer, Targets& t)
{
    if (!ResolveTargets(nullptr, depthBuffer, false, t)) // 크기 / 샘플 수 / DSV 포맷은 깊이 버퍼에서
        return false;
    GBufferState& state = t.gbufferState;
    for (UINT i = 0; i < kGBufferTargetCount; ++i)
    {
        if (!params.targets[i])
            continue;
        ID3D12Resource* res = g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(params.targets[i]));
        if (!res)
        {
            SetError("TextureFromRenderBuffer(G-buffer target %u) returned null - skipped", i);
            return false;
        }
        const D3D12_RESOURCE_DESC d = res->GetDesc();
        const uint32_t viewKind = (params.viewKinds >> (4 * i)) & 0xFu;
        const DXGI_FORMAT f = ToGBufferRtvFormat(d.Format, viewKind);
        if (f == DXGI_FORMAT_UNKNOWN || d.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || d.DepthOrArraySize != 1 ||
            d.Width != t.width || d.Height != t.height || d.SampleDesc.Count != t.samples)
        {
            SetError("Unsupported G-buffer target %u (format %d, view %u, %llux%u, array %u, %u samples; depth %llux%u, %u samples) - skipped", i,
                int(d.Format), viewKind, (unsigned long long)d.Width, d.Height, unsigned(d.DepthOrArraySize), d.SampleDesc.Count,
                (unsigned long long)t.width, t.height, t.samples);
            return false;
        }
        t.gbuffer[i] = res;
        state.formats[i] = f;
        state.count = i + 1;
    }
    if (state.count == 0)
    {
        SetError("G-buffer pass without color targets - skipped");
        return false;
    }
    if (params.stencilWriteMask != 0 && t.dsvFormat != DXGI_FORMAT_D32_FLOAT_S8X24_UINT && t.dsvFormat != DXGI_FORMAT_D24_UNORM_S8_UINT)
    {
        SetError("G-buffer pass writes stencil but the depth buffer has none (DSV format %d) - skipped", int(t.dsvFormat));
        return false;
    }
    state.stencilWriteMask = params.stencilWriteMask;
    return true;
}

// viewport: {x, y, width, height} 픽셀 (D3D 좌상단 원점). null 이거나 width == 0 이면 타깃 전체.
void SetViewport(ID3D12GraphicsCommandList6* cl, const Targets& t, const uint32_t* viewport)
{
    D3D12_VIEWPORT vp{0.0f, 0.0f, float(t.width), float(t.height), 0.0f, 1.0f};
    D3D12_RECT scissor{0, 0, LONG(t.width), LONG(t.height)};
    if (viewport && viewport[2] > 0 && viewport[3] > 0)
    {
        // 타깃 안으로 자른다 (잘못된 사각형이 다른 타일/영역을 덮지 않게)
        const LONG x0 = LONG(std::min<UINT64>(viewport[0], t.width)), y0 = LONG(std::min<UINT64>(viewport[1], t.height));
        const LONG x1 = LONG(std::min<UINT64>(UINT64(viewport[0]) + viewport[2], t.width));
        const LONG y1 = LONG(std::min<UINT64>(UINT64(viewport[1]) + viewport[3], t.height));
        vp = {float(viewport[0]), float(viewport[1]), float(viewport[2]), float(viewport[3]), 0.0f, 1.0f};
        scissor = {x0, y0, x1, y1};
    }
    cl->RSSetViewports(1, &vp);
    cl->RSSetScissorRects(1, &scissor);
}

// 타깃의 상태를 요청하고 묶는다 (뷰포트는 SetViewport)
void BindTargets(ID3D12GraphicsCommandList6* cl, const Targets& t)
{
    // 색 타깃: G 버퍼 패스는 GBufferParams 의 타깃들 (중간이 빌 수 있음), 나머지 패스는 color (+ color1 = 프리패스 렌더링 레이어, 2026-12-02)
    ID3D12Resource* colors[kGBufferTargetCount]{};
    DXGI_FORMAT formats[kGBufferTargetCount]{};
    UINT colorCount = 0;
    if (t.gbufferState.count > 0)
    {
        colorCount = t.gbufferState.count;
        std::copy(std::begin(t.gbuffer), std::end(t.gbuffer), colors);
        std::copy(std::begin(t.gbufferState.formats), std::end(t.gbufferState.formats), formats);
    }
    else if (t.color)
    {
        colors[0] = t.color;
        formats[0] = t.rtvFormat;
        colors[1] = t.color1;
        formats[1] = t.rtv1Format;
        colorCount = t.color1 ? 2 : 1;
    }
    for (UINT i = 0; i < colorCount; ++i)
        if (colors[i])
            g.d3d12->RequestResourceState(colors[i], D3D12_RESOURCE_STATE_RENDER_TARGET);
    if (t.depth)
        g.d3d12->RequestResourceState(t.depth, D3D12_RESOURCE_STATE_DEPTH_WRITE);

    // RTV/DSV 디스크립터는 OMSetRenderTargets 시점에 복사되지만, 이벤트가 여러 워커 스레드에서 동시에 실행될 수
    // 있으므로 이벤트마다 링에서 다른 디스크립터를 쓴다 (공유 1개 → 동시 덮어쓰기로 깨진 디스크립터).
    // RTV 힙은 이벤트마다 kGBufferTargetCount 칸, DSV 힙은 1 칸.
    const UINT index = g.targetCursor.fetch_add(1, std::memory_order_relaxed) % kTargetDescriptors;
    const bool msaa = t.samples > 1;
    D3D12_CPU_DESCRIPTOR_HANDLE rtvs[kGBufferTargetCount]{};
    for (UINT i = 0; i < colorCount; ++i)
    {
        rtvs[i] = g.rtvHeap->GetCPUDescriptorHandleForHeapStart();
        rtvs[i].ptr += (SIZE_T(index) * kGBufferTargetCount + i) * g.rtvIncrement;
        D3D12_RENDER_TARGET_VIEW_DESC rtvDesc{};
        rtvDesc.Format = colors[i] ? formats[i] : DXGI_FORMAT_R8G8B8A8_UNORM; // 비어 있는 번호 = null RTV (포맷은 의미 없지만 있어야 한다)
        rtvDesc.ViewDimension = msaa ? D3D12_RTV_DIMENSION_TEXTURE2DMS : D3D12_RTV_DIMENSION_TEXTURE2D;
        g.device->CreateRenderTargetView(colors[i], &rtvDesc, rtvs[i]);
    }

    D3D12_CPU_DESCRIPTOR_HANDLE dsv{};
    if (t.depth)
    {
        D3D12_DEPTH_STENCIL_VIEW_DESC dsvDesc{};
        dsvDesc.Format = t.dsvFormat;
        dsvDesc.ViewDimension = msaa ? D3D12_DSV_DIMENSION_TEXTURE2DMS : D3D12_DSV_DIMENSION_TEXTURE2D;
        dsv = g.dsvHeap->GetCPUDescriptorHandleForHeapStart();
        dsv.ptr += SIZE_T(index) * g.dsvIncrement;
        g.device->CreateDepthStencilView(t.depth, &dsvDesc, dsv);
    }

    cl->OMSetRenderTargets(colorCount, colorCount > 0 ? rtvs : nullptr, FALSE, t.depth ? &dsv : nullptr);
}

void NotifyTargets(const Targets& t)
{
    if (t.color)
        g.d3d12->NotifyResourceState(t.color, D3D12_RESOURCE_STATE_RENDER_TARGET, false);
    for (ID3D12Resource* r : t.gbuffer)
        if (r)
            g.d3d12->NotifyResourceState(r, D3D12_RESOURCE_STATE_RENDER_TARGET, false);
    if (t.depth)
        g.d3d12->NotifyResourceState(t.depth, D3D12_RESOURCE_STATE_DEPTH_WRITE, false);
}

void DrawCubes(const DrawParams* p)
{
    if (p->cubeCount == 0 || !p->colorBuffer)
        return;
    ComPtr<ID3D12GraphicsCommandList6> holder;
    ID3D12GraphicsCommandList6* cl = AcquireCommandList(holder);
    Targets t;
    if (!cl || !ResolveTargets(p->colorBuffer, p->depthBuffer, p->colorSRGB != 0, t))
        return;
    ID3D12PipelineState* pso = GetPipeline(PipelineKind::Cubes, t.rtvFormat, t.dsvFormat, t.samples, p->reversedZ);
    if (!pso)
        return;

    BindTargets(cl, t);
    SetViewport(cl, t, nullptr);
    cl->SetGraphicsRootSignature(g.cubeRootSignature.Get());
    cl->SetPipelineState(pso);
    cl->SetGraphicsRoot32BitConstants(0, kCubeConstantCount, p->viewProj, 0);
    cl->DispatchMesh((p->cubeCount + 31) / 32, 1, 1);
    NotifyTargets(t);
    g.drawCount.fetch_add(1, std::memory_order_relaxed);
}

// Unity 텍스처 리소스는 sRGB/선형 뷰를 모두 만들 수 있도록 typeless 로 생성되기도 한다 → 뷰 포맷으로 변환
DXGI_FORMAT ToSrvFormat(DXGI_FORMAT f, bool srgb)
{
    switch (f)
    {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS:     return srgb ? DXGI_FORMAT_R8G8B8A8_UNORM_SRGB : DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS:     return srgb ? DXGI_FORMAT_B8G8R8A8_UNORM_SRGB : DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_B8G8R8X8_TYPELESS:     return srgb ? DXGI_FORMAT_B8G8R8X8_UNORM_SRGB : DXGI_FORMAT_B8G8R8X8_UNORM;
    case DXGI_FORMAT_BC1_TYPELESS:          return srgb ? DXGI_FORMAT_BC1_UNORM_SRGB : DXGI_FORMAT_BC1_UNORM;
    case DXGI_FORMAT_BC2_TYPELESS:          return srgb ? DXGI_FORMAT_BC2_UNORM_SRGB : DXGI_FORMAT_BC2_UNORM;
    case DXGI_FORMAT_BC3_TYPELESS:          return srgb ? DXGI_FORMAT_BC3_UNORM_SRGB : DXGI_FORMAT_BC3_UNORM;
    case DXGI_FORMAT_BC7_TYPELESS:          return srgb ? DXGI_FORMAT_BC7_UNORM_SRGB : DXGI_FORMAT_BC7_UNORM;
    case DXGI_FORMAT_BC4_TYPELESS:          return DXGI_FORMAT_BC4_UNORM;
    case DXGI_FORMAT_BC5_TYPELESS:          return DXGI_FORMAT_BC5_UNORM;
    case DXGI_FORMAT_BC6H_TYPELESS:         return DXGI_FORMAT_BC6H_UF16;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS:  return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R8G8_TYPELESS:         return DXGI_FORMAT_R8G8_UNORM;
    case DXGI_FORMAT_R8_TYPELESS:           return DXGI_FORMAT_R8_UNORM;
    case DXGI_FORMAT_R16G16_TYPELESS:       return DXGI_FORMAT_R16G16_FLOAT;
    case DXGI_FORMAT_R16_TYPELESS:          return DXGI_FORMAT_R16_UNORM;
    case DXGI_FORMAT_R32_TYPELESS:          return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R32G32_TYPELESS:       return DXGI_FORMAT_R32G32_FLOAT; // URP _ExposureMultiplierTexture
    default:                                return f;
    }
}

// 이 프레임보다 앞 프레임이 GPU 에서 끝나기를 기다린다. false = 기다릴 수 없거나 시간이 지났다
bool WaitForFrame(ID3D12Fence* fence, UINT64 value)
{
    if (g.slotWaitFailed)
        return false;
    LARGE_INTEGER start, end;
    QueryPerformanceCounter(&start);
    if (!g.slotEvent)
        g.slotEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!g.slotEvent || FAILED(fence->SetEventOnCompletion(value, g.slotEvent)))
        return false;
    WaitForSingleObject(g.slotEvent, kSlotWaitTimeoutMs);
    QueryPerformanceCounter(&end);
    if ((g.debugFlags.load(std::memory_order_relaxed) & kDbgCpuTiming) != 0)
    {
        g.cpuTicks[kCpuWait].fetch_add(uint64_t(end.QuadPart - start.QuadPart), std::memory_order_relaxed);
        g.cpuCalls[kCpuWait].fetch_add(1, std::memory_order_relaxed);
    }
    g.slotWaitFailed = fence->GetCompletedValue() < value;
    return !g.slotWaitFailed;
}

// 링에서 드로우 슬롯 하나를 잡는다. 슬롯을 마지막으로 쓴 앞 프레임이 GPU 에서 끝나지 않았으면 그 프레임을 기다린다 (2026-12-25: CPU 가 빨라지면
// GPU 보다 여러 프레임 앞서가서 슬롯이 모자랄 수 있다. 예전에는 드로우를 건너뛰었다). 이번 프레임이 슬롯을 다 썼으면 실패.
// nextFence / completed = 이번 프레임의 펜스 값과 끝난 값 (이벤트마다 한 번만 읽고, 모자랄 때만 다시 읽는다)
bool AllocateSlot(UINT& slot, UINT64 nextFence, UINT64& completed)
{
    std::lock_guard<std::mutex> lock(g.ringMutex);
    slot = g.ringCursor;
    const UINT64 used = g.slotFence[slot];
    if (used > completed)
    {
        ID3D12Fence* fence = g.d3d12->GetFrameFence();
        completed = fence ? fence->GetCompletedValue() : used;
        if (used > completed && used < nextFence && WaitForFrame(fence, used))
            completed = fence->GetCompletedValue();
        if (used > completed)
        {
            SetError("Material ring exhausted (%u draws in flight) - skipping draw", kRingSlots);
            return false;
        }
    }
    g.slotFence[slot] = nextFence;
    g.ringCursor = (slot + 1) % kRingSlots;
    return true;
}

bool AllocateSlot(UINT& slot)
{
    UINT64 completed = 0;
    return AllocateSlot(slot, g.d3d12->GetNextFrameFenceValue(), completed);
}

// 텍스처 SRV 를 쓴다. 지원하지 않는 리소스(2D 단일 슬라이스가 아님)나 null 은 null SRV (샘플 시 0).
// 반환: 실제 텍스처를 바인딩했으면 true (리소스 상태 요청 대상)
bool WriteTextureSrv(ID3D12Resource* tex, bool srgb, D3D12_CPU_DESCRIPTOR_HANDLE dst)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC desc{};
    desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.Texture2D.MipLevels = 1;
    if (tex)
    {
        const D3D12_RESOURCE_DESC rd = tex->GetDesc();
        if (rd.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D && rd.DepthOrArraySize == 1 && rd.SampleDesc.Count == 1)
        {
            desc.Format = ToSrvFormat(rd.Format, srgb);
            desc.Texture2D.MipLevels = rd.MipLevels;
            g.device->CreateShaderResourceView(tex, &desc, dst);
            return true;
        }
        SetError("Unsupported material texture (dimension %d, array %u, samples %u) - bound as null",
            int(rd.Dimension), unsigned(rd.DepthOrArraySize), unsigned(rd.SampleDesc.Count));
    }
    g.device->CreateShaderResourceView(nullptr, &desc, dst);
    return false;
}

// 섀도맵 SRV (Texture2D<float>, 깊이 채널만). URP 섀도맵 = RenderTextureFormat.Shadowmap 16비트.
// 2026-11-26 측정: 이 에디터(UnityRHI Agility SDK, enhanced barriers)에서 Unity 는 섀도맵을 typeless 가 아닌 D16_UNORM(55)으로 만든다.
// Unity 자신도 그 리소스를 R16_UNORM SRV 로 샘플링하므로 relaxed format casting (OPTIONS12) 으로 캐스팅 가능한 형식 목록과 함께
// 만든 것 → 장치가 relaxed casting 을 지원할 때만 같은 캐스팅(D16 → R16_UNORM 등)을 쓴다. typeless 리소스는 언제나 가능.
// 깊이 리소스 형식 → 깊이 채널 SRV 형식 (UNKNOWN = 읽을 수 없음). D 형식은 relaxed format casting 이 있을 때만 (섀도맵 / HiZ 빌드 공용)
DXGI_FORMAT DepthSrvFormat(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R16_TYPELESS:      return DXGI_FORMAT_R16_UNORM;
    case DXGI_FORMAT_R32_TYPELESS:      return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R24G8_TYPELESS:    return DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
    case DXGI_FORMAT_R32G8X24_TYPELESS: return DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;
    case DXGI_FORMAT_D16_UNORM:            return g.relaxedFormatCasting ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_UNKNOWN;
    case DXGI_FORMAT_D32_FLOAT:            return g.relaxedFormatCasting ? DXGI_FORMAT_R32_FLOAT : DXGI_FORMAT_UNKNOWN;
    case DXGI_FORMAT_D24_UNORM_S8_UINT:    return g.relaxedFormatCasting ? DXGI_FORMAT_R24_UNORM_X8_TYPELESS : DXGI_FORMAT_UNKNOWN;
    case DXGI_FORMAT_D32_FLOAT_S8X24_UINT: return g.relaxedFormatCasting ? DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS : DXGI_FORMAT_UNKNOWN;
    default:                               return DXGI_FORMAT_UNKNOWN;
    }
}

bool WriteShadowMapSrv(ID3D12Resource* tex, D3D12_CPU_DESCRIPTOR_HANDLE dst)
{
    const D3D12_RESOURCE_DESC rd = tex->GetDesc();
    const DXGI_FORMAT format = DepthSrvFormat(rd.Format);
    if (format == DXGI_FORMAT_UNKNOWN || rd.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || rd.DepthOrArraySize != 1 || rd.SampleDesc.Count != 1)
    {
        SetError("Unsupported shadow map (format %d, dimension %d, array %u, samples %u, relaxed casting %d) - drawing without received shadows",
            int(rd.Format), int(rd.Dimension), unsigned(rd.DepthOrArraySize), unsigned(rd.SampleDesc.Count), int(g.relaxedFormatCasting));
        return false;
    }
    D3D12_SHADER_RESOURCE_VIEW_DESC desc{};
    desc.Format = format;
    desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    desc.Texture2D.MipLevels = 1;
    g.device->CreateShaderResourceView(tex, &desc, dst);
    return true;
}

// URP Lit PS 의 URP 텍스처 SRV (space1). dim 3 = TextureCube (6 슬라이스), 그 외 2D. 깊이 형식(섀도맵)은 WriteShadowMapSrv 와 같은 캐스팅.
// 없거나 지원하지 않는 리소스는 같은 차원의 null SRV (샘플 = 0). 반환: 실제 리소스를 바인딩했으면 true
// srgb: 2D 색 텍스처가 typeless 면 sRGB 뷰로 (C# srvKind 의 kUrpSrvSrgb — URP _DBufferTexture0 처럼 sRGB 렌더 텍스처)
bool WriteUrpSrv(ID3D12Resource* tex, UINT dim, D3D12_CPU_DESCRIPTOR_HANDLE dst, bool srgb = false)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC desc{};
    desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    if (dim == 3)
    {
        desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURECUBE;
        desc.TextureCube.MipLevels = 1;
        if (tex)
        {
            const D3D12_RESOURCE_DESC rd = tex->GetDesc();
            if (rd.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE2D && rd.DepthOrArraySize == 6 && rd.SampleDesc.Count == 1)
            {
                desc.Format = ToSrvFormat(rd.Format, false);
                desc.TextureCube.MipLevels = rd.MipLevels;
                g.device->CreateShaderResourceView(tex, &desc, dst);
                return true;
            }
            SetError("Unsupported URP cube texture (dimension %d, array %u) - bound as null", int(rd.Dimension), unsigned(rd.DepthOrArraySize));
        }
        g.device->CreateShaderResourceView(nullptr, &desc, dst);
        return false;
    }
    if (tex)
    {
        const DXGI_FORMAT f = tex->GetDesc().Format;
        const bool depth = f == DXGI_FORMAT_D16_UNORM || f == DXGI_FORMAT_D32_FLOAT || f == DXGI_FORMAT_D24_UNORM_S8_UINT ||
                           f == DXGI_FORMAT_D32_FLOAT_S8X24_UINT || f == DXGI_FORMAT_R16_TYPELESS || f == DXGI_FORMAT_R32_TYPELESS ||
                           f == DXGI_FORMAT_R24G8_TYPELESS || f == DXGI_FORMAT_R32G8X24_TYPELESS;
        if (depth)
        {
            if (WriteShadowMapSrv(tex, dst))
                return true;
            tex = nullptr;
        }
    }
    return WriteTextureSrv(tex, srgb, dst);
}

// 구조화 버퍼 SRV (StructuredBuffer<T>, stride = 셰이더 구조체 크기). 요소 수 = 리소스 전체 / stride.
// null 이면 null SRV (읽으면 0 — 셰이더는 플래그가 꺼진 버퍼에 접근하지 않는다).
void WriteBufferSrv(ID3D12Resource* buffer, UINT stride, D3D12_CPU_DESCRIPTOR_HANDLE dst)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC desc{};
    desc.Format = DXGI_FORMAT_UNKNOWN;
    desc.ViewDimension = D3D12_SRV_DIMENSION_BUFFER;
    desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    desc.Buffer.StructureByteStride = stride;
    desc.Buffer.NumElements = 1;
    if (buffer)
    {
        const UINT64 elements = buffer->GetDesc().Width / stride;
        if (elements == 0)
            buffer = nullptr; // stride 보다 작은 버퍼 — 잘못된 입력, null 로 바인딩
        else
            desc.Buffer.NumElements = UINT(std::min<UINT64>(elements, UINT_MAX));
    }
    g.device->CreateShaderResourceView(buffer, &desc, dst);
}

// 플러그인만 쓰는 DEFAULT UAV 버퍼 (uint size 개, COMMON). 실패하면 null
ComPtr<ID3D12Resource> CreateUavBuffer(UINT64 size, const wchar_t* name)
{
    D3D12_HEAP_PROPERTIES heap{D3D12_HEAP_TYPE_DEFAULT, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = size * 4;
    desc.Height = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc = {1, 0};
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    ComPtr<ID3D12Resource> resource;
    const HRESULT hr = g.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&resource));
    if (FAILED(hr))
    {
        SetError("UAV buffer creation failed (%llu bytes) hr=0x%08X", (unsigned long long)(size * 4), unsigned(hr));
        return nullptr;
    }
    resource->SetName(name);
    return resource;
}

// 컬링 버퍼 조회. 이벤트 동안 ComPtr 로 참조를 유지한다 (C# 이 그 사이 해제해도 지연 해제 목록이 GPU 사용을 보호).
// 버퍼는 여기서 처음 만든다 — 모아서 준비하는 드로우만 있는 렌더러는 쓰지 않는다 (2026-12-25).
// released = 이미 해제된 핸들 (C# 이 해제하기 전에 기록된 이벤트가 늦게 실행된 경우 — 조용히 건너뛴다)
ComPtr<ID3D12Resource> FindCullBuffer(uint32_t handle, UINT& capacity, UINT& workCapacity, bool& released)
{
    std::lock_guard<std::mutex> lock(g.cullMutex);
    auto it = g.cullBuffers.find(int(handle));
    if (it == g.cullBuffers.end())
    {
        released = handle > 0 && int(handle) < g.nextCullHandle;
        return nullptr;
    }
    capacity = it->second.capacity;
    workCapacity = it->second.workCapacity;
    if (!it->second.resource)
        it->second.resource = CreateUavBuffer(UINT64(kCullHeader) + 2ull * capacity + (workCapacity > 0 ? 4ull + 2ull * workCapacity : 0ull),
                                              L"UnityMeshShader Instance Cull Buffer");
    return it->second.resource;
}

// 프레임 펜스가 지난 지연 해제를 실제로 해제한다 (cullMutex 안에서 호출)
void PurgeCullReleases()
{
    ID3D12Fence* fence = g.d3d12 ? g.d3d12->GetFrameFence() : nullptr;
    const UINT64 completed = fence ? fence->GetCompletedValue() : 0;
    auto& v = g.cullReleases;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const State::PendingRelease& r) { return r.fence <= completed; }), v.end());
}

// HiZ 지연 해제 (hizMutex 안에서 호출)
void PurgeHiZReleases()
{
    ID3D12Fence* fence = g.d3d12 ? g.d3d12->GetFrameFence() : nullptr;
    const UINT64 completed = fence ? fence->GetCompletedValue() : 0;
    auto& v = g.hizReleases;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const State::PendingRelease& r) { return r.fence <= completed; }), v.end());
}

// 1차 드로우의 보류 meshlet 목록 영역 (hizMutex 안에서 호출). 프레임 (seq) 의 첫 요청에서 지난 프레임이 요청한 만큼 버퍼를 키운다 —
// 같은 프레임의 1차와 2차는 같은 버퍼를 쓴다. 자리가 없으면 false (이번 프레임은 meshlet 판정 없이, 다음 프레임에 커진다).
bool AcquireHiZList(State::HiZ& h, uint32_t seq, uint32_t id, UINT64 items, ComPtr<ID3D12Resource>& buffer, State::HiZ::ListRegion& region)
{
    if (h.listSeq != seq)
    {
        if (h.listWanted > h.listSize && h.listSize < kHiZListMaxSize)
        {
            const UINT64 size = std::min(h.listWanted + h.listWanted / 4, kHiZListMaxSize);
            if (ComPtr<ID3D12Resource> created = CreateUavBuffer(size, L"UnityMeshShader HiZ Meshlet List"))
            {
                if (h.list)
                    g.hizReleases.push_back({h.list, g.d3d12->GetNextFrameFenceValue() + 2});
                h.list = created;
                h.listSize = size;
            }
        }
        h.listSeq = seq;
        h.listUsed = h.listWanted = 0;
        h.listRegions.clear();
    }
    const UINT64 need = kHiZListHeader + kHiZListItem * items;
    h.listWanted += need;
    if (!h.list || items == 0 || h.listUsed + need > h.listSize)
        return false;
    region.base = UINT(h.listUsed);
    region.capacity = UINT(items);
    h.listUsed += need;
    h.listRegions[id] = region;
    buffer = h.list;
    return true;
}

// HiZ SRV (Texture2D<float>, 모든 mip). null 이면 null SRV (읽으면 0 = 가장 멂 — 셰이더는 HIZ_TEST 가 없으면 접근하지 않는다)
void WriteHiZSrv(ID3D12Resource* tex, D3D12_CPU_DESCRIPTOR_HANDLE dst)
{
    D3D12_SHADER_RESOURCE_VIEW_DESC desc{};
    desc.Format = DXGI_FORMAT_R32_FLOAT;
    desc.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
    desc.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    desc.Texture2D.MipLevels = tex ? tex->GetDesc().MipLevels : 1;
    g.device->CreateShaderResourceView(tex, &desc, dst);
}

// UnityRHI HeapHook: 우리 힙 바인딩을 "플러그인 소유"로 표시 (스레드 로컬 깊이 카운터) → 끝나면 Unity 힙 복원
struct HeapHookScope
{
    ID3D12GraphicsCommandList* list;
    bool active;
    explicit HeapHookScope(ID3D12GraphicsCommandList* l) : list(l), active(kHeapHookBracket && g.hookBegin && g.hookEnd)
    {
        if (active)
            g.hookBegin();
    }
    ~HeapHookScope()
    {
        if (!active)
            return;
        g.hookEnd();
        if (g.hookRestore)
            g.hookRestore(list);
    }
};

// ---------------------------------------------------------------------------
// 동적 인스턴스 버퍼 — 렌더 스레드 쪽 (2026-11-26 7번)
// ---------------------------------------------------------------------------

UINT64 CompletedFrameFence()
{
    ID3D12Fence* fence = g.d3d12 ? g.d3d12->GetFrameFence() : nullptr;
    return fence ? fence->GetCompletedValue() : 0;
}

// instanceGpuMutex 안에서 호출
void PurgeInstanceReleases()
{
    const UINT64 completed = CompletedFrameFence();
    auto& v = g.instanceReleases;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const State::PendingRelease& r) { return r.fence <= completed; }), v.end());
}

// 드로우가 쓸 인스턴스 버퍼. 이벤트 동안 ComPtr 로 잡아 둔다. missing = 핸들은 있지만 아직 업로드된 적이 없음 (조용히 건너뜀)
ComPtr<ID3D12Resource> FindInstanceBuffer(int handle, UINT& capacity, bool& notUploaded, bool* everTinted = nullptr)
{
    std::lock_guard<std::mutex> lock(g.instanceGpuMutex);
    auto it = g.instanceGpu.find(handle);
    notUploaded = it != g.instanceGpu.end() && !it->second.resource;
    if (it == g.instanceGpu.end() || !it->second.resource)
        return nullptr;
    capacity = it->second.capacity;
    it->second.usedFence = g.d3d12->GetNextFrameFenceValue();
    if (everTinted)
        *everTinted = it->second.everTinted;
    return it->second.resource;
}

// 업로드 공간: 링 (단조 오프셋, 할당마다 이번 프레임 펜스) → 모자라면 이 업로드만 임시 UPLOAD 버퍼 (펜스 후 해제).
// 렌더 스레드에서만 호출 (이벤트 직렬화 안).
bool AllocateUpload(UINT64 size, ID3D12Resource*& resource, UINT64& offset, uint8_t*& ptr)
{
    size = (size + 15) & ~UINT64(15);
    const UINT64 nextFence = g.d3d12->GetNextFrameFenceValue();
    if (!g.uploadRing)
    {
        D3D12_HEAP_PROPERTIES heap{D3D12_HEAP_TYPE_UPLOAD, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        desc.Width = kUploadRingSize;
        desc.Height = 1;
        desc.DepthOrArraySize = 1;
        desc.MipLevels = 1;
        desc.SampleDesc = {1, 0};
        desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        const D3D12_RANGE noRead{0, 0};
        if (SUCCEEDED(g.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr,
                IID_PPV_ARGS(&g.uploadRing))) &&
            SUCCEEDED(g.uploadRing->Map(0, &noRead, reinterpret_cast<void**>(&g.uploadMapped))))
            g.uploadRing->SetName(L"UnityMeshShader Instance Upload Ring");
        else
        {
            g.uploadRing.Reset();
            g.uploadMapped = nullptr;
        }
    }
    if (g.uploadRing && size <= kUploadRingSize)
    {
        const UINT64 completed = CompletedFrameFence();
        auto& live = g.uploadLive;
        size_t done = 0;
        while (done < live.size() && live[done].fence <= completed)
            ++done;
        live.erase(live.begin(), live.begin() + done);
        const UINT64 tail = live.empty() ? g.uploadHead : live.front().begin;
        UINT64 pos = g.uploadHead;
        const UINT64 wrapped = pos % kUploadRingSize;
        if (wrapped + size > kUploadRingSize)
            pos += kUploadRingSize - wrapped; // 끝에 안 들어가면 처음부터
        if (pos + size - tail <= kUploadRingSize)
        {
            g.uploadHead = pos + size;
            live.push_back({pos, g.uploadHead, nextFence});
            resource = g.uploadRing.Get();
            offset = pos % kUploadRingSize;
            ptr = g.uploadMapped + offset;
            return true;
        }
    }
    // 링이 이전 프레임 업로드로 차 있음 (또는 링보다 큼) → 이번만 임시 버퍼
    D3D12_HEAP_PROPERTIES heap{D3D12_HEAP_TYPE_UPLOAD, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = size;
    desc.Height = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc = {1, 0};
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ComPtr<ID3D12Resource> temp;
    const D3D12_RANGE noRead{0, 0};
    void* mapped = nullptr;
    if (FAILED(g.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_GENERIC_READ, nullptr, IID_PPV_ARGS(&temp))) ||
        FAILED(temp->Map(0, &noRead, &mapped)))
    {
        SetError("Instance upload buffer creation failed (%llu bytes)", static_cast<unsigned long long>(size));
        return false;
    }
    temp->SetName(L"UnityMeshShader Instance Upload (temp)");
    {
        std::lock_guard<std::mutex> lock(g.instanceGpuMutex);
        g.instanceReleases.push_back({temp, nextFence + 1});
    }
    resource = temp.Get();
    offset = 0;
    ptr = static_cast<uint8_t*>(mapped);
    return true;
}

ComPtr<ID3D12Resource> CreateInstanceResource(UINT capacity)
{
    D3D12_HEAP_PROPERTIES heap{D3D12_HEAP_TYPE_DEFAULT, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = UINT64(capacity) * kInstanceStride;
    desc.Height = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc = {1, 0};
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ComPtr<ID3D12Resource> buffer;
    const HRESULT hr = g.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&buffer));
    if (FAILED(hr))
    {
        SetError("Instance buffer creation failed (%u instances) hr=0x%08X", capacity, unsigned(hr));
        return nullptr;
    }
    buffer->SetName(L"UnityMeshShader Instance Buffer");
    return buffer;
}

// kEventInstances: Upload = 이 번호까지의 대기 업로드를 (필요하면 버퍼를 키운 뒤) 복사 / Release = 버퍼를 펜스 후 해제
// 드로우는 인스턴스 버퍼를 전환하지 않는다 (RecordDraw). 그래서 이번 프레임에 이미 쓴 버퍼는 COMMON 인지 읽기 상태인지 알 수 없고
// (ExecuteCommandLists 가 어디서 끊겼는지 모른다), 그때는 새 버퍼에 옛 내용과 업로드를 복사해 바꿔 끼운다. 이번 프레임에 처음 쓰는 버퍼는 항상 COMMON 이다.
void InstanceEvent(const InstanceEventParams* e)
{
    std::vector<State::PendingUpload> work;
    ComPtr<ID3D12Resource> target;
    UINT capacity = 0;
    bool usedThisFrame = false;
    {
        std::lock_guard<std::mutex> lock(g.instanceGpuMutex);
        PurgeInstanceReleases();
        auto it = g.instanceGpu.find(e->handle);
        if (it == g.instanceGpu.end())
            return; // 이미 해제됨
        State::InstanceGpu& gpu = it->second;
        const UINT64 releaseFence = g.d3d12->GetNextFrameFenceValue() + 1;
        if (e->op == kInstanceOpRelease)
        {
            if (gpu.resource)
                g.instanceReleases.push_back({gpu.resource, releaseFence});
            g.instanceGpu.erase(it);
            return;
        }
        if (e->op != kInstanceOpUpload)
            return;
        size_t n = 0;
        while (n < gpu.pending.size() && gpu.pending[n].seq <= e->seq)
            ++n;
        if (n == 0)
            return; // 이미 적용됨 (같은 카메라의 다른 패스가 먼저 실행)
        work.assign(std::make_move_iterator(gpu.pending.begin()), std::make_move_iterator(gpu.pending.begin() + n));
        gpu.pending.erase(gpu.pending.begin(), gpu.pending.begin() + n);
        UINT need = 0;
        for (const auto& w : work)
            need = std::max<UINT>(need, w.capacity);
        if (need > gpu.capacity || !gpu.resource)
        {
            // 키운다: 새 버퍼 (내용 없음 — 메인 스레드가 용량을 올릴 때 전체를 더티로 만들어 이 업로드에 전부 들어 있다)
            ComPtr<ID3D12Resource> grown = CreateInstanceResource(std::max<UINT>(need, 1));
            if (!grown)
                return;
            if (gpu.resource)
                g.instanceReleases.push_back({gpu.resource, releaseFence});
            gpu.resource = grown;
            gpu.capacity = std::max<UINT>(need, 1);
            gpu.usedFence = 0;
        }
        const UINT64 frameFence = g.d3d12->GetNextFrameFenceValue();
        usedThisFrame = gpu.usedFence == frameFence;
        gpu.usedFence = frameFence;
        capacity = gpu.capacity;
        target = gpu.resource;
    }

    ComPtr<ID3D12GraphicsCommandList6> holder;
    ID3D12GraphicsCommandList6* cl = AcquireCommandList(holder);
    if (!cl)
        return;
    UINT64 total = 0;
    for (const auto& w : work)
        total += w.bytes.size();
    if (total == 0)
        return;
    ID3D12Resource* upload = nullptr;
    UINT64 uploadOffset = 0;
    uint8_t* dst = nullptr;
    if (!AllocateUpload(total, upload, uploadOffset, dst))
        return;
    ComPtr<ID3D12Resource> previous; // 이어받을 옛 내용 (이번 프레임에 이미 쓴 버퍼). 읽기 상태끼리는 겹쳐 승격되므로 배리어 없이 읽는다
    if (usedThisFrame)
    {
        ComPtr<ID3D12Resource> fresh = CreateInstanceResource(capacity);
        if (!fresh)
            return;
        previous = target;
        target = fresh;
        std::lock_guard<std::mutex> lock(g.instanceGpuMutex);
        auto it = g.instanceGpu.find(e->handle);
        if (it != g.instanceGpu.end())
            it->second.resource = fresh;
        g.instanceReleases.push_back({previous, g.d3d12->GetNextFrameFenceValue() + 1});
    }
    D3D12_RESOURCE_BARRIER b{};
    b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    b.Transition.pResource = target.Get();
    b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COMMON;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_COPY_DEST;
    cl->ResourceBarrier(1, &b);
    if (previous)
        cl->CopyBufferRegion(target.Get(), 0, previous.Get(), 0, UINT64(capacity) * kInstanceStride);
    UINT64 src = 0;
    for (const auto& w : work)
    {
        std::memcpy(dst + src, w.bytes.data(), w.bytes.size());
        UINT64 local = 0;
        for (const auto& [bufferOffset, bytes] : w.ranges)
        {
            cl->CopyBufferRegion(target.Get(), bufferOffset, upload, uploadOffset + src + local, bytes);
            local += bytes;
        }
        src += w.bytes.size();
    }
    // COMMON 으로 되돌리지 않고 읽기 상태로 둔다 (COPY_SOURCE = 같은 프레임의 다음 업로드가 옛 내용으로 읽을 때). ExecuteCommandLists 뒤 COMMON 으로 decay
    b.Transition.StateBefore = D3D12_RESOURCE_STATE_COPY_DEST;
    b.Transition.StateAfter = D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_COPY_SOURCE;
    cl->ResourceBarrier(1, &b);
    g.instanceUploadBytes.fetch_add(total, std::memory_order_relaxed);
    g.instanceUploadCount.fetch_add(1, std::memory_order_relaxed);
}

// ---------------------------------------------------------------------------
// 동적 인스턴스 버퍼 — 메인 스레드 미러 (instanceMirrorMutex 안에서 호출)
// Auto 모드의 이전 변환 규칙 = 렌더러 이동 이력과 같은 "지난 프레임 마지막 값":
//   변환을 설정할 때 이번 프레임에 이미 설정했으면 prev 유지, 아니면 prev = 지금 row (= 지난 프레임에 마지막으로 그린 값).
//   새 프레임의 첫 Flush 에서, 지난 프레임에 움직였지만 이번 프레임에 설정되지 않은 인스턴스는 prev = row (멈춤 → 모션 0).
// ---------------------------------------------------------------------------
constexpr uint32_t kHalfOnePair = 0x3C003C00u; // half(1) | half(1) << 16
constexpr size_t kMaxPendingUploads = 32;      // 소비되지 않는 업로드가 쌓이면 (그리지 않는 카메라만 Flush) 전체 업로드 하나로 접는다

void PackRows(const float* m, float row[3][4])
{
    // Unity Matrix4x4 메모리 = 열 우선 (m00 m10 m20 m30 m01 ...). row k = (m[k], m[4+k], m[8+k], m[12+k])
    for (int k = 0; k < 3; ++k)
    {
        row[k][0] = m[k];
        row[k][1] = m[4 + k];
        row[k][2] = m[8 + k];
        row[k][3] = m[12 + k];
    }
}

// C# MeshletInstance.From 과 같은 식: sqrt(max(|c0|², |c1|², |c2|²))
float MaxScaleOf(const float* m)
{
    const float a = m[0] * m[0] + m[1] * m[1] + m[2] * m[2];
    const float b = m[4] * m[4] + m[5] * m[5] + m[6] * m[6];
    const float c = m[8] * m[8] + m[9] * m[9] + m[10] * m[10];
    return std::sqrt(std::max(a, std::max(b, c)));
}

bool IsMirrored(const float* m)
{
    // 3x3 행렬식 = c0 · (c1 × c2)
    const float cx = m[5] * m[10] - m[6] * m[9];
    const float cy = m[6] * m[8] - m[4] * m[10];
    const float cz = m[4] * m[9] - m[5] * m[8];
    return m[0] * cx + m[1] * cy + m[2] * cz < 0.0f;
}

bool RowsDiffer(const GpuInstance& d) { return std::memcmp(d.row, d.prevRow, sizeof(d.row)) != 0; }

uint32_t ChunkCount(uint32_t count) { return (count + kInstanceChunk - 1) / kInstanceChunk; }

void MirrorMarkDirty(State::InstanceMirror& m, uint32_t slot)
{
    m.dirtyChunks[slot / kInstanceChunk] = 1;
    m.anyDirty = true;
}

void MirrorMarkAll(State::InstanceMirror& m)
{
    m.dirtyChunks.assign(ChunkCount(m.count), 1);
    m.anyDirty = m.count > 0;
}

void MirrorExpandMotion(State::InstanceMirror& m, uint32_t slot)
{
    if (m.motionHi <= m.motionLo)
    {
        m.motionLo = slot;
        m.motionHi = slot + 1;
    }
    else
    {
        m.motionLo = std::min(m.motionLo, slot);
        m.motionHi = std::max(m.motionHi, slot + 1);
    }
}

uint32_t MirrorSlot(const State::InstanceMirror& m, uint32_t user) { return m.mode == kInstanceModeAuto ? m.slotOf[user] : user; }

void MirrorApplyAttributes(const State::InstanceMirror& m, uint32_t user, GpuInstance& d)
{
    d.flags = m.userFlags[user];
    d.tintRG = m.userTint[2 * size_t(user)];
    d.tintBA = m.userTint[2 * size_t(user) + 1];
}

// 사용자 인덱스 배열 (플래그/틴트/설정 프레임) 길이 맞추기 — 남는 인덱스의 값은 유지
void MirrorResizeUsers(State::InstanceMirror& m, uint32_t count)
{
    m.userFlags.resize(count, 0);
    m.userTint.resize(2 * size_t(count), kHalfOnePair);
    m.setFrame.resize(count, INT_MIN);
}

// Auto: 행렬식 부호가 바뀐 인스턴스를 경계 슬롯과 바꿔 "양수 먼저" 를 유지한다. 반환 = 새 슬롯
uint32_t MirrorSetSign(State::InstanceMirror& m, uint32_t user, bool negative)
{
    const uint32_t s = m.slotOf[user];
    if (negative == (s >= m.positive))
        return s;
    const uint32_t t = negative ? --m.positive : m.positive++;
    if (t != s)
    {
        std::swap(m.data[s], m.data[t]);
        const uint32_t other = m.userOf[t];
        m.userOf[t] = user;
        m.userOf[s] = other;
        m.slotOf[user] = t;
        m.slotOf[other] = s;
        MirrorMarkDirty(m, s);
        MirrorExpandMotion(m, s);
    }
    MirrorMarkDirty(m, t);
    return t;
}

void MirrorComputeBounds(State::InstanceMirror& m)
{
    float mn[3] = {FLT_MAX, FLT_MAX, FLT_MAX}, mx[3] = {-FLT_MAX, -FLT_MAX, -FLT_MAX};
    uint32_t visible = 0;
    for (uint32_t s = 0; s < m.count; ++s)
    {
        const GpuInstance& d = m.data[s];
        if ((d.flags & kInstanceHidden) != 0)
            continue;
        const float r = m.sphere[3] * d.maxScale;
        for (int k = 0; k < 3; ++k)
        {
            const float c = d.row[k][0] * m.sphere[0] + d.row[k][1] * m.sphere[1] + d.row[k][2] * m.sphere[2] + d.row[k][3];
            mn[k] = std::min(mn[k], c - r);
            mx[k] = std::max(mx[k], c + r);
        }
        ++visible;
    }
    m.visible = visible;
    for (int k = 0; k < 3; ++k)
    {
        m.boundsMin[k] = visible ? mn[k] : 0.0f;
        m.boundsMax[k] = visible ? mx[k] : 0.0f;
    }
    m.boundsDirty = false;
}

void PackTint(const float* rgba, uint32_t& rg, uint32_t& ba, bool& tinted)
{
    using DirectX::PackedVector::XMConvertFloatToHalf;
    rg = uint32_t(XMConvertFloatToHalf(rgba[0])) | (uint32_t(XMConvertFloatToHalf(rgba[1])) << 16);
    ba = uint32_t(XMConvertFloatToHalf(rgba[2])) | (uint32_t(XMConvertFloatToHalf(rgba[3])) << 16);
    tinted = !(rgba[0] == 1.0f && rgba[1] == 1.0f && rgba[2] == 1.0f && rgba[3] == 1.0f);
}

State::InstanceMirror* FindMirror(int handle, int requiredMode = -1)
{
    auto it = g.instanceMirrors.find(handle);
    if (it == g.instanceMirrors.end() || (requiredMode >= 0 && it->second.mode != uint32_t(requiredMode)))
        return nullptr;
    return &it->second;
}

// ---------------------------------------------------------------------------
// HiZ 사용 방법과 모아서 준비 (2026-12-25)
// ---------------------------------------------------------------------------

// 드로우의 HiZ 셰이더 플래그와 바인딩할 HiZ 를 정한다. 인스턴스 판정 / 보류 (Main 의 kHiZDefer, Post) 는 Indirect 만,
// meshlet 판정 (보류 meshlet 목록, Test) 은 모든 드로우. 반환 false = 그릴 것이 없다. List 의 영역은 부르는 쪽이 찾는다
bool ResolveHiZ(const MeshletDrawParams* p, uint32_t mode, bool indirect, bool lists, HiZUse& use)
{
    if (mode > kHiZModeList || (mode == kHiZModePost && !indirect))
        return false; // 모르는 모드 / 인스턴스 보류 목록이 없는 2차: 1차가 이미 다 그렸다
    if (mode == kHiZModeNone)
        return true;
    std::lock_guard<std::mutex> lock(g.hizMutex);
    auto it = g.hizs.find(int(p->hizHandle));
    const State::HiZ* h = it != g.hizs.end() && it->second.valid && it->second.texture ? &it->second : nullptr;
    const bool current = h && h->seq == p->hizSeq; // 이번 프레임 빌드 (2차 / 판정만은 C.viewProj 로 읽는다)
    if (mode == kHiZModeList)
        use.flags = kHiZList | (current ? kHiZTest : 0u); // HiZ 가 무효면 보류 전부를 그린다
    else if (mode == kHiZModeMain && h)
        use.flags = kHiZTest | (indirect ? kHiZDefer : 0u) |
                    ((p->hizMode >> kHiZListIdShift) != 0 && lists ? kHiZDeferMeshlet : 0u); // 목록 자리는 부르는 쪽이 (없으면 DropHiZList)
    else if (mode == kHiZModePost)
        use.flags = kHiZPost | (current ? kHiZTest : 0u); // HiZ 가 무효면 보류 전부를 그린다
    else if (mode == kHiZModeTest && current)
        use.flags = kHiZTest;
    if (use.flags == kHiZTest && mode == kHiZModeMain)
        use.flags = 0; // Direct / 끔의 1차는 보류 meshlet 목록이 있어야만 이전 HiZ 로 판정한다
    if ((use.flags & kHiZTest) != 0)
    {
        use.texture = h->texture;
        use.info[0] = h->width | (h->height << 16);
        use.info[1] = h->mips;
        std::memcpy(use.viewProj, h->viewProj, sizeof(use.viewProj));
    }
    return true;
}

// 보류 meshlet 목록의 자리를 못 얻었다: meshlet 판정 없이. Direct / 끔은 판정할 것이 남지 않는다
void DropHiZList(HiZUse& use, bool indirect)
{
    use.flags = indirect ? use.flags & ~kHiZDeferMeshlet : 0u;
}

// DrawData 사본에 HiZ 값을 쓴다. hizInfo 는 항상 플러그인 값 (C# 은 0), 1차는 이전 프레임 HiZ 의 viewProj 를 nonJitteredViewProj 자리에 (색 패스는 그 필드를 안 쓴다)
void WriteHiZDrawData(uint8_t* drawData, const HiZUse& use)
{
    const uint32_t info[2] = {use.info[0], use.info[1] | (use.flags << 8)};
    std::memcpy(drawData + kDrawDataHiZInfoOffset, info, sizeof(info));
    if ((use.flags & (kHiZDefer | kHiZDeferMeshlet)) != 0)
        std::memcpy(drawData + kDrawDataHiZViewProjOffset, use.viewProj, sizeof(use.viewProj));
}

// 1차 드로우의 보류 meshlet 목록 용량: AS 그룹마다 항목 1개 (그룹 = 청크 또는 meshlet 32 개)
UINT64 HiZListItems(const MeshletDrawParams* p, uint32_t chunkCount)
{
    const UINT64 groups = chunkCount > 0 ? chunkCount : p->dispatchGroups;
    const UINT64 instances = p->instancingMode == kInstancingOff ? 1 : p->instanceCount;
    return std::min<UINT64>(groups * instances, g.hizListLimit.load(std::memory_order_relaxed));
}

// LOD 청크 컬링을 쓰는 드로우의 청크 수 (0 = 평평한 LOD 판정 / LOD 없음)
uint32_t LodChunkCount(const MeshletDrawParams* p)
{
    uint32_t flags, count;
    std::memcpy(&flags, p->drawData + kDrawDataLodFlagsOffset, 4);
    std::memcpy(&count, p->drawData + kDrawDataLodChunkCountOffset, 4);
    return (flags & kLodFlagChunks) != 0 && p->lods ? count : 0;
}

// 드로우를 위해 준비된 것을 꺼낸다 (한 번만, cullMutex 안에서 호출). 준비되지 않았으면 false
bool TakePrepared(const MeshletDrawParams* p, UINT64 nextFence, PreparedDraw& out)
{
    const uint32_t id = p->cullFlags >> kCullFlagIdShift;
    if (id == 0)
        return false;
    auto it = g.preparedDraws.find(id);
    if (it == g.preparedDraws.end())
        return false;
    out = std::move(it->second);
    g.preparedDraws.erase(it);
    for (PrepareArena* arena : {out.arena.get(), out.list.get()})
        if (arena)
            arena->usedFence = nextFence;
    g.preparedConsumed.fetch_add(1, std::memory_order_relaxed);
    return true;
}

// 오래된 준비 (드로우가 실행되지 않은 것) 와 오래 쓰지 않은 버퍼를 놓는다
void PurgePrepared(UINT64 nextFence)
{
    {
        std::lock_guard<std::mutex> lock(g.hizMutex);
        for (auto& kv : g.hizs)
        {
            State::HiZ& h = kv.second;
            if (h.preparedFence + 1 < nextFence)
            {
                h.preparedLists.clear();
                h.preparedDeferrals.clear();
            }
        }
    }
    const UINT64 completed = CompletedFrameFence();
    std::lock_guard<std::mutex> lock(g.cullMutex);
    for (auto it = g.preparedDraws.begin(); it != g.preparedDraws.end();)
        it = it->second.fence + 1 < nextFence ? g.preparedDraws.erase(it) : std::next(it);
    auto& v = g.prepareArenas;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const std::shared_ptr<PrepareArena>& a) {
                return a.use_count() == 1 && a->usedFence <= completed && a->usedFence + kPrepareArenaIdleFrames < nextFence;
            }), v.end());
}

// 이번 프레임에 아직 쓰지 않은 버퍼 (상태 = COMMON 이 확실하다) 중 가장 작은 것, 없으면 새로 만든다
std::shared_ptr<PrepareArena> AcquireArena(UINT64 size, UINT64 nextFence, const wchar_t* name)
{
    std::lock_guard<std::mutex> lock(g.cullMutex);
    std::shared_ptr<PrepareArena> best;
    for (const auto& a : g.prepareArenas)
        if (a.use_count() == 1 && a->usedFence < nextFence && a->size >= size && a->size / 4 <= size + kPrepareArenaAlign && (!best || a->size < best->size))
            best = a;
    if (!best)
    {
        best = std::make_shared<PrepareArena>();
        best->size = (size + size / 4 + kPrepareArenaAlign - 1) / kPrepareArenaAlign * kPrepareArenaAlign;
        best->resource = CreateUavBuffer(best->size, name);
        if (!best->resource)
            return nullptr;
        g.prepareArenas.push_back(best);
    }
    best->usedFence = nextFence;
    return best;
}

// 한 패스 (여러 렌더러) 의 Indirect 드로우를 그리기 전에 한꺼번에 컬링한다 (2026-12-25). 드로우마다 하면 컴퓨트 / 복사 / 상태 전환이 드로우 사이에 끼어
// GPU 가 매번 앞 드로우가 끝나기를 기다린다 (렌더러 40 × 25 인스턴스에서 드로우 하나에 100 µs 넘게). 여기서는 단계마다 배리어 하나:
//   0 으로 → 인스턴스 컬링 (배치마다) → LOD 청크 컬링 (드로우마다) → 인자 (한 번) → 버퍼를 읽기 상태로. 드로우는 ExecuteIndirect 만 한다.
// 셰이더 결과는 드로우마다 컬링할 때와 같다. 드로우의 대상 버퍼 / 그림자 / URP 포인터는 아직 채워지지 않았을 수 있으므로 읽지 않는다.
// 검사에 걸린 드로우는 빼고 (ResolveDraw 가 같은 검사에서 알리고 건너뛴다), 버퍼를 못 만들면 전부 드로우마다 컬링한다.
void PrepareDraws(const MeshletDrawParams* const* draws, size_t drawCount)
{
    CpuTimer timer(kCpuPrepare);
    const UINT64 nextFence = g.d3d12->GetNextFrameFenceValue();
    PurgePrepared(nextFence);
    if (!g.prepareArgsPso || (g.debugFlags.load(std::memory_order_relaxed) & kDbgAny) != 0)
        return;

    struct Job // 배치 하나의 인스턴스 컬링 (배치의 서브메시 드로우들이 결과를 나눠 쓴다)
    {
        const MeshletDrawParams* p;
        ComPtr<ID3D12Resource> instances;
        HiZUse   hiz;
        State::HiZ::Deferral source;   // 2차: 1차의 보류 목록
        uint32_t counter = 0, listBase = 0;
        D3D12_GPU_VIRTUAL_ADDRESS drawData = 0;
    };
    struct Item // 드로우 하나
    {
        const MeshletDrawParams* p;
        HiZUse   hiz;
        int      job = -1;             // 없으면 인스턴스 컬링이 없는 드로우 (보류 meshlet 목록만)
        uint32_t chunkCount = 0, args = 0, workCapacity = 0;
        std::shared_ptr<PrepareArena> list;
        HiZListRegion region;
        bool     listDraw = false;
        D3D12_GPU_VIRTUAL_ADDRESS drawData = 0;
    };
    std::vector<Job> jobs;
    std::vector<Item> items;
    std::map<std::pair<uint32_t, uint32_t>, int> jobOf; // (cullHandle, cullBatch) → 마지막 작업
    UINT64 work = 0, listUints = 0;
    for (size_t i = 0; i < drawCount; ++i)
    {
        const MeshletDrawParams* p = draws[i];
        const uint32_t mode = p->passKind == kPassShadow ? kHiZModeNone : p->hizMode & kHiZModeMask;
        const uint32_t dispatchY = p->instancingMode == kInstancingOff ? 1u : p->instanceCount;
        const std::pair<uint32_t, uint32_t> batch{p->cullHandle, p->constants[kConstCullBatch]};
        if ((p->cullFlags & kCullFlagRunCull) != 0)
            jobOf.erase(batch); // 새 컬링 (그림자의 다음 캐스케이드 등): 앞의 결과를 쓰지 않는다
        if ((p->cullFlags >> kCullFlagIdShift) == 0 || p->dispatchGroups == 0 || dispatchY == 0 || p->dispatchGroups > kMaxDispatchDim ||
            dispatchY > kMaxDispatchDim || UINT64(p->dispatchGroups) * dispatchY > kMaxDispatchGroups)
            continue;
        Item item{p};
        item.listDraw = mode == kHiZModeList;
        const bool indirect = p->instancingMode == kInstancingIndirect && !item.listDraw;
        if (!ResolveHiZ(p, mode, indirect, true, item.hiz))
            continue;
        if (mode == kHiZModeMain)
        {
            // 지난 프레임의 1차가 넘긴 것을 놓는다 (그 버퍼를 아래에서 다시 쓸 수 있게)
            std::lock_guard<std::mutex> lock(g.hizMutex);
            auto it = g.hizs.find(int(p->hizHandle));
            if (it != g.hizs.end() && it->second.preparedSeq != p->hizSeq)
            {
                it->second.preparedLists.clear();
                it->second.preparedDeferrals.clear();
            }
        }
        if (item.listDraw)
        {
            // 보류 meshlet 목록의 2차: 1차가 모아서 준비한 것만 (아니면 드로우가 스스로 찾는다)
            std::lock_guard<std::mutex> lock(g.hizMutex);
            auto it = g.hizs.find(int(p->hizHandle));
            if (it == g.hizs.end() || it->second.preparedSeq != p->hizSeq)
                continue;
            auto list = it->second.preparedLists.find(p->hizMode >> kHiZListIdShift);
            if (list == it->second.preparedLists.end())
                continue;
            item.list = list->second.arena;
            item.region = list->second.region;
        }
        if (indirect)
        {
            auto found = jobOf.find(batch);
            if (found == jobOf.end())
            {
                Job job{p};
                job.hiz = item.hiz;
                if ((p->drawFlags & kDrawFlagInstanceHandle) != 0)
                {
                    UINT capacity = 0;
                    bool notUploaded = false;
                    job.instances = FindInstanceBuffer(int(reinterpret_cast<intptr_t>(p->instances)), capacity, notUploaded);
                    if (job.instances && UINT64(p->constants[kConstInstanceOffset]) + p->instanceCount > capacity)
                        job.instances = nullptr;
                }
                else
                    job.instances = static_cast<ID3D12Resource*>(p->instances);
                if (!job.instances)
                    continue;
                if (mode == kHiZModePost)
                {
                    std::lock_guard<std::mutex> lock(g.hizMutex);
                    auto it = g.hizs.find(int(p->hizHandle));
                    if (it == g.hizs.end() || it->second.preparedSeq != p->hizSeq)
                        continue;
                    auto deferral = it->second.preparedDeferrals.find(batch);
                    if (deferral == it->second.preparedDeferrals.end())
                        continue;
                    job.source = deferral->second;
                }
                found = jobOf.emplace(batch, int(jobs.size())).first;
                jobs.push_back(std::move(job));
            }
            item.job = found->second;
            item.chunkCount = LodChunkCount(p);
            work += UINT64(p->instanceCount) * item.chunkCount;
        }
        if ((item.hiz.flags & kHiZDeferMeshlet) != 0)
        {
            const UINT64 count = HiZListItems(p, item.chunkCount), need = kHiZListHeader + kHiZListItem * count;
            if (count > 0 && listUints + need <= kHiZListMaxSize)
            {
                item.region = {UINT(listUints), UINT(count)};
                listUints += need;
            }
            else
                DropHiZList(item.hiz, indirect);
        }
        if (indirect || item.listDraw || (item.hiz.flags & kHiZDeferMeshlet) != 0)
            items.push_back(std::move(item));
    }
    if (items.empty())
        return;

    // 배치: [카운터 (kCullHeader 칸씩: 보이는 수 256 + 보류 수 256)] [드로우마다 인자 3 + 개수 1 + 작업 2 × 용량] [작업마다 보이는 목록 + 보류 목록]
    const UINT counters = UINT((jobs.size() + kCullBatches - 1) / kCullBatches) * kCullHeader;
    UINT64 size = counters;
    UINT indirectCount = 0, listCount = 0, listArgsCount = 0;
    for (Item& item : items)
    {
        listArgsCount += item.listDraw ? 1 : 0;
        listCount += (item.hiz.flags & kHiZDeferMeshlet) != 0 ? 1 : 0;
        if (item.job < 0)
            continue;
        ++indirectCount;
        const UINT64 want = UINT64(item.p->instanceCount) * item.chunkCount;
        item.workCapacity = uint32_t(work <= kPrepareWorkBudget || want == 0 ? want : std::max<UINT64>(1, want * kPrepareWorkBudget / work));
        item.args = uint32_t(size);
        size += 4 + 2ull * item.workCapacity;
        if (size > kPrepareMaxSize)
            return;
    }
    for (size_t j = 0; j < jobs.size(); ++j)
    {
        Job& job = jobs[j];
        job.counter = uint32_t(j / kCullBatches * kCullHeader + j % kCullBatches);
        job.listBase = uint32_t(size);
        size += UINT64(job.p->instanceCount) * ((job.hiz.flags & kHiZDefer) != 0 ? 2 : 1);
        if (size > kPrepareMaxSize)
            return;
    }

    ComPtr<ID3D12GraphicsCommandList6> holder;
    ID3D12GraphicsCommandList6* cl = AcquireCommandList(holder);
    if (!cl)
        return;
    std::shared_ptr<PrepareArena> arena, lists;
    if (indirectCount > 0 && !(arena = AcquireArena(size, nextFence, L"UnityMeshShader Prepared Culling")))
        return;
    if (listCount > 0 && !(lists = AcquireArena(listUints, nextFence, L"UnityMeshShader Prepared HiZ Lists")))
        return;
    // 표: [Indirect 드로우의 인자] [1차 목록 (0 으로)] [2차 목록 (인자)], 그 뒤 256 정렬 DrawData (작업의 첫 드로우와 청크 드로우)
    constexpr UINT64 kConstantsStride = (kDrawDataSize + 255) & ~255u;
    const UINT64 tableBytes = UINT64(indirectCount + listCount + listArgsCount) * kPrepareEntryUints * 4;
    UINT64 drawDataCount = jobs.size();
    for (const Item& item : items)
        drawDataCount += item.job >= 0 && item.workCapacity > 0 && jobs[item.job].p != item.p ? 1 : 0;
    ID3D12Resource* upload = nullptr;
    UINT64 uploadOffset = 0;
    uint8_t* mapped = nullptr;
    UINT slot = 0;
    if (!AllocateUpload(tableBytes + 256 + drawDataCount * kConstantsStride, upload, uploadOffset, mapped) || !AllocateSlot(slot))
        return;
    const D3D12_GPU_VIRTUAL_ADDRESS tableVA = upload->GetGPUVirtualAddress() + uploadOffset;
    UINT64 drawDataOffset = ((uploadOffset + tableBytes + 255) & ~UINT64(255)) - uploadOffset;
    auto writeDrawData = [&](const Item& item) {
        const Job& job = jobs[item.job];
        uint8_t* dst = mapped + drawDataOffset;
        std::memcpy(dst, item.p->drawData, kDrawDataSize);
        WriteHiZDrawData(dst, item.hiz);
        std::memcpy(dst + kDrawDataLodWorkBaseOffset, &item.args, 4);
        std::memcpy(dst + kDrawDataLodWorkCapacityOffset, &item.workCapacity, 4);
        std::memcpy(dst + kDrawDataCullListBaseOffset, &job.listBase, 4);
        const D3D12_GPU_VIRTUAL_ADDRESS va = upload->GetGPUVirtualAddress() + uploadOffset + drawDataOffset;
        drawDataOffset += kConstantsStride;
        return va;
    };
    {
        uint32_t* argsEntry = reinterpret_cast<uint32_t*>(mapped);
        uint32_t* clearEntry = argsEntry + size_t(indirectCount) * kPrepareEntryUints;
        uint32_t* listEntry = clearEntry + size_t(listCount) * kPrepareEntryUints;
        auto entry = [](uint32_t*& at, uint32_t args, uint32_t counter, uint32_t groups, uint32_t capacity) {
            const uint32_t values[kPrepareEntryUints] = {args, counter, groups, capacity};
            std::memcpy(at, values, sizeof(values));
            at += kPrepareEntryUints;
        };
        for (Item& item : items)
        {
            if (item.job >= 0)
            {
                Job& job = jobs[item.job];
                entry(argsEntry, item.args, job.counter, item.p->dispatchGroups, item.workCapacity);
                if (job.p == item.p || item.workCapacity > 0)
                    item.drawData = writeDrawData(item);
                if (job.p == item.p)
                    job.drawData = item.drawData;
            }
            if ((item.hiz.flags & kHiZDeferMeshlet) != 0)
            {
                entry(clearEntry, item.region.base, 0, 0, item.region.capacity);
                item.list = lists;
            }
            else if (item.listDraw)
                entry(listEntry, item.region.base, 0, 0, item.region.capacity);
        }
    }

    // Unity 가 추적하는 리소스의 상태 요청은 우리 명령보다 먼저
    std::vector<ID3D12Resource*> requested;
    auto request = [&](ID3D12Resource* r) {
        if (r && std::find(requested.begin(), requested.end(), r) == requested.end())
        {
            requested.push_back(r);
            g.d3d12->RequestResourceState(r, D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE);
        }
    };
    for (const Job& job : jobs)
        if ((job.p->drawFlags & kDrawFlagInstanceHandle) == 0)
            request(job.instances.Get());
    bool anyChunks = false, statsJobs = false, statsBegin = false;
    for (const Item& item : items)
    {
        if (item.job < 0)
            continue;
        if (item.workCapacity > 0)
        {
            anyChunks = true;
            request(static_cast<ID3D12Resource*>(item.p->lods));
        }
        const bool stats = item.p->statsSlot != 0 && item.p->statsSlot < kStatsSlots;
        statsJobs |= stats;
        statsBegin |= stats && (item.p->statsFlags & kStatsBegin) != 0;
    }

    std::vector<D3D12_RESOURCE_BARRIER> pending;
    auto transition = [&](ID3D12Resource* res, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition = {res, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after};
        pending.push_back(b);
    };
    auto uavBarrier = [&]() {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; // 모든 UAV
        pending.push_back(b);
    };
    auto flush = [&]() {
        if (!pending.empty())
            cl->ResourceBarrier(UINT(pending.size()), pending.data());
        pending.clear();
    };
    constexpr D3D12_RESOURCE_STATES kUav = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    constexpr D3D12_RESOURCE_STATES kRead = D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    if (arena)
        transition(arena->resource.Get(), D3D12_RESOURCE_STATE_COMMON, kUav);
    if (lists)
        transition(lists->resource.Get(), D3D12_RESOURCE_STATE_COMMON, kUav);
    if (listArgsCount > 0)
        uavBarrier(); // 1차의 AS 가 쓴 목록
    if (statsBegin)
    {
        transition(g.statsBuffer.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
        flush();
        for (const Item& item : items)
            if (item.job >= 0 && item.p->statsSlot != 0 && item.p->statsSlot < kStatsSlots && (item.p->statsFlags & kStatsBegin) != 0)
                cl->CopyBufferRegion(g.statsBuffer.Get(), UINT64(item.p->statsSlot) * kStatsSlotBytes, g.statsZero.Get(), 0, kStatsSlotBytes);
        transition(g.statsBuffer.Get(), D3D12_RESOURCE_STATE_COPY_DEST, kUav);
    }
    else if (statsJobs)
        transition(g.statsBuffer.Get(), D3D12_RESOURCE_STATE_COMMON, kUav);
    flush();

    {
        HeapHookScope hookScope(cl);
        ID3D12DescriptorHeap* heaps[] = {g.srvHeap.Get()};
        cl->SetDescriptorHeaps(1, heaps);
        cl->SetComputeRootSignature(g.prepareRootSignature.Get());
        const D3D12_GPU_VIRTUAL_ADDRESS dummyVA = g.statsDummy->GetGPUVirtualAddress(); // 셰이더가 쓰지 않는 칸
        // HiZ 는 카메라마다 하나 = 패스마다 하나다 (없으면 null SRV)
        ID3D12Resource* hizTexture = nullptr;
        for (const Job& job : jobs)
            if (job.hiz.texture)
                hizTexture = job.hiz.texture.Get();
        D3D12_CPU_DESCRIPTOR_HANDLE cpu = g.srvHeap->GetCPUDescriptorHandleForHeapStart();
        D3D12_GPU_DESCRIPTOR_HANDLE gpu = g.srvHeap->GetGPUDescriptorHandleForHeapStart();
        cpu.ptr += SIZE_T(slot) * kSlotDescriptors * g.srvIncrement;
        gpu.ptr += UINT64(slot) * kSlotDescriptors * g.srvIncrement;
        WriteHiZSrv(hizTexture, cpu);
        cl->SetComputeRootDescriptorTable(kPrepareRootHiZ, gpu);
        cl->SetComputeRootConstantBufferView(kPrepareRootDrawData, tableVA & ~D3D12_GPU_VIRTUAL_ADDRESS(255)); // CSPrepare* 는 읽지 않는다
        cl->SetComputeRootShaderResourceView(kPrepareRootInstances, tableVA);
        cl->SetComputeRootShaderResourceView(kPrepareRootLods, tableVA);
        cl->SetComputeRootUnorderedAccessView(kPrepareRootStats, dummyVA);

        // 표를 읽는 CS (CSPrepareClear / CSPrepareArgs)
        auto tablePass = [&](ID3D12PipelineState* pso, ID3D12Resource* target, UINT firstEntry, UINT entries, UINT clearCounters) {
            uint32_t consts[kMeshletConstantCount]{};
            consts[kConstInstanceOffset] = firstEntry * kPrepareEntryUints;
            consts[kConstInstanceCount] = entries;
            consts[kConstCullBatch] = clearCounters;
            cl->SetPipelineState(pso);
            cl->SetComputeRoot32BitConstants(kPrepareRootConstants, kMeshletConstantCount, consts, 0);
            cl->SetComputeRootShaderResourceView(kPrepareRootInput, tableVA);
            cl->SetComputeRootUnorderedAccessView(kPrepareRootOut, target->GetGPUVirtualAddress());
            cl->Dispatch((std::max(entries, clearCounters) + kCullGroupSize - 1) / kCullGroupSize, 1, 1);
        };
        if (arena)
            tablePass(g.prepareClearPso.Get(), arena->resource.Get(), 0, indirectCount, counters);
        if (lists)
            tablePass(g.prepareClearPso.Get(), lists->resource.Get(), indirectCount, listCount, 0);
        if (arena)
        {
            uavBarrier();
            flush();
            // 인스턴스 컬링: 배치마다. 서로 다른 영역에만 쓰므로 사이에 배리어가 없다 (통계는 원자 덧셈)
            cl->SetComputeRootUnorderedAccessView(kPrepareRootOut, arena->resource->GetGPUVirtualAddress());
            auto bindDraw = [&](const MeshletDrawParams* p, const Job& job, D3D12_GPU_VIRTUAL_ADDRESS drawData, uint32_t* consts) {
                std::memcpy(consts, p->constants, sizeof(uint32_t) * kMeshletConstantCount);
                consts[kConstCullBatch] = job.counter;
                cl->SetComputeRootConstantBufferView(kPrepareRootDrawData, drawData);
                cl->SetComputeRootShaderResourceView(kPrepareRootInstances, job.instances->GetGPUVirtualAddress());
            };
            uint32_t consts[kMeshletConstantCount];
            for (const Job& job : jobs)
            {
                bindDraw(job.p, job, job.drawData, consts);
                const bool deferred = job.source.arena != nullptr;
                if (deferred)
                {
                    consts[kConstSelectedMeshlet] = job.source.counter; // MeshletRender.hlsl DeferredCount / DeferredInstance
                    consts[kConstMeshletOffset] = job.source.listBase;
                    cl->SetComputeRootShaderResourceView(kPrepareRootInput, job.source.arena->resource->GetGPUVirtualAddress());
                }
                const UINT statsSlot = job.p->statsSlot < kStatsSlots ? job.p->statsSlot : 0;
                cl->SetComputeRootUnorderedAccessView(kPrepareRootStats,
                    statsSlot != 0 ? g.statsBuffer->GetGPUVirtualAddress() + UINT64(statsSlot) * kStatsSlotBytes : dummyVA);
                cl->SetPipelineState(deferred ? g.prepareCullSourcePso.Get() : g.prepareCullPso.Get());
                cl->SetComputeRoot32BitConstants(kPrepareRootConstants, kMeshletConstantCount, consts, 0);
                cl->Dispatch((job.p->instanceCount + kCullGroupSize - 1) / kCullGroupSize, 1, 1);
            }
            uavBarrier();
            flush();
            if (anyChunks)
            {
                // LOD 청크 컬링 (M8-4): 그룹 1개 = 인스턴스 슬롯 1개. instanceCount <= kMaxDispatchDim (위에서 검사)
                cl->SetPipelineState(g.prepareChunkPso.Get());
                for (const Item& item : items)
                {
                    if (item.job < 0 || item.workCapacity == 0)
                        continue;
                    bindDraw(item.p, jobs[item.job], item.drawData, consts);
                    cl->SetComputeRootShaderResourceView(kPrepareRootLods, static_cast<ID3D12Resource*>(item.p->lods)->GetGPUVirtualAddress());
                    cl->SetComputeRoot32BitConstants(kPrepareRootConstants, kMeshletConstantCount, consts, 0);
                    cl->Dispatch(item.p->instanceCount, 1, 1);
                }
                uavBarrier();
                flush();
            }
            tablePass(g.prepareArgsPso.Get(), arena->resource.Get(), 0, indirectCount, 0);
            transition(arena->resource.Get(), kUav, kRead);
        }
        else if (lists)
            uavBarrier();
        if (listArgsCount > 0)
        {
            // 2차 목록: 한 카메라의 1차가 모두 같은 버퍼에 썼다. 여기서 UAV 로 쓰므로 (커맨드 리스트가 나뉘어 COMMON 이 됐어도) 상태는 UAV 다
            std::vector<ID3D12Resource*> targets;
            UINT entry = indirectCount + listCount, run = 0; // 같은 버퍼가 이어지는 만큼 한 번에
            auto dispatchRun = [&]() {
                if (run > 0)
                    tablePass(g.prepareArgsPso.Get(), targets.back(), entry, run, 0);
                entry += run;
                run = 0;
            };
            for (const Item& item : items)
            {
                if (!item.listDraw)
                    continue;
                ID3D12Resource* target = item.list->resource.Get();
                if (targets.empty() || targets.back() != target)
                {
                    dispatchRun();
                    targets.push_back(target);
                }
                ++run;
            }
            dispatchRun();
            std::sort(targets.begin(), targets.end());
            targets.erase(std::unique(targets.begin(), targets.end()), targets.end());
            for (ID3D12Resource* target : targets)
                transition(target, kUav, kRead);
        }
    }
    if (statsJobs)
        transition(g.statsBuffer.Get(), kUav, D3D12_RESOURCE_STATE_COMMON);
    flush();
    for (ID3D12Resource* r : requested)
        g.d3d12->NotifyResourceState(r, D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE, false);

    // 1차가 넘기는 것: 보류 meshlet 목록의 자리, 보류 인스턴스 목록
    {
        std::lock_guard<std::mutex> lock(g.hizMutex);
        auto state = [&](const MeshletDrawParams* p) -> State::HiZ* {
            auto it = g.hizs.find(int(p->hizHandle));
            if (it == g.hizs.end())
                return nullptr;
            State::HiZ& h = it->second;
            h.preparedSeq = p->hizSeq; // 다른 프레임의 것은 위에서 지웠다
            h.preparedFence = nextFence;
            return &h;
        };
        for (const Item& item : items)
        {
            if (item.p->passKind == kPassShadow || (item.p->hizMode & kHiZModeMask) != kHiZModeMain)
                continue;
            State::HiZ* h = state(item.p);
            if (h && (item.hiz.flags & kHiZDeferMeshlet) != 0)
                h->preparedLists[item.p->hizMode >> kHiZListIdShift] = {item.list, item.region};
            if (h && item.job >= 0)
            {
                const Job& job = jobs[item.job];
                h->preparedDeferrals[{item.p->cullHandle, item.p->constants[kConstCullBatch]}] =
                    {arena, job.counter + kCullBatches, job.listBase + job.p->instanceCount};
            }
        }
    }
    std::lock_guard<std::mutex> lock(g.cullMutex);
    for (Item& item : items)
    {
        PreparedDraw& d = g.preparedDraws[item.p->cullFlags >> kCullFlagIdShift];
        d = PreparedDraw{};
        if (item.job >= 0)
        {
            d.arena = arena;
            d.args = item.args;
            d.listBase = jobs[item.job].listBase;
            d.workCapacity = item.workCapacity;
            d.statsBegun = (item.p->statsFlags & kStatsBegin) != 0;
        }
        d.list = item.list;
        d.region = item.region;
        d.hiz = item.hiz;
        d.fence = nextFence;
    }
    g.preparedCount.fetch_add(items.size(), std::memory_order_relaxed);
}

// ---------------------------------------------------------------------------
// 드로우 테이블 (2026-12-25)
// 드로우마다 디스크립터 41 개를 새로 만들면 렌더 스레드 시간의 절반이 거기에 든다. 바뀌는 단위별로 CPU 전용 힙 (templateHeap) 에 한 번만 만들고 드로우의 테이블은
// 거기서 복사한다: 머티리얼 + 에셋 (MaterialTable), 카메라의 URP 입력 + 섀도맵 (CameraTable), 인스턴스 / 컬링 / HiZ 버퍼. 모두 같은 드로우는 테이블을 같이 쓴다.
// 포인터가 같으면 같은 리소스라고 볼 수 있는 것은 프레임 안에서만이다: 이번 프레임에 기록한 리소스는 프레임 펜스가 지날 때까지 해제되지 않는다.
// 모두 렌더 스레드 이벤트 안에서만 쓴다 (serializeMutex).
// ---------------------------------------------------------------------------

// 키 → 번호. 키는 통째로 비교하므로 8 바이트 배수이고 빈틈이 없어야 한다. Clear 는 세대만 바꾸고 메모리는 계속 쓴다
template <class Key>
class KeyMap
{
    static_assert(sizeof(Key) % 8 == 0 && std::is_trivially_copyable_v<Key>, "key is hashed and compared as 64-bit words");
    struct Entry
    {
        Key      key;
        uint32_t generation;
        uint32_t value;
    };
    std::vector<Entry> m_Entries; // 크기 = 2 의 거듭제곱, 절반까지만 채운다
    size_t             m_Count = 0;
    uint32_t           m_Generation = 1;

    Entry& Probe(const Key& key)
    {
        uint64_t words[sizeof(Key) / 8], h = 0;
        std::memcpy(words, &key, sizeof(Key));
        for (uint64_t w : words)
        {
            h = (h ^ w) * 0x9E3779B97F4A7C15ull;
            h ^= h >> 32;
        }
        const size_t mask = m_Entries.size() - 1;
        for (size_t i = size_t(h) & mask;; i = (i + 1) & mask)
        {
            Entry& entry = m_Entries[i];
            if (entry.generation != m_Generation || std::memcmp(&entry.key, &key, sizeof(Key)) == 0)
                return entry;
        }
    }
    void Grow()
    {
        std::vector<Entry> old(std::max<size_t>(64, m_Entries.size() * 2)); // 세대 0 = 빈 칸
        old.swap(m_Entries);
        for (const Entry& entry : old)
            if (entry.generation == m_Generation)
                Probe(entry.key) = entry;
    }

public:
    void Clear()
    {
        m_Count = 0;
        if (++m_Generation == 0)
        {
            std::fill(m_Entries.begin(), m_Entries.end(), Entry{});
            m_Generation = 1;
        }
    }
    // 키의 번호. added = 처음 보는 키 (부르는 쪽이 번호를 채운다). 참조는 다음 호출까지만 쓴다
    uint32_t& At(const Key& key, bool& added)
    {
        if ((m_Count + 1) * 2 > m_Entries.size())
            Grow();
        Entry& entry = Probe(key);
        added = entry.generation != m_Generation;
        if (added)
        {
            entry.key = key;
            entry.generation = m_Generation;
            ++m_Count;
        }
        return entry.value;
    }
};

struct ResourceKey { ID3D12Resource* resource; };
struct BufferKey { ID3D12Resource* resource; uint64_t kind; }; // kind = 구조체 크기, 0 = HiZ 텍스처
struct MaterialKey
{
    void*    buffers[kMeshletSrvCount];
    void*    textures[kMaterialTextureCount];
    void*    lods;
    void*    vertexColors;
    uint32_t textureSRGBMask;
    uint32_t fullVertex;
};
static_assert(sizeof(MaterialKey) == 8 * (kMeshletSrvCount + kMaterialTextureCount + 3), "MaterialKey must have no padding");
struct TableKey
{
    uint32_t material, camera, instances, cullIn, hiz, unused; // templateHeap 안의 위치 (이번 프레임에서 하나뿐인 값)
    D3D12_GPU_VIRTUAL_ADDRESS perDraw;                         // UnityPerDraw (URP PS 가 아니면 0)
};
static_assert(sizeof(TableKey) == 32, "TableKey must have no padding");

// 머티리얼 + 에셋의 디스크립터: templateHeap 의 first + 레지스터 (t0..t9, t13..t16, t18..t22 만 채운다)
struct MaterialTable
{
    UINT first = 0;
    uint64_t event = 0;                             // 리소스 상태를 요청한 마지막 이벤트
    D3D12_GPU_VIRTUAL_ADDRESS buffers[kMeshletSrvCount] = {};
    UINT trackedCount = 0;                          // Unity 가 상태를 추적하는 리소스 (중복은 이벤트가 거른다)
    ID3D12Resource* tracked[kMeshletSrvCount + kMaterialTextureCount + 2] = {};
};

// 카메라의 입력: templateHeap 의 first = t12 (섀도맵), first + 1.. = space1 (URP CBV + SRV, UnityPerDraw 자리는 null CBV)
struct CameraTable
{
    const UrpFrameParams* urp = nullptr;            // null = URP PS 가 아님
    ID3D12Resource* shadowMap = nullptr;
    bool gbuffer = false;
    bool shadowBound = false;                       // 섀도맵을 읽을 수 있다
    UINT first = 0;
    D3D12_GPU_VIRTUAL_ADDRESS globals = 0;          // URP $Globals (b2)
};

// 이벤트 안에서 같은 타깃을 쓰는 드로우들
struct DrawTargets
{
    // 키
    uint32_t passKind = 0, colorSRGB = 0, snorm = 0;
    void*    colorBuffer = nullptr;
    void*    depthBuffer = nullptr;
    void*    colorBuffer1 = nullptr;
    Targets  t;
    bool     valid = false;                         // false = 그릴 수 없다 (오류는 한 번만 알린다)
};

struct PipelineKey
{
    uint32_t kind, targets, reversedZ, rasterCull, state, flags;
    bool operator==(const PipelineKey& o) const { return std::memcmp(this, &o, sizeof(*this)) == 0; }
};

// 검사가 끝나고 바인딩할 것이 정해진 드로우 (ResolveDraw → RecordDraw)
struct MeshletDraw
{
    const MeshletDrawParams* p = nullptr;
    PreparedDraw prep;
    bool prepared = false;         // 모아서 준비한 드로우: 컬링 / 인자 / 보류 목록이 이미 있고, 그 버퍼들은 드로우 사이에서 상태가 바뀌지 않는다
    bool indirect = false, listDraw = false, chunkMode = false;
    bool pluginInstances = false;
    bool hizListShared = false;    // 모아서 준비한 1차의 목록 (상태가 드로우마다 COMMON 으로 돌아오지 않는다)
    bool statsBegin = false, statsEnd = false;
    UINT targets = 0;              // DrawScratch::targets 의 번호
    UINT slot = 0, statsSlot = 0, dispatchY = 1;
    uint32_t cullFlags = 0, hizFlags = 0, workBase = 0;
    ID3D12PipelineState* pso = nullptr;
    ID3D12Resource* instances = nullptr;
    ID3D12Resource* cull = nullptr;
    ID3D12Resource* hizList = nullptr; // 보류 meshlet 목록 버퍼 (1차: UAV, 2차: 인자 + SRV)
    ComPtr<ID3D12Resource> cullHolder, hizHolder; // 드로우가 스스로 컬링할 때 (준비한 드로우의 버퍼는 prep 이 잡고 있다)
    HiZListRegion hizRegion;
    D3D12_GPU_DESCRIPTOR_HANDLE table{};
    D3D12_GPU_VIRTUAL_ADDRESS drawData = 0, receiver = 0;
    D3D12_GPU_VIRTUAL_ADDRESS buffers[kMeshletSrvCount] = {};
    uint32_t consts[kMeshletConstantCount]; // Constants (b0)

    ID3D12Resource* CullIn() const { return listDraw ? hizList : cull; }
};

// 이벤트들이 돌려 쓰는 메모리와 이번 프레임의 디스크립터 묶음
struct DrawScratch
{
    // 이번 프레임 (tablesFence)
    KeyMap<MaterialKey>        materialMap;         // → materials 의 번호
    std::vector<MaterialTable> materials;
    KeyMap<BufferKey>          buffers;             // → templateHeap 의 위치
    // 이번 이벤트
    KeyMap<TableKey>           tables;              // → 테이블을 가진 드로우 슬롯
    std::vector<CameraTable>   cameras;
    std::vector<DrawTargets>   targets;
    std::vector<std::pair<PipelineKey, ID3D12PipelineState*>> pipelines;
    KeyMap<ResourceKey>        trackedMap;
    std::vector<std::pair<ID3D12Resource*, D3D12_RESOURCE_STATES>> tracked; // 상태를 요청하고 알릴 리소스
    std::vector<MeshletDraw>   draws;
    std::vector<const MeshletDrawParams*> pointers; // RunEventList
    uint64_t                   event = 0;
};
DrawScratch scratch;

// 드로우 이벤트 하나에서 바뀌지 않는 것과, 바로 앞 드로우에서 찾은 것
struct DrawEvent
{
    ID3D12GraphicsCommandList6* cl = nullptr;
    UINT64 nextFence = 0, completedFence = 0;
    uint32_t dbg = 0;
    int layout = 0, perfDiag = 0;
    const State::BindingLayout* L = nullptr;
    // 인스턴스 버퍼: 렌더러의 서브메시들이 같은 핸들을 쓴다
    int instanceHandle = 0;
    ComPtr<ID3D12Resource> instances;
    UINT instanceCapacity = 0;
    bool instancesNotUploaded = false, instancesEverTinted = true;
    // 포인터가 같으면 내용도 같다 (이벤트 링의 칸은 이벤트가 끝날 때까지 바뀌지 않는다) → 앞 드로우의 슬롯에 쓴 것을 같이 쓴다
    const void* urpPerDraw = nullptr;
    D3D12_GPU_VIRTUAL_ADDRESS urpPerDrawVA = 0;
    const void* receiver = nullptr;
    D3D12_GPU_VIRTUAL_ADDRESS receiverVA = 0, noReceiverVA = 0;
    void* shadowBuffer = nullptr;
    ID3D12Resource* shadowMap = nullptr;
};

D3D12_CPU_DESCRIPTOR_HANDLE TemplateAt(UINT index)
{
    D3D12_CPU_DESCRIPTOR_HANDLE h = g.templateHeap->GetCPUDescriptorHandleForHeapStart();
    h.ptr += SIZE_T(index) * g.srvIncrement;
    return h;
}

UINT AllocateTemplates(UINT count)
{
    const UINT first = g.templateCursor;
    g.templateCursor += count;
    return first;
}

// 디스크립터 묶음을 모두 잊는다: 새 프레임, 또는 힙을 다 썼을 때 (이미 복사한 테이블은 셰이더 가시 힙에 있으므로 그대로 유효하다)
void ResetTables()
{
    g.templateCursor = 0;
    scratch.materialMap.Clear();
    scratch.materials.clear();
    scratch.buffers.Clear();
    scratch.tables.Clear();
    scratch.cameras.clear();
}

// 이 이벤트가 읽는 Unity 리소스를 적는다. 상태는 첫 기록 앞에서 한 번 요청하고 끝에서 한 번 알린다
void Track(ID3D12Resource* resource, D3D12_RESOURCE_STATES state = D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE)
{
    bool added = false;
    if (!resource)
        return;
    scratch.trackedMap.At({resource}, added) = 0;
    if (added)
        scratch.tracked.push_back({resource, state});
}

// 구조화 버퍼 (stride) / HiZ 텍스처 (stride 0) 디스크립터의 위치. null 이면 null SRV
UINT BufferTemplate(ID3D12Resource* resource, UINT stride)
{
    bool added = false;
    uint32_t& index = scratch.buffers.At({resource, stride}, added);
    if (added)
    {
        index = AllocateTemplates(1);
        if (stride > 0)
            WriteBufferSrv(resource, stride, TemplateAt(index));
        else
            WriteHiZSrv(resource, TemplateAt(index));
    }
    return index;
}

const MaterialTable& FindMaterialTable(const MeshletDrawParams* p, bool fullVertex)
{
    MaterialKey key;
    std::memcpy(key.buffers, p->buffers, sizeof(key.buffers));
    static_assert(sizeof(p->textures) + sizeof(p->texturesExtra) == sizeof(key.textures), "textures + texturesExtra = material slots");
    std::memcpy(key.textures, p->textures, sizeof(p->textures));
    std::memcpy(key.textures + std::size(p->textures), p->texturesExtra, sizeof(p->texturesExtra));
    key.lods = p->lods;
    key.vertexColors = p->vertexColors;
    key.textureSRGBMask = p->textureSRGBMask;
    key.fullVertex = fullVertex ? 1u : 0u;
    bool added = false;
    uint32_t& index = scratch.materialMap.At(key, added);
    if (added)
    {
        index = uint32_t(scratch.materials.size());
        MaterialTable m;
        m.first = AllocateTemplates(kTableSrvCount);
        auto keep = [&](ID3D12Resource* r) { m.tracked[m.trackedCount++] = r; };
        for (UINT i = 0; i < kMeshletSrvCount; ++i)
        {
            ID3D12Resource* buffer = static_cast<ID3D12Resource*>(key.buffers[i]);
            WriteBufferSrv(buffer, i == 0 && fullVertex ? kFullVertexStride : kBufferStrides[i], TemplateAt(m.first + i));
            m.buffers[i] = buffer->GetGPUVirtualAddress();
            keep(buffer);
        }
        for (UINT i = 0; i < kMaterialTextureCount; ++i)
        {
            ID3D12Resource* texture = static_cast<ID3D12Resource*>(key.textures[i]);
            if (WriteTextureSrv(texture, (key.textureSRGBMask >> i) & 1u, TemplateAt(m.first + MaterialTextureRegister(i))))
                keep(texture);
        }
        ID3D12Resource* lods = static_cast<ID3D12Resource*>(key.lods); // LOD 가 꺼져 있으면 null SRV (AS 는 lodScale == 0 이면 읽지 않음, LodLevel 뷰는 0)
        ID3D12Resource* vertexColors = static_cast<ID3D12Resource*>(key.vertexColors);
        WriteBufferSrv(lods, kLodStride, TemplateAt(m.first + kTableLod));
        WriteBufferSrv(vertexColors, kVertexColorStride, TemplateAt(m.first + kTableVertexColors));
        if (lods)
            keep(lods);
        if (vertexColors)
            keep(vertexColors);
        scratch.materials.push_back(m);
    }
    MaterialTable& m = scratch.materials[index];
    if (m.event != scratch.event)
    {
        m.event = scratch.event;
        for (UINT i = 0; i < m.trackedCount; ++i)
            Track(m.tracked[i]);
    }
    return m;
}

// urp = null 이면 space1 은 모두 null 디스크립터 (다른 PS 는 읽지 않지만 테이블은 항상 유효하게 채운다).
// G 버퍼 PS 는 읽는 리소스가 적어 space1 레지스터 번호가 색 PS 와 다르다 → 칸 i 에 놓을 것을 kUrpGBuffer* 로 바꿔 찾는다 (남는 칸은 null).
const CameraTable& FindCameraTable(const UrpFrameParams* urp, bool gbuffer, ID3D12Resource* shadowMap)
{
    for (const CameraTable& c : scratch.cameras)
        if (c.urp == urp && c.gbuffer == gbuffer && c.shadowMap == shadowMap)
            return c;
    CameraTable c;
    c.urp = urp;
    c.gbuffer = gbuffer;
    c.shadowMap = shadowMap;
    c.first = AllocateTemplates(1 + kUrpCbvCount + kUrpSrvCount);
    // t12 섀도맵. 받지 않으면 null SRV (b2 의 cascadeCount 도 0)
    c.shadowBound = shadowMap && WriteShadowMapSrv(shadowMap, TemplateAt(c.first));
    if (c.shadowBound)
        Track(shadowMap);
    else
        WriteTextureSrv(nullptr, false, TemplateAt(c.first));

    // CBV = 카메라 스냅샷 (Unity 컴퓨트가 URP 전역 값을 복사한 버퍼) 의 구간, SRV = 섀도맵 / SSAO / 환경 큐브맵 / 반사 프로브 아틀라스 / 추가 라이트 섀도맵 ...
    // URP $Globals 는 b2 (루트 CBV) → URP 드로우는 그림자 받기 상수 대신 스냅샷 $Globals 를 건다.
    ID3D12Resource* snapshot = urp ? static_cast<ID3D12Resource*>(urp->snapshot) : nullptr;
    const D3D12_GPU_VIRTUAL_ADDRESS snapshotVA = snapshot ? snapshot->GetGPUVirtualAddress() : 0;
    if (snapshot)
    {
        c.globals = snapshotVA + kUrpGlobalsSnapshotOffset;
        Track(snapshot, D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER);
    }
    const UINT cbvCount = !snapshot ? 0 : gbuffer ? kUrpGBufferCbvCount : kUrpCbvCount;
    const UINT srvCount = !snapshot ? 0 : gbuffer ? kUrpGBufferSrvCount : kUrpSrvCount;
    for (UINT reg = 0; reg < kUrpCbvCount; ++reg)
    {
        const D3D12_CPU_DESCRIPTOR_HANDLE dst = TemplateAt(c.first + 1 + reg);
        const UINT i = reg >= cbvCount ? 0 : gbuffer ? kUrpGBufferCbvs[reg] : reg;
        if (reg >= cbvCount || kUrpCbvs[i].perDraw) // UnityPerDraw 는 드로우의 테이블에 (WriteDrawTable)
        {
            g.device->CreateConstantBufferView(nullptr, dst);
            continue;
        }
        D3D12_CONSTANT_BUFFER_VIEW_DESC cbv{};
        cbv.BufferLocation = snapshotVA + kUrpCbvs[i].snapshotOffset;
        cbv.SizeInBytes = (kUrpCbvs[i].size + 255u) & ~255u;
        g.device->CreateConstantBufferView(&cbv, dst);
    }
    for (UINT reg = 0; reg < kUrpSrvCount; ++reg)
    {
        const D3D12_CPU_DESCRIPTOR_HANDLE dst = TemplateAt(c.first + 1 + kUrpCbvCount + reg);
        if (reg >= srvCount)
        {
            WriteUrpSrv(nullptr, kUrpSrvs[reg].dim, dst);
            continue;
        }
        const UINT i = gbuffer ? kUrpGBufferSrvs[reg] : reg;
        ID3D12Resource* res = nullptr;
        const uint32_t srvKind = urp->srvKind[i] & kUrpSrvKindMask;
        if (urp->srv[i])
        {
            if (srvKind == kUrpSrvRenderBuffer)
                res = g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(urp->srv[i]));
            else if (srvKind == kUrpSrvResource)
                res = static_cast<ID3D12Resource*>(urp->srv[i]);
        }
        // 섀도맵과 URP 텍스처도 머티리얼 텍스처와 같은 상태 (ALL) 로 요청하고 알린다. 빈 칸은 둘 다 Unity 기본 흰 텍스처인데, 이미 ALL 인 텍스처에 PIXEL 을
        // 요청하면 배리어 없이 지나가고, 이어서 PIXEL 이라고 알리면 Unity 가 실제 상태와 다르게 기억해 다음 드로우의 배리어가 어긋난다
        if (WriteUrpSrv(res, kUrpSrvs[i].dim, dst, (urp->srvKind[i] & kUrpSrvSrgb) != 0))
            Track(res);
    }
    scratch.cameras.push_back(c);
    return scratch.cameras.back();
}

// 드로우의 테이블 (t0..t22 + space1). 이 이벤트에서 이미 만든 것과 같으면 그것을, 아니면 드로우의 슬롯에 복사해 만든다
D3D12_GPU_DESCRIPTOR_HANDLE WriteDrawTable(const TableKey& key, bool gbuffer, UINT drawSlot)
{
    bool added = false;
    uint32_t& tableSlot = scratch.tables.At(key, added);
    if (added)
    {
        tableSlot = drawSlot;
        D3D12_CPU_DESCRIPTOR_HANDLE dst = g.srvHeap->GetCPUDescriptorHandleForHeapStart();
        dst.ptr += SIZE_T(drawSlot) * kSlotDescriptors * g.srvIncrement;
        // 테이블 순서대로 (레지스터 = 테이블 오프셋)
        const D3D12_CPU_DESCRIPTOR_HANDLE src[] = {
            TemplateAt(key.material), TemplateAt(key.instances), TemplateAt(key.cullIn), TemplateAt(key.camera),
            TemplateAt(key.material + kTableDetail), TemplateAt(key.hiz), TemplateAt(key.material + kTableVertexColors), TemplateAt(key.camera + 1)};
        const UINT sizes[] = {kTableInstances, 1, 1, 1, kTableHiZ - kTableDetail, 1, kTableSrvCount - kTableVertexColors, kUrpCbvCount + kUrpSrvCount};
        static_assert(kTableCullIn == kTableInstances + 1 && kTableShadowMap == kTableCullIn + 1 && kTableDetail == kTableShadowMap + 1 &&
                      kTableVertexColors == kTableHiZ + 1 && kSlotUrpCbvBase == kTableSrvCount && kSlotUrpSrvBase == kSlotUrpCbvBase + kUrpCbvCount,
                      "table order of the copied ranges");
        const UINT ranges = UINT(std::size(sizes)) - (kUrpCbvCount + kUrpSrvCount == 0 ? 1u : 0u);
        const UINT total = kTableSrvCount + kUrpCbvCount + kUrpSrvCount;
        g.device->CopyDescriptors(1, &dst, &total, ranges, src, sizes, D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        if (key.perDraw != 0)
        {
            const UINT cbvCount = gbuffer ? kUrpGBufferCbvCount : kUrpCbvCount;
            for (UINT reg = 0; reg < cbvCount; ++reg)
            {
                const UINT i = gbuffer ? kUrpGBufferCbvs[reg] : reg;
                if (!kUrpCbvs[i].perDraw)
                    continue;
                const D3D12_CONSTANT_BUFFER_VIEW_DESC cbv{key.perDraw, (kUrpCbvs[i].size + 255u) & ~255u};
                g.device->CreateConstantBufferView(&cbv, {dst.ptr + SIZE_T(kSlotUrpCbvBase + reg) * g.srvIncrement});
            }
        }
    }
    D3D12_GPU_DESCRIPTOR_HANDLE table = g.srvHeap->GetGPUDescriptorHandleForHeapStart();
    table.ptr += UINT64(tableSlot) * kSlotDescriptors * g.srvIncrement;
    return table;
}

// ---------------------------------------------------------------------------
// Meshlet 드로우
// ---------------------------------------------------------------------------

// 드로우의 타깃 (DrawScratch::targets 의 번호). 바로 앞 드로우와 같으면 다시 찾지 않는다. false = 그릴 수 없다
bool ResolveDrawTargets(const MeshletDrawParams* p, UINT& index)
{
    const bool shadowPass = p->passKind == kPassShadow; // 색 버퍼를 넘기지 않는다 (깊이 전용 타깃)
    const uint32_t snorm = p->drawFlags & kDrawFlagColorSNorm;
    void* color = shadowPass ? nullptr : p->colorBuffer;
    auto& all = scratch.targets;
    if (!all.empty())
    {
        const DrawTargets& last = all.back();
        if (last.passKind == p->passKind && last.colorBuffer == color && last.depthBuffer == p->depthBuffer && last.colorBuffer1 == p->colorBuffer1 &&
            last.colorSRGB == p->colorSRGB && last.snorm == snorm)
        {
            index = UINT(all.size() - 1);
            return last.valid;
        }
    }
    index = UINT(all.size());
    DrawTargets& d = all.emplace_back();
    d.passKind = p->passKind;
    d.colorBuffer = color;
    d.depthBuffer = p->depthBuffer;
    d.colorBuffer1 = p->colorBuffer1;
    d.colorSRGB = p->colorSRGB;
    d.snorm = snorm;
    if (!(p->passKind == kPassGBuffer ? ResolveGBufferTargets(*static_cast<const GBufferParams*>(p->colorBuffer1), p->depthBuffer, d.t)
                                      : ResolveTargets(color, p->depthBuffer, p->colorSRGB != 0, d.t, snorm != 0)))
        return false;
    if (p->passKind == kPassMotion && !d.t.depth)
    {
        // 깊이 테스트 없이 그리면 가려진 meshlet 의 모션 벡터가 앞 물체 픽셀을 덮는다 → 그리지 않는다
        SetError("Motion vector pass needs a depth buffer matching the motion vector target (size/MSAA) - skipped");
        return false;
    }
    if (p->passKind == kPassDepthNormals)
    {
        if (!d.t.depth)
        {
            // 깊이 없이 노멀만 쓰면 가려진 면의 노멀이 남는다 → 그리지 않는다
            SetError("SSAO prepass needs a depth buffer matching the normals target (size/MSAA) - skipped");
            return false;
        }
        // 프리패스의 두 번째 타깃 = URP 렌더링 레이어 텍스처 (2026-12-02 데칼 레이어). 맞지 않으면 노멀 / 깊이만 쓴다
        ResolveSecondTarget(p->colorBuffer1, d.t);
    }
    d.valid = true;
    return true;
}

// 드로우 하나를 검사하고 바인딩할 것을 모두 정한다 (상수 / 테이블을 슬롯에 쓰지만 커맨드 리스트에는 기록하지 않는다). false = 그릴 것이 없다.
// d.p / d.prepared / d.prep 은 부르는 쪽이 채운다
bool ResolveDraw(DrawEvent& e, MeshletDraw& d)
{
    CpuTimer timer(kCpuDrawLookup);
    const MeshletDrawParams* p = d.p;
    const bool prepared = d.prepared;
    const bool shadowPass = p->passKind == kPassShadow;
    // SSAO 프리패스: 깊이는 필수, 노멀 (색) 타깃은 선택 (SSAO 소스 = 깊이면 없음)
    const bool depthNormalsPass = p->passKind == kPassDepthNormals;
    // G 버퍼: 타깃은 colorBuffer 가 아니라 GBufferParams (colorBuffer1 칸) 로 받는다. 깊이는 필수
    const bool gbufferPass = p->passKind == kPassGBuffer;
    const bool motionPass = p->passKind == kPassMotion;
    const bool colorPass = p->passKind == kPassColor;
    const GBufferParams* gbuffer = gbufferPass ? static_cast<const GBufferParams*>(p->colorBuffer1) : nullptr;
    if (p->dispatchGroups == 0 || (shadowPass || depthNormalsPass || gbufferPass ? !p->depthBuffer : !p->colorBuffer))
        return false;
    if (gbufferPass && !gbuffer)
    {
        SetError("G-buffer pass without GBufferParams");
        return false;
    }
    const bool gbufferTest = gbufferPass && (gbuffer->flags & kGBufferTestPattern) != 0;
    for (UINT i = 0; i < kMeshletSrvCount; ++i)
    {
        if (!p->buffers[i])
        {
            SetError("Meshlet buffer %u is null", i);
            return false;
        }
    }

    // ---- GPU 인스턴싱 검증 ----
    const uint32_t mode = p->instancingMode <= kInstancingIndirect ? p->instancingMode : kInstancingOff;
    // 인스턴스 버퍼: 플러그인 동적 버퍼 핸들 (7번, Unity 상태 추적 밖 — 명시적 배리어) 또는 Unity GraphicsBuffer 리소스
    d.pluginInstances = mode != kInstancingOff && (p->drawFlags & kDrawFlagInstanceHandle) != 0;
    bool instancesEverTinted = true; // Unity GraphicsBuffer 인스턴스 (핸들 아님) 는 틴트를 모른다 → 번호 있는 PSO
    if (d.pluginInstances)
    {
        const int handle = int(reinterpret_cast<intptr_t>(p->instances));
        if (!e.instances || handle != e.instanceHandle)
        {
            e.instanceHandle = handle;
            e.instances = FindInstanceBuffer(handle, e.instanceCapacity, e.instancesNotUploaded, &e.instancesEverTinted);
        }
        if (!e.instances)
        {
            if (!e.instancesNotUploaded)
                SetError("Instance buffer handle %d not found", handle);
            return false;
        }
        if (UINT64(p->constants[kConstInstanceOffset]) + p->instanceCount > e.instanceCapacity)
        {
            SetError("Instance range out of bounds (%u+%u, capacity %u)", p->constants[kConstInstanceOffset], p->instanceCount, e.instanceCapacity);
            return false;
        }
        // 핸들의 버퍼는 이벤트 (업로드 / 해제) 에서만 바뀌고 옛것은 프레임 펜스까지 남는다 → 이 이벤트 동안은 포인터만 들고 있어도 된다
        d.instances = e.instances.Get();
        instancesEverTinted = e.instancesEverTinted;
    }
    else if (mode != kInstancingOff)
        d.instances = static_cast<ID3D12Resource*>(p->instances);
    if (mode != kInstancingOff && (!d.instances || p->instanceCount == 0))
    {
        if (!d.instances)
            SetError("Instance buffer is null");
        return false;
    }
    d.dispatchY = mode == kInstancingOff ? 1u : p->instanceCount; // Indirect 는 실제 Y ≤ instanceCount
    if (p->dispatchGroups > kMaxDispatchDim || d.dispatchY > kMaxDispatchDim || UINT64(p->dispatchGroups) * d.dispatchY > kMaxDispatchGroups)
    {
        SetError("DispatchMesh limit exceeded (%u groups x %u instances) - skipping draw", p->dispatchGroups, d.dispatchY);
        return false;
    }
    const bool asDirect = (e.dbg & kDbgIndirectAsDirect) != 0 && mode == kInstancingIndirect;
    // 보류 meshlet 목록의 2차 드로우: 인스턴스 / 청크 목록 대신 1차가 채운 목록을 ExecuteIndirect 한다 (모든 인스턴싱 모드 공통)
    const uint32_t hizRequest = shadowPass ? kHiZModeNone : p->hizMode & kHiZModeMask;
    const uint32_t hizListId = p->hizMode >> kHiZListIdShift;
    d.listDraw = hizRequest == kHiZModeList;
    d.indirect = mode == kInstancingIndirect && !asDirect && !d.listDraw;
    std::memcpy(d.consts, p->constants, sizeof(d.consts));
    if (asDirect)
        d.consts[kConstFlags] &= ~kShaderFlagIndirect; // AS 가 Direct 경로 (instanceOffset + Y, AS 인스턴스 컬링)
    d.cullFlags = p->cullFlags | ((e.dbg & kDbgCullEveryDraw) != 0 ? kCullFlagRunCull : 0u);
    const uint32_t instanceOffset = p->constants[kConstInstanceOffset];
    const uint32_t cullBatch = p->constants[kConstCullBatch];
    const State::BindingLayout& L = *e.L;
    UINT cullCapacity = 0, workCapacity = 0;
    if (d.indirect && prepared)
    {
        if (!d.prep.arena)
            return false;
        d.cull = d.prep.arena->resource.Get();
        workCapacity = d.prep.workCapacity;
    }
    else if (d.indirect)
    {
        if (!g.dispatchMeshSig || !L.cullPso || !g.argsBuffer)
        {
            SetError("Indirect instancing unavailable on this device");
            return false;
        }
        bool released = false;
        d.cullHolder = FindCullBuffer(p->cullHandle, cullCapacity, workCapacity, released);
        d.cull = d.cullHolder.Get();
        if (!d.cull)
        {
            if (!released)
                SetError("Cull buffer handle %u not found", p->cullHandle);
            return false;
        }
        if (cullBatch >= kCullBatches || UINT64(instanceOffset) + p->instanceCount > cullCapacity)
        {
            SetError("Cull buffer range out of bounds (batch %u, instances %u+%u, capacity %u)", cullBatch, instanceOffset, p->instanceCount, cullCapacity);
            return false;
        }
    }

    // ---- HiZ 오클루전 (2026-11-27): 색 / G 버퍼 / 모션 벡터 패스 ----
    HiZUse ownHiz;
    HiZUse& hiz = prepared ? d.prep.hiz : ownHiz;
    if (prepared)
    {
        d.hizRegion = d.prep.region;
        d.hizList = d.prep.list ? d.prep.list->resource.Get() : nullptr;
        if (d.listDraw && !d.hizList)
            return false;
    }
    else
    {
        const bool lists = L.hizListArgsPso && g.dispatchMeshSig;
        if (!ResolveHiZ(p, hizRequest, d.indirect, lists, hiz))
            return false;
        if (d.listDraw || hizRequest == kHiZModePost)
        {
            std::lock_guard<std::mutex> lock(g.hizMutex);
            auto it = g.hizs.find(int(p->hizHandle));
            const bool sharedMain = it != g.hizs.end() && it->second.preparedSeq == p->hizSeq; // 1차를 모아서 준비했다
            if (!d.listDraw)
            {
                if (sharedMain)
                {
                    SetError("Deferred instances were prepared but the second pass was not - skipping draw");
                    return false;
                }
            }
            else
            {
                if (it == g.hizs.end() || !lists)
                    return false;
                State::HiZ& h = it->second;
                auto shared = h.preparedLists.find(hizListId);
                auto own = h.listRegions.find(hizListId);
                if (sharedMain && shared != h.preparedLists.end())
                {
                    d.hizHolder = shared->second.arena->resource;
                    d.hizRegion = shared->second.region;
                    d.hizListShared = true;
                }
                else if (h.listSeq == p->hizSeq && own != h.listRegions.end())
                {
                    d.hizHolder = h.list;
                    d.hizRegion = own->second;
                }
                else
                    return false; // 1차가 보류 없이 그렸다
            }
        }
    }

    d.statsSlot = p->statsSlot < kStatsSlots ? p->statsSlot : 0;
    d.statsBegin = d.statsSlot != 0 && (p->statsFlags & kStatsBegin) != 0;
    d.statsEnd = d.statsSlot != 0 && (p->statsFlags & kStatsEnd) != 0;

    if (!ResolveDrawTargets(p, d.targets))
        return false;
    const Targets& t = scratch.targets[d.targets].t;
    // 그림자 받기 (색 패스): C# 블록의 섀도맵 렌더 버퍼 → 리소스. 해석 실패 시 받지 않음 (b2 cascadeCount = 0)
    const ShadowReceiverParams* receiver = colorPass && (p->drawFlags & kDrawFlagReceiveShadows) != 0
        ? static_cast<const ShadowReceiverParams*>(p->shadowReceiver) : nullptr;
    ID3D12Resource* shadowMap = nullptr;
    if (receiver && receiver->shadowMap)
    {
        if (receiver->shadowMap != e.shadowBuffer)
        {
            e.shadowBuffer = receiver->shadowMap;
            e.shadowMap = g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(receiver->shadowMap));
        }
        shadowMap = e.shadowMap;
    }
    if (receiver && !shadowMap)
        SetError("Shadow map render buffer could not be resolved - drawing without received shadows");
    // URP Lit (색 패스 / 머티리얼 G 버퍼 패스): 카메라 스냅샷 + UnityPerDraw 가 있어야 한다. 없으면 색 패스는 기존 근사 PS 로, G 버퍼 패스는 그리지 않는다
    const bool wantsUrp = (colorPass && (p->drawFlags & kDrawFlagUrpLit) != 0) || (gbufferPass && !gbufferTest);
    const UrpFrameParams* urp = wantsUrp && p->urpPerDraw ? static_cast<const UrpFrameParams*>(p->urpFrame) : nullptr;
    const bool urpLit = urp && urp->snapshot;
    if (wantsUrp && !urpLit)
    {
        if (gbufferPass)
        {
            SetError("G-buffer draw without URP snapshot / UnityPerDraw - skipped");
            return false;
        }
        SetError("URP Lit draw without snapshot / UnityPerDraw - drawing with the approximate Lit shader");
    }
    const bool urpSpec = urpLit && (p->drawFlags & kDrawFlagUrpSpecular) != 0;
    const PipelineKind kind = shadowPass ? (p->alphaTest ? PipelineKind::MeshletShadowAlphaTest : PipelineKind::MeshletShadow)
                            : motionPass ? (p->alphaTest ? PipelineKind::MeshletMotionAlphaTest : PipelineKind::MeshletMotion)
                            : depthNormalsPass ? (p->alphaTest ? PipelineKind::MeshletDepthNormalsAlphaTest : PipelineKind::MeshletDepthNormals)
                            : gbufferTest ? PipelineKind::MeshletGBufferTest
                            : gbufferPass ? (urpSpec ? (p->alphaTest ? PipelineKind::MeshletUrpGBufferSpecAlphaTest : PipelineKind::MeshletUrpGBufferSpec)
                                                     : (p->alphaTest ? PipelineKind::MeshletUrpGBufferAlphaTest : PipelineKind::MeshletUrpGBuffer))
                            : urpLit     ? (urpSpec ? (p->alphaTest ? PipelineKind::MeshletUrpLitSpecAlphaTest : PipelineKind::MeshletUrpLitSpec)
                                                    : (p->alphaTest ? PipelineKind::MeshletUrpLitAlphaTest : PipelineKind::MeshletUrpLit))
                                         : (p->alphaTest ? PipelineKind::MeshletAlphaTest : PipelineKind::Meshlet);
    // 알파 투 커버리지 (URP Lit 색 패스의 AlphaToMask): 알파 클립 + 머티리얼이 켬 + MSAA 타깃일 때만. 셰이더에는 materialFlags 로 알린다
    const bool alphaToCoverage = colorPass && urpLit && p->alphaTest && (p->drawFlags & kDrawFlagAlphaToCoverage) != 0 && t.samples > 1;
    const int diag = e.perfDiag;
    // 출력 구성 비교 (11..15) 는 셰이더를 바꾸지 않고 아래 noIds / lean / 64 선언 / noFade / noTangent 만 바꾼다 (모든 패스)
    const int perfDiag = colorPass && diag < kPerfDiagNoLean ? diag : kPerfDiagNone;
    // 번호 없는 PSO (2026-12-03): C# 이 PS 가 번호를 안 쓴다고 했고, 인스턴스 틴트가 없다 (인스턴싱 끔 또는 틴트를 쓴 적 없는 플러그인 버퍼)
    const bool noIds = (p->drawFlags & kDrawFlagNoIds) != 0 && (mode == kInstancingOff || !instancesEverTinted) && diag != kPerfDiagForceIds;
    // PS 가 읽지 않는 출력 빼기 (HMS_LEAN, 2 단계) — 해당 종류는 GetPipeline 이 가린다. 그림자 / 모션 64 선언도 2 단계
    const bool shadowOrMotion = shadowPass || motionPass;
    const bool lean = diag != kPerfDiagNoLean && !(shadowOrMotion && diag == kPerfDiagShadowMotionOld);
    const bool smallMeshlets = (p->drawFlags & kDrawFlagSmallMeshlets) != 0 &&
                               !(shadowOrMotion && (diag == kPerfDiagShadowMotion128 || diag == kPerfDiagShadowMotionOld));
    const bool fullVertex = (p->drawFlags & kDrawFlagPackedVertices) == 0;
    // 남는 출력 더 빼기 (2026-12-26): 크로스페이드가 꺼진 알파 테스트 PSO, 탄젠트 없는 색 / G 버퍼 / 깊이-노멀. 깊이 전용 (PS 없음) 은 머티리얼과 관계없이 탄젠트가 필요 없다
    const bool noFade = p->alphaTest && (p->drawFlags & kDrawFlagNoLodFade) != 0 && diag != kPerfDiagKeepOutputs;
    const bool depthOnly = kind == PipelineKind::MeshletDepthNormals && t.rtvFormat == DXGI_FORMAT_UNKNOWN;
    const bool noTangent = (depthOnly || (p->drawFlags & kDrawFlagNoTangent) != 0) && diag != kPerfDiagKeepOutputs && diag != kPerfDiagKeepTangent;
    timer.Next(kCpuDrawPipeline);
    {
        // 레이아웃 / 진단 변형은 이벤트 안에서 같다
        const PipelineKey key{uint32_t(kind), d.targets, p->reversedZ, p->rasterCull, colorPass || shadowPass ? p->blendState : 0u,
                              (alphaToCoverage ? 1u : 0u) | (smallMeshlets ? 2u : 0u) | (noIds ? 4u : 0u) | (lean ? 8u : 0u) | (fullVertex ? 16u : 0u) |
                                  (noFade ? 32u : 0u) | (noTangent ? 64u : 0u)};
        auto& known = scratch.pipelines;
        auto it = std::find_if(known.begin(), known.end(), [&](const auto& entry) { return entry.first == key; });
        if (it == known.end())
        {
            ID3D12PipelineState* pso = GetPipeline(kind, t.rtvFormat, t.dsvFormat, t.samples, p->reversedZ, p->rasterCull, e.layout, alphaToCoverage, t.rtv1Format,
                                                   colorPass ? p->blendState : 0u, perfDiag, smallMeshlets, noIds, lean, fullVertex,
                                                   shadowPass ? p->blendState : 0u, gbufferPass ? &t.gbufferState : nullptr, noFade, noTangent);
            it = known.insert(known.end(), {key, pso});
        }
        d.pso = it->second;
    }
    if (!d.pso)
        return false;
    if (perfDiag == kPerfDiagTriStats) // 삼각형 분류: 뷰포트 = 타깃 전체 (진단 테스트는 뷰포트 사각형을 쓰지 않는다)
        d.consts[kConstSelectedMeshlet] = uint32_t(std::min<UINT64>(t.width, 0x3FFF)) | (uint32_t(std::min<UINT>(t.height, 0x3FFF)) << 14) |
                                          (std::min<uint32_t>(p->rasterCull, 2u) << 28);
    timer.Next(kCpuDrawTable);
    if (!AllocateSlot(d.slot, e.nextFence, e.completedFence))
        return false;

    // 슬롯에 DrawData + (Indirect) 인자 초기값 + 그림자 받기 상수 / UnityPerDraw 기록. 슬롯은 쓰기 결합 메모리라 읽으면 느리다 → DrawData 는 사본에서 고쳐 한 번에 쓴다
    uint8_t* slotData = g.drawDataMapped + size_t(d.slot) * kDrawDataSlotSize;
    alignas(16) uint8_t drawData[kDrawDataSize];
    std::memcpy(drawData, p->drawData, kDrawDataSize);
    if (alphaToCoverage)
    {
        uint32_t materialFlags;
        std::memcpy(&materialFlags, drawData + kDrawDataMaterialFlagsOffset, 4);
        materialFlags |= kMatAlphaToCoverage;
        std::memcpy(drawData + kDrawDataMaterialFlagsOffset, &materialFlags, 4);
    }
    // M8-4 LOD 청크 컬링: C# 이 요청 (LOD_FLAG_CHUNKS + 서브메시 청크 범위) → Indirect + 작업 영역이 충분하면 켜고 작업 영역 위치를 채운다.
    // 아니면 플래그를 지워 평평한 LOD 판정으로 (같은 결과, 느릴 뿐).
    const uint32_t chunkCount = d.indirect ? LodChunkCount(p) : 0;
    d.chunkMode = prepared ? d.indirect && workCapacity > 0
                           : chunkCount > 0 && L.chunkPso && L.chunkArgsPso && workCapacity > 0 && UINT64(p->instanceCount) * chunkCount <= workCapacity;
    d.workBase = prepared ? d.prep.args : kCullHeader + 2 * cullCapacity;
    const uint32_t cullListBase = prepared ? d.prep.listBase : kCullHeader + 2 * instanceOffset;
    std::memcpy(drawData + kDrawDataCullListBaseOffset, &cullListBase, 4);
    if (d.chunkMode)
    {
        std::memcpy(drawData + kDrawDataLodWorkBaseOffset, &d.workBase, 4);
        std::memcpy(drawData + kDrawDataLodWorkCapacityOffset, &workCapacity, 4);
    }
    else
    {
        uint32_t lodFlags;
        std::memcpy(&lodFlags, drawData + kDrawDataLodFlagsOffset, 4);
        lodFlags &= ~kLodFlagChunks;
        std::memcpy(drawData + kDrawDataLodFlagsOffset, &lodFlags, 4);
    }
    // 보류 meshlet 목록 자리 (1차): AS 그룹마다 항목 1개까지. 슬롯까지 받은 뒤 (여기부터는 반드시 그린다) 등록해야 2차가 채워지지 않은 영역을 읽지 않는다
    if (!prepared && (hiz.flags & kHiZDeferMeshlet) != 0)
    {
        std::lock_guard<std::mutex> lock(g.hizMutex);
        auto it = g.hizs.find(int(p->hizHandle));
        if (it == g.hizs.end() || !AcquireHiZList(it->second, p->hizSeq, hizListId, HiZListItems(p, d.chunkMode ? chunkCount : 0), d.hizHolder, d.hizRegion))
            DropHiZList(hiz, d.indirect);
    }
    if (!prepared)
        d.hizList = d.hizHolder.Get();
    WriteHiZDrawData(drawData, hiz);
    d.hizFlags = hiz.flags;
    std::memcpy(slotData, drawData, kDrawDataSize);
    if (d.indirect && !prepared && !d.chunkMode)
    {
        const D3D12_DISPATCH_MESH_ARGUMENTS init{p->dispatchGroups, 0, 1}; // Y 는 GPU 카운터로 덮어쓴다
        std::memcpy(slotData + kArgsInitOffset, &init, sizeof(init));
    }
    d.drawData = g.drawDataRing->GetGPUVirtualAddress() + UINT64(d.slot) * kDrawDataSlotSize;

    // SRV / CBV 테이블
    if (g.templateCursor + kTemplateMaxPerDraw > kTemplateDescriptors)
        ResetTables();
    const MaterialTable& material = FindMaterialTable(p, fullVertex);
    const CameraTable& camera = FindCameraTable(urpLit ? urp : nullptr, urpLit && gbufferPass, shadowMap);
    std::memcpy(d.buffers, material.buffers, sizeof(d.buffers));
    if (d.instances && !d.pluginInstances)
        Track(d.instances);
    if (urpLit && p->urpPerDraw != e.urpPerDraw)
    {
        std::memcpy(slotData + kUrpPerDrawOffset, p->urpPerDraw, kUrpPerDrawSize);
        e.urpPerDraw = p->urpPerDraw;
        e.urpPerDrawVA = d.drawData + kUrpPerDrawOffset;
    }
    TableKey key{};
    key.material = material.first;
    key.camera = camera.first;
    key.instances = BufferTemplate(d.instances, kInstanceStride);
    key.cullIn = BufferTemplate(d.CullIn(), kCullStride);
    key.hiz = BufferTemplate(hiz.texture.Get(), 0); // HiZ 판정이 없으면 null SRV (셰이더가 읽지 않음). 텍스처는 늘 kHiZRestState
    key.perDraw = urpLit ? e.urpPerDrawVA : 0;
    d.table = WriteDrawTable(key, gbufferPass, d.slot);

    // b2: URP PS 는 스냅샷의 URP $Globals, 아니면 그림자 받기 상수 (받지 않으면 cascadeCount 0 — 셰이더가 첫 uint 만 읽고 1 을 돌려준다)
    if (urpLit)
        d.receiver = camera.globals;
    else if (camera.shadowBound)
    {
        if (receiver != e.receiver)
        {
            std::memcpy(slotData + kShadowReceiverOffset, receiver->cbv, kShadowReceiverCbvSize);
            e.receiver = receiver;
            e.receiverVA = d.drawData + kShadowReceiverOffset;
        }
        d.receiver = e.receiverVA;
    }
    else
    {
        if (e.noReceiverVA == 0)
        {
            std::memset(slotData + kShadowReceiverOffset, 0, 16); // cascadeCount, receiverFlags, pad
            e.noReceiverVA = d.drawData + kShadowReceiverOffset;
        }
        d.receiver = e.noReceiverVA;
    }

    // 보류 meshlet 목록 영역 (HizListBase / HizListCapacity): 컬링 CS 만 쓰는 상수 두 칸. 1차는 컬링 CS 가 먼저 원래 값을 읽으므로 그래픽스에만 넣는다 (RecordDraw)
    if (d.listDraw)
    {
        d.consts[kConstCullBatch] = d.hizRegion.base;
        d.consts[kConstInstanceCount] = d.hizRegion.capacity;
    }
    return true;
}

// 커맨드 리스트에 지금 묶여 있는 그래픽스 상태 (RecordDraw 가 바뀐 것만 다시 묶는다)
struct GraphicsBindings
{
    bool rootSignature = false;
    ID3D12PipelineState* pso = nullptr;
    UINT64 table = 0;
    D3D12_GPU_VIRTUAL_ADDRESS srvs[kTableSrvCount] = {};
    D3D12_GPU_VIRTUAL_ADDRESS stats = 0, receiver = 0, cullOut = 0;
};

// 드로우 하나를 기록한다. 타깃 / 뷰포트 / 힙은 묶여 있다
void RecordDraw(const DrawEvent& e, const MeshletDraw& d, GraphicsBindings& bound)
{
    ID3D12GraphicsCommandList6* cl = e.cl;
    const MeshletDrawParams* p = d.p;
    const State::BindingLayout& L = *e.L;
    const uint32_t dbg = e.dbg;
    const bool prepared = d.prepared, indirect = d.indirect, listDraw = d.listDraw, chunkMode = d.chunkMode;
    const uint32_t hizFlags = d.hizFlags;

    // 플러그인 소유 버퍼 (통계 / 컬링 / args) 는 Unity 상태 추적에 넣지 않는다. 이벤트마다 COMMON → ... → COMMON:
    // 버퍼는 ExecuteCommandLists 후 COMMON 으로 decay 하므로, 이벤트 시작 상태가 항상 COMMON 으로 확정된다.
    // 통계를 안 모으는 드로우 (기본): 셰이더가 u0 에 접근하지 않으므로 전환하지 않는 더미를 묶는다. 드로우마다 통계 버퍼를 COMMON ↔ UAV 로
    // 바꾸면 GPU 가 앞 드로우의 셰이더가 끝나기를 기다린다 (2026-12-24). 더미는 첫 드로우에서 COMMON → UAV 로 암시적으로 승격된다
    const UINT statsSlot = d.statsSlot;
    const bool statsBound = statsSlot != 0 || (dbg & kDbgDrawBarriers) != 0;
    ID3D12Resource* statsRes = statsBound ? g.statsBuffer.Get() : g.statsDummy.Get();
    auto barrier = [&](ID3D12Resource* res, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = res;
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = before;
        b.Transition.StateAfter = after;
        cl->ResourceBarrier(1, &b);
    };
    auto uavBarrier = [&](ID3D12Resource* res) {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        b.UAV.pResource = res;
        cl->ResourceBarrier(1, &b);
    };
    auto transition = [&](D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) { barrier(statsRes, before, after); };
    if (d.statsBegin && !d.prep.statsBegun)
    {
        transition(D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
        cl->CopyBufferRegion(statsRes, UINT64(statsSlot) * kStatsSlotBytes, g.statsZero.Get(), 0, kStatsSlotBytes);
        transition(D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    }
    else if (statsBound)
        transition(D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    // 플러그인 인스턴스 버퍼: 컬링 CS (컴퓨트) / AS / MS / PS(틴트) 가 읽기만 하므로 전환하지 않는다. COMMON 에서 암시적으로 승격되거나,
    // 이번 프레임에 업로드했으면 InstanceEvent 가 이미 읽기 상태로 바꿔 두었다. 드로우마다 전환하면 통계 버퍼와 같은 이유로 느리다 (2026-12-24)
    const bool instanceBarriers = d.pluginInstances && (dbg & kDbgDrawBarriers) != 0;
    if (instanceBarriers)
        barrier(d.instances, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE);

    const D3D12_GPU_VIRTUAL_ADDRESS statsVA = statsRes->GetGPUVirtualAddress() + UINT64(statsSlot) * kStatsSlotBytes;
    ID3D12Resource* args = g.argsBuffer.Get();
    ID3D12Resource* cull = d.cull;
    ID3D12Resource* hizList = d.hizList;
    ID3D12Resource* cullIn = d.CullIn();
    // 레이아웃이 루트 SRV 로 두는 레지스터의 GPU 주소 (없는 인스턴스/컬링 버퍼는 접근하지 않으므로 아무 유효한 버퍼로 채운다)
    auto rootSrvVA = [&](UINT reg) {
        if (reg < kMeshletSrvCount)
            return d.buffers[reg];
        ID3D12Resource* r = reg == kTableInstances ? d.instances : reg == kTableCullIn ? cullIn : reg == kTableLod ? static_cast<ID3D12Resource*>(p->lods) : nullptr;
        return r ? r->GetGPUVirtualAddress() : d.buffers[0];
    };
    const UINT64 hizListOffset = UINT64(d.hizRegion.base) * 4;
    // 컴퓨트 (컬링 CS 들) 바인딩: 그래픽스와 같은 루트 시그니처 / 테이블 / 상수
    bool computeBound = false;
    auto bindCompute = [&](D3D12_GPU_VIRTUAL_ADDRESS cullOutVA) {
        if (computeBound)
            return;
        computeBound = true;
        cl->SetComputeRootSignature(L.computeRootSignature.Get());
        cl->SetComputeRoot32BitConstants(kRootConstants, kMeshletConstantCount, d.consts, 0);
        cl->SetComputeRootDescriptorTable(kRootTable, d.table); // CS 는 t10 (인스턴스) / t16 (LOD) 만 읽는다. t11 은 이 동안 UAV 상태지만 접근하지 않음
        for (UINT reg = 0; reg < kTableSrvCount; ++reg)
            if (L.srvParam[reg] != kNoRootParam)
                cl->SetComputeRootShaderResourceView(L.srvParam[reg], rootSrvVA(reg));
        cl->SetComputeRootConstantBufferView(kRootDrawData, d.drawData);
        cl->SetComputeRootConstantBufferView(kRootShadowReceiver, d.receiver); // CS 는 사용 안 함 (유효한 주소로만 채움)
        cl->SetComputeRootUnorderedAccessView(kRootStats, statsVA);
        cl->SetComputeRootUnorderedAccessView(kRootCullOut, cullOutVA);
    };
    auto globalBarrier = [&]() {
        D3D12_RESOURCE_BARRIER gb[2]{};
        gb[0].Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
        gb[1].Type = D3D12_RESOURCE_BARRIER_TYPE_ALIASING;
        cl->ResourceBarrier(2, gb);
    };
    if ((dbg & kDbgGlobalBarrier) != 0)
        globalBarrier();
    if ((dbg & kDbgDummyCompute) != 0 && !indirect)
    {
        bindCompute(statsVA);
        computeBound = false; // 2차 목록의 인자 CS 는 다시 묶는다 (u1 이 다르다)
        if (L.cullPso)
            cl->SetPipelineState(L.cullPso.Get());
        bound = GraphicsBindings{};
    }
    if (indirect && !prepared)
    {
        // (1) 배치의 첫 서브메시: 인스턴스 컬링 CS → 컬링 버퍼에 보이는 인스턴스 목록 + 카운터
        // (청크 모드면 같은 복사 단계에서 청크 작업 개수도 0 으로, HiZ 1차면 보류 카운터도 0 으로 — HiZ 가 무효라도 2차가 빈 목록을 읽게)
        const uint32_t cullBatch = p->constants[kConstCullBatch];
        D3D12_RESOURCE_STATES cullState = D3D12_RESOURCE_STATE_COMMON;
        if ((d.cullFlags & kCullFlagRunCull) != 0)
        {
            barrier(cull, cullState, D3D12_RESOURCE_STATE_COPY_DEST);
            cl->CopyBufferRegion(cull, UINT64(cullBatch) * 4, g.statsZero.Get(), 0, 4); // 카운터 = 0
            if (p->passKind != kPassShadow && (p->hizMode & kHiZModeMask) == kHiZModeMain)
                cl->CopyBufferRegion(cull, UINT64(kCullBatches + cullBatch) * 4, g.statsZero.Get(), 0, 4);
            if (chunkMode)
                cl->CopyBufferRegion(cull, UINT64(d.workBase + 3) * 4, g.statsZero.Get(), 0, 4);
            barrier(cull, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            bindCompute(cull->GetGPUVirtualAddress());
            cl->SetPipelineState(L.cullPso.Get());
            cl->Dispatch((p->instanceCount + kCullGroupSize - 1) / kCullGroupSize, 1, 1);
            cullState = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
        }
        else if (chunkMode)
        {
            barrier(cull, cullState, D3D12_RESOURCE_STATE_COPY_DEST);
            cl->CopyBufferRegion(cull, UINT64(d.workBase + 3) * 4, g.statsZero.Get(), 0, 4);
            barrier(cull, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
            cullState = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
        }

        if (chunkMode)
        {
            // (2c) M8-4: (보이는 인스턴스 × 서브메시 청크) 를 LOD 로 걸러 작업 목록에 압축 → 인자 CS → 작업마다 AS 그룹 1개
            bindCompute(cull->GetGPUVirtualAddress());
            if (cullState == D3D12_RESOURCE_STATE_UNORDERED_ACCESS && (d.cullFlags & kCullFlagRunCull) != 0)
                uavBarrier(cull); // 인스턴스 목록 / 개수 → 청크 CS
            // 그룹 1개 = 인스턴스 슬롯 1개 (보이지 않는 슬롯은 바로 나감). 배치의 인스턴스 수 ≤ 65535 (C# 배치 분할)
            const UINT gx = std::min<UINT>(p->instanceCount, kMaxDispatchDim);
            const UINT gy = (p->instanceCount + kMaxDispatchDim - 1) / kMaxDispatchDim;
            cl->SetPipelineState(L.chunkPso.Get());
            cl->Dispatch(gx, gy, 1);
            uavBarrier(cull);
            cl->SetPipelineState(L.chunkArgsPso.Get());
            cl->Dispatch(1, 1, 1);
            barrier(cull, D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
                    D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        }
        else
        {
            barrier(cull, cullState, D3D12_RESOURCE_STATE_COPY_SOURCE);
            // (2) args = {meshletGroups (슬롯 초기값), 보이는 인스턴스 수 (카운터), 1}. 겹치지 않는 복사 3개 (복사 간 WAW 회피)
            const UINT64 argsOffset = UINT64(d.slot) * kArgsSlotSize;
            const UINT64 initOffset = UINT64(d.slot) * kDrawDataSlotSize + kArgsInitOffset;
            barrier(args, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
            cl->CopyBufferRegion(args, argsOffset + 0, g.drawDataRing.Get(), initOffset + 0, 4);
            cl->CopyBufferRegion(args, argsOffset + 4, cull, UINT64(cullBatch) * 4, 4);
            cl->CopyBufferRegion(args, argsOffset + 8, g.drawDataRing.Get(), initOffset + 8, 4);
            barrier(args, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT);
            barrier(cull, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        }
    }

    constexpr D3D12_RESOURCE_STATES kListReadState = D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    if (prepared)
    {
        // 목록도 이미 0 으로 지웠거나 (1차) 인자까지 만들었다 (2차)
    }
    else if ((hizFlags & kHiZDeferMeshlet) != 0)
    {
        // 1차: 보류 meshlet 개수 = 0 → AS 가 채운다
        barrier(hizList, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
        cl->CopyBufferRegion(hizList, hizListOffset, g.statsZero.Get(), 0, kHiZListHeader * 4);
        barrier(hizList, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    }
    else if (listDraw)
    {
        // 2차: 보류 meshlet 개수 → 인자
        if (d.hizListShared)
            uavBarrier(hizList); // 모아서 준비한 1차의 목록은 UAV 상태로 남아 있다
        else
            barrier(hizList, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        bindCompute(hizList->GetGPUVirtualAddress());
        cl->SetPipelineState(L.hizListArgsPso.Get());
        cl->Dispatch(1, 1, 1);
        barrier(hizList, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, kListReadState);
    }
    // 드로우 사이에서 버퍼 내용이나 PSO 가 바뀌었다 → 모두 다시 묶는다 (정적 데이터로 선언한 테이블 / 루트 뷰는 내용이 정해진 뒤에 묶어야 한다)
    if (!prepared && (indirect || listDraw || (hizFlags & kHiZDeferMeshlet) != 0))
        bound = GraphicsBindings{};

    if (!bound.rootSignature)
    {
        cl->SetGraphicsRootSignature(L.rootSignature.Get());
        bound.rootSignature = true;
    }
    if (bound.pso != d.pso)
        cl->SetPipelineState(bound.pso = d.pso);
    if ((hizFlags & kHiZDeferMeshlet) != 0)
    {
        uint32_t consts[kMeshletConstantCount];
        std::memcpy(consts, d.consts, sizeof(consts));
        consts[kConstCullBatch] = d.hizRegion.base;
        consts[kConstInstanceCount] = d.hizRegion.capacity;
        cl->SetGraphicsRoot32BitConstants(kRootConstants, kMeshletConstantCount, consts, 0);
    }
    else
        cl->SetGraphicsRoot32BitConstants(kRootConstants, kMeshletConstantCount, d.consts, 0);
    if (bound.table != d.table.ptr) // 인스턴싱/Indirect 가 꺼져 있으면 t10/t11 은 null SRV (접근 안 함)
    {
        cl->SetGraphicsRootDescriptorTable(kRootTable, d.table);
        bound.table = d.table.ptr;
    }
    for (UINT reg = 0; reg < kTableSrvCount; ++reg)
    {
        if (L.srvParam[reg] == kNoRootParam)
            continue;
        const D3D12_GPU_VIRTUAL_ADDRESS va = rootSrvVA(reg);
        if (bound.srvs[reg] != va)
            cl->SetGraphicsRootShaderResourceView(L.srvParam[reg], bound.srvs[reg] = va);
    }
    if (bound.stats != statsVA)
        cl->SetGraphicsRootUnorderedAccessView(kRootStats, bound.stats = statsVA);
    cl->SetGraphicsRootConstantBufferView(kRootDrawData, d.drawData);
    if (bound.receiver != d.receiver)
        cl->SetGraphicsRootConstantBufferView(kRootShadowReceiver, bound.receiver = d.receiver);
    // 그래픽스의 u1 = 1차 AS 가 쓰는 보류 meshlet 목록. 아니면 사용 안 함 (유효한 주소로만 채움)
    const D3D12_GPU_VIRTUAL_ADDRESS cullOutVA = (hizFlags & kHiZDeferMeshlet) != 0 ? hizList->GetGPUVirtualAddress() : statsVA;
    if (bound.cullOut != cullOutVA)
        cl->SetGraphicsRootUnorderedAccessView(kRootCullOut, bound.cullOut = cullOutVA);
    if (listDraw)
        cl->ExecuteIndirect(g.dispatchMeshSig.Get(), 1, hizList, hizListOffset, nullptr, 0);
    else if (chunkMode || (indirect && prepared))
        cl->ExecuteIndirect(g.dispatchMeshSig.Get(), 1, cull, UINT64(d.workBase) * 4, nullptr, 0); // 인자 = 청크 인자 CS / CSPrepareArgs 결과
    else if (indirect)
        cl->ExecuteIndirect(g.dispatchMeshSig.Get(), 1, args, UINT64(d.slot) * kArgsSlotSize, nullptr, 0);
    else
        cl->DispatchMesh(p->dispatchGroups, d.dispatchY, 1);
    if (!prepared)
    {
        if (listDraw)
            barrier(hizList, kListReadState, d.hizListShared ? D3D12_RESOURCE_STATE_UNORDERED_ACCESS : D3D12_RESOURCE_STATE_COMMON);
        else if ((hizFlags & kHiZDeferMeshlet) != 0)
            barrier(hizList, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
        if (chunkMode)
            barrier(cull, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
        else if (indirect)
        {
            barrier(args, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT, D3D12_RESOURCE_STATE_COMMON);
            barrier(cull, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
        }
    }
    if (instanceBarriers)
        barrier(d.instances, D3D12_RESOURCE_STATE_ALL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
    if ((dbg & kDbgGlobalBarrier) != 0)
        globalBarrier();

    if (d.statsEnd)
    {
        // 누적이 끝난 슬롯을 readback 링으로 복사하고, 이 프레임 펜스가 지나면 C# 이 읽는다
        // 같은 프레임(펜스 값)에 같은 슬롯을 여러 번 복사하면 마지막 엔트리를 덮어쓴다 (프레임당 기록 1개).
        // 예전에는 매번 새 엔트리를 추가해, 한 프레임에 kStatsHistory 번 넘게 그리면 기록이 전부 미완료 프레임으로
        // 채워져 HMS_ReadStats 가 갱신되지 않았다.
        UINT entry;
        {
            std::lock_guard<std::mutex> lock(g.statsMutex);
            const UINT64 frameFence = g.d3d12->GetNextFrameFenceValue();
            auto& history = g.statsHistory[statsSlot];
            if (!history.empty() && history.back().fence == frameFence)
                entry = history.back().entry;
            else
            {
                entry = g.statsReadbackCursor;
                g.statsReadbackCursor = (entry + 1) % kStatsReadbackEntries;
                if (history.size() >= kStatsHistory)
                    history.erase(history.begin());
                history.push_back({entry, frameFence});
            }
        }
        transition(D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
        cl->CopyBufferRegion(g.statsReadback.Get(), UINT64(entry) * kStatsSlotBytes, statsRes, UINT64(statsSlot) * kStatsSlotBytes, kStatsSlotBytes);
        transition(D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_COMMON);
    }
    else if (statsBound)
        transition(D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
}

// 한 패스의 드로우들을 순서대로 그린다 (이벤트 하나 = 목록 하나, 예전 방식은 드로우 하나).
//   (1) 드로우마다 검사 + 상수 / 테이블 쓰기 → (2) 읽는 Unity 리소스의 상태를 한 번씩 요청 → (3) 기록 (바뀐 것만 다시 묶는다) → (4) 상태를 한 번씩 알린다
void DrawMeshletList(const MeshletDrawParams* const* params, size_t count)
{
    ComPtr<ID3D12GraphicsCommandList6> holder;
    DrawEvent e;
    e.cl = count > 0 ? AcquireCommandList(holder) : nullptr;
    if (!e.cl)
        return;
    e.nextFence = g.d3d12->GetNextFrameFenceValue();
    e.completedFence = CompletedFrameFence();
    e.dbg = g.debugFlags.load(std::memory_order_relaxed);
    e.layout = std::clamp(g.layout.load(std::memory_order_relaxed), 0, kLayoutCount - 1);
    e.perfDiag = std::clamp(g.perfDiag.load(std::memory_order_relaxed), 0, kPerfDiagCount - 1);
    e.L = &g.layouts[e.layout];
    if (g.tablesFence != e.nextFence)
    {
        g.tablesFence = e.nextFence;
        ResetTables();
    }
    ++scratch.event;
    scratch.tables.Clear();
    scratch.cameras.clear();
    scratch.targets.clear();
    scratch.pipelines.clear();
    scratch.trackedMap.Clear();
    scratch.tracked.clear();

    auto& draws = scratch.draws;
    draws.clear();
    draws.resize(count);
    {
        // 모아서 준비한 것을 꺼낸다 (한 번만)
        CpuTimer timer(kCpuDrawLookup);
        std::lock_guard<std::mutex> lock(g.cullMutex);
        for (size_t i = 0; i < count; ++i)
        {
            draws[i].p = params[i];
            draws[i].prepared = TakePrepared(params[i], e.nextFence, draws[i].prep);
        }
    }
    size_t used = 0;
    for (size_t i = 0; i < count; ++i)
    {
        if (!ResolveDraw(e, draws[i]))
            continue;
        if (used != i)
            draws[used] = std::move(draws[i]);
        ++used;
    }

    CpuTimer timer(kCpuDrawStates);
    for (const auto& [resource, state] : scratch.tracked)
        g.d3d12->RequestResourceState(resource, state);
    timer.Next(kCpuDrawRecord);
    for (size_t i = 0; i < used;)
    {
        const DrawTargets& targets = scratch.targets[draws[i].targets];
        BindTargets(e.cl, targets.t);
        if (targets.passKind == kPassGBuffer)
            e.cl->OMSetStencilRef(static_cast<const GBufferParams*>(targets.colorBuffer1)->stencilRef);
        {
            // UnityRHI HeapHook: 우리 힙 바인딩을 "플러그인 소유"로 표시 → 끝나면 Unity 힙 복원
            HeapHookScope hookScope(e.cl);
            // 테이블을 쓰는 첫 바인딩(컬링 CS 포함) 전에 우리 힙을 바인딩한다 (HeapHook 괄호 안).
            // 이벤트 후 Unity 가 자기 힙을 다시 바인딩한다 (ModifiesCommandBuffersState).
            ID3D12DescriptorHeap* heaps[] = {g.srvHeap.Get()};
            e.cl->SetDescriptorHeaps(1, heaps);
            GraphicsBindings bound;
            const MeshletDrawParams* view = nullptr; // 지금 뷰포트의 드로우
            const UINT current = draws[i].targets;
            for (; i < used && draws[i].targets == current; ++i)
            {
                const MeshletDrawParams* p = draws[i].p;
                if (!view || p->viewportX != view->viewportX || p->viewportY != view->viewportY || p->viewportWidth != view->viewportWidth ||
                    p->viewportHeight != view->viewportHeight)
                {
                    const uint32_t viewport[4] = {p->viewportX, p->viewportY, p->viewportWidth, p->viewportHeight};
                    SetViewport(e.cl, targets.t, viewport);
                    view = p;
                }
                RecordDraw(e, draws[i], bound);
            }
        }
        NotifyTargets(targets.t);
    }
    timer.Next(kCpuDrawNotify);
    for (const auto& [resource, state] : scratch.tracked)
        g.d3d12->NotifyResourceState(resource, state, false);
    g.meshletDrawCount.fetch_add(used, std::memory_order_relaxed);
    draws.clear(); // 준비한 버퍼들을 놓는다
}

// kEventList: 블록들을 순서대로 실행한다. 같은 종류가 이어진 블록은 한 묶음
void RunEventList(const EventBlock* block)
{
    auto& pointers = scratch.pointers;
    while (block)
    {
        const uint32_t kind = block->kind;
        pointers.clear();
        for (; block && block->kind == kind; block = block->next)
        {
            const uint64_t* items = block->Items();
            if (kind == kBlockUploads)
            {
                for (uint32_t i = 0; i + 1 < block->count; i += 2)
                {
                    const InstanceEventParams upload{kInstanceOpUpload, int32_t(items[i]), items[i + 1]};
                    InstanceEvent(&upload);
                }
            }
            else
                for (uint32_t i = 0; i < block->count; ++i)
                    pointers.push_back(reinterpret_cast<const MeshletDrawParams*>(uintptr_t(items[i])));
        }
        if (kind == kBlockDraws)
            DrawMeshletList(pointers.data(), pointers.size());
        else if (kind == kBlockPrepare)
            PrepareDraws(pointers.data(), pointers.size());
    }
}

// ---------------------------------------------------------------------------
// HiZ 빌드 (kEventHiZ, 2026-11-27). 카메라 깊이 (SRV, Unity 상태 NON_PIXEL_SHADER_RESOURCE 요청) → 플러그인 HiZ 텍스처 mip 피라미드.
// 슬롯 디스크립터: [0] 깊이 SRV, [1] null UAV, [2 + m] mip m UAV → mip m 디스패치의 UAV 테이블 = [1 + m] (u0 = 이전 mip, u1 = mip m).
// 텍스처는 크기가 바뀌면 새로 만들고 (옛것은 펜스 후 해제), 끝나면 viewProj / 크기 / 번호를 기록해 다음 드로우들이 쓴다.
// ---------------------------------------------------------------------------
void BuildHiZ(const HiZEventParams* e)
{
    if (!g.hizRootSignature || !g.hizDepthPso || !g.hizReducePso || !e->depthBuffer)
        return;
    ID3D12Resource* depth = g.d3d12->TextureFromRenderBuffer(static_cast<UnityRenderBuffer>(e->depthBuffer));
    if (!depth)
    {
        SetError("HiZ: depth render buffer could not be resolved");
        return;
    }
    const D3D12_RESOURCE_DESC dd = depth->GetDesc();
    const DXGI_FORMAT srvFormat = DepthSrvFormat(dd.Format);
    const UINT samples = dd.SampleDesc.Count;
    if (srvFormat == DXGI_FORMAT_UNKNOWN || dd.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || dd.DepthOrArraySize != 1 ||
        dd.Width > 65535 || dd.Height > 65535 || (samples > 1 && !g.hizDepthMsPso))
    {
        SetError("HiZ: unsupported depth (format %d, dimension %d, array %u, %llux%u, samples %u, relaxed casting %d) - occlusion culling skipped",
            int(dd.Format), int(dd.Dimension), unsigned(dd.DepthOrArraySize), (unsigned long long)dd.Width, dd.Height, samples, int(g.relaxedFormatCasting));
        return;
    }
    const UINT width = UINT(dd.Width), height = dd.Height;
    const UINT width0 = (width + 1) / 2, height0 = (height + 1) / 2; // mip L = max(1, mip0 >> L), 홀수 줄은 셰이더가 마지막 텍셀에 합친다
    UINT mips = 1;
    while ((std::max(width0, height0) >> (mips - 1)) > 1)
        ++mips;
    if (2 + mips > kSlotDescriptors)
        return;

    ComPtr<ID3D12Resource> tex;
    {
        std::lock_guard<std::mutex> lock(g.hizMutex);
        PurgeHiZReleases();
        auto it = g.hizs.find(e->handle);
        if (it == g.hizs.end())
            return; // 이미 해제된 핸들 (C# 이 해제하기 전에 기록된 이벤트)
        State::HiZ& h = it->second;
        if (!h.texture || h.width0 != width0 || h.height0 != height0)
        {
            D3D12_HEAP_PROPERTIES heap{D3D12_HEAP_TYPE_DEFAULT, D3D12_CPU_PAGE_PROPERTY_UNKNOWN, D3D12_MEMORY_POOL_UNKNOWN, 1, 1};
            D3D12_RESOURCE_DESC td{};
            td.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
            td.Width = width0;
            td.Height = height0;
            td.DepthOrArraySize = 1;
            td.MipLevels = UINT16(mips);
            td.Format = DXGI_FORMAT_R32_FLOAT;
            td.SampleDesc = {1, 0};
            td.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
            td.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
            ComPtr<ID3D12Resource> created;
            HRESULT hr = g.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &td, kHiZRestState,
                nullptr, IID_PPV_ARGS(&created));
            if (FAILED(hr))
            {
                SetError("HiZ texture creation failed (%ux%u, %u mips) hr=0x%08X", width0, height0, mips, unsigned(hr));
                return;
            }
            created->SetName(L"UnityMeshShader HiZ");
            if (h.texture) // 이번 프레임에 이미 기록된 1차 드로우가 읽을 수 있다 → 펜스 후 해제
                g.hizReleases.push_back({h.texture, g.d3d12->GetNextFrameFenceValue() + 2});
            h.texture = created;
            h.width0 = width0;
            h.height0 = height0;
            h.mips = mips;
            h.valid = false;
        }
        tex = h.texture;
    }

    ComPtr<ID3D12GraphicsCommandList6> holder;
    ID3D12GraphicsCommandList6* cl = AcquireCommandList(holder);
    UINT slot;
    if (!cl || !AllocateSlot(slot))
        return;
    const UINT firstDescriptor = slot * kSlotDescriptors;
    D3D12_CPU_DESCRIPTOR_HANDLE cpu = g.srvHeap->GetCPUDescriptorHandleForHeapStart();
    D3D12_GPU_DESCRIPTOR_HANDLE gpu = g.srvHeap->GetGPUDescriptorHandleForHeapStart();
    cpu.ptr += SIZE_T(firstDescriptor) * g.srvIncrement;
    gpu.ptr += UINT64(firstDescriptor) * g.srvIncrement;
    auto cpuAt = [&](UINT i) { return D3D12_CPU_DESCRIPTOR_HANDLE{cpu.ptr + SIZE_T(i) * g.srvIncrement}; };
    auto gpuAt = [&](UINT i) { return D3D12_GPU_DESCRIPTOR_HANDLE{gpu.ptr + UINT64(i) * g.srvIncrement}; };
    {
        D3D12_SHADER_RESOURCE_VIEW_DESC sd{};
        sd.Format = srvFormat;
        sd.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
        if (samples > 1)
            sd.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2DMS;
        else
        {
            sd.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D;
            sd.Texture2D.MipLevels = 1;
        }
        g.device->CreateShaderResourceView(depth, &sd, cpuAt(0));
        D3D12_UNORDERED_ACCESS_VIEW_DESC ud{};
        ud.Format = DXGI_FORMAT_R32_FLOAT;
        ud.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
        g.device->CreateUnorderedAccessView(nullptr, nullptr, &ud, cpuAt(1));
        for (UINT m = 0; m < mips; ++m)
        {
            ud.Texture2D.MipSlice = m;
            g.device->CreateUnorderedAccessView(tex.Get(), nullptr, &ud, cpuAt(2 + m));
        }
    }

    g.d3d12->RequestResourceState(depth, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
    auto transition = [&](D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after) {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = tex.Get();
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = before;
        b.Transition.StateAfter = after;
        cl->ResourceBarrier(1, &b);
    };
    transition(kHiZRestState, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    {
        HeapHookScope hookScope(cl);
        ID3D12DescriptorHeap* heaps[] = {g.srvHeap.Get()};
        cl->SetDescriptorHeaps(1, heaps);
        cl->SetComputeRootSignature(g.hizRootSignature.Get());
        cl->SetComputeRootDescriptorTable(1, gpuAt(0));
        for (UINT m = 0; m < mips; ++m)
        {
            const UINT dw = std::max(1u, width0 >> m), dh = std::max(1u, height0 >> m);
            const uint32_t k[kHiZConstantCount] = {
                m == 0 ? width : std::max(1u, width0 >> (m - 1)), m == 0 ? height : std::max(1u, height0 >> (m - 1)),
                dw, dh, samples, 0, 0, 0};
            cl->SetPipelineState(m > 0 ? g.hizReducePso.Get() : samples > 1 ? g.hizDepthMsPso.Get() : g.hizDepthPso.Get());
            cl->SetComputeRoot32BitConstants(0, kHiZConstantCount, k, 0);
            cl->SetComputeRootDescriptorTable(2, gpuAt(1 + m));
            cl->Dispatch((dw + kHiZGroupSize - 1) / kHiZGroupSize, (dh + kHiZGroupSize - 1) / kHiZGroupSize, 1);
            D3D12_RESOURCE_BARRIER uav{};
            uav.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
            uav.UAV.pResource = tex.Get(); // 다음 mip 이 이번 mip 을 읽는다
            cl->ResourceBarrier(1, &uav);
        }
    }
    transition(D3D12_RESOURCE_STATE_UNORDERED_ACCESS, kHiZRestState);
    g.d3d12->NotifyResourceState(depth, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, false);

    std::lock_guard<std::mutex> lock(g.hizMutex);
    auto it = g.hizs.find(e->handle);
    if (it != g.hizs.end() && it->second.texture == tex)
    {
        State::HiZ& h = it->second;
        h.width = width;
        h.height = height;
        h.seq = e->seq;
        std::memcpy(h.viewProj, e->viewProj, sizeof(h.viewProj));
        h.valid = true;
        ++h.builds;
    }
}

std::string CurrentThreadName()
{
    using Fn = HRESULT(WINAPI*)(HANDLE, PWSTR*);
    static const Fn fn = reinterpret_cast<Fn>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "GetThreadDescription"));
    PWSTR wide = nullptr;
    if (!fn || FAILED(fn(GetCurrentThread(), &wide)) || !wide)
        return "?";
    char name[128] = {};
    WideCharToMultiByte(CP_UTF8, 0, wide, -1, name, int(sizeof(name)) - 1, nullptr, nullptr);
    LocalFree(wide);
    return name[0] ? name : "(unnamed)";
}

void ResolveHeapHook()
{
    // UnityRHI 가 로드한 경우에만 존재. 없으면(다른 PC 등) 모두 null 로 두고 건너뛴다.
    HMODULE m = GetModuleHandleW(L"D3D12HeapHook.dll");
    if (!m)
        return;
    g.hookBegin = reinterpret_cast<State::HookFn>(GetProcAddress(m, "?BeginPluginDispatch@D3D12HeapHook@@YAXXZ"));
    g.hookEnd = reinterpret_cast<State::HookFn>(GetProcAddress(m, "?EndPluginDispatch@D3D12HeapHook@@YAXXZ"));
    g.hookRestore = reinterpret_cast<State::RestoreFn>(GetProcAddress(m, "?RestoreUnityHeaps@D3D12HeapHook@@YAXPEAUID3D12GraphicsCommandList@@@Z"));
    if (!g.hookBegin || !g.hookEnd)
        g.hookBegin = g.hookEnd = nullptr;
    Log(kUnityLogTypeLog, "[UnityMeshShader] D3D12HeapHook %s (bracket %s).", g.hookBegin ? "found" : "export mismatch",
        kHeapHookBracket ? "on" : "off");
}

// Unity 가 호출 (DontCare: 렌더 스레드 또는 그래픽스 잡 워커). 동시 실행/스레드/커맨드 리스트 공유를 기록한다.
void UNITY_INTERFACE_API OnRenderEventAndData(int eventId, void* data)
{
    if (!data)
        return;
    if (!g.ready)
    {
        g.lastEventData.store(data, std::memory_order_release);
        return;
    }
    CpuTimer timer(kCpuEvents);
    std::call_once(g.hookOnce, ResolveHeapHook);

    UnityGraphicsD3D12RecordingState recording{};
    void* list = g.d3d12->CommandRecordingState(&recording) ? recording.commandList : nullptr;
    const DWORD tid = GetCurrentThreadId();
    const int now = g.inFlight.fetch_add(1) + 1;
    for (int prev = g.maxInFlight.load(); now > prev && !g.maxInFlight.compare_exchange_weak(prev, now);)
    {
    }
    g.eventCount.fetch_add(1, std::memory_order_relaxed);
    if (now > 1)
        g.overlapCount.fetch_add(1, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lock(g.threadMutex);
        auto& t = g.threads[tid];
        if (t.first++ == 0)
            t.second = CurrentThreadName();
        if (list && std::find(g.activeLists.begin(), g.activeLists.end(), list) != g.activeLists.end())
            g.sameListOverlap.fetch_add(1, std::memory_order_relaxed);
        g.activeLists.push_back(list);
    }

    {
        std::unique_lock<std::mutex> serial(g.serializeMutex, std::defer_lock);
        if (kSerializeEvents)
            serial.lock();
        if (eventId == kEventCubes)
            DrawCubes(static_cast<const DrawParams*>(data));
        else if (eventId == kEventMeshlet)
        {
            const MeshletDrawParams* draw = static_cast<const MeshletDrawParams*>(data);
            DrawMeshletList(&draw, 1);
        }
        else if (eventId == kEventInstances)
            InstanceEvent(static_cast<const InstanceEventParams*>(data));
        else if (eventId == kEventHiZ)
            BuildHiZ(static_cast<const HiZEventParams*>(data));
        else if (eventId == kEventPrepare)
        {
            // MeshletDrawParams 사본의 연결 리스트 (사본의 colorBuffer = 다음 사본)
            scratch.pointers.clear();
            for (auto* p = static_cast<const MeshletDrawParams*>(data); p; p = static_cast<const MeshletDrawParams*>(p->colorBuffer))
                scratch.pointers.push_back(p);
            PrepareDraws(scratch.pointers.data(), scratch.pointers.size());
        }
        else if (eventId == kEventList)
            RunEventList(static_cast<const EventBlock*>(data));
    }

    {
        std::lock_guard<std::mutex> lock(g.threadMutex);
        auto it = std::find(g.activeLists.begin(), g.activeLists.end(), list);
        if (it != g.activeLists.end())
            g.activeLists.erase(it);
    }
    g.lastEventData.store(data, std::memory_order_release);
    g.inFlight.fetch_sub(1);
}
} // namespace

extern "C"
{
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
{
    g.interfaces = interfaces;
    g.graphics = interfaces->Get<IUnityGraphics>();
    g.log = interfaces->Get<IUnityLog>();
    g.graphics->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
    // DllImport 로 늦게 로드된 경우 디바이스가 이미 존재하므로 직접 초기화한다.
    OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API UnityPluginUnload()
{
    if (g.graphics)
        g.graphics->UnregisterDeviceEventCallback(OnGraphicsDeviceEvent);
    ShutdownDevice();
}

UNITY_INTERFACE_EXPORT UnityRenderingEventAndData UNITY_INTERFACE_API HMS_GetRenderEventAndDataFunc()
{
    return OnRenderEventAndData;
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetDrawEventId() { return kEventCubes; }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetMeshletEventId() { return kEventMeshlet; }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_IsReady() { return g.ready ? 1 : 0; }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetMeshShaderTier() { return g.meshShaderTier; }
UNITY_INTERFACE_EXPORT unsigned long long UNITY_INTERFACE_API HMS_GetDrawCount() { return g.drawCount.load(); }
UNITY_INTERFACE_EXPORT unsigned long long UNITY_INTERFACE_API HMS_GetMeshletDrawCount() { return g.meshletDrawCount.load(); }
UNITY_INTERFACE_EXPORT unsigned long long UNITY_INTERFACE_API HMS_GetFailCount() { return g.failCount.load(); }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetDrawParamsSize() { return int(sizeof(DrawParams)); }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetMeshletDrawParamsSize() { return int(sizeof(MeshletDrawParams)); }
// 그림자 받기 지원 (2026-11-26 M3-2). C# 은 이 export 가 없는 예전 DLL 이면 받기를 끈다. 반환 = ShadowReceiverParams 크기
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetShadowReceiverSize() { return int(sizeof(ShadowReceiverParams)); }
// URP Lit (2026-11-26): C# 생성 레이아웃(MeshletUrpLayout)과 DLL 이 같은 빌드인지 확인용
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetUrpSnapshotSize() { return int(kUrpSnapshotSize); }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetUrpPerDrawSize() { return int(kUrpPerDrawSize); }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetUrpFrameSize() { return int(sizeof(UrpFrameParams)); }

// 이 DLL 에 컴파일된 커스텀 셰이더의 이름 (ID 1..63, 없으면 null). C# 이 등록한 셰이더가 실제로 들어 있는지 확인한다 (2026-12-29)
UNITY_INTERFACE_EXPORT const char* UNITY_INTERFACE_API HMS_GetShaderName(int id)
{
    return id >= 0 && id < int(std::size(g_CustomShaderNames)) ? g_CustomShaderNames[id] : nullptr;
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetInfo(char* buffer, int size)
{
    if (!buffer || size <= 0)
        return 0;
    snprintf(buffer, size_t(size), "%s", g.info.c_str());
    return int(strlen(buffer));
}

// ---- 통계 슬롯 (플러그인 소유 버퍼) ----
// 슬롯 할당: 1..kStatsSlots-1, 실패 시 0 (더미 = 통계 없음)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_AllocStatsSlot()
{
    std::lock_guard<std::mutex> lock(g.statsMutex);
    for (UINT i = 1; i < UINT(g.statsSlotUsed.size()); ++i)
    {
        if (!g.statsSlotUsed[i])
        {
            g.statsSlotUsed[i] = 1;
            g.statsHistory[i].clear();
            return int(i);
        }
    }
    return 0;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_FreeStatsSlot(int slot)
{
    std::lock_guard<std::mutex> lock(g.statsMutex);
    if (slot > 0 && slot < int(g.statsSlotUsed.size()))
    {
        g.statsSlotUsed[slot] = 0;
        g.statsHistory[slot].clear();
    }
}

// 펜스가 지난 복사 중 최신 값을 out[8] 에 쓴다. 반환 1 = 있음, 0 = 아직 없음. outFence = 그 복사의 프레임 펜스 값
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_ReadStats(int slot, uint32_t* out, uint64_t* outFence)
{
    if (!out || slot <= 0 || slot >= int(kStatsSlots) || !g.statsReadbackMapped || !g.d3d12)
        return 0;
    ID3D12Fence* fence = g.d3d12->GetFrameFence();
    const UINT64 completed = fence ? fence->GetCompletedValue() : 0;
    std::lock_guard<std::mutex> lock(g.statsMutex);
    const auto& history = g.statsHistory[slot];
    for (auto it = history.rbegin(); it != history.rend(); ++it)
    {
        if (it->fence <= completed)
        {
            std::memcpy(out, g.statsReadbackMapped + size_t(it->entry) * kStatsSlotBytes, kStatsSlotBytes);
            if (outFence)
                *outFence = it->fence;
            return 1;
        }
    }
    return 0;
}

// ---- GPU 인스턴싱 (Indirect) 컬링 버퍼 (플러그인 소유) ----
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsIndirect()
{
    return g.ready && g.dispatchMeshSig && g.layouts[0].cullPso && g.argsBuffer ? 1 : 0;
}

// 진단: meshlet 바인딩 레이아웃 전환 (kLayoutMasks 인덱스, 다음 드로우부터). 반환 = 적용된 레이아웃의 루트 시그니처 DWORD 수, 범위 밖 -1.
// 레이아웃 간 GPU 비용 비교용 (같은 세션에서 번갈아 측정). 렌더링 결과는 레이아웃과 무관해야 한다.
// 진단 플래그 (kDbg*, 다음 드로우부터). 반환 = 이전 값
UNITY_INTERFACE_EXPORT unsigned int UNITY_INTERFACE_API HMS_SetDebugFlags(unsigned int flags)
{
    return g.debugFlags.exchange(flags, std::memory_order_relaxed);
}

// 진단: 렌더 스레드 (이벤트) CPU 시간의 누적 (kDbgCpuTiming 이 켜진 동안). ns / calls 는 count 칸, 순서 = CpuPhase. 반환 = 구간 수
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetCpuTimes(unsigned long long* ns, unsigned long long* calls, int count)
{
    LARGE_INTEGER frequency;
    QueryPerformanceFrequency(&frequency);
    for (int i = 0; i < count && i < kCpuPhaseCount; ++i)
    {
        if (ns)
            ns[i] = static_cast<unsigned long long>(double(g.cpuTicks[i].load()) * 1e9 / double(frequency.QuadPart));
        if (calls)
            calls[i] = g.cpuCalls[i].load();
    }
    return kCpuPhaseCount;
}

// 마지막으로 실행이 끝난 이벤트의 데이터 포인터 (C# NativeEventRing). null = 아직 없음
UNITY_INTERFACE_EXPORT const void* UNITY_INTERFACE_API HMS_GetLastEventData()
{
    return g.lastEventData.load(std::memory_order_acquire);
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetBindingLayout(int layout)
{
    if (layout < 0 || layout >= kLayoutCount)
        return -1;
    g.layout.store(layout, std::memory_order_relaxed);
    return int(LayoutDwords(kLayoutMasks[layout]));
}

// 진단: 색 패스 처리량 변형 (kPerfDiag*, 다음 색 드로우부터 — Shaders/MeshletPerfDiag.hlsl). 반환 = 이전 값, 범위 밖 -1.
// 0 이 아니면 그림이 달라진다 (6 은 그림 그대로 + Stats[12..15]). 같은 세션에서 번갈아 잰다 (Tests/msBottleneckDiag.cs)
// 7..10 = 정점 출력 줄이기 비교 (2026-12-03: 예전 출력 / 지금 출력 128 선언 / 번호 없음 / 번호 강제 — 10 은 그림 그대로)
// 11..13 = 2 단계 비교 (그림 그대로, 모든 패스): HMS_LEAN 끔 / 그림자 · 모션 128 선언 / 그림자 · 모션 1 단계 그대로
// 14..15 = 남는 출력 더 빼기 비교 (2026-12-26, 그림 그대로, 모든 패스): 2 단계 그대로 / 크로스페이드 출력만 빼고 탄젠트는 그대로 (Tests/outputPerf.cs)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetPerfDiag(int variant)
{
    if (variant < 0 || variant >= kPerfDiagCount)
        return -1;
    return g.perfDiag.exchange(variant, std::memory_order_relaxed);
}

// 진단: 드로우마다 보류 meshlet 목록 항목 수 상한 (목록이 넘치는 경로를 시험할 때 작게). 0 이하 = 기본값. 반환 = 이전 값.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetHiZListLimit(int items)
{
    const uint32_t limit = items <= 0 ? kHiZListMaxItems : std::min<uint32_t>(uint32_t(items), kHiZListMaxItems);
    return int(g.hizListLimit.exchange(limit, std::memory_order_relaxed));
}

// 진단: 그림자 PSO 의 하드웨어 깊이 바이어스 (Unity 규약 값 — 역Z 면 플러그인이 부호를 뒤집는다). 다음 그림자 드로우부터
// 새 PSO. URP 캐스터와 섀도 아틀라스 깊이를 비교해 Unity SetGlobalDepthBias(1, 2.5) 의 D3D12 대응을 찾는 용도.
// 반환 = 새 세대 번호. depthBias 가 INT_MIN 이면 기본값(1, 2.5)으로 되돌린다.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetShadowDepthBias(int depthBias, float slopeBias)
{
    std::lock_guard<std::mutex> lock(g.psoMutex);
    if (depthBias == INT_MIN)
    {
        g.shadowDepthBias = kDefaultShadowDepthBias;
        g.shadowSlopeBias = kDefaultShadowSlopeBias;
    }
    else
    {
        g.shadowDepthBias = depthBias;
        g.shadowSlopeBias = slopeBias;
    }
    return ++g.shadowBiasGeneration;
}

// 인스턴스 capacity 개 + LOD 청크 작업 workCapacity 개 (M8-4, 0 = 청크 모드 없음)를 담는 컬링 버퍼
// ((kCullHeader + 2 × capacity + 4 + 2 × workCapacity) × 4 B — 인스턴스마다 보이는 목록 + HiZ 보류 목록 2 칸, 2026-11-27).
// 반환: 핸들 (> 0), 실패 0. 메인 스레드에서 호출.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_CreateCullBuffer2(unsigned int capacity, unsigned int workCapacity)
{
    if (!g.ready || !g.device || capacity == 0 || capacity > (1u << 28) || workCapacity > (1u << 22))
        return 0;
    std::lock_guard<std::mutex> lock(g.cullMutex);
    PurgeCullReleases();
    const int handle = g.nextCullHandle++;
    g.cullBuffers[handle] = {nullptr, capacity, workCapacity}; // 버퍼는 FindCullBuffer 가 처음 쓸 때 만든다
    return handle;
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_CreateCullBuffer(unsigned int capacity)
{
    return HMS_CreateCullBuffer2(capacity, 0);
}

// 해제: 맵에서 즉시 빼고(이후 이벤트는 건너뜀) 리소스는 GPU 가 다 쓸 때까지 (현재 다음 프레임 펜스 + 2) 보관한다.
// 렌더 스레드가 메인 스레드보다 최대 한 프레임 늦게 기록하므로 여유를 둔다.
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_ReleaseCullBuffer(int handle)
{
    std::lock_guard<std::mutex> lock(g.cullMutex);
    auto it = g.cullBuffers.find(handle);
    if (it != g.cullBuffers.end())
    {
        const UINT64 fence = g.d3d12 ? g.d3d12->GetNextFrameFenceValue() + 2 : 0;
        if (it->second.resource)
            g.cullReleases.push_back({it->second.resource, fence});
        g.cullBuffers.erase(it);
        if (g.cullBuffers.empty())
        {
            // Indirect 렌더러가 하나도 없다 → 모아서 준비하는 버퍼도 (남은 드로우가 들고 있는 것은 그 드로우가 끝난 뒤) 놓는다
            for (const auto& arena : g.prepareArenas)
                g.cullReleases.push_back({arena->resource, fence});
            g.prepareArenas.clear();
        }
    }
    PurgeCullReleases();
}

// ---- 모아서 준비 (2026-12-25, C# MeshletPrepare). 예전 DLL 에는 이 export 가 없다 → 드로우마다 컬링한다 ----
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetPrepareEventId() { return kEventPrepare; }
// 이벤트 묶음 (2026-12-25, C# MeshletEventList). 예전 DLL 에는 이 export 가 없다 → 드로우마다 이벤트 하나
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetListEventId() { return kEventList; }
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsPrepare()
{
    return g.ready && g.prepareArgsPso && HMS_SupportsIndirect() ? 1 : 0;
}

// 진단: 준비한 드로우 수 / 그것을 꺼내 그린 드로우 수 (누적), 지금 잡아 둔 버퍼 수 / 바이트
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_GetPrepareInfo(unsigned long long* prepared, unsigned long long* consumed, unsigned int* buffers, unsigned long long* bytes)
{
    std::lock_guard<std::mutex> lock(g.cullMutex);
    UINT64 total = 0;
    for (const auto& arena : g.prepareArenas)
        total += arena->size * 4;
    if (prepared)
        *prepared = g.preparedCount.load();
    if (consumed)
        *consumed = g.preparedConsumed.load();
    if (buffers)
        *buffers = unsigned(g.prepareArenas.size());
    if (bytes)
        *bytes = total;
}

// ---- HiZ 오클루전 컬링 (2026-11-27). 핸들 = 카메라마다 1개 (메인 스레드), 텍스처는 렌더 스레드 빌드 이벤트가 만든다 ----
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetHiZEventId() { return kEventHiZ; }

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsHiZ()
{
    return g.ready && g.hizRootSignature && g.hizDepthPso && g.hizReducePso && HMS_SupportsIndirect() ? 1 : 0;
}

// Meshlet 단위 1차 판정 (보류 meshlet 목록, hizMode List) + Direct / 인스턴싱 끔의 HiZ, 2026-12-24.
// 예전 DLL 에는 이 export 가 없다 → C# 이 목록 번호와 List 드로우를 넣지 않는다 (예전 DLL 은 List 를 HiZ 없는 드로우로 한 번 더 그린다)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsHiZMeshlets()
{
    if (!HMS_SupportsHiZ())
        return 0;
    for (const auto& L : g.layouts)
        if (!L.hizListArgsPso)
            return 0;
    return 1;
}

// SSAO 프리패스 (passKind = kPassDepthNormals, 2026-11-27). 예전 DLL 에는 이 export 가 없다 → C# 이 프리패스를 넣지 않음
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsDepthNormals()
{
    return g.ready ? 1 : 0;
}

// G 버퍼 패스 (passKind = kPassGBuffer, 2026-12-23): 타깃 / 스텐실 블록 크기. 예전 DLL 에는 이 export 가 없다 → C# 이 G 버퍼 패스를 넣지 않음
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetGBufferParamsSize() { return int(sizeof(GBufferParams)); }
// 이 DLL 에 머티리얼 G 버퍼 PS (PSMeshletUrpGBuffer) 가 있다
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_HasUrpGBuffer() { return 1; }

// 점 / 스폿 라이트 그림자 슬라이스 (PASS_FLAG_PUNCTUAL_SHADOW) + 알파 투 커버리지 (kDrawFlagAlphaToCoverage), 2026-11-27.
// 예전 DLL 에는 이 export 가 없다 → C# 이 추가 라이트 그림자 패스를 넣지 않는다 (방향광 식으로 잘못 그려지지 않게)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SupportsPunctualShadows()
{
    return g.ready ? 1 : 0;
}

// 통계 슬롯 uint 개수 (C# 은 이만큼의 배열로 HMS_ReadStats 를 부른다)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetStatsCount() { return int(kStatsSlotBytes / 4); }

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_CreateHiZ()
{
    if (!g.ready)
        return 0;
    std::lock_guard<std::mutex> lock(g.hizMutex);
    const int handle = g.nextHiZHandle++;
    g.hizs[handle] = State::HiZ{};
    return handle;
}

// 해제: 맵에서 빼고 (이후 이벤트는 건너뜀) 텍스처는 프레임 펜스 + 2 후에 해제
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_ReleaseHiZ(int handle)
{
    std::lock_guard<std::mutex> lock(g.hizMutex);
    auto it = g.hizs.find(handle);
    if (it == g.hizs.end())
        return;
    for (const ComPtr<ID3D12Resource>& res : {it->second.texture, it->second.list})
        if (res)
            g.hizReleases.push_back({res, g.d3d12 ? g.d3d12->GetNextFrameFenceValue() + 2 : 0});
    g.hizs.erase(it);
    PurgeHiZReleases();
}

// 진단: out[6] = {valid, 깊이 너비, 높이, mip 수, 마지막 빌드 번호, 빌드 횟수(하위 32비트)}. 반환 1 = 핸들 있음
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetHiZInfo(int handle, uint32_t* out)
{
    if (!out)
        return 0;
    std::lock_guard<std::mutex> lock(g.hizMutex);
    auto it = g.hizs.find(handle);
    if (it == g.hizs.end())
        return 0;
    const State::HiZ& h = it->second;
    out[0] = h.valid ? 1u : 0u;
    out[1] = h.width;
    out[2] = h.height;
    out[3] = h.mips;
    out[4] = h.seq;
    out[5] = uint32_t(h.builds);
    return 1;
}

// ---- 동적 인스턴스 버퍼 (플러그인 소유, 2026-11-26 7번). 아래 함수는 모두 메인 스레드에서 호출. ----
// 흐름: Create → Set*/Write* (미러 갱신 + 더티) → 카메라마다 Flush (바뀐 범위를 대기 업로드로, 번호 반환) →
//       C# 패스가 kEventInstances {Upload, 번호} 를 드로우 앞에 넣는다 → 렌더 스레드가 업로드 링 → CopyBufferRegion.
//       해제 = HMS_ReleaseInstanceBuffer (미러) + C# 이 렌더 스레드 순서로 보내는 {Release} 이벤트 (GPU 버퍼).
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetInstanceEventId() { return kEventInstances; }

// mode: kInstanceModeAuto (0) / kInstanceModeExplicit (1). 반환 = 핸들 (> 0), 실패 0
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_CreateInstanceBuffer(int mode)
{
    if (!g.ready)
        return 0;
    std::lock_guard<std::mutex> mlock(g.instanceMirrorMutex);
    std::lock_guard<std::mutex> glock(g.instanceGpuMutex); // 잠금 순서: 미러 → GPU (Flush 와 같음)
    const int handle = g.nextInstanceHandle++;
    g.instanceMirrors[handle].mode = mode == int(kInstanceModeExplicit) ? kInstanceModeExplicit : kInstanceModeAuto;
    g.instanceGpu[handle];
    return handle;
}

// 미러만 지운다. GPU 버퍼는 C# 이 렌더 스레드 순서로 보내는 Release 이벤트가 (그 전에 기록된 드로우가 다 쓴 뒤) 해제한다
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_ReleaseInstanceBuffer(int handle)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    g.instanceMirrors.erase(handle);
}

// Auto: 전체 설정 (matrices = Unity Matrix4x4 × count, 사용자 인덱스 순). 슬롯 = 행렬식 양수는 앞에서부터 원본 순, 음수는 뒤에서부터
// (예전 C# 인스턴스 버퍼와 같은 배치). keepMotion 이고 수가 같으면 이전 변환 규칙, 아니면 순간이동 (prev = row).
// 틴트 / 숨김은 수가 같으면 사용자 인덱스별로 유지, 수가 바뀌면 기본값 (보임, 틴트 없음). 반환 = count, 실패 -1
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetInstancesFull(int handle, const float* matrices, uint32_t count, int frame, int keepMotion)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle, int(kInstanceModeAuto));
    if (!mp || (count > 0 && !matrices))
        return -1;
    State::InstanceMirror& m = *mp;
    const bool keep = keepMotion != 0 && count == m.count;
    std::vector<GpuInstance> data(count);
    std::vector<uint32_t> slotOf(count), userOf(count);
    uint32_t pos = 0, neg = count;
    for (uint32_t u = 0; u < count; ++u)
        slotOf[u] = IsMirrored(matrices + 16 * size_t(u)) ? --neg : pos++;
    if (count != m.count)
    {
        // 수가 바뀌면 다른 인스턴스 목록 → 틴트 / 숨김을 기본값으로 (같은 수면 인덱스별로 유지)
        m.userFlags.assign(count, 0);
        m.userTint.assign(2 * size_t(count), kHalfOnePair);
    }
    MirrorResizeUsers(m, count);
    bool motion = false;
    for (uint32_t u = 0; u < count; ++u)
    {
        const float* mat = matrices + 16 * size_t(u);
        const uint32_t s = slotOf[u];
        userOf[s] = u;
        GpuInstance& d = data[s];
        PackRows(mat, d.row);
        d.maxScale = MaxScaleOf(mat);
        MirrorApplyAttributes(m, u, d);
        if (keep)
        {
            const GpuInstance& old = m.data[m.slotOf[u]];
            std::memcpy(d.prevRow, m.setFrame[u] == frame ? old.prevRow : old.row, sizeof(d.prevRow));
            motion |= RowsDiffer(d);
        }
        else
            std::memcpy(d.prevRow, d.row, sizeof(d.prevRow));
        m.setFrame[u] = frame;
    }
    m.data.swap(data);
    m.slotOf.swap(slotOf);
    m.userOf.swap(userOf);
    m.count = count;
    m.positive = pos;
    MirrorMarkAll(m);
    m.motionLo = 0;
    m.motionHi = motion ? count : 0;
    m.boundsDirty = true;
    return int(count);
}

// Auto: 부분 갱신 [start, start + count) (사용자 인덱스). teleport = 이번 값이 이전 변환도 됨 (모션 없음)
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetInstanceTransforms(int handle, uint32_t start, uint32_t count, const float* matrices, int frame, int teleport)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle, int(kInstanceModeAuto));
    if (!mp || (count > 0 && !matrices) || UINT64(start) + count > mp->count)
        return -1;
    State::InstanceMirror& m = *mp;
    for (uint32_t i = 0; i < count; ++i)
    {
        const uint32_t u = start + i;
        const float* mat = matrices + 16 * size_t(i);
        float prev[3][4];
        if (teleport)
            PackRows(mat, prev);
        else
        {
            const GpuInstance& old = m.data[m.slotOf[u]];
            std::memcpy(prev, m.setFrame[u] == frame ? old.prevRow : old.row, sizeof(prev));
        }
        const uint32_t s = MirrorSetSign(m, u, IsMirrored(mat)); // 부호가 바뀌면 슬롯이 옮겨진다
        GpuInstance& d = m.data[s];
        PackRows(mat, d.row);
        d.maxScale = MaxScaleOf(mat);
        std::memcpy(d.prevRow, prev, sizeof(prev));
        m.setFrame[u] = frame;
        MirrorMarkDirty(m, s);
        if (RowsDiffer(d))
            MirrorExpandMotion(m, s);
    }
    m.boundsDirty = true;
    return int(count);
}

// Explicit: 슬롯 [start, start + count) 에 현재/이전 행렬을 그대로 쓴다. total = 전체 슬롯 수 (바뀌면 크기 조정, 전체 더티),
// positive = 앞쪽 행렬식 양수 슬롯 수 (호출자가 정렬). 반환 = count, 실패 -1
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_WriteInstances(int handle, uint32_t start, uint32_t count, const float* cur, const float* prev,
    uint32_t total, uint32_t positive)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle, int(kInstanceModeExplicit));
    if (!mp || (count > 0 && (!cur || !prev)) || UINT64(start) + count > total)
        return -1;
    State::InstanceMirror& m = *mp;
    if (total != m.count)
    {
        m.count = total;
        m.data.resize(total);
        MirrorResizeUsers(m, total);
        for (uint32_t s = 0; s < total; ++s)
            MirrorApplyAttributes(m, s, m.data[s]);
        MirrorMarkAll(m);
    }
    m.positive = std::min(positive, total);
    for (uint32_t i = 0; i < count; ++i)
    {
        const uint32_t s = start + i;
        GpuInstance& d = m.data[s];
        PackRows(cur + 16 * size_t(i), d.row);
        d.maxScale = MaxScaleOf(cur + 16 * size_t(i));
        PackRows(prev + 16 * size_t(i), d.prevRow);
        MirrorApplyAttributes(m, s, d);
        MirrorMarkDirty(m, s);
    }
    m.boundsDirty = true;
    return int(count);
}

// 틴트 (선형 RGBA × count, 인덱스 = Auto 사용자 인덱스 / Explicit 슬롯). (1,1,1,1) 이면 틴트 없음. Lit 베이스 색(RGB)에 곱한다
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetInstanceTints(int handle, uint32_t start, uint32_t count, const float* rgba)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle);
    if (!mp || (count > 0 && !rgba) || UINT64(start) + count > mp->count)
        return -1;
    State::InstanceMirror& m = *mp;
    bool anyTinted = false;
    for (uint32_t i = 0; i < count; ++i)
    {
        const uint32_t u = start + i;
        bool tinted = false;
        PackTint(rgba + 4 * size_t(i), m.userTint[2 * size_t(u)], m.userTint[2 * size_t(u) + 1], tinted);
        m.userFlags[u] = tinted ? (m.userFlags[u] | kInstanceTinted) : (m.userFlags[u] & ~kInstanceTinted);
        anyTinted |= tinted;
        const uint32_t s = MirrorSlot(m, u);
        MirrorApplyAttributes(m, u, m.data[s]);
        MirrorMarkDirty(m, s);
    }
    if (anyTinted)
    {
        // 번호 없는 PSO (인스턴스 틴트 = 1) 를 이 버퍼에 더는 쓰지 않는다. 업로드보다 먼저 켜지므로 틴트가 빠지는 프레임은 없다
        std::lock_guard<std::mutex> glock(g.instanceGpuMutex); // 잠금 순서: 미러 → GPU
        auto it = g.instanceGpu.find(handle);
        if (it != g.instanceGpu.end())
            it->second.everTinted = true;
    }
    return int(count);
}

// 숨김 (hidden != 0) / 보임. 숨긴 인스턴스는 화면·통계·모션 벡터·그림자·바운드에서 빠진다
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_SetInstanceHidden(int handle, uint32_t start, uint32_t count, int hidden)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle);
    if (!mp || UINT64(start) + count > mp->count)
        return -1;
    State::InstanceMirror& m = *mp;
    for (uint32_t i = 0; i < count; ++i)
    {
        const uint32_t u = start + i;
        const uint32_t flags = hidden ? (m.userFlags[u] | kInstanceHidden) : (m.userFlags[u] & ~kInstanceHidden);
        if (flags == m.userFlags[u])
            continue;
        m.userFlags[u] = flags;
        const uint32_t s = MirrorSlot(m, u);
        MirrorApplyAttributes(m, u, m.data[s]);
        MirrorMarkDirty(m, s);
    }
    m.boundsDirty = true;
    return int(count);
}

// 카메라마다: (새 프레임이면 멈춘 인스턴스 prev = row) → 바운드 → 바뀐 범위를 대기 업로드로. sphere = 에셋 바운딩 구 (바운드용).
// 반환 = 마지막으로 제출한 업로드 번호 (패스가 이 번호로 Upload 이벤트를 넣는다, 0 = 아직 없음), 없는 핸들 -1
UNITY_INTERFACE_EXPORT long long UNITY_INTERFACE_API HMS_FlushInstances(int handle, int frame, const float* sphere, InstanceBufferInfo* info)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    if (info)
        *info = {};
    State::InstanceMirror* mp = FindMirror(handle);
    if (!mp)
        return -1;
    State::InstanceMirror& m = *mp;
    if (m.mode == kInstanceModeAuto && frame != m.lastFlushFrame)
    {
        uint32_t lo = UINT_MAX, hi = 0;
        for (uint32_t s = m.motionLo; s < std::min(m.motionHi, m.count); ++s)
        {
            GpuInstance& d = m.data[s];
            if (!RowsDiffer(d))
                continue;
            if (m.setFrame[m.userOf[s]] != frame)
            {
                std::memcpy(d.prevRow, d.row, sizeof(d.prevRow));
                MirrorMarkDirty(m, s);
            }
            else
            {
                lo = std::min(lo, s);
                hi = std::max(hi, s + 1);
            }
        }
        m.motionLo = hi > 0 ? lo : 0;
        m.motionHi = hi;
        m.lastFlushFrame = frame;
    }
    if (sphere && std::memcmp(sphere, m.sphere, sizeof(m.sphere)) != 0)
    {
        std::memcpy(m.sphere, sphere, sizeof(m.sphere));
        m.boundsDirty = true;
    }
    if (m.boundsDirty)
        MirrorComputeBounds(m);
    if (m.count > m.requestedCapacity)
    {
        // 새 GPU 버퍼 (렌더 스레드가 만든다) = 내용 없음 → 전체 업로드
        m.requestedCapacity = std::max({m.count, m.requestedCapacity + m.requestedCapacity / 2, 64u});
        MirrorMarkAll(m);
    }
    if (m.anyDirty)
    {
        {
            std::lock_guard<std::mutex> glock(g.instanceGpuMutex);
            auto git = g.instanceGpu.find(handle);
            if (git != g.instanceGpu.end() && git->second.pending.size() >= kMaxPendingUploads)
            {
                git->second.pending.clear();
                MirrorMarkAll(m);
            }
        }
        State::PendingUpload up;
        up.capacity = m.requestedCapacity;
        const uint32_t chunks = uint32_t(m.dirtyChunks.size());
        for (uint32_t c = 0; c < chunks;)
        {
            if (!m.dirtyChunks[c])
            {
                ++c;
                continue;
            }
            uint32_t e = c;
            while (e < chunks && m.dirtyChunks[e])
                ++e;
            const uint32_t first = c * kInstanceChunk, last = std::min(e * kInstanceChunk, m.count);
            if (last > first)
            {
                const UINT64 bytes = UINT64(last - first) * sizeof(GpuInstance);
                up.ranges.push_back({UINT64(first) * sizeof(GpuInstance), bytes});
                const size_t at = up.bytes.size();
                up.bytes.resize(at + size_t(bytes));
                std::memcpy(up.bytes.data() + at, &m.data[first], size_t(bytes));
            }
            c = e;
        }
        std::fill(m.dirtyChunks.begin(), m.dirtyChunks.end(), uint8_t(0));
        m.anyDirty = false;
        if (!up.ranges.empty())
        {
            up.seq = ++m.seq;
            std::lock_guard<std::mutex> glock(g.instanceGpuMutex);
            auto git = g.instanceGpu.find(handle);
            if (git != g.instanceGpu.end())
                git->second.pending.push_back(std::move(up));
        }
    }
    if (info)
    {
        info->count = m.count;
        info->positive = m.positive;
        info->visible = m.visible;
        info->capacity = m.requestedCapacity;
        info->seq = m.seq;
        std::memcpy(info->boundsMin, m.boundsMin, sizeof(info->boundsMin));
        std::memcpy(info->boundsMax, m.boundsMax, sizeof(info->boundsMax));
    }
    return static_cast<long long>(m.seq);
}

// 미러의 슬롯 [slotStart, +count) 를 out 에 복사 (기즈모 / 테스트). 반환 = 복사한 수, 없는 핸들 -1
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_ReadInstances(int handle, uint32_t slotStart, uint32_t count, GpuInstance* out)
{
    std::lock_guard<std::mutex> lock(g.instanceMirrorMutex);
    State::InstanceMirror* mp = FindMirror(handle);
    if (!mp || (count > 0 && !out))
        return -1;
    const uint32_t n = slotStart < mp->count ? std::min(count, mp->count - slotStart) : 0;
    if (n > 0)
        std::memcpy(out, &mp->data[slotStart], size_t(n) * sizeof(GpuInstance));
    return int(n);
}

// 진단: 렌더 스레드가 실제로 복사한 인스턴스 업로드 바이트 / 횟수 (누적)
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_GetInstanceUploadStats(uint64_t* bytes, uint64_t* uploads)
{
    if (bytes)
        *bytes = g.instanceUploadBytes.load();
    if (uploads)
        *uploads = g.instanceUploadCount.load();
}

// 진단: 이벤트 스레드/동시 실행 통계
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetThreadStats(char* buffer, int size)
{
    if (!buffer || size <= 0)
        return 0;
    std::lock_guard<std::mutex> lock(g.threadMutex);
    int written = snprintf(buffer, size_t(size),
        "events=%llu maxInFlight=%d overlaps=%llu sameCommandListOverlaps=%llu inFlightNow=%d | syncWorkers=%d serialize=%d heapHookBracket=%d hook=%s\n",
        g.eventCount.load(), g.maxInFlight.load(), g.overlapCount.load(), g.sameListOverlap.load(), g.inFlight.load(),
        int(kSyncWorkerThreads), int(kSerializeEvents), int(kHeapHookBracket), g.hookBegin ? "found" : "none");
    for (auto& [tid, t] : g.threads)
        if (written < size - 1)
            written += snprintf(buffer + written, size_t(size - written), "  thread %lu '%s': %llu events\n", tid, t.second.c_str(), t.first);
    return written;
}

UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API HMS_ResetThreadStats()
{
    std::lock_guard<std::mutex> lock(g.threadMutex);
    g.eventCount = 0;
    g.maxInFlight = 0;
    g.overlapCount = 0;
    g.sameListOverlap = 0;
    for (auto& [tid, t] : g.threads)
        t.first = 0;
}

// 진단 v2: 저장 필터 조회/교체 + ID 별 집계.
// mode bit0 = 현재 저장 필터 출력, bit1 = 빈 저장 필터 push (전부 저장, 디버그 출력은 음소거),
//      bit2 = 저장 필터 pop + 음소거 원복, bit3 = 저장된 메시지 비우기, bit4 = ID 별 집계 출력
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_DebugInfoQueue2(int mode, char* buffer, int size)
{
    if (!buffer || size <= 0)
        return -1;
    buffer[0] = 0;
    ComPtr<ID3D12InfoQueue> queue;
    if (!g.device || FAILED(g.device.As(&queue)))
    {
        snprintf(buffer, size_t(size), "ID3D12InfoQueue unavailable (debug layer off)");
        return -1;
    }
    static BOOL s_prevMute = FALSE;
    int written = 0;
    auto put = [&](const char* fmt, auto... args) {
        if (written < size - 1)
            written += snprintf(buffer + written, size_t(size - written), fmt, args...);
    };
    static const char* const kSeverity[] = {"CORRUPTION", "ERROR", "WARNING", "INFO", "MESSAGE"};
    auto sev = [&](int s) { return s >= 0 && s < 5 ? kSeverity[s] : "?"; };

    if (mode & 1)
    {
        SIZE_T length = 0;
        queue->GetStorageFilter(nullptr, &length);
        std::vector<uint8_t> storage(length ? length : sizeof(D3D12_INFO_QUEUE_FILTER));
        auto* filter = reinterpret_cast<D3D12_INFO_QUEUE_FILTER*>(storage.data());
        if (length && SUCCEEDED(queue->GetStorageFilter(filter, &length)))
        {
            put("storage filter (stack size %u): allow sev %u ids %u cats %u | deny sev %u ids %u cats %u\n", queue->GetStorageFilterStackSize(),
                filter->AllowList.NumSeverities, filter->AllowList.NumIDs, filter->AllowList.NumCategories,
                filter->DenyList.NumSeverities, filter->DenyList.NumIDs, filter->DenyList.NumCategories);
            for (UINT i = 0; i < filter->AllowList.NumSeverities; ++i) put("  allow severity %s\n", sev(int(filter->AllowList.pSeverityList[i])));
            for (UINT i = 0; i < filter->DenyList.NumSeverities; ++i) put("  deny severity %s\n", sev(int(filter->DenyList.pSeverityList[i])));
            for (UINT i = 0; i < filter->DenyList.NumIDs && i < 64; ++i) put("  deny id %d\n", int(filter->DenyList.pIDList[i]));
            for (UINT i = 0; i < filter->AllowList.NumIDs && i < 64; ++i) put("  allow id %d\n", int(filter->AllowList.pIDList[i]));
        }
        else
            put("storage filter: (empty)\n");
    }
    if (mode & 8)
        queue->ClearStoredMessages();
    if (mode & 2)
    {
        s_prevMute = queue->GetMuteDebugOutput();
        queue->SetMuteDebugOutput(TRUE);        // 전부 저장하되 OutputDebugString 폭주는 막는다
        queue->SetMessageCountLimit(65536);
        queue->PushEmptyStorageFilter();
        put("pushed empty storage filter (stack %u)\n", queue->GetStorageFilterStackSize());
    }
    if (mode & 4)
    {
        queue->PopStorageFilter();
        queue->SetMuteDebugOutput(s_prevMute);
        put("popped storage filter (stack %u)\n", queue->GetStorageFilterStackSize());
    }
    const UINT64 stored = queue->GetNumStoredMessagesAllowedByRetrievalFilter();
    put("stored=%llu discardedByLimit=%llu deniedByStorageFilter=%llu\n", stored,
        queue->GetNumMessagesDiscardedByMessageCountLimit(), queue->GetNumMessagesDeniedByStorageFilter());
    if (mode & 16)
    {
        struct Entry { int severity; UINT64 count; std::string sample; };
        std::map<int, Entry> byId;
        for (UINT64 i = 0; i < stored; ++i)
        {
            SIZE_T length = 0;
            if (FAILED(queue->GetMessage(i, nullptr, &length)) || length == 0)
                continue;
            std::vector<uint8_t> storage(length);
            auto* m = reinterpret_cast<D3D12_MESSAGE*>(storage.data());
            if (FAILED(queue->GetMessage(i, m, &length)))
                continue;
            auto& e = byId[int(m->ID)];
            if (e.count++ == 0)
            {
                e.severity = int(m->Severity);
                e.sample.assign(m->pDescription, strnlen(m->pDescription, 700));
            }
        }
        for (int s = 0; s < 5; ++s)
            for (auto& [id, e] : byId)
                if (e.severity == s)
                    put("[%s] id %d x%llu: %s\n", sev(s), id, e.count, e.sample.c_str());
    }
    return int(stored);
}

// 진단: D3D12 디버그 레이어 InfoQueue (에디터를 -force-d3d12-debug 로 실행했을 때만 존재).
// unmute != 0 이면 디버거 출력(OutputDebugString) 음소거를 해제한다. 반환: 저장된 메시지 수 (InfoQueue 없음 = -1).
// buffer 에는 상태 한 줄 + 최근 메시지(최대 maxMessages)를 "[심각도] ID: 설명" 형식으로 쓴다.
UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_DebugInfoQueue(int unmute, int maxMessages, char* buffer, int size)
{
    if (!buffer || size <= 0)
        return -1;
    buffer[0] = 0;
    if (!g.device)
    {
        snprintf(buffer, size_t(size), "no device");
        return -1;
    }
    ComPtr<ID3D12InfoQueue> queue;
    if (FAILED(g.device.As(&queue)))
    {
        snprintf(buffer, size_t(size), "ID3D12InfoQueue unavailable (debug layer off)");
        return -1;
    }
    const BOOL wasMuted = queue->GetMuteDebugOutput();
    if (unmute)
        queue->SetMuteDebugOutput(FALSE);
    const UINT64 stored = queue->GetNumStoredMessagesAllowedByRetrievalFilter();
    const UINT64 limit = queue->GetMessageCountLimit();
    const UINT64 discarded = queue->GetNumMessagesDiscardedByMessageCountLimit();
    const UINT64 denied = queue->GetNumMessagesDeniedByStorageFilter();
    int written = snprintf(buffer, size_t(size), "muted(before)=%d stored=%llu limit=%llu discarded=%llu deniedByStorageFilter=%llu\n",
        int(wasMuted), stored, limit, discarded, denied);
    static const char* const kSeverity[] = {"CORRUPTION", "ERROR", "WARNING", "INFO", "MESSAGE"};
    const UINT64 first = stored > UINT64(maxMessages > 0 ? maxMessages : 0) ? stored - UINT64(maxMessages) : 0;
    for (UINT64 i = first; i < stored && written < size - 1; ++i)
    {
        SIZE_T length = 0;
        if (FAILED(queue->GetMessage(i, nullptr, &length)) || length == 0)
            continue;
        std::vector<uint8_t> storage(length);
        auto* message = reinterpret_cast<D3D12_MESSAGE*>(storage.data());
        if (FAILED(queue->GetMessage(i, message, &length)))
            continue;
        const int severity = int(message->Severity);
        written += snprintf(buffer + written, size_t(size - written), "[%s] %d: %s\n",
            severity >= 0 && severity < 5 ? kSeverity[severity] : "?", int(message->ID), message->pDescription);
    }
    return int(stored);
}

UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API HMS_GetLastError(char* buffer, int size)
{
    if (!buffer || size <= 0)
        return 0;
    std::lock_guard<std::mutex> lock(g.errorMutex);
    snprintf(buffer, size_t(size), "%s", g.lastError.c_str());
    return int(strlen(buffer));
}
}
