// Meshlet 레이트레이싱 — 메인 라이트 그림자 (2026-11-28, MeshletRenderer.rayTracing)
//
// 가능성 확인 (Docs/CG-DEV-Study/Meshlet/feasibility-raytracing.md) 의 권장 1단계:
//   - Unity RayTracingAccelerationStructure 하나에 그림자를 드리우는 모든 MeshletRenderer 를 넣는다.
//     BLAS = 에셋마다 레벨 0 삼각형 (meshlet 인덱스를 펼친 것, 서브메시마다 하나) 을 인스턴스들이 공유한다.
//     인스턴싱 렌더러는 플러그인 인스턴스 버퍼의 CPU 미러를 읽어 월드 행렬 버퍼를 만들고 AddInstancesIndirect 로 넣는다
//     (인스턴스마다 AddInstance 하면 TLAS 빌드가 4 만 개에서 9.5 ms / 회, 간접은 3.3 ms — 2026-11-28 측정).
//     includeSceneRenderers 면 가속 구조를 Automatic 모드로 만들어 씬의 MeshRenderer 등도 Unity 가 넣는다 (meshlet 에 그림자를 드리우게).
//   - 카메라마다 (rayTracing 을 켠 렌더러가 그려질 때): AfterRenderingPrePasses 에 그림자 패스가 카메라 깊이 텍스처의 픽셀마다
//     메인 라이트 쪽으로 레이 하나를 쏴 화면 공간 그림자 텍스처 (R8) 를 만든다 (Resources/MeshletRayTracedShadows.compute, 인라인 RayQuery).
//     깊이 텍스처에 meshlet 이 들어 있어야 하므로 그 렌더러들은 깊이 프리패스 (SSAO 프리패스와 같은 패스, 깊이 제한 없음) 를 넣는다.
//   - 받기: rayTracing 을 켠 렌더러의 URP Lit 색 패스가 섀도맵 대신 이 텍스처를 읽는다 (D.urpFlags bit4, MeshletUrpLit.hlsl).
//     끈 렌더러와 URP 의 MeshRenderer 는 그대로 섀도맵을 쓴다 (그림자를 드리우는 것은 모두 가속 구조에 들어 있다).
//   - 알파 테스트 가리개: 머티리얼이 알파 클립이고 베이스 맵에 알파 채널이 있으면 그 서브메시는 불투명 플래그 없이 (인스턴스 마스크 0x02) 들어가고,
//     컴퓨트가 후보 삼각형마다 "알파 기록" (삼각형별 UV 표 + 알파 텍스처 배열의 한 장) 으로 알파를 읽는다. 기록 번호 = InstanceID 상위 8 비트.
// LOD: 래스터는 거리별 LOD 컷을 그리고 BLAS 는 레벨 0 이라 어긋남이 화면 오차 τ 픽셀 이하 → 레이 시작점을 화면 픽셀의 월드 크기에
//   비례해 민다 (shadowBiasPixels).
//
// 2026-11-30 추가:
//   - 소프트 섀도 + 디노이즈: lightAngularDiameter > 0 이면 라이트 원반 안으로 픽셀당 samplesPerPixel 개의 레이를 흩어 쏘고 (반그림자),
//     denoise 면 시간 누적 (깊이로 다시 투영 — 모션 벡터 없음) + à-trous 공간 필터 (반경 = 가리개 거리로 추정한 반그림자 너비에 비례)
//     로 노이즈를 지운다 (컴퓨트 CSShadowsRaw / CSTemporal / CSFilter / CSResolve).
//     카메라마다 누적 텍스처 2 장 (RGBA16F: 가시도, 프레임 수, 가리개 거리) + 선형 깊이 2 장 (R32F) 이 더 든다 (1080p 에서 약 50 MB).
//   - URP 수신자 (sceneReceivers): 그림자 패스 뒤에 전역 텍스처 _ScreenSpaceShadowmapTexture + 키워드 _MAIN_LIGHT_SHADOWS_SCREEN 을 걸어
//     URP 의 불투명 MeshRenderer (Lit / SimpleLit / Shader Graph, 포워드) 도 같은 화면 공간 그림자를 읽는다 (URP Screen Space Shadows 기능과
//     같은 경로). 불투명 패스 뒤 (AfterRenderingOpaques 의 첫 패스) 에 섀도맵 키워드로 되돌린다 → 투명 / 이후 패스는 섀도맵 그대로.
//     그동안 _MainLightShadowParams 의 거리 페이드를 0 으로 둔다 (URP 수신 식이 섀도 거리 밖에서 그림자를 지우지 않게).
//   - BLAS 정점 버퍼 = 압축 정점 (기본, 2026-12-23) 이면 위치만 푼 버퍼 (12 B, Geometry 소유 — 래스터와 같은 위치), 압축하지 않은 에셋이면
//     MeshletGpuAsset 의 정점 버퍼 (래스터와 공유, 48 B 정점의 위치만 읽는다).
// 한계: 원근 카메라만, URP Lit PS (MeshletUrpLighting) 로 그리는 Lit 뷰만 (meshlet 수신), 씬 렌더러는 Shadow Casting 이 Off 여도
//   가속 구조에 들어가고 알파 테스트 머티리얼은 꽉 찬 것으로 본다, 알파 기록은 255 개까지 (넘으면 불투명으로), 알파 텍스처는 1024² 로 줄여 쓴다.
//   - 추가 라이트 (additionalLights, 2026-11-30 저녁): 그림자를 드리우는 점 / 스폿 라이트 가운데 카메라에 가까운 4 개까지 슬롯을 주고
//     픽셀마다 그 라이트 쪽으로 레이 하나를 쏜다 (하드 섀도, 디노이즈 없음 — 컴퓨트 CSAdditionalShadows, 카메라마다 RGBA8 한 장).
//     rayTracing 을 켠 meshlet 의 URP Lit PS 가 슬롯을 맡은 라이트의 그림자를 섀도맵 대신 이 텍스처에서 읽는다 (플러그인 셰이더
//     MeshletUrpLit.hlsl MeshletAdditionalLightShadow, 전역 _MeshletRtSlotLights = 슬롯별 URP 추가 라이트 인덱스).
//     슬롯을 받지 못한 라이트와 URP 렌더러는 섀도맵 그대로.
//   움직이는 물체 위의 누적 (2026-11-30, motionVectorReprojection): Game 카메라에서 그림자 패스가 URP 에 모션 벡터를 요청한다
//   (URP 17.6 RenderGraph 는 깊이 프리패스 직후, 이 패스 앞에 그린다). URP 렌더러의 움직이는 픽셀은 그 모션 벡터로 지난 위치를 찾고,
//   움직이는 MeshletRenderer 는 자기 모션 벡터 패스를 깊이 프리패스 바로 뒤로 당겨 그린다 (MeshletRenderer.BeginCamera).
//   움직이는 그림자 (가리개 / 라이트) 쪽은 여전히 변화 감지로 따라간다.
//   URP 수신자: 플레이어 빌드는 URP 가 _MAIN_LIGHT_SHADOWS_SCREEN 변형을 지우지 않아야 한다 — 빌드에 든 렌더러 하나에 URP Screen Space
//   Shadows 기능을 켠다 (카메라가 쓰는 렌더러여도 된다: 그때는 그림자 패스가 URP 의 화면 공간 그림자 패스 뒤에 돌아 텍스처를 바꿔 건다).
//   변형이 빌드에 있는지는 처음 걸 때 탐침 셰이더 (Resources/MeshletRtVariantProbe) 로 확인하고, 없으면 경고를 남기고 걸지 않는다
//   (걸면 URP 가 오류 없이 섀도맵 변형으로 그린다). 디퍼드는 지원하지 않는다
//   (디퍼드 카메라에서 받는 meshlet 은 G 버퍼 대신 Forward 로 그린다 — MeshletRenderer.shadingPath).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletRayTracing
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 rayTracing 을 켠 렌더러도 섀도맵을 쓴다 — 비교 / 진단용.</summary>
        public static bool enabled = true;

        /// <summary>
        /// 씬의 일반 렌더러 (MeshRenderer 등, Ray Tracing Mode 가 Off 가 아닌 것) 도 가속 구조에 넣는다 (기본 켬) — meshlet 이 그 그림자를 받는다.
        /// 켜면 Unity 가 렌더러 변화를 따라가도록 가속 구조를 카메라마다 다시 빌드한다 (인스턴스 4 만 개에서 약 3 ms).
        /// 끄면 meshlet 끼리만 그림자를 드리우고, 바뀐 것이 없으면 빌드를 건너뛴다. 바꾸면 가속 구조를 다시 만든다.
        /// </summary>
        public static bool includeSceneRenderers = true;

        /// <summary>레이 시작점 바이어스: 그 픽셀의 월드 크기 × 이 값 (LOD 화면 오차 τ 보다 약간 크게).</summary>
        public static float shadowBiasPixels = 2f;

        /// <summary>레이 시작점 바이어스 최솟값 (월드 단위).</summary>
        public static float shadowBiasMin = 0.002f;

        /// <summary>
        /// 메인 라이트의 각지름 (도). 0 = 하드 섀도 (픽셀당 레이 1개, 디노이즈 없음). 0 보다 크면 라이트 원반 안으로 레이를 흩어 쏴
        /// 반그림자가 생긴다 (가리개에서 멀수록 넓다). 태양 ≈ 0.53.
        /// </summary>
        public static float lightAngularDiameter = k_DefaultAngularDiameter;

        /// <summary>소프트 섀도의 픽셀당 레이 수 (1 ~ 16). 디노이즈를 켜면 1 로 충분하다. 레이 비용이 그만큼 는다.</summary>
        public static int samplesPerPixel = 1;

        /// <summary>
        /// 편집 모드 (플레이 중이 아닐 때) 의 픽셀당 레이 수 최솟값 (기본 8). 편집 모드의 Game / Scene 뷰는 바뀔 때만 한 번 그려 시간 누적이
        /// 쌓이지 않으므로, 그 한 프레임의 노이즈를 레이 수로 줄인다. 플레이 모드 / 플레이어에는 영향 없음. 1 이면 플레이 모드와 같다.
        /// </summary>
        public static int editModeSamples = k_DefaultEditModeSamples;

        /// <summary>소프트 섀도 디노이즈 (기본 켬): 시간 누적 (temporalAccumulation) + 공간 필터 (filterIterations). 끄면 레이 결과 그대로 (노이즈).</summary>
        public static bool denoise = true;

        /// <summary>
        /// 디노이즈의 시간 누적 (기본 켬): 지난 프레임의 결과를 깊이로 다시 투영해 섞는다 (최대 maxHistoryFrames 프레임의 평균).
        /// 끄면 프레임마다 같은 표본 무늬로 쏘고 공간 필터만 쓴다 (정지 화면에서 어른거리지 않지만 무늬가 조금 남는다).
        /// </summary>
        public static bool temporalAccumulation = true;

        /// <summary>
        /// 시간 누적의 다시 투영에 모션 벡터를 쓴다 (기본 켬, Game 카메라): 움직이는 물체의 표면에서도 지난 프레임의 누적을 이어 쓴다.
        /// 켜면 그림자 패스가 URP 에 모션 벡터를 요청하고 (TAA 를 쓰지 않는 카메라에서도 URP 모션 벡터 패스가 돈다), rayTracing 을 켠
        /// MeshletRenderer 가운데 움직이는 것은 모션 벡터 패스를 깊이 프리패스 바로 뒤에 그린다 (motionVectors 가 Off 가 아닐 때).
        /// 끄면 카메라 움직임만으로 다시 투영한다 (움직이는 물체 위에서는 누적이 초기화된다).
        /// </summary>
        public static bool motionVectorReprojection = true;

        /// <summary>
        /// 추가 라이트 (점 / 스폿) 의 그림자도 레이트레이싱으로 받는다 (기본 켬, rayTracing 을 켠 MeshletRenderer 만 — URP 렌더러는 섀도맵 그대로).
        /// 그림자를 드리우는 라이트 가운데 카메라에 가까운 maxAdditionalLights 개까지. 나머지는 섀도맵. 레이 1 개의 하드 섀도다.
        /// </summary>
        public static bool additionalLights = true;

        /// <summary>레이트레이싱 그림자를 받는 추가 라이트 수 (0 ~ 4). 픽셀마다 범위 안에 든 라이트 수만큼 레이가 는다.</summary>
        public static int maxAdditionalLights = k_MaxAdditionalLights;

        public const int k_MaxAdditionalLights = 4;

        /// <summary>시간 누적의 최대 프레임 수 (클수록 매끈하고, 그림자가 움직일 때 늦게 따라온다).</summary>
        public static int maxHistoryFrames = k_DefaultHistoryFrames;

        /// <summary>
        /// 공간 필터 (5×5 à-trous) 반복 수 0 ~ 5 (간격 1, 2, 4 …). 필터 반경은 픽셀마다 반그림자 너비에 맞춘다 (가리개가 가까워 반그림자가
        /// 몇 픽셀뿐인 곳은 거의 뭉개지 않고 시간 누적에 맡긴다) — 반복 수는 넓은 반그림자에서 닿을 수 있는 최대 반경 (3 이면 약 14 픽셀).
        /// </summary>
        public static int filterIterations = k_DefaultFilterIterations;

        /// <summary>
        /// URP 의 불투명 렌더러 (MeshRenderer 등) 도 레이트레이싱 그림자를 받는다 (기본 끔). 켜면 rayTracing 을 켠 MeshletRenderer 가
        /// 하나라도 있는 동안 Game / Scene 카메라마다 그림자 패스가 돌고, URP 불투명 패스가 섀도맵 대신 그 텍스처를 읽는다
        /// (전역 키워드 _MAIN_LIGHT_SHADOWS_SCREEN — URP Screen Space Shadows 기능과 같은 경로, 투명은 섀도맵 그대로).
        /// includeSceneRenderers 가 켜져 있어야 한다 (씬 렌더러가 가속 구조에 없으면 서로 / 스스로 그림자를 드리우지 못한다).
        /// </summary>
        public static bool sceneReceivers = false;

        public const float k_DefaultAngularDiameter = 0.53f;
        public const int k_DefaultHistoryFrames = 16;
        public const int k_DefaultFilterIterations = 3;
        public const int k_DefaultEditModeSamples = 8;

        /// <summary>그림자 패스 이벤트: URP 깊이 프리패스 + meshlet 깊이 프리패스 + 깊이 복사 뒤, 불투명 패스 앞.</summary>
        public const RenderPassEvent k_Event = RenderPassEvent.AfterRenderingPrePasses;
        /// <summary>URP 수신자 키워드를 되돌리는 패스: URP 불투명 패스 바로 뒤 (meshlet 의 URP 전역 값 스냅샷 / 색 패스보다 먼저 넣는다).</summary>
        public const RenderPassEvent k_RestoreEvent = RenderPassEvent.AfterRenderingOpaques;

        // ---- 상태 (인스펙터 / 진단) ----
        /// <summary>마지막 그림자 패스 설명 (카메라, 크기, 인스턴스 수) 또는 돌지 않은 이유.</summary>
        public static string status { get; private set; } = string.Empty;
        /// <summary>가속 구조에 든 meshlet 렌더러 수 / meshlet 인스턴스 수 (인스턴스 × 보이는 서브메시).</summary>
        public static int casterCount => s_Casters.Count;
        public static int meshletInstanceCount { get; private set; }
        /// <summary>알파 테스트 기록 수 (서브메시 구간 × 머티리얼) 와 알파 텍스처 배열의 장 수.</summary>
        public static int alphaRecordCount => s_AlphaRecords.Count;
        public static int alphaTextureCount => s_AlphaSlices.Count;
        /// <summary>가속 구조 전체 인스턴스 수 (씬 렌더러 포함) 와 크기 (바이트). RefreshStats 를 부른 시점 (바뀐 뒤 자동으로도 부른다).</summary>
        public static int instanceCount { get; private set; }
        public static ulong accelerationStructureBytes { get; private set; }
        /// <summary>마지막 가속 구조 동기화에 든 CPU 시간 (ms) 과 그때 다시 넣은 / 변환만 고친 렌더러 수.</summary>
        public static double lastSyncMilliseconds { get; private set; }
        public static int lastRebuiltCasters { get; private set; }
        public static int lastUpdatedCasters { get; private set; }
        /// <summary>마지막 그림자 패스의 방식 ("하드", "소프트 0.53° × 1 레이, 디노이즈 (누적 16 + 필터 3)" …).</summary>
        public static string modeStatus { get; private set; } = string.Empty;
        /// <summary>마지막 그림자 패스가 레이트레이싱으로 처리한 추가 라이트 수와 슬롯별 URP 추가 라이트 인덱스 (없으면 -1).</summary>
        public static int additionalLightCount { get; private set; }
        public static Vector4 additionalLightSlots { get; private set; } = new Vector4(-1f, -1f, -1f, -1f);
        /// <summary>URP 수신자 (sceneReceivers) 상태: 마지막 카메라에서 걸었는지 / 걸지 않은 이유.</summary>
        public static string sceneReceiverStatus { get; private set; } = "Off";
        /// <summary>
        /// URP 수신자에 필요한 셰이더 변형 (_MAIN_LIGHT_SHADOWS_SCREEN) 이 이 빌드에 있는가: null = 아직 확인 전 (URP 수신자를 처음 걸 때
        /// 탐침으로 확인한다), true = 있음, false = 없음 (URP 가 빌드에서 지웠다 → URP 수신자를 걸지 않는다).
        /// 에디터는 변형을 필요할 때 컴파일하므로 늘 true 가 된다.
        /// </summary>
        public static bool? screenShadowVariantAvailable => s_ScreenVariant == 0 ? (bool?)null : s_ScreenVariant > 0;
        /// <summary>지금까지 기록한 그림자 패스 수 (카메라 렌더마다 1) 와 그중 URP 수신자에 건 수 — 진단 / 테스트.</summary>
        public static long shadowPassCount { get; private set; }
        public static long receiverPassCount { get; private set; }

        const string k_ComputeName = "MeshletRayTracedShadows";
        const string k_MaterialShaderName = "MeshletRayTracing";
        const int k_ChunkInstances = 65536;   // 간접 인스턴스 묶음 하나의 최대 인스턴스 수 (InstanceID = 기록 << 16 + 묶음 안 인덱스)
        const int k_MaxAlphaRecords = 255;
        const int k_AlphaTextureSize = 1024;
        const int k_BuildsAfterChange = 16;   // 바뀐 뒤 이만큼의 카메라 렌더 동안은 빌드한다 (BLAS 압축이 몇 번의 빌드에 걸쳐 끝난다)

        static readonly int k_SceneId = Shader.PropertyToID("_MeshletRtScene");
        static readonly int k_DepthId = Shader.PropertyToID("_MeshletRtDepth");
        static readonly int k_ShadowId = Shader.PropertyToID("_MeshletRtShadow");
        static readonly int k_InvViewProjId = Shader.PropertyToID("_MeshletRtInvViewProj");
        static readonly int k_LightId = Shader.PropertyToID("_MeshletRtLight");
        static readonly int k_CameraId = Shader.PropertyToID("_MeshletRtCamera");
        static readonly int k_CameraForwardId = Shader.PropertyToID("_MeshletRtCameraForward");
        static readonly int k_ParamsId = Shader.PropertyToID("_MeshletRtParams");
        static readonly int k_AlphaParamsId = Shader.PropertyToID("_MeshletRtAlphaParams");
        static readonly int k_AlphaRecordsId = Shader.PropertyToID("_MeshletRtAlphaRecords");
        static readonly int k_AlphaUvsId = Shader.PropertyToID("_MeshletRtAlphaUvs");
        static readonly int k_AlphaTexturesId = Shader.PropertyToID("_MeshletRtAlphaTextures");
        static readonly int k_AlphaSourceId = Shader.PropertyToID("_MeshletRtAlphaSource");
        static readonly int k_AlphaTargetId = Shader.PropertyToID("_MeshletRtAlphaTarget");
        static readonly int k_AlphaCopyId = Shader.PropertyToID("_MeshletRtAlphaCopy");
        static readonly int k_SoftId = Shader.PropertyToID("_MeshletRtSoft");
        static readonly int k_RawOutId = Shader.PropertyToID("_MeshletRtRawOut");
        static readonly int k_RawId = Shader.PropertyToID("_MeshletRtRaw");
        static readonly int k_AccumInId = Shader.PropertyToID("_MeshletRtAccumIn");
        static readonly int k_AccumPrevId = Shader.PropertyToID("_MeshletRtAccumPrev");
        static readonly int k_LinearPrevId = Shader.PropertyToID("_MeshletRtLinearPrev");
        static readonly int k_AccumId = Shader.PropertyToID("_MeshletRtAccum");
        static readonly int k_LinearId = Shader.PropertyToID("_MeshletRtLinear");
        static readonly int k_WorkOutId = Shader.PropertyToID("_MeshletRtWorkOut");
        static readonly int k_WorkInId = Shader.PropertyToID("_MeshletRtWorkIn");
        static readonly int k_LinearInId = Shader.PropertyToID("_MeshletRtLinearIn");
        static readonly int k_PrevViewProjId = Shader.PropertyToID("_MeshletRtPrevViewProj");
        static readonly int k_ReprojectInvId = Shader.PropertyToID("_MeshletRtReprojectInv");
        static readonly int k_PrevCameraId = Shader.PropertyToID("_MeshletRtPrevCamera");
        static readonly int k_PrevForwardId = Shader.PropertyToID("_MeshletRtPrevForward");
        static readonly int k_DepthParamsId = Shader.PropertyToID("_MeshletRtDepthParams");
        static readonly int k_FilterId = Shader.PropertyToID("_MeshletRtFilter");
        static readonly int k_MotionId = Shader.PropertyToID("_MeshletRtMotion");
        static readonly int k_AdditionalId = Shader.PropertyToID("_MeshletRtAdditional");
        static readonly int k_AddPositionId = Shader.PropertyToID("_MeshletRtAddPosition");
        static readonly int k_AddDirectionId = Shader.PropertyToID("_MeshletRtAddDirection");
        static readonly int k_AddParamsId = Shader.PropertyToID("_MeshletRtAddParams");
        static readonly int k_AddCountId = Shader.PropertyToID("_MeshletRtAddCount");
        // 플러그인 PS (MeshletUrpLit.hlsl) 가 스냅샷으로 읽는 전역: 슬롯 0..3 이 맡은 URP 추가 라이트 인덱스
        static readonly int k_SlotLightsId = Shader.PropertyToID("_MeshletRtSlotLights");
        static readonly int k_MotionDepthId = Shader.PropertyToID("_MeshletRtMotionDepth");
        static readonly int k_MotionParamsId = Shader.PropertyToID("_MeshletRtMotionParams");
        // URP 수신자: URP 가 선언한 전역 텍스처 / 상수 (ScreenSpaceShadows.cs, MainLightShadowCasterPass.cs 와 같은 이름)
        static readonly int k_ScreenShadowId = Shader.PropertyToID("_ScreenSpaceShadowmapTexture");
        static readonly int k_MainLightShadowParamsId = Shader.PropertyToID("_MainLightShadowParams");
        const float k_FilterSigma = 4f;       // 공간 필터의 가시도 차이 허용 = 이 값 × 표준편차 (SVGF 의 σ_l)
        const float k_FilterPenumbra = 0.12f; // 공간 필터 한 단계의 σ (월드) = 반그림자 너비 × 이 값 (3 단계를 합쳐도 반그림자가 약 16 % 만 넓어진다)
        const int k_MaxSamples = 16, k_MaxFilterIterations = 5;

        // 진단 스위치 (비용 분해용 — 테스트가 리플렉션으로 켠다): 가속 구조 빌드 / 레이 디스패치 / 알파 테스트 생략, 늘 빌드
        static bool s_DebugSkipBuild, s_DebugSkipDispatch, s_DebugForceOpaque, s_DebugAlwaysBuild;
        // 진단: 디노이즈 출력을 "다시 투영한 자리의 지난 깊이와 예상 깊이의 상대 오차 / 0.4 %" 로 바꾼다 (다시 투영이 맞으면 평면 위에서 0)
        static bool s_DebugReprojection;
        // 진단: 2 = 모션 벡터 위치와 카메라 다시 투영 위치의 거리 / 4 px, 3 = 모션 벡터로 다시 투영한 픽셀 (s_DebugReprojection 이 꺼져 있을 때)
        static int s_DebugMotion;
        // 진단: 탐침 결과를 "변형 없음" 으로 본다 (에디터에서 경고 / 걸지 않는 경로를 시험)
        static bool s_DebugForceVariantMissing;

        const string k_ProbeShaderName = "MeshletRtVariantProbe";
        const string k_VariantMissingReason =
            "이 빌드에 _MAIN_LIGHT_SHADOWS_SCREEN 셰이더 변형이 없음 (URP 가 빌드에서 지움) — 파이프라인 에셋의 Renderer List 에 든 렌더러 하나에 " +
            "Screen Space Shadows 기능을 켜고 다시 빌드";
        static int s_ScreenVariant;           // 0 = 아직 모름, 1 = 있음, -1 = 없음
        static bool s_ProbePending;           // 탐침을 그렸고 readback 을 기다리는 중
        static Material s_ProbeMaterial;
        static RTHandle s_ProbeTexture;       // 1×1 R8: 탐침 셰이더가 _MAIN_LIGHT_SHADOWS_SCREEN 변형으로 그려지면 1

        static int s_State; // 0 = 아직, 1 = 준비됨, -1 = 못 씀
        static string s_Reason = string.Empty;
        static ComputeShader s_Compute;
        static int s_ShadowKernel, s_CopyKernel, s_RawKernel, s_TemporalKernel, s_FilterKernel, s_ResolveKernel, s_AdditionalKernel;
        // 그림자 패스의 렌더 함수가 마지막으로 쓴 추가 라이트 텍스처 (없으면 null) — 같은 카메라의 뒤따르는 meshlet 색 패스가 읽는다
        static RenderTexture s_ExecutedAdditional;
        internal static RenderTexture executedAdditionalShadows => s_ExecutedAdditional;
        static readonly List<(float key, int index, VisibleLight light)> s_LightCandidates = new List<(float, int, VisibleLight)>();
        static GlobalKeyword s_MainLightShadows, s_MainLightShadowCascades, s_MainLightShadowScreen; // URP 수신자
        static Material s_Material; // 가속 구조 인스턴스용 (실행되지 않는다. AddInstancesIndirect 가 GPU 인스턴싱 머티리얼을 요구)

        /// <summary>레이트레이싱 그림자를 쓸 수 없는 이유 (쓸 수 있으면 빈 문자열).</summary>
        public static string unavailableReason => s_Reason;

        /// <summary>장치와 셰이더가 준비됐는가 (전역 스위치와 무관).</summary>
        public static bool supported
        {
            get
            {
                if (s_State == 0)
                    Initialize();
                return s_State > 0;
            }
        }

        static void Initialize()
        {
            s_State = -1;
            if (!SystemInfo.supportsRayTracing || !SystemInfo.supportsInlineRayTracing)
            {
                s_Reason = "이 장치 / 그래픽 API 는 (인라인) 레이트레이싱을 지원하지 않음";
                return;
            }
            s_Compute = Resources.Load<ComputeShader>(k_ComputeName);
            Shader shader = Resources.Load<Shader>(k_MaterialShaderName);
            if (s_Compute == null || shader == null)
            {
                s_Reason = $"Resources/{k_ComputeName}.compute 또는 Resources/{k_MaterialShaderName}.shader 없음";
                return;
            }
            s_ShadowKernel = s_Compute.FindKernel("CSShadows");
            s_CopyKernel = s_Compute.FindKernel("CSCopyAlpha");
            s_RawKernel = s_Compute.FindKernel("CSShadowsRaw");
            s_TemporalKernel = s_Compute.FindKernel("CSTemporal");
            s_FilterKernel = s_Compute.FindKernel("CSFilter");
            s_ResolveKernel = s_Compute.FindKernel("CSResolve");
            s_AdditionalKernel = s_Compute.FindKernel("CSAdditionalShadows");
            s_MainLightShadows = GlobalKeyword.Create(ShaderKeywordStrings.MainLightShadows);
            s_MainLightShadowCascades = GlobalKeyword.Create(ShaderKeywordStrings.MainLightShadowCascades);
            s_MainLightShadowScreen = GlobalKeyword.Create(ShaderKeywordStrings.MainLightShadowScreen);
            if (!s_Compute.IsSupported(s_ShadowKernel))
            {
                s_Reason = "그림자 컴퓨트 커널을 이 장치에서 쓸 수 없음";
                return;
            }
            s_Material = new Material(shader) { name = "Meshlet RT Instance", hideFlags = HideFlags.HideAndDontSave, enableInstancing = true };
            Shader probe = Resources.Load<Shader>(k_ProbeShaderName);
            if (probe != null && probe.isSupported)
                s_ProbeMaterial = new Material(probe) { name = "Meshlet RT Variant Probe", hideFlags = HideFlags.HideAndDontSave };
            else if (s_ScreenVariant == 0)
                s_ScreenVariant = 1; // 탐침을 쓸 수 없으면 확인하지 못한다 → 있는 것으로 본다
            s_Reason = string.Empty;
            s_State = 1;
        }

        /// <summary>이 카메라에 레이트레이싱 그림자를 만들 수 있는가 (렌더러 설정과 무관한 조건).</summary>
        public static bool IsAvailable(Camera camera, out string reason)
        {
            if (!enabled) { reason = "Off (전역 스위치 MeshletRayTracing.enabled)"; return false; }
            if (!supported) { reason = s_Reason; return false; }
            if (!MeshletUrpLighting.available) { reason = "URP Lit PS 를 쓸 수 없음 (" + MeshletUrpLighting.unavailableReason + ")"; return false; }
            if (!MeshShaderNative.supportsDepthNormals) { reason = "플러그인 DLL 이 예전 버전 (깊이 프리패스 없음)"; return false; }
            if (camera.orthographic) { reason = "직교 카메라 (지원 안 함)"; return false; }
            reason = string.Empty;
            return true;
        }

        // ------------------------------------------------------------------
        // 카메라마다
        // ------------------------------------------------------------------

        sealed class CameraState
        {
            public RTHandle texture;
            public RTHandle additional;       // 추가 라이트 그림자 (RGBA8, 채널 = 슬롯). 처음 쓸 때 만든다
            public int width, height;
            public TextureHandle graphHandle; // 이번 RenderGraph 기록에서 가져온 핸들 (s_RecordedCamera 가 이 카메라일 때만 유효)
            // 디노이즈 (소프트 섀도): 프레임 사이에 번갈아 쓰는 누적 (가시도, 프레임 수, 가리개 거리) / 선형 깊이. history = 지난 프레임이 쓴 쪽
            public readonly RTHandle[] accum = new RTHandle[2], linearDepth = new RTHandle[2];
            public int history;
            public bool historyValid;
            public Matrix4x4 previousViewProj;  // 지터 없는 GPU viewProj, 카메라 기준 (뷰 행렬의 이동 성분 없음)
            public Vector3 previousPosition;
            public int frame;                 // 표본 번호 (이 카메라의 그림자 패스가 돈 횟수)
            public bool usedMotion;           // 마지막 그림자 패스가 모션 벡터로 다시 투영했다
            public int lastFrameCount = -1;   // 마지막 그림자 패스의 Time.frameCount (같은 프레임에 두 번 그리면 URP 모션 벡터의 '이전' 과 어긋난다)

            public void ReleaseHistory()
            {
                for (int i = 0; i < 2; i++)
                {
                    accum[i]?.Release();
                    linearDepth[i]?.Release();
                    accum[i] = linearDepth[i] = null;
                }
                historyValid = false;
            }

            public void Release()
            {
                texture?.Release();
                texture = null;
                additional?.Release();
                additional = null;
                ReleaseHistory();
            }
        }

        static readonly Dictionary<Camera, CameraState> s_Cameras = new Dictionary<Camera, CameraState>();
        static readonly List<Camera> s_DeadCameras = new List<Camera>();
        static Camera s_RequestCamera;   // 이번 beginCameraRendering 에서 레이트레이싱 그림자를 받겠다는 렌더러가 있다
        static Camera s_ReceiverCamera;  // 이번 카메라에서 URP 수신자에게도 건다 (BeginCamera 가 정한다)
        static Camera s_RecordedCamera;  // 이번 카메라 렌더에서 그림자 패스가 기록됐다 (색 패스가 확인)
        static bool s_ReceiversApplied;  // 이번 카메라의 그림자 패스가 URP 수신자 키워드를 걸었다 (되돌리는 패스가 확인)
        static bool s_ReceiverAfterUrp;  // 이 카메라의 렌더러에 URP Screen Space Shadows 가 켜져 있다 → 그림자 패스를 그 뒤에 돌린다
        static ShadowPass s_Pass;
        static ReceiverRestorePass s_RestorePass;
        static bool s_Subscribed;
        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo s_RendererFeatures = typeof(ScriptableRenderer).GetField("m_RendererFeatures", k_Any);

        /// <summary>
        /// MeshletBatcher.OnBeginCamera 처음 (URP 전역 값 스냅샷 / 렌더러 패스보다 먼저): URP 수신자에게 걸 카메라면 되돌리는 패스를 먼저 넣는다
        /// (같은 이벤트의 meshlet 패스들보다 앞 — 스냅샷이 되돌린 뒤의 URP 전역 값을 읽게).
        /// </summary>
        internal static void BeginCamera(Camera camera)
        {
            s_ReceiverCamera = null;
            s_RequestCamera = null;
            if (!sceneReceivers)
            {
                sceneReceiverStatus = "Off";
                return;
            }
            if (!WantsSceneReceivers(camera, out ScriptableRenderer renderer, out bool afterUrp, out string reason))
            {
                if (camera.cameraType == CameraType.Game)
                    sceneReceiverStatus = "걸지 않음: " + reason;
                return;
            }
            s_ReceiverCamera = camera;
            s_ReceiverAfterUrp = afterUrp;
            s_RestorePass ??= new ReceiverRestorePass();
            s_RestorePass.renderPassEvent = k_RestoreEvent;
            renderer.EnqueuePass(s_RestorePass);
        }

        /// <summary>
        /// 이 카메라에서 URP 수신자에게도 레이트레이싱 그림자를 걸 것인가: Game / Scene 카메라, 포워드 UniversalRenderer,
        /// 필요한 셰이더 변형이 빌드에 있고, rayTracing 을 켠 활성 MeshletRenderer 가 (카메라 컬링 마스크 안에) 하나라도 있을 때.
        /// 렌더러가 화면 밖이어도 건다 (meshlet 이 시야에서 나갈 때 URP 수신자의 그림자가 섀도맵으로 바뀌어 튀지 않게).
        /// afterUrpShadows = 이 렌더러에 URP Screen Space Shadows 기능이 켜져 있다 (그림자 패스를 그 패스 뒤에 돌려 텍스처를 바꿔 건다).
        /// </summary>
        static bool WantsSceneReceivers(Camera camera, out ScriptableRenderer renderer, out bool afterUrpShadows, out string reason)
        {
            renderer = null;
            afterUrpShadows = false;
            if (s_ScreenVariant < 0) { reason = k_VariantMissingReason; return false; }
            if (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView) { reason = "Game / Scene 카메라가 아님"; return false; }
            if (!includeSceneRenderers) { reason = "includeSceneRenderers 가 꺼짐 (씬 렌더러가 가속 구조에 없음)"; return false; }
            if (!IsAvailable(camera, out reason))
                return false;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer is not UniversalRenderer universal) { reason = "UniversalRenderer 가 아님"; return false; }
            if (MeshletGBuffer.IsDeferred(universal))
            {
                reason = "디퍼드 렌더링 (지원 안 함)";
                return false;
            }
            if (s_RendererFeatures?.GetValue(universal) is List<ScriptableRendererFeature> features)
                foreach (ScriptableRendererFeature f in features)
                    if (f != null && f.isActive && f.GetType().Name == "ScreenSpaceShadows")
                        afterUrpShadows = true;
            bool any = false;
            IReadOnlyList<MeshletRenderer> renderers = MeshletBatcher.renderers;
            for (int i = 0; i < renderers.Count && !any; i++)
            {
                MeshletRenderer r = renderers[i];
                any = r != null && r.rayTracing && r.isActiveAndEnabled && (camera.cullingMask & (1 << r.gameObject.layer)) != 0;
            }
            if (!any) { reason = "rayTracing 을 켠 MeshletRenderer 가 없음"; return false; }
            renderer = universal;
            reason = string.Empty;
            return true;
        }

        /// <summary>
        /// 이 카메라의 그림자 디노이즈가 모션 벡터로 다시 투영하려 하는가 (설정 기준 — 그림자 패스가 URP 에 모션 벡터를 요청하고,
        /// 움직이는 MeshletRenderer 가 모션 벡터 패스를 깊이 프리패스 뒤로 당길지 정한다).
        /// </summary>
        internal static bool WantsMotionVectors(Camera camera) =>
            enabled && motionVectorReprojection && denoise && temporalAccumulation && maxHistoryFrames > 1 && lightAngularDiameter > 0f &&
            camera.cameraType == CameraType.Game && !camera.orthographic;

        /// <summary>이 카메라의 마지막 그림자 패스가 모션 벡터로 다시 투영했는가 (진단 / 테스트).</summary>
        public static bool UsedMotionVectors(Camera camera) =>
            camera != null && s_Cameras.TryGetValue(camera, out CameraState state) && state.usedMotion;

        /// <summary>렌더러 BeginCamera: 이 카메라에서 레이트레이싱 그림자를 받는다 → EndCamera 가 가속 구조를 맞추고 그림자 패스를 넣는다.</summary>
        internal static void Request(Camera camera) => s_RequestCamera = camera;

        /// <summary>MeshletBatcher.OnBeginCamera 끝 (모든 렌더러의 프리패스 + 깊이 복사 패스를 넣은 뒤 — 같은 이벤트라 그 뒤에 실행된다).</summary>
        internal static void EndCamera(Camera camera)
        {
            if (s_RequestCamera != camera && s_ReceiverCamera != camera)
                return;
            s_RequestCamera = null;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null || !IsAvailable(camera, out _))
                return;
            if (!s_Subscribed)
            {
                s_Subscribed = true;
                RenderPipelineManager.endCameraRendering += OnEndCamera;
            }
            SyncScene();
            s_Pass ??= new ShadowPass();
            // URP Screen Space Shadows 가 켜진 렌더러: 그 패스 (AfterRenderingPrePasses + 1) 가 섀도맵으로 만든 화면 공간 그림자를 전역 텍스처에
            // 걸고 키워드를 켠다 → 우리 패스를 그 뒤 (+2) 에 돌려 전역 텍스처를 레이트레이싱 그림자로 바꾼다. 키워드 / 상수는 평소처럼 걸고 되돌린다
            // (URP 의 되돌리기 패스는 투명 앞에서 같은 값을 한 번 더 설정한다).
            s_Pass.renderPassEvent = s_ReceiverCamera == camera && s_ReceiverAfterUrp ? k_Event + 2 : k_Event;
            // 불투명 앞에서 깊이가 필요 → URP 가 깊이 프리패스를 만든다. 모션 벡터를 요청하면 URP 가 프리패스 직후 (이 패스 앞) 에 그린다
            s_Pass.ConfigureInput(WantsMotionVectors(camera) ? ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Motion : ScriptableRenderPassInput.Depth);
            data.scriptableRenderer.EnqueuePass(s_Pass);
        }

        static void OnEndCamera(ScriptableRenderContext context, Camera camera)
        {
            if (s_RecordedCamera == camera)
                s_RecordedCamera = null;
            if (s_ReceiverCamera == camera)
                s_ReceiverCamera = null;
        }

        /// <summary>
        /// 진단 / 테스트: 이 카메라의 마지막 레이트레이싱 그림자 텍스처 (R8, 1 = 밝음, 그림자 강도 반영). 그림자 패스가 돈 적이 없으면 null.
        /// </summary>
        public static RenderTexture GetShadowTexture(Camera camera) =>
            camera != null && s_Cameras.TryGetValue(camera, out CameraState state) && state.texture != null ? state.texture.rt : null;

        /// <summary>
        /// 색 패스 (RecordRenderGraph): 이 카메라의 이번 렌더에서 만든 레이트레이싱 그림자 텍스처. 그림자 패스가 기록되지 않았으면 false.
        /// </summary>
        internal static bool TryGetShadowTexture(Camera camera, out TextureHandle handle)
        {
            handle = TextureHandle.nullHandle;
            if (s_RecordedCamera != camera || !s_Cameras.TryGetValue(camera, out CameraState state) || !state.graphHandle.IsValid())
                return false;
            handle = state.graphHandle;
            return true;
        }

        static CameraState GetCameraState(Camera camera, int width, int height)
        {
            if (!s_Cameras.TryGetValue(camera, out CameraState state))
            {
                // 없어진 카메라의 텍스처 정리 (카메라가 늘 때만 훑는다)
                foreach (var kv in s_Cameras)
                    if (kv.Key == null)
                        s_DeadCameras.Add(kv.Key);
                foreach (Camera dead in s_DeadCameras)
                {
                    s_Cameras[dead].Release();
                    s_Cameras.Remove(dead);
                }
                s_DeadCameras.Clear();
                state = new CameraState();
                s_Cameras.Add(camera, state);
            }
            if (state.texture == null || state.width != width || state.height != height)
            {
                state.texture?.Release();
                state.texture = RTHandles.Alloc(width, height, GraphicsFormat.R8_UNorm, enableRandomWrite: true, filterMode: FilterMode.Point,
                    wrapMode: TextureWrapMode.Clamp, name: "Meshlet RT Shadow " + camera.name);
                state.additional?.Release();
                state.additional = null;
                state.width = width;
                state.height = height;
                state.ReleaseHistory();
            }
            return state;
        }

        /// <summary>진단 / 테스트: 이 카메라의 마지막 추가 라이트 그림자 텍스처 (RGBA8, 채널 = 슬롯). 만든 적이 없으면 null.</summary>
        public static RenderTexture GetAdditionalShadowTexture(Camera camera) =>
            camera != null && s_Cameras.TryGetValue(camera, out CameraState state) && state.additional != null ? state.additional.rt : null;

        /// <summary>
        /// 레이트레이싱으로 처리할 추가 라이트를 고른다: URP 가 이 카메라에 고른 보이는 라이트 가운데 그림자를 드리우는 점 / 스폿 라이트,
        /// 카메라에 가까운 것 (거리 − 범위) 부터 maxAdditionalLights 개. 슬롯마다 URP 추가 라이트 인덱스 (셰이더의 _AdditionalLights* 인덱스:
        /// 보이는 라이트 순서에서 메인 라이트를 뺀 것 — URP ForwardLights.SetupAdditionalLightConstants 와 같은 규칙) 를 적는다.
        /// </summary>
        static int SelectAdditionalLights(UniversalLightData lightData, Vector3 cameraPosition, Vector4[] positions, Vector4[] directions,
            Vector4[] parameters, out Vector4 slots)
        {
            slots = new Vector4(-1f, -1f, -1f, -1f);
            int limit = Mathf.Clamp(maxAdditionalLights, 0, k_MaxAdditionalLights);
            if (!additionalLights || limit == 0)
                return 0;
            s_LightCandidates.Clear();
            int additionalIndex = 0;
            for (int i = 0; i < lightData.visibleLights.Length; i++)
            {
                if (i == lightData.mainLightIndex)
                    continue;
                int index = additionalIndex++;
                if (index >= lightData.additionalLightsCount)
                    break;
                VisibleLight visible = lightData.visibleLights[i];
                Light light = visible.light;
                if (light == null || light.shadows == LightShadows.None || light.shadowStrength <= 0f ||
                    (visible.lightType != LightType.Spot && visible.lightType != LightType.Point))
                    continue;
                Vector3 position = visible.localToWorldMatrix.GetColumn(3);
                s_LightCandidates.Add((Vector3.Distance(position, cameraPosition) - visible.range, index, visible));
            }
            s_LightCandidates.Sort(static (a, b) => a.key != b.key ? a.key.CompareTo(b.key) : a.index.CompareTo(b.index));
            int count = Mathf.Min(limit, s_LightCandidates.Count);
            for (int s = 0; s < count; s++)
            {
                VisibleLight visible = s_LightCandidates[s].light;
                Vector3 position = visible.localToWorldMatrix.GetColumn(3);
                Vector3 forward = ((Vector3)visible.localToWorldMatrix.GetColumn(2)).normalized;
                bool spot = visible.lightType == LightType.Spot;
                positions[s] = new Vector4(position.x, position.y, position.z, visible.range);
                directions[s] = new Vector4(forward.x, forward.y, forward.z, spot ? Mathf.Cos(visible.spotAngle * 0.5f * Mathf.Deg2Rad) : -2f);
                parameters[s] = new Vector4(visible.light.shadowStrength, Mathf.Max(0f, visible.light.shadowNearPlane), 0f, 0f);
                slots[s] = s_LightCandidates[s].index;
            }
            s_LightCandidates.Clear();
            return count;
        }

        /// <summary>디노이즈용 누적 / 선형 깊이 텍스처 (처음 쓸 때 만든다. 크기가 바뀌면 GetCameraState 가 지운다).</summary>
        static void EnsureHistory(CameraState state, Camera camera)
        {
            if (state.accum[0] != null)
                return;
            for (int i = 0; i < 2; i++)
            {
                state.accum[i] = RTHandles.Alloc(state.width, state.height, GraphicsFormat.R16G16B16A16_SFloat, enableRandomWrite: true,
                    filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: $"Meshlet RT Shadow Accum {i} {camera.name}");
                state.linearDepth[i] = RTHandles.Alloc(state.width, state.height, GraphicsFormat.R32_SFloat, enableRandomWrite: true,
                    filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: $"Meshlet RT Shadow Depth {i} {camera.name}");
            }
            state.historyValid = false;
        }

        sealed class ShadowPass : ScriptableRenderPass
        {
            class PassData
            {
                public TextureHandle depth, shadow;
                public int width, height;
                public bool build;
                public Matrix4x4 invViewProj;
                public Vector4 light, cameraPos, cameraForward, parameters, alphaParameters, soft;
                // 디노이즈
                public bool denoise;
                public int filterIterations;
                public TextureHandle raw, workA, workB, accumPrev, accum, linearPrev, linear;
                public TextureHandle probe;   // 셰이더 변형 탐침 (그리지 않으면 무효 핸들)
                public Matrix4x4 previousViewProj, reprojectInv;
                public Vector4 previousCamera, previousForward, depthParameters, filterParameters;
                public bool motion;
                public TextureHandle motionColor, motionDepth;
                // 추가 라이트
                public int additionalCount;
                public TextureHandle additional;
                public RenderTexture additionalTexture;
                public Vector4 additionalSlots;
                public readonly Vector4[] additionalPositions = new Vector4[k_MaxAdditionalLights], additionalDirections = new Vector4[k_MaxAdditionalLights],
                    additionalParameters = new Vector4[k_MaxAdditionalLights];
                // URP 수신자
                public bool receivers;
                public Vector4 receiverShadowParams;
            }

            public ShadowPass() { profilingSampler = new ProfilingSampler("Meshlet RT Shadows"); }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                Camera camera = cameraData.camera;
                if (s_State <= 0 || s_Rtas == null || resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return;
                if (!resourceData.cameraDepthTexture.IsValid())
                {
                    status = $"그리지 않음: _CameraDepthTexture 없음 — {camera.name}";
                    return;
                }
                TextureDesc depthDesc = renderGraph.GetTextureDesc(resourceData.cameraDepthTexture);
                if (depthDesc.msaaSamples != MSAASamples.None || depthDesc.width <= 0 || depthDesc.height <= 0)
                {
                    status = $"그리지 않음: 깊이 텍스처가 MSAA — {camera.name}";
                    return;
                }
                CameraState state = GetCameraState(camera, depthDesc.width, depthDesc.height);
                state.graphHandle = renderGraph.ImportTexture(state.texture);
                s_RecordedCamera = camera;

                // 메인 라이트 (URP 가 고른 것). 방향광이 아니거나 그림자를 끈 라이트면 강도 0 → 텍스처는 전부 1.
                var lightData = frameData.Get<UniversalLightData>();
                Vector3 toLight = Vector3.up;
                float strength = 0f;
                Light mainLight = null;
                if (lightData.mainLightIndex >= 0 && lightData.mainLightIndex < lightData.visibleLights.Length)
                {
                    VisibleLight visible = lightData.visibleLights[lightData.mainLightIndex];
                    toLight = -((Vector3)visible.localToWorldMatrix.GetColumn(2)).normalized;
                    mainLight = visible.light;
                    if (visible.lightType == LightType.Directional && mainLight != null && mainLight.shadows != LightShadows.None && cameraData.maxShadowDistance > 0f)
                        strength = mainLight.shadowStrength;
                }

                // meshlet 색 패스 C.viewProj 와 같은 식 (MeshletRenderer.BuildConstants): 지터 포함, 중간 RT
                Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true);
                Matrix4x4 viewProj = gpuProj * cameraData.GetViewMatrix();
                float pixelPerDepth = 2f * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(1, depthDesc.height);
                Transform t = camera.transform;
                Vector3 position = cameraData.worldSpaceCameraPos, forward = t.forward;

                // 빌드: 씬 렌더러를 Unity 가 관리하면 (Automatic) 매번, 아니면 바뀐 뒤 몇 번만
                bool build = (s_RtasAutomatic || s_BuildCountdown > 0 || s_DebugAlwaysBuild) && !s_DebugSkipBuild;
                if (s_BuildCountdown > 0 && --s_BuildCountdown == 0)
                    s_StatsDirty = true;

                // 소프트 섀도 / 디노이즈
                float angle = Mathf.Clamp(lightAngularDiameter, 0f, 30f);
                bool soft = angle > 0f && strength > 0f;
                int samples = soft ? Mathf.Clamp(Mathf.Max(samplesPerPixel, Application.isPlaying ? 1 : editModeSamples), 1, k_MaxSamples) : 1;
                bool denoised = soft && denoise;
                bool temporal = denoised && temporalAccumulation && maxHistoryFrames > 1;
                int iterations = denoised ? Mathf.Clamp(filterIterations, 0, k_MaxFilterIterations) : 0;
                if (denoised)
                    EnsureHistory(state, camera);
                else
                    state.historyValid = false;
                int current = 1 - state.history;
                int sampleFrame = denoised && !temporal ? 0 : state.frame; // 시간 누적이 없으면 프레임마다 같은 무늬 (어른거리지 않게)
                // 모션 벡터: URP 가 이 카메라에 만들었고 (깊이 프리패스 직후에 그린다) 깊이 텍스처와 같은 크기일 때
                // URP 의 '이전' (카메라 viewProj / 물체 변환) 은 프레임 단위다. 우리 누적은 이 카메라의 지난 그림자 패스 기준이라, 같은 프레임에
                // 이 카메라를 두 번째로 그릴 때 (수동 Camera.Render 등) 는 둘이 어긋난다 → 그때는 카메라 다시 투영만 쓴다
                bool firstThisFrame = state.lastFrameCount != Time.frameCount;
                state.lastFrameCount = Time.frameCount;
                bool motion = temporal && firstThisFrame && WantsMotionVectors(camera) && resourceData.motionVectorColor.IsValid() && resourceData.motionVectorDepth.IsValid();
                if (motion)
                {
                    TextureDesc motionDesc = renderGraph.GetTextureDesc(resourceData.motionVectorColor);
                    motion = motionDesc.width == depthDesc.width && motionDesc.height == depthDesc.height && motionDesc.msaaSamples == MSAASamples.None;
                }
                state.usedMotion = motion;
                modeStatus = !soft ? "하드 (레이 1개)"
                    : $"소프트 {angle:0.##}° × 레이 {samples}개" + (!denoised ? ", 디노이즈 없음"
                        : $", 디노이즈 ({(temporal ? $"누적 {Mathf.Max(1, maxHistoryFrames)}" : "누적 없음")} + 필터 {iterations}{(motion ? ", 모션 벡터" : "")})");

                // URP 수신자: 메인 라이트 그림자가 있을 때만 건다 (강도 0 이면 URP 도 그림자가 없다 — 그대로 둔다)
                bool receivers = s_ReceiverCamera == camera && strength > 0f;
                s_ReceiversApplied = receivers;
                if (s_ReceiverCamera == camera)
                    sceneReceiverStatus = !receivers ? $"걸지 않음: 메인 라이트 그림자 없음 — {camera.name}"
                        : "URP 불투명 패스에 걸음" + (s_ReceiverAfterUrp ? " (URP Screen Space Shadows 뒤에서 바꿔 걺)" : "") +
                          (s_ScreenVariant == 0 ? " (셰이더 변형 확인 중)" : "") + $" — {camera.name}";
                // 필요한 셰이더 변형이 이 빌드에 있는지 아직 모르면 이번 패스에서 탐침을 그린다 (한 번, 결과는 몇 프레임 뒤)
                bool probe = receivers && s_ScreenVariant == 0 && !s_ProbePending && s_ProbeMaterial != null;
                if (probe)
                {
                    s_ProbeTexture ??= RTHandles.Alloc(1, 1, GraphicsFormat.R8_UNorm, filterMode: FilterMode.Point, name: "Meshlet RT Variant Probe");
                    s_ProbePending = true;
                }

                using (var builder = renderGraph.AddUnsafePass<PassData>("Meshlet RT Shadows", out var passData, profilingSampler))
                {
                    passData.depth = resourceData.cameraDepthTexture;
                    passData.shadow = state.graphHandle;
                    passData.width = depthDesc.width;
                    passData.height = depthDesc.height;
                    passData.build = build;
                    passData.invViewProj = viewProj.inverse;
                    passData.light = new Vector4(toLight.x, toLight.y, toLight.z, strength);
                    passData.cameraPos = new Vector4(position.x, position.y, position.z, pixelPerDepth * Mathf.Max(0f, shadowBiasPixels));
                    passData.cameraForward = new Vector4(forward.x, forward.y, forward.z, Mathf.Max(0f, shadowBiasMin));
                    passData.parameters = new Vector4(Mathf.Max(camera.farClipPlane * 4f, 1000f), depthDesc.width, depthDesc.height, s_RtasAutomatic ? 1f : 0f);
                    passData.alphaParameters = new Vector4(s_AlphaRecords.Count, s_DebugForceOpaque ? 1f : 0f, 0f, 0f);
                    float tanHalfAngle = soft ? Mathf.Tan(angle * 0.5f * Mathf.Deg2Rad) : 0f;
                    passData.soft = new Vector4(tanHalfAngle, samples, sampleFrame & 0xFFFF, 0f);
                    // 필터: y = 가시도 차이 허용, z = 깊이 1 에서 픽셀의 월드 크기, w = 가리개 거리 → σ (x = 간격은 단계마다)
                    passData.filterParameters = new Vector4(0f, k_FilterSigma, pixelPerDepth, 2f * tanHalfAngle * k_FilterPenumbra);
                    passData.denoise = denoised;
                    passData.filterIterations = iterations;
                    passData.receivers = receivers;
                    // 추가 라이트: 고르고, 있으면 이 카메라의 RGBA8 텍스처에 쓴다
                    passData.additionalCount = SelectAdditionalLights(lightData, position, passData.additionalPositions, passData.additionalDirections,
                        passData.additionalParameters, out passData.additionalSlots);
                    passData.additional = TextureHandle.nullHandle;
                    passData.additionalTexture = null;
                    if (passData.additionalCount > 0)
                    {
                        state.additional ??= RTHandles.Alloc(state.width, state.height, GraphicsFormat.R8G8B8A8_UNorm, enableRandomWrite: true,
                            filterMode: FilterMode.Point, wrapMode: TextureWrapMode.Clamp, name: "Meshlet RT Additional Shadows " + camera.name);
                        passData.additional = renderGraph.ImportTexture(state.additional);
                        passData.additionalTexture = state.additional.rt;
                        builder.UseTexture(passData.additional, AccessFlags.Write);
                    }
                    additionalLightCount = passData.additionalCount;
                    additionalLightSlots = passData.additionalSlots;
                    if (passData.additionalCount > 0)
                        modeStatus += $", 추가 라이트 {passData.additionalCount}개 (하드)";
                    passData.probe = TextureHandle.nullHandle;
                    if (probe)
                    {
                        passData.probe = renderGraph.ImportTexture(s_ProbeTexture);
                        builder.UseTexture(passData.probe, AccessFlags.Write);
                    }
                    passData.receiverShadowParams = new Vector4(strength, 0f, 0f, 0f); // 거리 페이드 0 (z, w) — 화면 공간 그림자는 x, y 를 읽지 않는다
                    builder.UseTexture(passData.depth, AccessFlags.Read);
                    builder.UseTexture(passData.shadow, AccessFlags.Write);
                    if (denoised)
                    {
                        // 이 패스 안에서만 쓰는 텍스처 (RenderGraph 풀): 레이 결과, 필터 작업 2 장
                        var desc = new TextureDesc(depthDesc.width, depthDesc.height)
                        {
                            format = GraphicsFormat.R16G16_SFloat, enableRandomWrite = true, filterMode = FilterMode.Point, name = "Meshlet RT Shadow Raw",
                        };
                        passData.raw = builder.CreateTransientTexture(desc);
                        desc.name = "Meshlet RT Shadow Work A";
                        passData.workA = builder.CreateTransientTexture(desc);
                        desc.name = "Meshlet RT Shadow Work B";
                        passData.workB = builder.CreateTransientTexture(desc);
                        passData.accumPrev = renderGraph.ImportTexture(state.accum[state.history]);
                        passData.accum = renderGraph.ImportTexture(state.accum[current]);
                        passData.linearPrev = renderGraph.ImportTexture(state.linearDepth[state.history]);
                        passData.linear = renderGraph.ImportTexture(state.linearDepth[current]);
                        builder.UseTexture(passData.accumPrev, AccessFlags.Read);
                        builder.UseTexture(passData.linearPrev, AccessFlags.Read);
                        builder.UseTexture(passData.accum, AccessFlags.ReadWrite);
                        builder.UseTexture(passData.linear, AccessFlags.Write);
                        passData.motion = motion;
                        if (motion)
                        {
                            passData.motionColor = resourceData.motionVectorColor;
                            passData.motionDepth = resourceData.motionVectorDepth;
                            builder.UseTexture(passData.motionColor, AccessFlags.Read);
                            builder.UseTexture(passData.motionDepth, AccessFlags.Read);
                        }
                        // 다시 투영: 지터 없는 투영 (원근 투영의 지터는 m02 / m12 뿐) × 이동 성분을 뺀 뷰 행렬 = 카메라 기준 viewProj.
                        // 카메라 위치 차이는 따로 더한다 (큰 월드 좌표에서도 float 오차가 없고, 멈춘 카메라는 정확히 같은 픽셀로 간다)
                        Matrix4x4 projection = cameraData.GetProjectionMatrix();
                        projection.m02 = camera.projectionMatrix.m02;
                        projection.m12 = camera.projectionMatrix.m12;
                        Matrix4x4 view = cameraData.GetViewMatrix();
                        view.m03 = view.m13 = view.m23 = 0f;
                        Matrix4x4 relativeViewProj = GL.GetGPUProjectionMatrix(projection, true) * view;
                        bool history = temporal && state.historyValid;
                        Vector3 moved = position - state.previousPosition;
                        passData.reprojectInv = relativeViewProj.inverse;
                        passData.previousViewProj = state.previousViewProj;
                        passData.previousCamera = new Vector4(moved.x, moved.y, moved.z, history ? 1f : 0f);
                        passData.previousForward = new Vector4(0f, 0f, 0f, Mathf.Max(1, maxHistoryFrames));
                        // 눈 깊이 = m23 / (장치 깊이 + m22) (원근 투영: clip.z = m22·z + m23, clip.w = −z)
                        passData.depthParameters = new Vector4(gpuProj.m22, gpuProj.m23, samples, s_DebugReprojection ? 1f : s_DebugMotion);
                        state.history = current;
                        state.historyValid = true;
                        state.previousViewProj = relativeViewProj;
                        state.previousPosition = position;
                    }
                    state.frame++;
                    shadowPassCount++;
                    if (receivers)
                        receiverPassCount++;
                    if (receivers)
                        builder.SetGlobalTextureAfterPass(passData.shadow, k_ScreenShadowId);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) => Execute(data, ctx));
                }
                status = $"{depthDesc.width}×{depthDesc.height}, 그림자 강도 {strength:0.##}, meshlet 렌더러 {casterCount:N0} / 인스턴스 {meshletInstanceCount:N0}, " +
                         $"가속 구조 인스턴스 {instanceCount:N0} · {accelerationStructureBytes / 1048576.0:0.0} MB, 알파 기록 {s_AlphaRecords.Count} — {camera.name}";
            }

            static void Execute(PassData data, UnsafeGraphContext ctx)
            {
                if (s_Rtas == null || s_Compute == null || s_AlphaRecordBuffer == null)
                    return;
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                if (data.build)
                    cmd.BuildRayTracingAccelerationStructure(s_Rtas);
                if (data.receivers)
                {
                    // URP ScreenSpaceShadowsPass 와 같은 키워드 (전역 텍스처는 SetGlobalTextureAfterPass). 되돌리기 = ReceiverRestorePass
                    cmd.SetKeyword(s_MainLightShadows, false);
                    cmd.SetKeyword(s_MainLightShadowCascades, false);
                    cmd.SetKeyword(s_MainLightShadowScreen, true);
                    cmd.SetGlobalVector(k_MainLightShadowParamsId, data.receiverShadowParams);
                    if (data.probe.IsValid() && s_ProbeMaterial != null && s_ProbeTexture != null)
                    {
                        // 탐침: URP 셰이더와 같은 multi_compile 줄을 가진 셰이더를 지금의 키워드 상태 (SCREEN 만 켬) 로 그린다.
                        // SCREEN 변형이 빌드에 있으면 1, 지워졌으면 Unity 가 다른 변형으로 그려 0.
                        cmd.SetRenderTarget(data.probe);
                        cmd.DrawProcedural(Matrix4x4.identity, s_ProbeMaterial, 0, MeshTopology.Triangles, 3);
                        cmd.RequestAsyncReadback(s_ProbeTexture.rt, OnVariantProbe);
                    }
                }
                // 추가 라이트 슬롯: 플러그인 PS 가 URP 전역 값 스냅샷으로 읽는다 (없으면 전부 -1 → 섀도맵 경로)
                cmd.SetGlobalVector(k_SlotLightsId, data.additionalCount > 0 && !s_DebugSkipDispatch ? data.additionalSlots : new Vector4(-1f, -1f, -1f, -1f));
                s_ExecutedAdditional = data.additionalCount > 0 && !s_DebugSkipDispatch ? data.additionalTexture : null;
                if (s_DebugSkipDispatch)
                    return;
                int groupsX = (data.width + 7) / 8, groupsY = (data.height + 7) / 8;
                // 레이: 디노이즈면 가시도 + 가리개 거리 (CSShadowsRaw), 아니면 바로 R8 (CSShadows)
                int k = data.denoise ? s_RawKernel : s_ShadowKernel;
                cmd.SetRayTracingAccelerationStructure(s_Compute, k, k_SceneId, s_Rtas);
                cmd.SetComputeTextureParam(s_Compute, k, k_DepthId, data.depth);
                if (data.denoise)
                    cmd.SetComputeTextureParam(s_Compute, k, k_RawOutId, data.raw);
                else
                    cmd.SetComputeTextureParam(s_Compute, k, k_ShadowId, data.shadow);
                cmd.SetComputeBufferParam(s_Compute, k, k_AlphaRecordsId, s_AlphaRecordBuffer);
                cmd.SetComputeBufferParam(s_Compute, k, k_AlphaUvsId, s_AlphaUvBuffer);
                cmd.SetComputeTextureParam(s_Compute, k, k_AlphaTexturesId, s_AlphaArray);
                cmd.SetComputeMatrixParam(s_Compute, k_InvViewProjId, data.invViewProj);
                cmd.SetComputeVectorParam(s_Compute, k_LightId, data.light);
                cmd.SetComputeVectorParam(s_Compute, k_CameraId, data.cameraPos);
                cmd.SetComputeVectorParam(s_Compute, k_CameraForwardId, data.cameraForward);
                cmd.SetComputeVectorParam(s_Compute, k_ParamsId, data.parameters);
                cmd.SetComputeVectorParam(s_Compute, k_AlphaParamsId, data.alphaParameters);
                cmd.SetComputeVectorParam(s_Compute, k_SoftId, data.soft);
                cmd.DispatchCompute(s_Compute, k, groupsX, groupsY, 1);

                // 추가 라이트 (점 / 스폿): 슬롯마다 레이 하나 → RGBA8
                if (data.additionalCount > 0)
                {
                    int a = s_AdditionalKernel;
                    cmd.SetRayTracingAccelerationStructure(s_Compute, a, k_SceneId, s_Rtas);
                    cmd.SetComputeTextureParam(s_Compute, a, k_DepthId, data.depth);
                    cmd.SetComputeTextureParam(s_Compute, a, k_AdditionalId, data.additional);
                    cmd.SetComputeBufferParam(s_Compute, a, k_AlphaRecordsId, s_AlphaRecordBuffer);
                    cmd.SetComputeBufferParam(s_Compute, a, k_AlphaUvsId, s_AlphaUvBuffer);
                    cmd.SetComputeTextureParam(s_Compute, a, k_AlphaTexturesId, s_AlphaArray);
                    cmd.SetComputeVectorArrayParam(s_Compute, k_AddPositionId, data.additionalPositions);
                    cmd.SetComputeVectorArrayParam(s_Compute, k_AddDirectionId, data.additionalDirections);
                    cmd.SetComputeVectorArrayParam(s_Compute, k_AddParamsId, data.additionalParameters);
                    cmd.SetComputeVectorParam(s_Compute, k_AddCountId, new Vector4(data.additionalCount, 0f, 0f, 0f));
                    cmd.DispatchCompute(s_Compute, a, groupsX, groupsY, 1);
                }
                if (!data.denoise)
                    return;

                // 시간 누적: 레이 결과 + 지난 누적 → 이번 누적, 선형 깊이, 필터 입력 (가시도, 분산)
                k = s_TemporalKernel;
                cmd.SetComputeTextureParam(s_Compute, k, k_DepthId, data.depth);
                cmd.SetComputeTextureParam(s_Compute, k, k_RawId, data.raw);
                cmd.SetComputeTextureParam(s_Compute, k, k_AccumPrevId, data.accumPrev);
                cmd.SetComputeTextureParam(s_Compute, k, k_LinearPrevId, data.linearPrev);
                cmd.SetComputeTextureParam(s_Compute, k, k_AccumId, data.accum);
                cmd.SetComputeTextureParam(s_Compute, k, k_LinearId, data.linear);
                cmd.SetComputeTextureParam(s_Compute, k, k_WorkOutId, data.workA);
                cmd.SetComputeMatrixParam(s_Compute, k_PrevViewProjId, data.previousViewProj);
                cmd.SetComputeMatrixParam(s_Compute, k_ReprojectInvId, data.reprojectInv);
                cmd.SetComputeVectorParam(s_Compute, k_PrevCameraId, data.previousCamera);
                cmd.SetComputeVectorParam(s_Compute, k_PrevForwardId, data.previousForward);
                cmd.SetComputeVectorParam(s_Compute, k_DepthParamsId, data.depthParameters);
                cmd.SetComputeVectorParam(s_Compute, k_MotionParamsId, new Vector4(data.motion ? 1f : 0f, 0f, 0f, 0f));
                if (data.motion)
                {
                    cmd.SetComputeTextureParam(s_Compute, k, k_MotionId, data.motionColor);
                    cmd.SetComputeTextureParam(s_Compute, k, k_MotionDepthId, data.motionDepth, 0, RenderTextureSubElement.Depth);
                }
                else
                {
                    // 쓰지 않아도 커널의 텍스처는 묶여 있어야 한다
                    cmd.SetComputeTextureParam(s_Compute, k, k_MotionId, data.raw);
                    cmd.SetComputeTextureParam(s_Compute, k, k_MotionDepthId, data.linearPrev);
                }
                cmd.DispatchCompute(s_Compute, k, groupsX, groupsY, 1);

                // 공간 필터: 마지막 단계 (CSResolve) 가 강도를 적용해 R8 로 쓴다. 반복 0 이면 CSResolve 가 복사만
                TextureHandle source = data.workA, target = data.workB;
                Vector4 filter = data.filterParameters;
                for (int i = 0; i < data.filterIterations - 1; i++)
                {
                    k = s_FilterKernel;
                    filter.x = 1 << i;
                    cmd.SetComputeVectorParam(s_Compute, k_FilterId, filter);
                    cmd.SetComputeTextureParam(s_Compute, k, k_WorkInId, source);
                    cmd.SetComputeTextureParam(s_Compute, k, k_LinearInId, data.linear);
                    cmd.SetComputeTextureParam(s_Compute, k, k_AccumInId, data.accum);
                    cmd.SetComputeTextureParam(s_Compute, k, k_WorkOutId, target);
                    cmd.DispatchCompute(s_Compute, k, groupsX, groupsY, 1);
                    (source, target) = (target, source);
                }
                k = s_ResolveKernel;
                filter.x = data.filterIterations > 0 ? 1 << (data.filterIterations - 1) : 0;
                cmd.SetComputeVectorParam(s_Compute, k_FilterId, filter);
                cmd.SetComputeTextureParam(s_Compute, k, k_WorkInId, source);
                cmd.SetComputeTextureParam(s_Compute, k, k_LinearInId, data.linear);
                cmd.SetComputeTextureParam(s_Compute, k, k_AccumInId, data.accum);
                cmd.SetComputeTextureParam(s_Compute, k, k_ShadowId, data.shadow);
                cmd.DispatchCompute(s_Compute, k, groupsX, groupsY, 1);
            }
        }

        static void OnVariantProbe(AsyncGPUReadbackRequest request)
        {
            s_ProbePending = false;
            if (request.hasError || s_ScreenVariant != 0)
                return; // 실패하면 다음 그림자 패스가 다시 그린다
            bool available = request.GetData<byte>()[0] > 127 && !s_DebugForceVariantMissing;
            s_ScreenVariant = available ? 1 : -1;
            if (!available)
                UnityEngine.Debug.LogWarning("[MeshletRayTracing] sceneReceivers: " + k_VariantMissingReason +
                                             ". URP 렌더러는 섀도맵 그림자를 그대로 쓴다 (meshlet 의 레이트레이싱 그림자는 영향 없음).");
        }

        /// <summary>진단 / 테스트: 셰이더 변형 확인을 처음부터 다시 한다 (다음에 URP 수신자를 걸 때 탐침을 다시 그린다).</summary>
        public static void ResetScreenShadowVariantCheck()
        {
            if (!s_ProbePending)
                s_ScreenVariant = s_ProbeMaterial != null || s_State == 0 ? 0 : 1;
        }

        /// <summary>
        /// URP 수신자: 불투명 패스 뒤에 메인 라이트 그림자 키워드 / 상수를 URP 가 설정했던 값으로 되돌린다
        /// (URP ScreenSpaceShadowsPostPass 와 같은 키워드 규칙 + MainLightShadowCasterPass 의 _MainLightShadowParams).
        /// </summary>
        sealed class ReceiverRestorePass : ScriptableRenderPass
        {
            class PassData
            {
                public bool shadows, cascades;
                public Vector4 shadowParams;
            }

            public ReceiverRestorePass() { profilingSampler = new ProfilingSampler("Meshlet RT Shadows Restore"); }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var cameraData = frameData.Get<UniversalCameraData>();
                if (s_RecordedCamera != cameraData.camera || !s_ReceiversApplied)
                    return;
                s_ReceiversApplied = false;
                var shadowData = frameData.Get<UniversalShadowData>();
                using (var builder = renderGraph.AddUnsafePass<PassData>("Meshlet RT Shadows Restore", out var passData, profilingSampler))
                {
                    bool supported = shadowData.supportsMainLightShadows;
                    passData.shadows = supported && shadowData.mainLightShadowCascadesCount == 1;
                    passData.cascades = supported && shadowData.mainLightShadowCascadesCount > 1;
                    passData.shadowParams = UrpMainLightShadowParams(frameData.Get<UniversalRenderingData>(), cameraData, frameData.Get<UniversalLightData>(), shadowData);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) =>
                    {
                        CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                        cmd.SetKeyword(s_MainLightShadowScreen, false);
                        cmd.SetKeyword(s_MainLightShadows, data.shadows);
                        cmd.SetKeyword(s_MainLightShadowCascades, data.cascades);
                        cmd.SetGlobalVector(k_MainLightShadowParamsId, data.shadowParams);
                    });
                }
            }
        }

        /// <summary>
        /// URP MainLightShadowCasterPass 가 이 카메라에 설정한 _MainLightShadowParams (강도, 소프트 품질, 거리 페이드 배율 / 바이어스) 를 다시 계산한다.
        /// 실제 섀도맵을 그린 경우 = SetupMainLightShadowReceiverConstants, 빈 섀도맵 = SetupForEmptyRendering (거리를 제곱하지 않는 것까지 같게).
        /// </summary>
        static Vector4 UrpMainLightShadowParams(UniversalRenderingData renderingData, UniversalCameraData cameraData, UniversalLightData lightData,
            UniversalShadowData shadowData)
        {
            int index = lightData.mainLightIndex;
            Light light = index >= 0 && index < lightData.visibleLights.Length && shadowData.supportsMainLightShadows ? lightData.visibleLights[index].light : null;
            if (light == null)
                return new Vector4(0f, 0f, 1f, 0f);
            bool real = light.shadows != LightShadows.None && renderingData.cullResults.GetShadowCasterBounds(index, out _);
            float distance = real ? cameraData.maxShadowDistance * cameraData.maxShadowDistance : cameraData.maxShadowDistance;
            bool softShadows = light.shadows == LightShadows.Soft && shadowData.supportsSoftShadows;
            MeshletShadows.GetScaleAndBiasForLinearDistanceFade(distance, shadowData.mainLightShadowCascadeBorder, out float fadeScale, out float fadeBias);
            float softQuality = MeshletShadows.SoftShadowQualityToShaderProperty(light, softShadows);
#if UNITY_7000_0_OR_NEWER
            if (real && softQuality >= (int)SoftShadowQuality.High && mainLightPCSS)
                softQuality = (int)SoftShadowQuality.High + 1; // Shadows.hlsl SOFT_SHADOW_QUALITY_PCSS
#endif
            return new Vector4(light.shadowStrength, softQuality, fadeScale, fadeBias);
        }

#if UNITY_7000_0_OR_NEWER
        static readonly PropertyInfo s_MainLightPCSS =
            typeof(UniversalRenderPipelineAsset).GetProperty("mainLightShadowsPCSS", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        /// <summary>현재 URP 에셋의 Main Light Shadows PCSS (Unity 7, internal 속성 리플렉션). 읽지 못하면 false.</summary>
        static bool mainLightPCSS => UniversalRenderPipeline.asset != null && s_MainLightPCSS?.GetValue(UniversalRenderPipeline.asset) is true;
#endif

        // ------------------------------------------------------------------
        // 가속 구조
        // ------------------------------------------------------------------

        /// <summary>
        /// BLAS 입력: 에셋의 레벨 0 삼각형. 정점 = 압축 에셋이면 위치만 푼 버퍼 (이 객체 소유), 아니면 MeshletGpuAsset 의 정점 버퍼 (공유, 48 B 정점의 위치만),
        /// 인덱스 = meshlet 인덱스를 펼친 것 (서브메시마다 연속 구간).
        /// </summary>
        sealed class Geometry
        {
            public MeshletAsset asset;
            public int version;
            public MeshletGpuAsset gpu;                            // 정점 버퍼의 주인 (참조 +1)
            public int uploadSerial;                               // gpu 가 버퍼를 다시 올렸으면 (압축 스위치) 이 지오메트리도 다시 만든다
            public GraphicsBuffer vertices, indices;               // vertices = gpu.vertexBuffer (이 객체가 지우지 않는다), ownsVertices 면 위치 버퍼
            public bool ownsVertices;
            public int vertexCount;
            public uint[] cpuIndices;                              // 알파 기록의 삼각형별 UV 를 만들 때 쓴다
            public int[] rangeSubmesh, rangeStart, rangeCount;
            public int users;
            public bool current => version == asset.version && gpu != null && uploadSerial == gpu.uploadSerial;

            public void Dispose()
            {
                indices?.Dispose();
                if (ownsVertices)
                    vertices?.Dispose();
                gpu?.Release();
                gpu = null;
                vertices = indices = null;
            }
        }

        sealed class Caster
        {
            public Geometry geometry;
            public Material[] sourceMaterials = Array.Empty<Material>(); // 구간마다 (서브메시의 렌더러 머티리얼)
            public bool[] visible = Array.Empty<bool>();
            public List<int> handles = new List<int>();                  // 가속 구조 인스턴스 (직접: 구간마다, 간접: 묶음 × 구간)
            public GraphicsBuffer[] matrixBuffers = Array.Empty<GraphicsBuffer>(); // 간접: 묶음마다 월드 행렬 (숨기지 않은 인스턴스만 앞에서부터)
            public GraphicsBuffer argsBuffer;                            // 간접: 묶음마다 { 시작 0, 수 }
            public int instances;                                        // 원본 인스턴스 수 (숨긴 것 포함)
            public int rtInstances;                                      // 가속 구조에 든 인스턴스 수 (숨기지 않은 것 × 보이는 구간)
            public bool instanced;
            public ulong seq;
            public Matrix4x4 localToWorld;
            public int stamp;
        }

        struct AlphaRecord // 컴퓨트 AlphaRecord 와 같은 배치 (32 bytes)
        {
            public uint firstTriangle, slice;
            public float cutoff, alphaScale;
            public Vector4 st;
        }

        struct AlphaMaterial
        {
            public bool alphaTest;
            public Texture texture;
            public float cutoff, alphaScale;
            public Vector4 st;
        }

        // MeshletVertex (48 B): 위치 / 노멀 / 탄젠트 / UV — 가속 구조는 위치만 읽는다 (스트라이드는 버퍼에서)
        static readonly VertexAttributeDescriptor[] k_Attributes =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 0),
            new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4, 0),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 0),
        };

        // 압축 에셋의 위치 버퍼 (12 B)
        static readonly VertexAttributeDescriptor[] k_PositionAttributes =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
        };

        static RayTracingAccelerationStructure s_Rtas;
        static bool s_RtasAutomatic;
        static int s_BuildCountdown;
        static bool s_StatsDirty;
        static readonly Dictionary<MeshletRenderer, Caster> s_Casters = new Dictionary<MeshletRenderer, Caster>();
        static readonly Dictionary<MeshletAsset, Geometry> s_Geometries = new Dictionary<MeshletAsset, Geometry>();
        static readonly List<MeshletRenderer> s_Removed = new List<MeshletRenderer>();
        static readonly List<(IDisposable resource, int countdown)> s_Retired = new List<(IDisposable, int)>();
        static MeshletInstance[] s_Slots = new MeshletInstance[64];
        static Matrix4x4[] s_Matrices = new Matrix4x4[64];
        static readonly uint[] s_Args = new uint[2];
        static int s_Stamp;

        // 알파 테스트 기록
        static readonly Dictionary<Material, AlphaMaterial> s_AlphaMaterials = new Dictionary<Material, AlphaMaterial>();
        static readonly Dictionary<(Geometry geometry, int range, Material material), int> s_AlphaIndex = new Dictionary<(Geometry, int, Material), int>();
        static readonly List<AlphaRecord> s_AlphaRecords = new List<AlphaRecord>();
        static readonly List<Vector2> s_AlphaUvs = new List<Vector2>();
        static readonly Dictionary<Texture, int> s_AlphaSlices = new Dictionary<Texture, int>();
        static RenderTexture s_AlphaArray;
        static GraphicsBuffer s_AlphaRecordBuffer, s_AlphaUvBuffer;
        static bool s_AlphaDirty = true;

        /// <summary>머티리얼 속성 (베이스 맵, 알파 클립, 컷오프) 을 바꿨을 때: 다음 동기화에서 다시 읽고 인스턴스를 다시 넣는다.</summary>
        public static void InvalidateMaterials()
        {
            ClearCasters(true);
            ClearAlpha();
        }

        /// <summary>가속 구조의 인스턴스 수 / 크기를 다시 읽는다 (Unity 쪽 조회가 인스턴스 5 만 개에서 2 ms 라 매번 하지 않는다).</summary>
        public static void RefreshStats()
        {
            s_StatsDirty = false;
            instanceCount = s_Rtas != null ? (int)s_Rtas.GetInstanceCount() : 0;
            accelerationStructureBytes = s_Rtas != null ? s_Rtas.GetSize() : 0ul;
        }

        static bool Eligible(MeshletRenderer r) =>
            r != null && r.isActiveAndEnabled && r.asset != null && r.asset.isValid && r.shadowCasting != ShadowCastingMode.Off;

        /// <summary>가속 구조를 지금의 렌더러 / 인스턴스 상태에 맞춘다 (카메라마다, 바뀐 것만).</summary>
        static void SyncScene()
        {
            var watch = Stopwatch.StartNew();
            if (s_Rtas != null && s_RtasAutomatic != includeSceneRenderers)
                DisposeAccelerationStructure();
            if (s_Rtas == null)
            {
                s_RtasAutomatic = includeSceneRenderers;
                s_Rtas = new RayTracingAccelerationStructure(new RayTracingAccelerationStructure.Settings(
                    includeSceneRenderers ? RayTracingAccelerationStructure.ManagementMode.Automatic : RayTracingAccelerationStructure.ManagementMode.Manual,
                    RayTracingAccelerationStructure.RayTracingModeMask.Everything, -1));
                s_BuildCountdown = k_BuildsAfterChange;
            }

            // 물러난 버퍼: 인스턴스를 뺀 뒤 몇 번의 빌드가 지나고 지운다
            for (int i = s_Retired.Count - 1; i >= 0; i--)
            {
                var (resource, countdown) = s_Retired[i];
                if (countdown <= 0)
                {
                    resource.Dispose();
                    s_Retired.RemoveAt(i);
                }
                else
                    s_Retired[i] = (resource, countdown - 1);
            }

            s_Stamp++;
            int rebuilt = 0, updated = 0;
            IReadOnlyList<MeshletRenderer> renderers = MeshletBatcher.renderers;
            for (int n = 0; n < renderers.Count; n++)
            {
                MeshletRenderer r = renderers[n];
                if (!Eligible(r))
                    continue;
                if (!s_Casters.TryGetValue(r, out Caster c))
                {
                    c = new Caster();
                    s_Casters.Add(r, c);
                }
                c.stamp = s_Stamp;

                bool instanced = r.instancing != MeshletInstancingMode.Off;
                int count = instanced ? r.instanceCount : 1;
                ulong seq = instanced ? r.instanceUploadSeq : 0ul;
                Matrix4x4 localToWorld = r.transform.localToWorldMatrix;
                bool rebuild = c.geometry == null || c.geometry.asset != r.asset || !c.geometry.current ||
                               c.instances != count || c.instanced != instanced || !SameSubmeshes(c, r);
                if (rebuild)
                {
                    RemoveInstances(c);
                    AddInstances(c, r, instanced, count, localToWorld);
                    rebuilt++;
                }
                else if (seq != c.seq || localToWorld != c.localToWorld)
                {
                    UpdateInstances(c, r, localToWorld);
                    updated++;
                }
                c.seq = seq;
                c.localToWorld = localToWorld;
            }
            foreach (var kv in s_Casters)
                if (kv.Value.stamp != s_Stamp)
                    s_Removed.Add(kv.Key);
            foreach (MeshletRenderer r in s_Removed)
            {
                RemoveInstances(s_Casters[r]);
                s_Casters.Remove(r);
                rebuilt++;
            }
            s_Removed.Clear();

            if (rebuilt > 0 || updated > 0)
            {
                s_BuildCountdown = k_BuildsAfterChange;
                int meshletInstances = 0;
                foreach (var kv in s_Casters)
                    meshletInstances += kv.Value.rtInstances;
                meshletInstanceCount = meshletInstances;
                if (rebuilt > 0)
                    s_StatsDirty = true;
            }
            UploadAlpha();
            if (s_StatsDirty)
                RefreshStats();
            lastRebuiltCasters = rebuilt;
            lastUpdatedCasters = updated;
            lastSyncMilliseconds = watch.Elapsed.TotalMilliseconds;
        }

        static bool SameSubmeshes(Caster c, MeshletRenderer r)
        {
            Geometry g = c.geometry;
            if (g == null || c.sourceMaterials.Length != g.rangeSubmesh.Length)
                return false;
            for (int k = 0; k < g.rangeSubmesh.Length; k++)
            {
                int sub = g.rangeSubmesh[k];
                if (!ReferenceEquals(c.sourceMaterials[k], r.GetMaterial(sub)) || c.visible[k] != r.IsSubmeshVisible(sub))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 숨기지 않은 인스턴스의 월드 행렬을 s_Matrices 앞에서부터 채운다 (인스턴싱 렌더러: 플러그인 인스턴스 버퍼의 CPU 미러). 채운 수.
        /// </summary>
        static int FillMatrices(MeshletRenderer r, int count, Matrix4x4 localToWorld)
        {
            if (count <= 0)
                return 0;
            if (s_Slots.Length < count)
            {
                s_Slots = new MeshletInstance[Mathf.NextPowerOfTwo(count)];
                s_Matrices = new Matrix4x4[s_Slots.Length];
            }
            int slots = r.ReadInstanceSlots(0, new Span<MeshletInstance>(s_Slots, 0, count));
            int visible = 0;
            for (int i = 0; i < slots; i++)
                if (!s_Slots[i].hidden)
                    s_Matrices[visible++] = localToWorld * s_Slots[i].matrix;
            return visible;
        }

        static void AddInstances(Caster c, MeshletRenderer r, bool instanced, int count, Matrix4x4 localToWorld)
        {
            Geometry g = AcquireGeometry(r.asset);
            c.geometry = g;
            c.instanced = instanced;
            c.instances = count;
            c.rtInstances = 0;
            int ranges = g != null ? g.rangeSubmesh.Length : 0;
            c.sourceMaterials = new Material[ranges];
            c.visible = new bool[ranges];
            if (g == null || count <= 0)
                return;

            var configs = new RayTracingGeometryInstanceConfig[ranges];
            var ids = new uint[ranges];
            int visibleRanges = 0;
            for (int k = 0; k < ranges; k++)
            {
                int sub = g.rangeSubmesh[k];
                Material source = r.GetMaterial(sub);
                c.sourceMaterials[k] = source;
                c.visible[k] = r.IsSubmeshVisible(sub);
                if (!c.visible[k])
                    continue;
                visibleRanges++;
                int record = GetAlphaRecord(g, k, source);
                ids[k] = record >= 0 ? (uint)record << 16 : 0u;
                configs[k] = new RayTracingGeometryInstanceConfig
                {
                    vertexBuffer = g.vertices, vertexAttributes = g.ownsVertices ? k_PositionAttributes : k_Attributes, vertexStart = 0, vertexCount = g.vertexCount,
                    indexBuffer = g.indices, indexStart = (uint)g.rangeStart[k], indexCount = g.rangeCount[k],
                    material = s_Material,
                    enableTriangleCulling = false, // 그림자 레이는 어느 면이든 막힌다
                    // 알파 테스트 구간: 불투명 플래그 없이 → 컴퓨트의 후보 루프가 알파를 읽는다 (마스크 0x02). 나머지는 불투명 (0x01)
                    subMeshFlags = record >= 0 ? RayTracingSubMeshFlags.Enabled : RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly,
                    mask = record >= 0 ? 0x02u : 0x01u,
                    layer = r.gameObject.layer,
                };
            }
            if (visibleRanges == 0)
                return;

            if (!instanced)
            {
                for (int k = 0; k < ranges; k++)
                    if (c.visible[k])
                        c.handles.Add(s_Rtas.AddInstance(configs[k], localToWorld, null, ids[k]));
                c.rtInstances = visibleRanges;
                return;
            }

            // 인스턴싱: 묶음 (≤ 65,536 인스턴스) 마다 월드 행렬 버퍼 하나, 구간마다 간접 인스턴스 하나
            int visible = FillMatrices(r, count, localToWorld);
            int chunks = (count + k_ChunkInstances - 1) / k_ChunkInstances;
            c.matrixBuffers = new GraphicsBuffer[chunks];
            c.argsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, chunks * 2, 4) { name = r.name + " RT Args" };
            for (int chunk = 0; chunk < chunks; chunk++)
            {
                int capacity = Mathf.Min(k_ChunkInstances, count - chunk * k_ChunkInstances);
                c.matrixBuffers[chunk] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 64) { name = r.name + " RT Matrices" };
            }
            UploadMatrices(c, visible);
            for (int chunk = 0; chunk < chunks; chunk++)
            {
                int capacity = c.matrixBuffers[chunk].count;
                for (int k = 0; k < ranges; k++)
                    if (c.visible[k])
                        c.handles.Add(s_Rtas.AddInstancesIndirect(configs[k], c.matrixBuffers[chunk], capacity, c.argsBuffer, (uint)(chunk * 8), ids[k]));
            }
            c.rtInstances = visible * visibleRanges;
        }

        /// <summary>간접 인스턴스: s_Matrices 의 앞 visible 개를 묶음 버퍼들에 나눠 쓰고 묶음별 수를 인자 버퍼에 쓴다.</summary>
        static void UploadMatrices(Caster c, int visible)
        {
            for (int chunk = 0; chunk < c.matrixBuffers.Length; chunk++)
            {
                int start = chunk * k_ChunkInstances;
                int n = Mathf.Clamp(visible - start, 0, c.matrixBuffers[chunk].count);
                if (n > 0)
                    c.matrixBuffers[chunk].SetData(s_Matrices, start, 0, n);
                s_Args[0] = 0;
                s_Args[1] = (uint)n;
                c.argsBuffer.SetData(s_Args, 0, chunk * 2, 2);
            }
        }

        static void UpdateInstances(Caster c, MeshletRenderer r, Matrix4x4 localToWorld)
        {
            if (c.handles.Count == 0)
                return;
            if (!c.instanced)
            {
                foreach (int handle in c.handles)
                    s_Rtas.UpdateInstanceTransform(handle, localToWorld);
                return;
            }
            int visible = FillMatrices(r, c.instances, localToWorld);
            UploadMatrices(c, visible);
            int visibleRanges = 0;
            foreach (bool v in c.visible)
                if (v) visibleRanges++;
            c.rtInstances = visible * visibleRanges;
        }

        static void RemoveInstances(Caster c)
        {
            if (s_Rtas != null)
                foreach (int handle in c.handles)
                    s_Rtas.RemoveInstance(handle);
            c.handles.Clear();
            c.instances = 0;
            c.rtInstances = 0;
            foreach (GraphicsBuffer b in c.matrixBuffers)
                if (b != null)
                    s_Retired.Add((b, 4));
            c.matrixBuffers = Array.Empty<GraphicsBuffer>();
            if (c.argsBuffer != null)
            {
                s_Retired.Add((c.argsBuffer, 4));
                c.argsBuffer = null;
            }
            if (c.geometry != null)
            {
                ReleaseGeometry(c.geometry);
                c.geometry = null;
            }
        }

        // ---- 알파 테스트 기록 ----

        static AlphaMaterial GetAlphaMaterial(Material source)
        {
            if (s_AlphaMaterials.TryGetValue(source, out AlphaMaterial cached))
                return cached;
            MeshletMaterialInfo info = MeshletMaterialReader.Read(source);
            // 알파 테스트: 알파 클립 머티리얼이고, 베이스 맵의 알파가 불투명도일 때 (알파 채널 없는 포맷이면 늘 1 → 불투명으로)
            var result = new AlphaMaterial
            {
                alphaTest = info.alphaClip && info.baseMap is Texture2D && (info.flags & MeshletMaterialFlags.SmoothnessFromAlbedoAlpha) == 0 &&
                            GraphicsFormatUtility.HasAlphaChannel(info.baseMap.graphicsFormat),
                texture = info.baseMap, cutoff = info.alphaCutoff, alphaScale = info.baseColor.a, st = info.baseMapST,
            };
            s_AlphaMaterials[source] = result;
            return result;
        }

        /// <summary>이 구간 + 머티리얼의 알파 기록 번호 (불투명이거나 기록이 가득 찼으면 -1).</summary>
        static int GetAlphaRecord(Geometry g, int range, Material source)
        {
            if (source == null)
                return -1;
            AlphaMaterial m = GetAlphaMaterial(source);
            if (!m.alphaTest)
                return -1;
            if (s_AlphaIndex.TryGetValue((g, range, source), out int index))
                return index;
            if (s_AlphaRecords.Count >= k_MaxAlphaRecords)
                return -1;
            int slice = GetAlphaSlice(m.texture);
            index = s_AlphaRecords.Count;
            s_AlphaRecords.Add(new AlphaRecord { firstTriangle = (uint)(s_AlphaUvs.Count / 3), slice = (uint)slice, cutoff = m.cutoff, alphaScale = m.alphaScale, st = m.st });
            MeshletVertex[] vertices = g.asset.vertices;
            for (int i = g.rangeStart[range], end = i + g.rangeCount[range]; i < end; i++)
                s_AlphaUvs.Add(vertices[g.cpuIndices[i]].uv);
            s_AlphaIndex.Add((g, range, source), index);
            s_AlphaDirty = true;
            return index;
        }

        static int GetAlphaSlice(Texture texture)
        {
            if (s_AlphaSlices.TryGetValue(texture, out int slice))
                return slice;
            slice = s_AlphaSlices.Count;
            if (s_AlphaArray == null || slice >= s_AlphaArray.volumeDepth)
            {
                // 장 수를 늘려 새로 만들고, 지금까지의 텍스처를 다시 복사한다
                int depth = Mathf.Max(4, Mathf.NextPowerOfTwo(slice + 1));
                if (s_AlphaArray != null)
                    s_Retired.Add((new TextureRelease(s_AlphaArray), 4));
                s_AlphaArray = CreateAlphaArray(depth);
                foreach (var kv in s_AlphaSlices)
                    CopyAlpha(kv.Key, kv.Value);
            }
            s_AlphaSlices.Add(texture, slice);
            CopyAlpha(texture, slice);
            return slice;
        }

        sealed class TextureRelease : IDisposable
        {
            readonly RenderTexture m_Texture;
            public TextureRelease(RenderTexture texture) { m_Texture = texture; }
            public void Dispose()
            {
                if (m_Texture != null)
                {
                    m_Texture.Release();
                    UnityEngine.Object.DestroyImmediate(m_Texture);
                }
            }
        }

        static RenderTexture CreateAlphaArray(int depth)
        {
            var array = new RenderTexture(k_AlphaTextureSize, k_AlphaTextureSize, 0, GraphicsFormat.R8_UNorm)
            {
                name = "Meshlet RT Alpha Textures", dimension = TextureDimension.Tex2DArray, volumeDepth = depth, enableRandomWrite = true,
                useMipMap = false, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Repeat, hideFlags = HideFlags.HideAndDontSave,
            };
            array.Create();
            return array;
        }

        static void CopyAlpha(Texture source, int slice)
        {
            if (source == null || s_AlphaArray == null)
                return;
            s_Compute.SetTexture(s_CopyKernel, k_AlphaSourceId, source);
            s_Compute.SetTexture(s_CopyKernel, k_AlphaTargetId, s_AlphaArray);
            s_Compute.SetVector(k_AlphaCopyId, new Vector4(slice, k_AlphaTextureSize, 0f, 0f));
            s_Compute.Dispatch(s_CopyKernel, k_AlphaTextureSize / 8, k_AlphaTextureSize / 8, 1);
        }

        /// <summary>알파 기록 / UV 버퍼를 올린다 (바뀌었을 때). 기록이 없어도 컴퓨트 바인딩이 유효하도록 더미를 둔다.</summary>
        static void UploadAlpha()
        {
            if (!s_AlphaDirty && s_AlphaRecordBuffer != null)
                return;
            s_AlphaDirty = false;
            if (s_AlphaRecordBuffer != null)
                s_Retired.Add((s_AlphaRecordBuffer, 4));
            if (s_AlphaUvBuffer != null)
                s_Retired.Add((s_AlphaUvBuffer, 4));
            s_AlphaRecordBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, s_AlphaRecords.Count), 32) { name = "Meshlet RT Alpha Records" };
            s_AlphaUvBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, s_AlphaUvs.Count), 8) { name = "Meshlet RT Alpha UVs" };
            if (s_AlphaRecords.Count > 0)
            {
                s_AlphaRecordBuffer.SetData(s_AlphaRecords);
                s_AlphaUvBuffer.SetData(s_AlphaUvs);
            }
            if (s_AlphaArray == null)
                s_AlphaArray = CreateAlphaArray(4);
        }

        static void ClearAlpha()
        {
            s_AlphaMaterials.Clear();
            s_AlphaIndex.Clear();
            s_AlphaRecords.Clear();
            s_AlphaUvs.Clear();
            s_AlphaSlices.Clear();
            s_AlphaDirty = true;
        }

        // ---- 지오메트리 ----

        static Geometry AcquireGeometry(MeshletAsset asset)
        {
            if (s_Geometries.TryGetValue(asset, out Geometry g) && g.current)
            {
                g.users++;
                return g;
            }
            // 버전이 바뀐 예전 지오메트리는 쓰는 인스턴스가 다 빠지면 ReleaseGeometry 가 물린다 (사전에서는 새 것으로 바꾼다)
            g = BuildGeometry(asset);
            if (g == null)
                return null;
            g.users = 1;
            s_Geometries[asset] = g;
            return g;
        }

        static void ReleaseGeometry(Geometry g)
        {
            if (--g.users > 0)
                return;
            if (s_Geometries.TryGetValue(g.asset, out Geometry current) && current == g)
                s_Geometries.Remove(g.asset);
            s_Retired.Add((new GeometryRelease(g), 4));
        }

        sealed class GeometryRelease : IDisposable
        {
            readonly Geometry m_Geometry;
            public GeometryRelease(Geometry geometry) { m_Geometry = geometry; }
            public void Dispose() => m_Geometry.Dispose();
        }

        static Geometry BuildGeometry(MeshletAsset a)
        {
            var submeshes = new List<int>();
            var starts = new List<int>();
            var counts = new List<int>();
            var indices = new List<uint>(a.sourceTriangleCount * 3);
            for (int s = 0; s < a.submeshCount; s++)
            {
                MeshletSubmesh sub = a.GetSubmesh(s);
                if (sub.skipped)
                    continue;
                int start = indices.Count;
                // 레벨 0 (원본 삼각형) meshlet 만: [meshletOffset, +meshletCount)
                for (uint m = sub.meshletOffset; m < sub.meshletOffset + sub.meshletCount; m++)
                {
                    MeshletDesc d = a.meshlets[m];
                    for (uint t = 0; t < d.triangleCount; t++)
                    {
                        uint packed = a.meshletTriangles[d.triangleOffset + t];
                        indices.Add(a.meshletVertices[d.vertexOffset + (packed & 0xFF)]);
                        indices.Add(a.meshletVertices[d.vertexOffset + ((packed >> 8) & 0xFF)]);
                        indices.Add(a.meshletVertices[d.vertexOffset + ((packed >> 16) & 0xFF)]);
                    }
                }
                if (indices.Count > start)
                {
                    submeshes.Add(s);
                    starts.Add(start);
                    counts.Add(indices.Count - start);
                }
            }
            if (indices.Count == 0 || a.vertices.Length == 0)
                return null;
            // 정점: 압축하지 않은 에셋이면 래스터가 쓰는 공유 버퍼 (Vertex | Structured), 압축이면 푼 위치를 따로 올린다.
            // 이 지오메트리가 살아 있는 동안 참조를 하나 잡는다
            MeshletGpuAsset gpu = MeshletGpuAsset.Acquire(a);
            if (gpu == null || !gpu.isUploaded || gpu.version != a.version || gpu.vertexBuffer == null)
            {
                gpu?.Release();
                return null;
            }
            GraphicsBuffer vertices = gpu.vertexBuffer;
            if (gpu.isPacked)
            {
                // 래스터와 같은 (양자화한) 위치 — 자기 그림자 어긋남이 없게
                MeshletVertexDecode decode = gpu.VertexDecode(0); // 위치 상수는 모든 서브메시가 같다
                var positions = new Vector3[a.vertices.Length];
                for (int i = 0; i < positions.Length; i++)
                    positions[i] = MeshletVertexPacking.UnpackPosition(MeshletVertexPacking.Pack(a.vertices[i], decode), decode);
                vertices = new GraphicsBuffer(GraphicsBuffer.Target.Vertex | GraphicsBuffer.Target.Structured, positions.Length, 12) { name = a.name + " RT Positions" };
                vertices.SetData(positions);
            }
            var g = new Geometry
            {
                asset = a, version = a.version, uploadSerial = gpu.uploadSerial, ownsVertices = gpu.isPacked, vertexCount = a.vertices.Length, cpuIndices = indices.ToArray(),
                rangeSubmesh = submeshes.ToArray(), rangeStart = starts.ToArray(), rangeCount = counts.ToArray(),
                gpu = gpu, vertices = vertices,
                indices = new GraphicsBuffer(GraphicsBuffer.Target.Index, indices.Count, 4) { name = a.name + " RT Indices" },
            };
            g.indices.SetData(g.cpuIndices);
            return g;
        }

        /// <summary>
        /// MeshletGpuAsset 이 정점 버퍼를 놓을 때 (에셋 다시 빌드 / 마지막 사용자 해제): 가속 구조가 아직 그 버퍼의 인스턴스를 갖고 있을 수
        /// 있으므로 가속 구조가 있는 동안은 몇 번의 동기화 뒤에 지운다 (그 사이 SyncScene 이 인스턴스를 뺀다).
        /// </summary>
        internal static void ReleaseSharedVertexBuffer(GraphicsBuffer buffer)
        {
            if (buffer == null)
                return;
            if (s_Rtas == null)
                buffer.Release();
            else
                s_Retired.Add((buffer, 4));
        }

        static void ClearCasters(bool removeInstances)
        {
            foreach (var kv in s_Casters)
            {
                Caster c = kv.Value;
                if (!removeInstances)
                    c.handles.Clear(); // 가속 구조째 지울 때: 인스턴스 핸들은 버리고 버퍼만 물린다
                RemoveInstances(c);
            }
            s_Casters.Clear();
            meshletInstanceCount = 0;
            s_BuildCountdown = k_BuildsAfterChange;
            s_StatsDirty = true;
        }

        static void DisposeAccelerationStructure()
        {
            ClearCasters(false);
            ClearAlpha();
            s_Rtas?.Dispose();
            s_Rtas = null;
            // 가속 구조가 없어졌으므로 물러난 버퍼를 바로 지운다
            foreach (var (resource, _) in s_Retired)
                resource.Dispose();
            s_Retired.Clear();
            foreach (var kv in s_Geometries)
                kv.Value.Dispose();
            s_Geometries.Clear();
            instanceCount = 0;
            accelerationStructureBytes = 0;
        }

        /// <summary>MeshletRenderer 가 하나도 없을 때 (MeshletBatcher) / 도메인 리로드 전: 가속 구조, 버퍼, 텍스처를 모두 지운다.</summary>
        internal static void ReleaseAll()
        {
            DisposeAccelerationStructure();
            foreach (var kv in s_Cameras)
                kv.Value.Release();
            s_Cameras.Clear();
            s_AlphaRecordBuffer?.Dispose();
            s_AlphaUvBuffer?.Dispose();
            s_AlphaRecordBuffer = s_AlphaUvBuffer = null;
            if (s_AlphaArray != null)
            {
                s_AlphaArray.Release();
                UnityEngine.Object.DestroyImmediate(s_AlphaArray);
                s_AlphaArray = null;
            }
            s_AlphaDirty = true;
            s_RequestCamera = s_RecordedCamera = s_ReceiverCamera = null;
            s_ReceiversApplied = false;
            s_ExecutedAdditional = null;
            if (!s_ProbePending)
            {
                s_ProbeTexture?.Release();
                s_ProbeTexture = null;
            }
        }
    }
}
