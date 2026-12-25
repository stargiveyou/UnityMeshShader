// MeshletAsset 을 D3D12 메시 셰이더로 그리는 컴포넌트 (+ 머티리얼 / 디버그 뷰 / 컬링 통계 / 컬링 고정 / 기즈모)
//
// - [ExecuteAlways]: Play 하지 않아도 Scene/Game 뷰에서 그린다.
// - URP 렌더러 에셋을 수정하지 않도록 beginCameraRendering 에서 RenderGraph Unsafe 패스를 EnqueuePass.
// - 데이터: MeshletAsset 배열 → GraphicsBuffer(Structured) → GetNativeBufferPtr (ID3D12Resource*) → 네이티브 root SRV (에셋 버퍼) /
//   드로우 슬롯 SRV 테이블 (인스턴스·컬링 목록·텍스처).
// - 머티리얼: materials[서브메시] (MeshRenderer.sharedMaterials 와 같은 순서). Lit 모드는 URP 17.6 라이팅 코드를 그대로 컴파일한 PS
//   (MeshletUrpLit.hlsl, 2026-11-26): URP 가 카메라마다 설정한 전역 값(메인/추가 라이트, 그림자, Forward+ 클러스터, 반사 프로브,
//   SSAO, 포그)을 컴퓨트 스냅샷으로 받고(MeshletUrpLighting.cs), 머티리얼은 URP Lit 의 LitInput 을 런타임 플래그로 옮긴 함수.
//   (MeshletUrpLighting.enabled = false 면 예전 근사 PS: 메인 라이트 + SH L0/L1). 양면 머티리얼은 모든 모드에서 콘 컬링을 끄고,
//   단면 머티리얼은 Lit 모드에서 하드웨어 뒷면 컬링 (디버그 뷰는 컬링 없음).
//   자세한 속성 매핑은 MeshletMaterial.cs.
// - 통계: Game 카메라에서만. 플러그인 소유 통계 버퍼 슬롯에 서브메시 디스패치들이 누적 → 플러그인이 readback 링으로 복사 →
//   프레임 펜스가 지나면 PollStats 가 읽는다. (예전처럼 Unity GraphicsBuffer + SetBufferData/AsyncReadback 을 쓰면
//   버퍼 생성 직후 첫 드로우에서 에디터가 크래시했다, 2026-11-25)
// - 컬링 고정(Freeze Culling): Game 카메라의 프러스텀/위치를 고정 → Scene 뷰로 돌아다니며 무엇이 컬링됐는지 확인.
// - GPU 인스턴싱 (instancing): 같은 에셋을 인스턴스 버퍼(렌더러 로컬 공간 변환)로 여러 번 그린다.
//     Direct   : DispatchMesh(meshlet 그룹, 인스턴스 수, 1) — DrawMeshInstanced 에 해당. AS 가 인스턴스 구 → meshlet 컬링.
//     Indirect : 컴퓨트 셰이더가 보이는 인스턴스만 골라 GPU 가 인자를 쓰고 ExecuteIndirect — DrawMeshInstancedIndirect 에 해당.
//   인스턴스는 행렬식 부호(음수 스케일)로 나눠 배치를 만든다 (단면 머티리얼의 하드웨어 컬링 방향이 PSO 단위라서).
//   배치마다 DispatchMesh 한도(차원 65535, 곱 2^22) 안으로 쪼갠다.
//   동적 인스턴스 (2026-11-26 7번): 인스턴스 버퍼는 플러그인 소유 (CPU 미러 + 업로드 링). SetInstanceTransforms (Span / NativeArray) /
//   SetInstanceColors / SetInstanceVisible 로 일부만 바꾸면 카메라마다 바뀐 범위만 GPU 로 올라간다 (버퍼 재생성 없음).
//   모션 벡터의 이전 변환과 행렬식 부호 정렬은 플러그인이 맞춘다. 숨긴 인스턴스는 화면·통계·모션 벡터·그림자에서 빠진다.
// - 모션 벡터 (motionVectors): BeforeRenderingPostProcessing 에 두 번째 패스가 URP 모션 벡터 텍스처의 meshlet 픽셀을
//   (지터 없는 현재 − 이전 클립 위치)로 덮어쓴다. 카메라 이력은 URP MotionVectorsPersistentData 를 그대로 읽고,
//   렌더러/인스턴스 이전 변환은 Time.frameCount 기준 이력. 깊이 테스트(쓰기 없음)로 색 패스에서 보였던 픽셀만 기록.
// - 그림자 (shadowCasting, 2026-11-26 M3-1): AfterRenderingShadows 에 그림자 패스가 URP 메인 라이트 섀도 아틀라스의 캐스케이드 타일마다
//   깊이를 쓴다 (슬라이스는 URP 와 같은 공개 API 로 다시 계산 — MeshletShadows.cs). 그래서 URP 수신자(MeshRenderer)가 meshlet 그림자를 받는다.
// - 그림자 받기 (receiveShadows, 2026-11-26 M3-2): Lit / MainLightShadow 뷰의 색 패스가 URP 메인 라이트 섀도 아틀라스를 읽고
//   (RenderGraph 읽기 선언 → URP 캐스터 + meshlet 캐스터가 다 그린 뒤), URP 와 같은 수신 상수(MeshletShadows.TryGetReceiver)로
//   캐스케이드 선택 · 소프트 섀도 필터 · 거리 페이드를 계산해 메인 라이트 직접광에 곱한다.
// - 그림자 마무리 (2026-11-26 M3-3): 렌더러 바운드가 캐스케이드 타일 밖이면 그 캐스케이드의 드로우를 만들지 않고 (섀도 거리 밖 컬링),
//   shadowProxyCaster 가 URP 에 보이지 않는 ShadowsOnly 캐스터를 넘겨 meshlet 만 있는 장면에서도 URP 가 섀도맵을 만든다.
// - 렌더러 간 배칭 (batching, 2026-11-26 5번): beginCameraRendering 은 MeshletBatcher 만 구독한다. 설정이 같은 렌더러들은 그룹의 첫
//   멤버(리더)가 그룹 인스턴스 버퍼(멤버 월드 행렬)로 한 번에 그린다 (DrawSource). 에셋 GPU 버퍼는 에셋마다 공유 (MeshletGpuAsset).
// - HiZ 오클루전 컬링 (occlusionCulling, 2026-11-27): Indirect 드로우 (인스턴싱 Indirect / 배칭 그룹) 이고 passEvent 가
//   AfterRenderingOpaques 면 색 패스를 2 단계로 (1차 = 이전 프레임 HiZ 에 가려진 인스턴스 보류 → HiZ 빌드 → 2차 = 보류분을 이번 HiZ 로
//   다시 판정해 그림), 모션 벡터 패스는 이번 HiZ 로 판정만. 살아남은 인스턴스의 가려진 meshlet 도 같은 식으로 거르고 (2026-12-24),
//   Direct / 인스턴싱 끔 렌더러는 Indirect 가 HiZ 를 만드는 카메라에서 meshlet 단위로만 거른다. 그림은 끈 것과 같다. 자세한 흐름은 MeshletHiZ.cs.
// - SSAO (screenSpaceAmbientOcclusion, 2026-11-27): 카메라 렌더러에 URP SSAO 가 켜져 있으면 AfterRenderingPrePasses 에 SSAO 프리패스가
//   meshlet 노멀 + 깊이를 URP 노멀 / 깊이 텍스처에 더한다 → SSAO 가 meshlet 을 보고, 색 패스가 그 AO 를 받는다. 자세한 흐름은 MeshletSsao.cs.
// - DBuffer 데칼 (2026-12-02): 카메라 렌더러의 URP 데칼이 DBuffer 기법이고 보이는 투영기가 있으면 같은 프리패스를 그 깊이까지 넣어
//   (데칼 레이어면 렌더링 레이어도) 투영기가 meshlet 표면에 그리게 하고, Lit 색 패스가 URP DBuffer 를 읽어 섞는다. MeshletDecals.cs, 문서 decals.md.
// - 추가 라이트 그림자 / 알파 투 커버리지 / 렌더링 레이어 (2026-11-27): 그림자 패스가 URP 추가 라이트 섀도 아틀라스의 점 / 스폿
//   슬라이스에도 그린다 (MeshletShadows.TryGetAdditionalSlices), 알파 클립 머티리얼은 MSAA 타깃에서 알파 투 커버리지 (URP AlphaToMask),
//   renderingLayerMask 로 라이트 레이어 / 그림자 레이어를 따른다. 문서 urp-lit-parity.md.
// - 레이트레이싱 그림자 (rayTracing, 2026-11-28): 켠 렌더러의 Lit 색 패스는 메인 라이트 그림자를 섀도맵 대신 화면 공간 레이트레이싱
//   그림자 텍스처에서 읽는다. 그 텍스처는 카메라 깊이 텍스처로 만들므로 이 렌더러는 깊이 프리패스 (SSAO 프리패스와 같은 패스) 를 넣는다.
//   가속 구조 / 그림자 패스는 MeshletRayTracing.cs.
// - 셰이딩 경로 (shadingPath, 2026-12-24): 카메라의 렌더러가 Deferred / Deferred+ 면 불투명 서브메시를 색 패스 대신 URP G 버퍼에 그려 URP 의
//   Deferred 조명을 받는다. HiZ / 배칭 / 모션 벡터 / SSAO / 데칼은 Forward 와 같은 기능이 붙는다. G 버퍼로 나타낼 수 없는 서브메시 (Unlit / 클리어코트) 만
//   같은 카메라의 색 패스가 Deferred 조명 뒤에 그린다. 패스 순서는 MeshletGBuffer.cs.
// 한계: 라이트맵 / 쿠키 / 데칼 없음, 투명은 불투명으로, XR/백버퍼 직접 출력 미지원, 비균등 스케일에서 콘 컬링 근사.
//       인스턴싱 시 Scene 뷰 meshlet 피킹/meshlet 기즈모는 렌더러 원점(단위 변환) 기준.

using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;
using CopyDepthPass = UnityEngine.Rendering.Universal.Internal.CopyDepthPass;

namespace HuskyLibs.Rendering.MeshShader
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class MeshletRenderer : MonoBehaviour
    {
        public MeshletAsset asset;

        [Tooltip("서브메시별 머티리얼 (인덱스 = 원본 서브메시, MeshRenderer.sharedMaterials 와 같은 순서). " +
                 "Lit 모드에서 셰이딩에 쓰이고, 양면 머티리얼은 모든 모드에서 콘 컬링을 끈다. 비어 있으면 회색 기본값")]
        public List<Material> materials = new List<Material>();

        [Header("Debug View")]
        [Tooltip("Lit (Material) = 머티리얼 셰이딩, 나머지는 meshlet 디버그 뷰")]
        public MeshletDebugMode debugMode = MeshletDebugMode.MeshletId;
        public bool wireframe;
        public bool highlightSelected;
        [Min(0)] public int selectedMeshlet;

        [Header("Culling")]
        public bool frustumCulling = true;
        [Tooltip("노멀 콘(백페이스) 컬링. 비균등 스케일에서는 근사치")]
        public bool coneCulling = true;
        [Tooltip("HiZ 오클루전 컬링 (Indirect 인스턴싱 / 배칭 그룹. Direct 와 인스턴싱 끔은 그런 렌더러가 같은 카메라에 있을 때 meshlet 단위로만. passEvent = AfterRenderingOpaques 이거나 G 버퍼에 그릴 때). 앞의 물체(URP 불투명 + meshlet)에 " +
                 "완전히 가려진 인스턴스와 meshlet 은 그리지 않는다. 이전 프레임 깊이로 먼저 거르고 이번 프레임 깊이로 다시 확인하므로 그림은 끈 것과 같다. " +
                 "전역 스위치 MeshletHiZ.enabled")]
        public bool occlusionCulling = true;
        [Tooltip("Game 카메라 기준 컬링을 현재 시점으로 고정. Scene 뷰에서 컬링 결과를 둘러볼 때 사용")]
        public bool freezeCulling;
        [Tooltip("GPU 컬링 통계 (lastStats, 인스펙터). 셰이더가 meshlet 마다 세므로 필요할 때만 켠다. " +
                 "빌드한 플레이어에서는 MeshletRenderer.collectStatsInPlayer 도 켜야 센다")]
        public bool collectStats;
        /// <summary>
        /// 빌드한 플레이어에서도 collectStats 를 따른다 (기본 끔 — 2026-12-24 전에는 collectStats 가 기본으로 켜져 있어
        /// 저장된 씬 / 프리팹에 켜진 값이 남아 있다. 플레이어에서 통계가 필요한 코드만 켠다). 에디터에서는 항상 collectStats 대로.
        /// </summary>
        public static bool collectStatsInPlayer;

        [Header("Rendering")]
        public bool renderInSceneView = true;
        [Tooltip("불투명 머티리얼의 셰이딩 방식 (Lit 뷰).\n" +
                 "Auto = 카메라의 URP 렌더러가 Deferred / Deferred+ 면 G 버퍼에 그려 URP 의 Deferred 조명을 받고, 아니면 Forward. Deferred 카메라에서도 Unlit / 클리어코트 " +
                 "머티리얼의 서브메시와 레이트레이싱 그림자를 받는 렌더러는 Forward.\n" +
                 "Forward = 늘 Forward. GBuffer = Auto 와 같지만 레이트레이싱 그림자 대신 섀도맵을 쓰고 G 버퍼에 그린다.\n" +
                 "전역 스위치 MeshletGBuffer.enabled")]
        public MeshletShadingPath shadingPath = MeshletShadingPath.Auto;
        [Tooltip("Forward 색 패스 이벤트. G 버퍼에 그릴 때는 쓰지 않는다")]
        public RenderPassEvent passEvent = RenderPassEvent.AfterRenderingOpaques;
        [Tooltip("투명 머티리얼 (Surface Type Transparent) 의 색 패스 이벤트 (2026-12-02). 기본 = URP 투명 패스와 같은 이벤트 — 하늘 뒤,\n" +
                 "URP 투명 물체보다 먼저 그린다. 투명 meshlet 렌더러끼리는 카메라 거리로 뒤에서 앞으로 정렬 (렌더러 단위)")]
        public RenderPassEvent transparentPassEvent = RenderPassEvent.BeforeRenderingTransparents;
        [Tooltip("렌더링 레이어 (MeshRenderer 의 Rendering Layer Mask 와 같은 의미, URP 에셋의 Rendering Layers 가 켜져 있을 때만 쓰인다).\n" +
                 "라이트 레이어: 라이트의 Rendering Layers 와 겹치지 않으면 그 라이트를 받지 않는다 (Lit 뷰).\n" +
                 "그림자: 라이트의 (Custom Shadow) 레이어와 겹치지 않으면 그 라이트의 그림자를 드리우지 않는다")]
        public RenderingLayerMask renderingLayerMask = 1u;
        [Tooltip("서브메시별 표시 여부 (인덱스 = 원본 서브메시). 비어 있거나 짧으면 표시로 간주. 서브메시마다 DispatchMesh 를 한 번씩 한다")]
        public List<bool> submeshVisibility = new List<bool>();

        [Header("GPU Instancing")]
        [Tooltip("Off = 이 오브젝트 하나.\nDirect = DispatchMesh(meshlet 그룹, 인스턴스 수) — 모든 인스턴스의 AS 그룹이 돌며 AS 가 인스턴스 구 → meshlet 컬링.\n" +
                 "Indirect = 컴퓨트 셰이더가 보이는 인스턴스만 골라 GPU 가 쓴 인자로 ExecuteIndirect (컬링된 인스턴스는 AS 도 안 돈다)")]
        public MeshletInstancingMode instancing = MeshletInstancingMode.Off;
        public MeshletInstanceSource instanceSource = MeshletInstanceSource.Grid;
        [Tooltip("Grid: 인스턴스 수 (x, y, z). XZ 는 원점 중심, Y 는 원점부터 위로")]
        public Vector3Int gridCount = new Vector3Int(10, 1, 10);
        [Tooltip("Grid: 간격 (이 오브젝트 로컬 단위)")]
        public Vector3 gridSpacing = new Vector3(5f, 5f, 5f);
        [Tooltip("Grid: 위치 흔들림 (간격 비율)")]
        [Range(0f, 0.5f)] public float gridJitter;
        [Tooltip("Grid: 무작위 Y 회전 (±도)")]
        [Range(0f, 180f)] public float gridRandomYaw;
        [Tooltip("Grid: 무작위 균등 스케일 범위 (min, max)")]
        public Vector2 gridScaleRange = Vector2.one;
        [Tooltip("Grid: 음수 스케일(거울상) 인스턴스 비율 — 행렬식 부호별 배치 분리 확인용")]
        [Range(0f, 1f)] public float gridMirrorRatio;
        public int gridSeed = 1;
        [Tooltip("Matrices: 렌더러 로컬 공간 변환 목록 (SetInstances 로 지정)")]
        public List<Matrix4x4> instanceMatrices = new List<Matrix4x4>();
        [Tooltip("인스턴스 거리 컬링 (Direct / Indirect, 월드 단위, 0 = 끔): 카메라에서 인스턴스 바운딩 구의 가장 가까운 점까지가 이 거리보다 먼 " +
                 "인스턴스를 그리지 않는다 (구면 거리 — 카메라를 돌려도 바뀌지 않음). 색 · 깊이 · 모션 벡터 · SSAO 프리패스 · 그림자 모두 같은 카메라 위치로 " +
                 "판정하므로 그려지지 않은 인스턴스는 그림자도 없다. Frustum Culling 스위치와 별개이며, Freeze Culling 이면 고정한 카메라 위치 기준.\n" +
                 "모든 인스턴스가 거리 밖이면 그 카메라의 패스를 아예 넣지 않는다. 레이트레이싱 그림자 (가속 구조) 에는 적용되지 않는다")]
        [Min(0f)] public float instanceCullDistance;

        [Header("Motion Vectors")]
        [Tooltip("URP 모션 벡터 텍스처(TAA / DLSS 등 시간적 업스케일러 / 오브젝트 모션 블러가 읽음)에 meshlet 의 카메라·오브젝트 이동을 기록.\n" +
                 "Auto = URP 가 이 카메라에 모션 벡터를 그릴 때만 (TAA·시간적 업스케일러 또는 오브젝트 모션 블러).\n" +
                 "Always = 항상 (모션 벡터를 요청해 URP 가 그리게 만든다, Game 카메라만). Off = 기록 안 함 (잔상이 생김)")]
        public MeshletMotionVectorMode motionVectors = MeshletMotionVectorMode.Auto;
        [Tooltip("카메라 깊이 텍스처(_CameraDepthTexture)에 meshlet 깊이를 넣는다. URP 가 깊이 프리패스/깊이 프라이밍으로 깊이 텍스처를 " +
                 "meshlet 보다 먼저 만들면 meshlet 이 빠져 SSAO·DoF·UnityRHI DLSS·카메라 모션 벡터 등이 meshlet 을 못 본다.\n" +
                 "켜면 meshlet 을 그린 뒤 카메라 깊이를 깊이 텍스처로 다시 복사한다 (카메라당 1회).\n" +
                 "G 버퍼에 그릴 때는 Deferred 조명이 깊이 텍스처를 읽으므로 이 값과 관계없이 늘 복사한다")]
        public bool refreshDepthTexture = true;

        [Header("Ambient Occlusion")]
        [Tooltip("URP SSAO (Screen Space Ambient Occlusion 렌더러 기능) 에 meshlet 을 넣는다 (Lit 뷰).\n" +
                 "Auto = 카메라의 렌더러에 SSAO 가 켜져 있으면 SSAO 앞에서 meshlet 깊이 + 노멀을 URP 깊이 / 노멀 텍스처에 더한다 → " +
                 "meshlet 이 SSAO 를 받고, URP 물체와 서로 AO 를 드리운다. 대신 지오메트리 패스가 1번 늘어난다.\n" +
                 "Off = 넣지 않음 (meshlet 픽셀은 AO 없음). 전역 스위치 MeshletSsao.enabled")]
        public MeshletSsaoMode screenSpaceAmbientOcclusion = MeshletSsaoMode.Auto;

        [Header("Global Illumination")]
        [Tooltip("Unity 7 의 Surface Cache GI 에서 주변의 간접광을 가리고 튕긴다 (MeshRenderer 처럼). 켜 두면 이 기능이 켜진 카메라가 있을 때 meshlet 에셋에서 " +
                 "만든 메시로 보이지 않는 MeshRenderer 를 세운다 (에셋마다 메시 한 벌, LOD 가 있으면 거친 컷).\n" +
                 "끄면 간접광을 받기만 한다. GPU 인스턴싱을 쓰는 렌더러는 이 값과 관계없이 받기만 한다. Unity 6 에서는 쓰지 않는다. " +
                 "전역 스위치 MeshletUrpFeatures.surfaceCacheGI")]
        public bool surfaceCacheGIContribution = true;

        [Header("Shadows")]
        [Tooltip("URP 메인 라이트(방향광) 섀도맵에 그림자를 드리운다 (MeshRenderer.shadowCastingMode 와 같은 의미).\n" +
                 "On = 단면 머티리얼은 빛에서 본 뒷면 컬링 (URP ShadowCaster 의 Cull[_Cull]), TwoSided = 컬링 없음,\n" +
                 "ShadowsOnly = 색/모션 벡터 없이 그림자만, Off = 드리우지 않음")]
        public ShadowCastingMode shadowCasting = ShadowCastingMode.On;
        [Tooltip("URP 메인 라이트 그림자를 받는다 (MeshRenderer.receiveShadows 와 같은 의미). Lit / Main Light Shadow 뷰에서만.\n" +
                 "머티리얼의 Receive Shadows(_ReceiveShadows / _RECEIVE_SHADOWS_OFF)가 꺼져 있으면 그 서브메시는 받지 않는다")]
        public bool receiveShadows = true;
        [Tooltip("URP 섀도맵이 만들어지도록 보이지 않는 프록시 캐스터(점 하나짜리 삼각형, 이 렌더러의 바운드)를 URP 에 넘긴다.\n" +
                 "URP 는 섀도 캐스터(MeshRenderer 등)가 하나도 없으면 빈 섀도맵을 써서, meshlet 만 있는 장면에서는 그림자가 생기지 않는다.\n" +
                 "켜 두면 MeshRenderer 처럼 이 렌더러만으로 그림자가 생긴다 (캐스케이드마다 빈 드로우 1개)")]
        public bool shadowProxyCaster = true;

        [Header("Ray Tracing")]
        [Tooltip("메인 라이트 (방향광) 그림자를 섀도맵 대신 레이트레이싱으로 받는다 (Lit 뷰, Receive Shadows 가 켜져 있을 때).\n" +
                 "켜면 카메라마다 깊이 텍스처의 픽셀에서 라이트 쪽으로 레이를 쏜 화면 공간 그림자를 읽는다 — 섀도 거리 / 캐스케이드 해상도 제한이 없고, " +
                 "그림자를 드리우는 모든 MeshletRenderer (이 값과 무관) 와 씬의 일반 렌더러가 가리개가 된다.\n" +
                 "대신 이 렌더러의 깊이 프리패스가 1번 늘어난다 (지오메트리 패스). 꺼 두면 섀도맵 그대로.\n" +
                 "소프트 섀도 (라이트 각지름) / 디노이즈 / URP 렌더러도 받게 하기 (Scene Receivers) 는 전역 설정 — 씬에 MeshletRayTracingSettings " +
                 "컴포넌트를 두거나 MeshletRayTracing 의 정적 필드.\n" +
                 "레이트레이싱 지원 GPU + D3D12 필요. 전역 스위치 MeshletRayTracing.enabled")]
        public bool rayTracing;

        [Header("LOD (클러스터 DAG)")]
        [Tooltip("Off = 레벨 0 만. Auto = 화면 오차 ≤ τ 인 가장 거친 meshlet 컷 (AS 가 meshlet 마다 판정 — 크랙 없음). 에셋에 LOD 가 없으면 무시 " +
                 "(MeshletAsset 설정 LOD 켜고 Rebuild). 그림자 / 모션 벡터 패스도 같은 카메라의 컷을 쓴다")]
        public MeshletLodMode lodMode = MeshletLodMode.Auto;
        [Tooltip("허용 화면 오차 τ (픽셀, 카메라 출력 높이 기준). 작을수록 정밀 (삼각형 증가)")]
        [Min(0.01f)] public float lodPixelError = 1f;
        [Tooltip("디버그: 이 레벨로 고정 (-1 = 끔). 그 레벨까지 단순화되지 못한 영역은 가장 거친 (말단) meshlet")]
        [Min(-1)] public int lodForceLevel = -1;
        [Tooltip("LOD 크로스페이드: 컷이 바뀌는 경계에서 두 레벨을 픽셀 디더로 섞어, 한 번에 바뀌던 전환 (팝핑) 을 카메라 거리 구간에 걸쳐 나눈다 " +
                 "(Unity LODGroup Cross Fade 의 디더와 같은 방식, 상태 없음). 색 / SSAO 프리패스 / 모션 벡터 / 그림자 패스 모두 같은 디더.\n" +
                 "켜면 이 렌더러의 모든 패스가 discard 가 있는 알파 테스트 PSO 를 쓰고, 구간 안의 meshlet 은 두 레벨이 함께 그려진다 (비용 증가). " +
                 "고정 레벨 (LOD Force Level) 에서는 쓰지 않는다")]
        public bool lodCrossFade;
        [Tooltip("페이드 구간 폭 (옥타브): 투영 오차 τ ~ τ·2^폭 사이에서 섞는다 = 카메라 거리 2^폭 배 구간 (0.5 → 1.41 배, 1 → 2 배). " +
                 "Unity LODGroup 처럼 전환 거리 앞에서 다음 (거친) 레벨이 서서히 섞여 들므로 구간 안의 화면 오차는 τ·2^폭 까지. " +
                 "넓을수록 부드럽지만 함께 그리는 meshlet 이 늘어난다 (구간 위치: MeshletRenderer.lodCrossFadeBandPosition)")]
        [Range(0.1f, 2f)] public float lodCrossFadeWidth = 0.5f;

        /// <summary>
        /// 디버그 / 테스트 (2026-12-01): LOD 크로스페이드 디더를 모든 픽셀에서 이 값 (0..MeshletDrawData.k_LodFadeLevels-1) 으로 고정.
        /// -1 = 끔 (픽셀마다 R2 디더). 고정하면 그림은 τ_k = τ·2^(-폭·(k+0.5)/N) 의 컷 하나와 같아야 한다.
        /// </summary>
        public static int lodCrossFadeDebugDither = -1;

        /// <summary>
        /// LOD 크로스페이드 구간의 위치 (전역, 비교 / 진단용, 2026-12-01). 구간 = [τ·2^((p-1)·폭), τ·2^(p·폭)]:
        /// 1 (기본) = [τ, τ·2^폭] — 전환 거리 앞에서 더 거친 레벨이 섞여 든다 (Unity LODGroup Cross Fade 와 같은 쪽, 더 그리는 것은 거친 레벨이라 싸다).
        /// 0 = [τ·2^-폭, τ] — 화면 오차가 τ 를 넘지 않지만 더 정밀한 레벨을 함께 그려 비싸다. 0.5 = τ 가 가운데.
        /// </summary>
        public static float lodCrossFadeBandPosition = 1f;

        /// <summary>
        /// M8-4 계층 컬링 (2026-11-27) 전역 스위치 (기본 켬): Indirect 인스턴싱 / 배칭 그룹에서 LOD 판정을 meshlet 대신 청크 (같은 그룹의
        /// meshlet ≤ 32 개) 단위로 컴퓨트에서 먼저 해 AS 그룹을 줄인다. 그림은 같다 (청크 판정은 보수적, meshlet 판정은 AS 가 그대로) — 비교 / 진단용.
        /// </summary>
        public static bool lodChunkCulling = true;

        [Header("Batching")]
        [Tooltip("같은 에셋 · 머티리얼 · 뷰/컬링/그림자/모션 벡터 설정 · 레이어인 다른 MeshletRenderer 와 묶어 카메라당 패스 하나, 배치당 " +
                 "Indirect 드로우 하나로 그린다 (렌더러 간 배칭). 2개 이상 모여야 묶인다.\n" +
                 "GPU 인스턴싱을 쓰거나 Highlight Selected / Freeze Culling 을 켠 렌더러는 혼자 그린다. 그룹 통계는 그룹 전체 합")]
        public bool batching = true;

        [Header("Gizmos (선택 시)")]
        public bool drawBoundsGizmos;
        public bool drawConeGizmos;
        public bool drawSelectedMeshletGizmo = true;
        [Tooltip("인스턴싱: 인스턴스마다 에셋 바운딩 구 (인스턴스 컬링에 쓰는 구, InstanceId 뷰와 같은 색)")]
        public bool drawInstanceGizmos = true;
        [Min(1)] public int gizmoLimit = 2000;

        // ---- 런타임 상태 (에디터에서 표시) ----
        public string status { get; private set; } = string.Empty;
        public MeshletGpuStats lastStats { get; private set; }
        public bool hasFrozenCulling => m_Frozen;
        public string samplerName => m_SamplerName;
        /// <summary>업로드된 인스턴스 수 (Off 면 0).</summary>
        public int instanceCount => m_InstanceHandle != 0 ? (int)m_InstanceInfo.count : 0;
        /// <summary>음수 행렬식(거울상) 인스턴스 수. 양수 인스턴스 뒤에 모여 있다.</summary>
        public int mirroredInstanceCount => m_InstanceHandle != 0 ? (int)(m_InstanceInfo.count - m_InstanceInfo.positive) : 0;
        /// <summary>숨기지 않은 인스턴스 수 (SetInstanceVisible).</summary>
        public int visibleInstanceCount => m_InstanceHandle != 0 ? (int)m_InstanceInfo.visible : 0;
        /// <summary>지난 프레임에 그린 배치 수 (행렬식 부호 × DispatchMesh 한도 분할).</summary>
        public int batchCount { get; private set; }
        /// <summary>실제로 쓰인 인스턴싱 방식 (Indirect 를 지원하지 않으면 Direct 로 대체).</summary>
        public MeshletInstancingMode effectiveInstancing { get; private set; }
        /// <summary>
        /// 인스턴스 거리 컬링이 적용되는 거리 (월드 단위, 0 = 끔): instanceCullDistance, 단 인스턴싱 (Direct / Indirect) 일 때만.
        /// 배칭 그룹 (instancing Off 렌더러들의 묶음) 에는 적용하지 않는다.
        /// </summary>
        public float effectiveInstanceCullDistance =>
            instancing != MeshletInstancingMode.Off && instanceCullDistance > 0f && !float.IsNaN(instanceCullDistance) ? instanceCullDistance : 0f;
        /// <summary>마지막 Game 카메라에서 모든 인스턴스가 거리 컬링 거리 밖이라 패스를 넣지 않았는가 (lastStats 는 그 전 값 그대로).</summary>
        public bool allInstancesBeyondCullDistance { get; private set; }
        /// <summary>마지막으로 모션 벡터를 기록한 프레임 (Time.frameCount, 없으면 -1)과 그때의 카메라 / 사유.</summary>
        public int motionVectorFrame { get; private set; } = -1;
        public string motionVectorStatus { get; private set; } = string.Empty;
        /// <summary>마지막 그림자 패스 상태 (Game 카메라): 그린 캐스케이드 수 또는 건너뛴 이유, 그때의 프레임.</summary>
        public string shadowStatus { get; private set; } = string.Empty;
        /// <summary>LOD 선택이 실제로 켜져 있는가 (lodMode != Off, 에셋에 LOD 데이터, GPU 버퍼 준비).</summary>
        public bool lodActive => lodMode != MeshletLodMode.Off && asset != null && asset.hasLod && m_Gpu != null && m_Gpu.hasLod;
        /// <summary>LOD 크로스페이드가 실제로 쓰이는가 (LOD 켬 + lodCrossFade + 고정 레벨 아님).</summary>
        public bool lodCrossFadeActive => lodActive && lodCrossFade && lodForceLevel < 0 && lodCrossFadeWidth > 0f;
        public int shadowFrame { get; private set; } = -1;
        /// <summary>마지막 Game 카메라에서 불투명 서브메시를 그린 방식 (Forward 와 그 이유 / G 버퍼와 Forward 로 나눈 것), 그때의 프레임.</summary>
        public string shadingPathStatus { get; private set; } = string.Empty;
        public int shadingPathFrame { get; private set; } = -1;
        /// <summary>배칭 상태 (혼자 그림 / 그룹 리더 / 그룹 멤버 + 렌더러 수). MeshletBatcher 가 카메라마다 갱신.</summary>
        public string batchStatus { get; internal set; } = string.Empty;
        /// <summary>지금 속한 배칭 그룹의 렌더러 수 (혼자 그리면 0).</summary>
        public int batchGroupSize => m_BatchGroup != null ? m_BatchGroup.memberCount : 0;
        /// <summary>마지막 그림자 받기 상태 (Game 카메라 색 패스): 캐스케이드 수·소프트 품질 또는 받지 않은 이유, 그때의 프레임.</summary>
        public string shadowReceiveStatus { get; private set; } = string.Empty;
        public int shadowReceiveFrame { get; private set; } = -1;
        /// <summary>마지막 SSAO 프리패스 상태 (Game 카메라): 쓴 텍스처 또는 넣지 않은 이유, 그때의 프레임.</summary>
        public string ssaoStatus { get; private set; } = string.Empty;
        public int ssaoFrame { get; private set; } = -1;
        /// <summary>마지막 데칼 상태 (Game 카메라, 2026-12-02): DBuffer 프리패스 / 색 패스가 읽은 텍스처 수 또는 받지 않은 이유, 그때의 프레임.</summary>
        public string decalStatus { get; private set; } = string.Empty;
        public int decalFrame { get; private set; } = -1;
        /// <summary>마지막 레이트레이싱 그림자 상태 (Game 카메라): 받는 중 또는 받지 않은 이유, 그때의 프레임.</summary>
        public string rayTracingStatus { get; private set; } = string.Empty;
        public int rayTracingFrame { get; private set; } = -1;
        /// <summary>플러그인 인스턴스 버퍼의 마지막 업로드 번호 (인스턴스가 바뀌면 달라진다 — MeshletRayTracing 이 가속 구조 갱신 판단에 쓴다).</summary>
        internal ulong instanceUploadSeq => m_InstanceHandle != 0 ? m_InstanceInfo.seq : 0ul;

        /// <summary>
        /// 셰이더 / 그림자 컬링에 쓰는 렌더링 레이어. URP 에셋이 렌더링 레이어를 쓰지 않으면 URP 도 레이어를 보지 않으므로 Default (1) 로 둔다
        /// (그때는 라이트 쪽 레이어 값이 설정되지 않는다 — 2026-11-27 이전과 같은 값).
        /// </summary>
        internal uint effectiveRenderingLayers =>
            UniversalRenderPipeline.asset != null && UniversalRenderPipeline.asset.useRenderingLayers ? (uint)renderingLayerMask : 1u;

        /// <summary>컬링 버퍼 앞부분의 배치 카운터 수 (MeshletRender.hlsl CULL_HEADER).</summary>
        public const int k_MaxBatches = 256;

        // 그림자 패스 최적화 스위치 (M3-3). 결과를 바꾸지 않는 컬링이라 공개 옵션이 아니고, 검증 테스트가 리플렉션으로 끄고 켜며 비교한다.
        static bool s_ShadowCascadeCulling = true;   // CPU: 렌더러 바운드가 캐스케이드 타일 밖이면 그 캐스케이드의 드로우를 만들지 않음 (아틀라스 바이트 동일)
        // GPU AS: 단면 캐스터의 빛을 등진 meshlet 버림. 기본 끔 (2026-11-26 M3-3 측정): Gate × 1만 그림자 패스 Direct −0.31 ms, Indirect 0,
        // 대신 노멀 바이어스로 와인딩이 뒤집히는 실루엣 삼각형을 URP 는 그리고 이것은 버려 벚나무 아틀라스에서 33 텍셀이 빠진다.
        static bool s_ShadowLightConeCulling = false;
        const int k_MaxDispatchDim = 65535;
        const long k_MaxDispatchGroups = 1L << 22;

        // 에셋 GPU 버퍼: 에셋마다 한 벌을 렌더러들이 공유 (MeshletGpuAsset, 2026-11-26 5번). m_UploadedVersion = 이 렌더러가
        // 인스턴스 배치 분할/구를 준비한 기준 버전 (에셋을 다시 빌드하면 바뀐다).
        MeshletGpuAsset m_Gpu;
        int m_UploadedVersion = -1;
        Vector4 m_AssetSphere;
        bool hasGpuAsset => m_Gpu != null && m_Gpu.isUploaded;

        // 인스턴싱: 플러그인 소유 동적 인스턴스 버퍼 (2026-11-26 7번, Auto 모드 — 사용자 인덱스, 플러그인이 행렬식 부호로 슬롯 정렬,
        // 이전 변환 자동). 전체 설정(Grid / SetInstances)과 부분 갱신(SetInstanceTransforms / 틴트 / 숨김)이 같은 버퍼에 쓰고,
        // 카메라마다 Flush 가 바뀐 범위만 업로드 링으로 넘긴다 (예전: Unity GraphicsBuffer 를 바뀔 때마다 새로 만듦).
        // + 플러그인 소유 컬링 버퍼 (Indirect, GPU 가 쓴다)
        int m_InstanceHandle;
        MeshletInstanceBufferInfo m_InstanceInfo; // 마지막 Flush 결과 (수 / 양수 수 / 바운드 / 업로드 번호)
        ulong m_InstanceSeq;
        bool m_InstancesDirty = true;   // 다음 준비 때 instanceSource (Grid / instanceMatrices) 로 전체 설정
        bool m_KeepInstanceMotion;      // 그 전체 설정에서 인스턴스별 모션 벡터를 유지할지 (SetInstances keepMotion)
        int m_CullHandle, m_CullCapacity, m_CullWorkCapacity;
        MeshletInstance[] m_GizmoInstances = Array.Empty<MeshletInstance>();
        byte[] m_UrpPerDraw;            // URP Lit: UnityPerDraw (색 패스마다 다시 채움)
        bool m_WarnedInstanceApi;

        // 렌더러 이동 이력 (모션 벡터). URP 카메라 이력과 같은 Time.frameCount 기준으로 프레임당 한 번 갱신.
        Matrix4x4 m_CurrLocalToWorld, m_PrevLocalToWorld;
        int m_TransformFrame = -1;

        // 통계: 플러그인 소유 버퍼의 슬롯 (Unity GraphicsBuffer 가 아님 — Unity 가 같은 커맨드 버퍼에서 함께 다루면
        // 버퍼 생성 직후 첫 드로우에서 에디터가 크래시했다, 2026-11-25)
        int m_StatsSlot;
        ulong m_LastStatsFence;
        readonly uint[] m_StatsValues = new uint[MeshShaderNative.k_StatsCount];

        MeshletPass m_Pass;
        MeshletPass m_TransparentPass;  // 투명 머티리얼 (2026-12-02): transparentPassEvent, MeshletBatcher 가 카메라 거리로 정렬해 넣는다
        // 이번 카메라 (Lit 뷰): 보이는 서브메시 중 불투명 / 투명 머티리얼이 있는가 (BeginCamera 가 정한다. 디버그 뷰는 모두 불투명)
        bool m_HasOpaque = true, m_HasTransparent;
        // HiZ: 이번 카메라에서 참여했으면 핸들 / 빌드 번호 / 카메라 (BeginCamera 마다 초기화). 2차 드로우는 색 패스가 MeshletHiZ 에 넘긴다
        int m_HiZHandle;
        uint m_HiZSeq;
        Camera m_HiZCamera;
        Camera m_SplitCamera;           // 이번 카메라: G 버퍼에 그리고, 거기 넣을 수 없는 불투명 서브메시는 색 패스가 따로 그린다 (없으면 null)
        Camera m_RtCamera;              // 이번 beginCameraRendering 에서 레이트레이싱 그림자를 받기로 한 카메라 (없으면 null)
        MeshletMotionPass m_MotionPass;
        MeshletShadowPass m_ShadowPass;
        MeshletDepthNormalsPass m_DepthNormalsPass;
        MeshletGBufferPass m_GBufferPass;
        // 이번 카메라의 깊이 프리패스 최대 선형 깊이 (무한대 = 제한 없음). SSAO Falloff 와 보이는 데칼 상자 (2026-12-02) 중 먼 쪽
        float m_PrepassMaxDepth = float.PositiveInfinity;
        bool m_PrepassForDecals;        // 이번 카메라: 프리패스가 데칼 때문에도 들어갔다 (데칼 레이어면 렌더링 레이어 텍스처에 쓴다)
        bool m_PrepassToShadowDistance; // 이번 카메라: 프리패스를 그림자 거리까지도 그린다 (Deferred 의 Screen Space Shadows, 거리는 기록할 때 안다)
        string m_PrepassFeatures = string.Empty; // 이번 카메라: 프리패스를 넣게 한 URP 화면 공간 기능 (상태 표시용, MeshletUrpFeatures)
        string m_DecalPrepassText = string.Empty; // 이번 카메라의 데칼 프리패스 상태 (색 패스가 decalStatus 에 붙인다)
        readonly TextureHandle[] m_DBuffer = new TextureHandle[3]; // 색 패스 기록용 (URP DBuffer 핸들)
        string m_SamplerName;
        readonly Plane[] m_Planes = new Plane[6];

        bool m_Frozen;
        Vector4 m_FrozenPlane0, m_FrozenPlane1, m_FrozenPlane2, m_FrozenPlane3;
        Vector3 m_FrozenCameraPos;
        Matrix4x4 m_FrozenCameraToWorld;
        float m_FrozenFov, m_FrozenAspect, m_FrozenNear, m_FrozenFar;

        static readonly Vector3[] s_ShDirections = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        static readonly Color[] s_ShSamples = new Color[6];

        void OnEnable()
        {
            m_SamplerName = "Meshlet " + name;
            if (!MeshShaderNative.TryInitialize(out string reason))
            {
                status = "비활성: " + reason;
                if (Application.isPlaying)
                    Debug.LogWarning("[MeshletRenderer] " + status, this);
                return;
            }
            m_StatsSlot = MeshShaderNative.AllocStatsSlot();
            m_LastStatsFence = 0;
            m_Pass = new MeshletPass(this, false);
            m_TransparentPass = new MeshletPass(this, true);
            m_MotionPass = new MeshletMotionPass(this);
            m_ShadowPass = new MeshletShadowPass(this);
            m_DepthNormalsPass = new MeshletDepthNormalsPass(this);
            m_GBufferPass = new MeshletGBufferPass(this);
            m_TransformFrame = -1;
            MeshletBatcher.Register(this); // 배처가 카메라마다 BeginCamera 를 부른다 (혼자 또는 배칭 그룹으로)
            status = $"활성: {MeshShaderNative.dllName}, Mesh Shader Tier {MeshShaderNative.meshShaderTier}";
        }

        void OnDisable()
        {
            MeshletBatcher.Unregister(this);
#if UNITY_7000_0_OR_NEWER
            MeshletSurfaceCacheGI.Release(ref m_SurfaceCacheProxy);
#endif
            m_ActiveGroup = null;
            m_Pass = null;
            m_TransparentPass = null;
            m_HiZHandle = 0;
            m_HiZCamera = null;
            m_MotionPass = null;
            m_ShadowPass = null;
            m_DepthNormalsPass = null;
            m_GBufferPass = null;
            m_Frozen = false;
            m_TransformFrame = -1;
            ReleaseBuffers();
            ReleaseInstances();
            // 슬롯은 이미 기록된 이벤트가 마저 쓸 수 있지만, 다른 렌더러가 다시 받으면 첫 이벤트에서 0 으로 초기화하므로 안전하다
            MeshShaderNative.FreeStatsSlot(m_StatsSlot);
            m_StatsSlot = 0;
        }

        void OnValidate()
        {
            if (asset != null)
            {
                selectedMeshlet = Mathf.Clamp(selectedMeshlet, 0, Mathf.Max(0, asset.meshletCount - 1));
                SyncSubmeshVisibility();
            }
            materials ??= new List<Material>();
            instanceMatrices ??= new List<Matrix4x4>();
            gridCount = Vector3Int.Max(gridCount, Vector3Int.zero);
            gridScaleRange.x = Mathf.Max(1e-4f, gridScaleRange.x);
            gridScaleRange.y = Mathf.Max(gridScaleRange.x, gridScaleRange.y);
            MarkInstancesDirty(false); // 인스펙터 편집 = 순간이동 (모션 없음)
        }

        public bool IsSubmeshVisible(int submesh) =>
            submesh >= submeshVisibility.Count || submeshVisibility[submesh];

        /// <summary>서브메시의 머티리얼 (목록이 짧으면 null = 회색 기본값).</summary>
        public Material GetMaterial(int submesh) =>
            materials != null && submesh >= 0 && submesh < materials.Count ? materials[submesh] : null;

        public void SetMaterial(int submesh, Material material)
        {
            if (submesh < 0)
                return;
            materials ??= new List<Material>();
            while (materials.Count <= submesh) materials.Add(null);
            materials[submesh] = material;
        }

        /// <summary>정점 포맷이 예전 버전이라 텍스처/노멀 맵이 제대로 나오지 않는 경우 true (머티리얼이 하나라도 있을 때).</summary>
        public bool needsAssetRebuildForMaterials
        {
            get
            {
                if (asset == null || !asset.isValid || asset.hasMaterialAttributes || materials == null)
                    return false;
                foreach (var m in materials)
                    if (m != null)
                        return true;
                return false;
            }
        }

        public void SetSubmeshVisible(int submesh, bool visible)
        {
            SyncSubmeshVisibility();
            if (submesh >= 0 && submesh < submeshVisibility.Count)
                submeshVisibility[submesh] = visible;
        }

        /// <summary>표시 목록 길이를 에셋 서브메시 수에 맞춘다 (새 항목은 표시).</summary>
        public void SyncSubmeshVisibility()
        {
            int n = asset != null ? asset.submeshCount : 0;
            while (submeshVisibility.Count < n) submeshVisibility.Add(true);
            if (submeshVisibility.Count > n) submeshVisibility.RemoveRange(n, submeshVisibility.Count - n);
        }

        // ------------------------------------------------------------------
        // GPU 버퍼
        // ------------------------------------------------------------------

        bool EnsureBuffers()
        {
            if (asset == null || !asset.isValid)
            {
                status = asset == null ? "MeshletAsset 없음" : "MeshletAsset 비어 있음 (Build 필요)";
                return false;
            }
            if (m_Gpu != null && m_Gpu.asset != asset)
                ReleaseBuffers();
            if (m_Gpu == null)
                m_Gpu = MeshletGpuAsset.Acquire(asset);
            if (!m_Gpu.Refresh())
                return false;
            if (m_UploadedVersion == m_Gpu.version)
                return true;

            m_UploadedVersion = m_Gpu.version;
            m_AssetSphere = m_Gpu.sphere; // 인스턴스 바운드는 Flush 가 이 구로 다시 계산한다 (인스턴스 버퍼는 그대로)
            status = $"활성: {MeshShaderNative.dllName}, {asset.meshletCount:N0} meshlets (공유 에셋 버퍼)" +
                     (asset.hasMaterialAttributes ? "" : " (예전 정점 포맷: UV/탄젠트 없음 → 머티리얼 텍스처를 쓰려면 에셋 Rebuild)");
            return true;
        }

        void ReleaseBuffers()
        {
            m_Gpu?.Release();
            m_Gpu = null;
            m_UploadedVersion = -1;
        }

        /// <summary>
        /// 이 렌더러가 그리는 모든 것을 감싸는 월드 AABB (에셋 구, 인스턴싱이면 모든 인스턴스의 에셋 구). 그릴 것이 없으면 false.
        /// 그림자 패스의 캐스케이드 컬링과 URP 프록시 캐스터의 바운드에 쓴다.
        /// </summary>
        public bool TryGetWorldBounds(out Bounds bounds)
        {
            bounds = default;
            if (!hasGpuAsset)
                return false;
            if (m_ActiveGroup != null) // 배칭 그룹 리더: 그룹 전체
                return m_ActiveGroup.TryGetWorldBounds(out bounds);
            Bounds local;
            if (instancing != MeshletInstancingMode.Off)
            {
                if (m_InstanceHandle == 0 || m_InstanceInfo.visible == 0)
                    return false;
                local = new Bounds();
                local.SetMinMax(m_InstanceInfo.boundsMin, m_InstanceInfo.boundsMax);
            }
            else
            {
                float d = 2f * m_AssetSphere.w;
                local = new Bounds(m_AssetSphere, new Vector3(d, d, d));
            }
            Matrix4x4 m = transform.localToWorldMatrix;
            Vector3 e = local.extents;
            bounds = new Bounds(m.MultiplyPoint3x4(local.center), 2f * new Vector3(
                Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z));
            return true;
        }

        /// <summary>
        /// 인스턴스 거리 컬링의 CPU 조기 판정 (2026-12-01): 숨기지 않은 모든 인스턴스가 GPU 판정으로도 거리 밖이면 true.
        /// 플러그인의 인스턴스 AABB 는 각 인스턴스 에셋 구 (반지름 × 인스턴스 maxScale) 를 감싸므로 그 외접구 B(중심, |반대각|) 도 감싼다 →
        /// 렌더러 변환 후 B(M·중심, |반대각| × 렌더러 maxScale) 가 GPU 가 쓰는 인스턴스 구 (반지름 × 인스턴스 × 렌더러 maxScale) 를 모두 감싼다
        /// (기존 컬링과 같은 가정: 변환의 열이 직교). 그 구가 통째로 거리 밖이면 모든 인스턴스가 GPU 에서도 버려진다.
        /// </summary>
        bool AllInstancesBeyondCullDistance(Camera camera)
        {
            float limit = effectiveInstanceCullDistance;
            if (limit <= 0f || m_InstanceHandle == 0 || m_InstanceInfo.visible == 0)
                return false;
            Vector3 mn = m_InstanceInfo.boundsMin, mx = m_InstanceInfo.boundsMax;
            Matrix4x4 m = transform.localToWorldMatrix;
            Vector3 s = transform.lossyScale;
            float maxScale = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z)));
            Vector3 center = m.MultiplyPoint3x4((mn + mx) * 0.5f);
            float radius = 0.5f * (mx - mn).magnitude * maxScale;
            Vector3 cameraPos = m_Frozen ? m_FrozenCameraPos : camera.transform.position; // BuildDrawData 의 cullCameraPos 와 같은 값
            return (center - cameraPos).magnitude - radius > limit;
        }

        // ------------------------------------------------------------------
        // 드로우 소스 (2026-11-26 5번 배칭): 드로우 빌더가 읽는 "무엇을 어디에" — 렌더러 자신 (transform + 자기 인스턴스 버퍼) 또는,
        // 이 렌더러가 배칭 그룹의 리더면 그룹 (단위 변환 + 멤버들의 월드 행렬 인스턴스 버퍼). 머티리얼/뷰/컬링 설정은 리더 것 (그룹 키가 같음).
        // ------------------------------------------------------------------

        internal struct DrawSource
        {
            public MeshletInstancingMode mode;     // 요청한 인스턴싱 (Indirect 를 못 쓰면 BuildDraws 가 Direct 로)
            public int instanceHandle;              // 플러그인 동적 인스턴스 버퍼 (0 = 없음)
            public ulong instanceSeq;               // 그 버퍼의 마지막 Flush 업로드 번호 (패스가 드로우 앞에 Upload 이벤트로)
            public int instanceCount, positiveCount; // 양수 행렬식 인스턴스가 앞에 positiveCount 개
            public int cullHandle;
            public Matrix4x4 localToWorld, prevLocalToWorld;
            public float maxScale;                  // localToWorld 의 바운딩 반지름 스케일
        }

        /// <summary>패스가 드로우 앞에 넣는 동적 인스턴스 업로드 (이 번호까지의 대기 업로드 적용). 같은 카메라의 첫 패스가 실제로 복사한다.</summary>
        internal struct InstanceUpload
        {
            public int handle;
            public ulong seq;
        }

        /// <summary>이번 카메라에서 이 렌더러가 리더로 그리는 배칭 그룹 (없으면 자기 자신만). MeshletBatcher 가 카메라마다 정한다.</summary>
        internal MeshletBatcher.Group m_ActiveGroup;

        // ---- MeshletBatcher 가 쓰는 내부 상태 ----
        internal MeshletBatcher.Group m_BatchGroup;   // 속한 그룹 (리더/멤버 공통, 혼자면 null)
        internal MeshletBatcher.Key m_BatchKey;       // 마지막으로 계산한 그룹 키 (설정이 바뀌면 다시 만든다)
        internal int m_BatchOrder;                    // 등록 순서 (그룹 안 순서를 안정적으로)

        /// <summary>배칭 대상인가 (설정 기준 — 실제로 묶이려면 같은 키의 렌더러가 2개 이상).</summary>
        internal bool batchEligible =>
            batching && m_Pass != null && isActiveAndEnabled && instancing == MeshletInstancingMode.Off &&
            !highlightSelected && !freezeCulling && asset != null && asset.isValid && !HasTransparentMaterial();

        /// <summary>
        /// Lit 뷰에서 투명 머티리얼 (Surface Type Transparent) 을 쓰는 보이는 서브메시가 있는가 (2026-12-02). 있으면 투명 패스에서 렌더러 단위로
        /// 정렬해 그리므로 배칭하지 않는다. 디버그 뷰는 투명도 불투명으로 그린다.
        /// </summary>
        internal bool HasTransparentMaterial()
        {
            if (debugMode != MeshletDebugMode.Lit || asset == null)
                return false;
            for (int s = 0; s < asset.submeshCount; s++)
                if (IsSubmeshVisible(s) && MeshletMaterialReader.IsTransparent(GetMaterial(s)))
                    return true;
            return false;
        }

#if UNITY_7000_0_OR_NEWER
        MeshletSurfaceCacheGI.Proxy m_SurfaceCacheProxy; // Surface Cache GI 에 빛을 주는 숨은 짝 (없으면 null)

        /// <summary>MeshletBatcher (카메라마다): Surface Cache GI 의 숨은 짝을 맞춘다. active = 이 카메라에서 GI 가 돈다.</summary>
        internal void SyncSurfaceCacheProxy(bool active) => MeshletSurfaceCacheGI.Sync(this, ref m_SurfaceCacheProxy, active);
#endif

        /// <summary>보이는 서브메시의 불투명 / 투명 머티리얼 유무 (Lit 뷰만 투명을 따로).</summary>
        void UpdateSurfaceKinds()
        {
            m_HasOpaque = true;
            m_HasTransparent = false;
            if (debugMode != MeshletDebugMode.Lit || asset == null)
                return;
            bool opaque = false;
            for (int s = 0; s < asset.submeshCount; s++)
            {
                if (!IsSubmeshVisible(s) || asset.GetSubmesh(s).meshletCount == 0)
                    continue;
                if (MeshletMaterialReader.IsTransparent(GetMaterial(s)))
                    m_HasTransparent = true;
                else
                    opaque = true;
            }
            m_HasOpaque = opaque || !m_HasTransparent; // 서브메시가 하나도 없으면 예전처럼 (불투명 패스가 아무것도 그리지 않음)
        }

        /// <summary>MeshletBatcher: 정렬된 순서로 투명 패스를 넣는다 (같은 이벤트끼리는 넣은 순서대로 실행).</summary>
        internal void EnqueueTransparentPass(ScriptableRenderer renderer)
        {
            if (m_TransparentPass == null)
                return;
            m_TransparentPass.renderPassEvent = transparentPassEvent;
            m_TransparentPass.requiresIntermediateTexture = m_Pass.requiresIntermediateTexture; // 같은 카메라의 BeginCamera 가 정했다
            renderer.EnqueuePass(m_TransparentPass);
        }

        internal bool PrepareAsset() => EnsureBuffers();

        /// <summary>
        /// 이 카메라에서 URP Lit 색 패스를 그리는가 (MeshletBatcher 가 카메라당 URP 스냅샷 패스를 가장 이른 passEvent 에 먼저 넣으려고 묻는다).
        /// </summary>
        internal bool WantsUrpLighting(Camera camera, out RenderPassEvent colorEvent)
        {
            colorEvent = passEvent;
            // G 버퍼에 그릴 수 있는 카메라면 그 이벤트로 앞당긴다 (머티리얼 때문에 Forward 로 그리게 되어도 스냅샷의 값은 같다)
            if (shadingPath != MeshletShadingPath.Forward && MeshletGBuffer.IsActive(camera, out _) && MeshletGBuffer.k_Event < passEvent)
                colorEvent = MeshletGBuffer.k_Event;
            if (m_Pass == null || !isActiveAndEnabled || debugMode != MeshletDebugMode.Lit || shadowCasting == ShadowCastingMode.ShadowsOnly)
                return false;
            if ((camera.cullingMask & (1 << gameObject.layer)) == 0)
                return false;
            return camera.cameraType == CameraType.Game || (renderInSceneView && camera.cameraType == CameraType.SceneView);
        }
        internal Vector4 assetSphere => m_AssetSphere;
        internal MeshletGpuAsset gpuAsset => m_Gpu;
        internal Matrix4x4 currentLocalToWorld => m_CurrLocalToWorld;
        internal Matrix4x4 previousLocalToWorld => m_PrevLocalToWorld;
        internal void UpdateTransformHistoryForBatch() => UpdateTransformHistory();
        /// <summary>그룹 멤버(리더 아님)는 그리지 않으므로 통계를 리더 것으로 보여 준다.</summary>
        internal void SetBatchFollowerStats(MeshletGpuStats stats) => lastStats = stats;
        internal MeshletGpuStats batchLeaderStats => lastStats;
        /// <summary>지금 그리는 것의 통계를 모으는가. 배칭 그룹은 멤버 중 하나라도 켰으면 (리더가 그룹 전체를 센다).</summary>
        bool wantsStats => (Application.isEditor || collectStatsInPlayer) && (m_ActiveGroup != null ? m_ActiveGroup.anyMemberCollectsStats : collectStats);
        internal void PollStatsForBatch() => PollStats();

        DrawSource CurrentSource()
        {
            if (m_ActiveGroup != null)
                return m_ActiveGroup.source;
            Vector3 s = transform.lossyScale;
            bool hasInstances = m_InstanceHandle != 0 && m_InstanceInfo.count > 0;
            return new DrawSource
            {
                mode = instancing,
                instanceHandle = hasInstances ? m_InstanceHandle : 0,
                instanceSeq = m_InstanceSeq,
                instanceCount = hasInstances ? (int)m_InstanceInfo.count : 0,
                positiveCount = (int)m_InstanceInfo.positive,
                cullHandle = m_CullHandle,
                localToWorld = transform.localToWorldMatrix,
                prevLocalToWorld = m_PrevLocalToWorld,
                maxScale = Mathf.Max(Mathf.Abs(s.x), Mathf.Max(Mathf.Abs(s.y), Mathf.Abs(s.z))),
            };
        }

        static Mesh s_ProxyMesh;

        /// <summary>
        /// URP 프록시 섀도 캐스터: 점 하나로 모인 삼각형(픽셀 0개)을 이 렌더러의 월드 바운드로 ShadowsOnly 제출한다 (이 카메라만,
        /// 컬링 전인 beginCameraRendering 에서). URP 의 섀도 캐스터 컬링이 이것을 캐스터로 세어 실제 섀도맵을 만든다 →
        /// meshlet 만 있는 장면에서도 그림자 (2026-11-26 M3-3 확인). 머티리얼은 렌더러의 첫 머티리얼 (플레이어 빌드에도 포함되는 것),
        /// 없으면 파이프라인 기본 머티리얼 — 캐스터 판정은 렌더러 단위라 셰이더와 무관하고, 그려지는 픽셀은 없다.
        /// </summary>
        void SubmitShadowProxy(Camera camera)
        {
            Material material = null;
            if (materials != null)
                foreach (var m in materials)
                    if (m != null) { material = m; break; }
            if (material == null && GraphicsSettings.currentRenderPipeline != null)
                material = GraphicsSettings.currentRenderPipeline.defaultMaterial;
            if (material == null || !TryGetWorldBounds(out Bounds bounds))
                return;
            if (s_ProxyMesh == null)
            {
                s_ProxyMesh = new Mesh { name = "Meshlet Shadow Proxy", hideFlags = HideFlags.HideAndDontSave };
                s_ProxyMesh.vertices = new Vector3[3];
                s_ProxyMesh.triangles = new[] { 0, 1, 2 };
            }
            var rp = new RenderParams(material)
            {
                worldBounds = bounds,
                shadowCastingMode = ShadowCastingMode.ShadowsOnly,
                receiveShadows = false,
                camera = camera,
                layer = gameObject.layer,
                renderingLayerMask = (uint)renderingLayerMask, // URP 그림자 컬링의 레이어 테스트가 이 렌더러와 같게
                lightProbeUsage = LightProbeUsage.Off,
                reflectionProbeUsage = ReflectionProbeUsage.Off,
                motionVectorMode = MotionVectorGenerationMode.ForceNoMotion,
            };
            Graphics.RenderMesh(rp, s_ProxyMesh, 0, Matrix4x4.identity);
        }

        // ------------------------------------------------------------------
        // GPU 인스턴싱
        // ------------------------------------------------------------------

        /// <summary>
        /// 인스턴스 변환 목록을 지정한다 (이 렌더러 로컬 공간, DrawMeshInstanced 의 matrices 와 같은 역할).
        /// instanceSource 를 Matrices 로 바꾸고 다음 카메라(또는 다음 부분 갱신 호출) 때 인스턴스 버퍼 전체를 설정한다.
        /// keepMotion = true 이고 인스턴스 수가 직전과 같으면 직전 값을 이전 위치로 써서 인스턴스별 모션 벡터를 만든다
        /// (매 프레임 움직이는 인스턴스). false 면 순간이동으로 본다 (모션 없음).
        /// 매 프레임 많은 인스턴스를 움직일 때는 SetInstanceTransforms (부분 갱신, 목록 복사 없음) 가 더 싸다.
        /// </summary>
        public void SetInstances(IReadOnlyList<Matrix4x4> localMatrices, bool keepMotion = true)
        {
            instanceMatrices ??= new List<Matrix4x4>();
            instanceMatrices.Clear();
            if (localMatrices != null)
            {
                if (localMatrices is Matrix4x4[] array)
                    instanceMatrices.AddRange(array);
                else
                    for (int i = 0; i < localMatrices.Count; i++)
                        instanceMatrices.Add(localMatrices[i]);
            }
            instanceSource = MeshletInstanceSource.Matrices;
            MarkInstancesDirty(keepMotion);
        }

        /// <summary>Grid 설정이나 instanceMatrices 를 코드에서 직접 바꾼 뒤 호출 (인스펙터 변경은 자동, 모션 없음).</summary>
        public void MarkInstancesDirty(bool keepMotion = false)
        {
            m_InstancesDirty = true;
            m_KeepInstanceMotion = keepMotion;
        }

        // ---- 동적 인스턴스 (2026-11-26 7번): 부분 갱신 / 틴트 / 숨김. 인덱스 = SetInstances / Grid 의 원본 순서 ----
        // 플러그인 미러에 바로 쓰고, 카메라마다 바뀐 범위만 GPU 로 올라간다. instanceMatrices (직렬화 목록) 는 바꾸지 않는다 →
        // 인스펙터 편집 / SetInstances / MarkInstancesDirty 로 전체 설정이 다시 일어나면 부분 갱신 값은 그 목록으로 돌아간다.

        /// <summary>
        /// 인스턴스 [start, start + localMatrices.Length) 의 변환을 바꾼다 (렌더러 로컬 공간). 모션 벡터는 자동
        /// (이번 프레임 첫 설정이면 지난 프레임 값이 이전 위치, 다음 프레임에 설정하지 않으면 멈춘 것으로).
        /// teleport = 모션 없이 옮김. 행렬식 부호(거울상)가 바뀌어도 된다. 인스턴싱이 꺼져 있으면 false.
        /// </summary>
        public bool SetInstanceTransforms(int start, ReadOnlySpan<Matrix4x4> localMatrices, bool teleport = false)
        {
            if (!PrepareInstanceApi(start, localMatrices.Length))
                return false;
            return MeshShaderNative.SetInstanceTransforms(m_InstanceHandle, start, localMatrices, Time.frameCount, teleport);
        }

        /// <summary>Job / Burst 용: NativeArray 를 그대로 넘긴다 (잡을 Complete 한 뒤 호출).</summary>
        public bool SetInstanceTransforms(int start, Unity.Collections.NativeArray<Matrix4x4> localMatrices, bool teleport = false) =>
            SetInstanceTransforms(start, localMatrices.AsReadOnlySpan(), teleport);

        public bool SetInstanceTransform(int index, Matrix4x4 localMatrix, bool teleport = false) =>
            SetInstanceTransforms(index, System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref localMatrix, 1), teleport);

        /// <summary>
        /// 인스턴스 색 (Lit 뷰에서 베이스 색 RGB 에 곱함, 머티리얼 색처럼 감마 공간 Color — 선형 색 공간이면 선형으로 바꿔 넣는다).
        /// 흰색 = 틴트 없음. 알파는 쓰지 않는다.
        /// </summary>
        public bool SetInstanceColors(int start, ReadOnlySpan<Color> colors)
        {
            if (!PrepareInstanceApi(start, colors.Length))
                return false;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Span<Vector4> rgba = colors.Length <= 1024 ? stackalloc Vector4[colors.Length] : new Vector4[colors.Length];
            for (int i = 0; i < colors.Length; i++)
            {
                Color c = colors[i];
                Color l = linear ? c.linear : c;
                rgba[i] = c == Color.white ? Vector4.one : new Vector4(l.r, l.g, l.b, 1f);
            }
            return MeshShaderNative.SetInstanceTints(m_InstanceHandle, start, rgba);
        }

        public bool SetInstanceColor(int index, Color color) =>
            SetInstanceColors(index, System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref color, 1));

        /// <summary>인스턴스 [start, start + count) 를 보이기 / 숨기기. 숨긴 인스턴스는 화면·통계·모션 벡터·그림자·바운드에서 빠진다.</summary>
        public bool SetInstancesVisible(int start, int count, bool visible)
        {
            if (!PrepareInstanceApi(start, count))
                return false;
            return MeshShaderNative.SetInstanceHidden(m_InstanceHandle, start, count, !visible);
        }

        public bool SetInstanceVisible(int index, bool visible) => SetInstancesVisible(index, 1, visible);

        /// <summary>
        /// 인스턴스 데이터를 슬롯 순서(행렬식 양수 먼저 — GPU 버퍼 순서)로 읽는다 (기즈모 / 테스트). 반환 = 읽은 수.
        /// </summary>
        public int ReadInstanceSlots(int slotStart, Span<MeshletInstance> output) =>
            m_InstanceHandle != 0 ? MeshShaderNative.ReadInstances(m_InstanceHandle, slotStart, output) : 0;

        /// <summary>부분 API 공통: 인스턴싱이 켜져 있고 버퍼가 준비됐는지 (대기 중인 전체 설정은 먼저 적용), 범위 검사.</summary>
        bool PrepareInstanceApi(int start, int length)
        {
            string error = null;
            if (m_Pass == null)
                error = "렌더러가 비활성이거나 플러그인이 준비되지 않음";
            else if (instancing == MeshletInstancingMode.Off)
                error = "GPU 인스턴싱이 Off";
            else if (!ApplyInstanceSource())
                error = "인스턴스 버퍼를 만들 수 없음";
            else if (start < 0 || length < 0 || start + length > m_InstanceSetCount)
                throw new ArgumentOutOfRangeException(nameof(start), $"인스턴스 범위 [{start}, {start + length}) 가 인스턴스 수 {m_InstanceSetCount} 밖");
            if (error == null)
                return true;
            if (!m_WarnedInstanceApi)
            {
                m_WarnedInstanceApi = true;
                Debug.LogWarning($"[MeshletRenderer] 인스턴스 갱신 무시: {error}", this);
            }
            return false;
        }

        int m_InstanceSetCount; // 마지막 전체 설정의 인스턴스 수 (부분 API 범위 검사)

        /// <summary>현재 설정으로 만든 인스턴스 변환 (렌더러 로컬 공간).</summary>
        public List<Matrix4x4> BuildInstanceMatrices()
        {
            var list = new List<Matrix4x4>();
            if (instanceSource == MeshletInstanceSource.Matrices)
            {
                if (instanceMatrices != null)
                    list.AddRange(instanceMatrices);
                return list;
            }
            Vector3Int n = Vector3Int.Max(gridCount, Vector3Int.zero);
            long total = (long)n.x * n.y * n.z;
            if (total <= 0)
                return list;
            if (total > 4_000_000)
            {
                Debug.LogWarning($"[MeshletRenderer] 인스턴스 {total:N0}개는 너무 많아 4,000,000 개로 자릅니다.", this);
                total = 4_000_000;
            }
            var rng = new System.Random(gridSeed);
            float Rand() => (float)rng.NextDouble();
            Vector3 origin = new Vector3(-(n.x - 1) * 0.5f * gridSpacing.x, 0f, -(n.z - 1) * 0.5f * gridSpacing.z);
            list.Capacity = (int)total;
            for (int y = 0; y < n.y && list.Count < total; y++)
            for (int z = 0; z < n.z && list.Count < total; z++)
            for (int x = 0; x < n.x && list.Count < total; x++)
            {
                Vector3 jitter = new Vector3((Rand() - 0.5f) * gridSpacing.x, 0f, (Rand() - 0.5f) * gridSpacing.z) * (2f * gridJitter);
                Vector3 pos = origin + Vector3.Scale(new Vector3(x, y, z), gridSpacing) + jitter;
                Quaternion rot = Quaternion.Euler(0f, (Rand() * 2f - 1f) * gridRandomYaw, 0f);
                float s = Mathf.Lerp(gridScaleRange.x, gridScaleRange.y, Rand());
                Vector3 scale = Rand() < gridMirrorRatio ? new Vector3(-s, s, s) : new Vector3(s, s, s);
                list.Add(Matrix4x4.TRS(pos, rot, scale));
            }
            return list;
        }

        /// <summary>
        /// 인스턴스 버퍼를 만들고, 대기 중인 전체 설정(Grid / instanceMatrices)을 적용한다. 인스턴싱이 Off 면 해제하고 false.
        /// </summary>
        bool ApplyInstanceSource()
        {
            if (instancing == MeshletInstancingMode.Off)
            {
                if (m_InstanceHandle != 0 || m_CullHandle != 0)
                    ReleaseInstances();
                return false;
            }
            if (m_InstanceHandle == 0)
            {
                m_InstanceHandle = MeshShaderNative.CreateInstanceBuffer(MeshletInstanceBufferMode.Auto);
                if (m_InstanceHandle == 0)
                    return false;
                m_InstanceInfo = default;
                m_InstanceSeq = 0;
                m_InstancesDirty = true;
                m_KeepInstanceMotion = false;
            }
            if (m_InstancesDirty)
            {
                m_InstancesDirty = false;
                Matrix4x4[] local = instanceSource == MeshletInstanceSource.Matrices && instanceMatrices != null
                    ? instanceMatrices.ToArray() : BuildInstanceMatrices().ToArray();
                // 이전 위치: keepMotion 이고 수가 같으면 직전 값 (같은 프레임에 이미 설정했으면 그때의 이전 값), 아니면 순간이동
                MeshShaderNative.SetInstancesFull(m_InstanceHandle, local, Time.frameCount, m_KeepInstanceMotion);
                m_KeepInstanceMotion = false;
                m_InstanceSetCount = local.Length;
            }
            return true;
        }

        /// <summary>
        /// 카메라마다: 대기 중인 전체 설정을 적용하고 바뀐 범위를 업로드로 넘긴다 (Flush) + Indirect 컬링 버퍼. 그릴 인스턴스가 있으면 true.
        /// </summary>
        bool EnsureInstances()
        {
            if (!ApplyInstanceSource())
                return false;
            long seq = MeshShaderNative.FlushInstances(m_InstanceHandle, Time.frameCount, m_AssetSphere, out m_InstanceInfo);
            if (seq < 0)
            {
                // 플러그인이 버퍼를 모름 (그래픽 장치가 다시 만들어짐 등) → 다음 카메라에서 새로 만든다
                m_InstanceHandle = 0;
                m_InstanceInfo = default;
                MarkInstancesDirty(false);
                return false;
            }
            m_InstanceSeq = (ulong)seq;
            int count = (int)m_InstanceInfo.count;
            if (count == 0)
                return false;

            // Indirect: 인스턴스 수만큼의 컬링 버퍼 (수가 바뀌면 새로) + LOD 에셋이면 청크 작업 영역 (M8-4)
            bool wantCull = instancing == MeshletInstancingMode.Indirect && MeshShaderNative.supportsIndirect;
            int work = LodChunkWorkCapacity(m_Gpu, count);
            if (!wantCull || m_CullCapacity != count || m_CullWorkCapacity != work)
            {
                MeshShaderNative.ReleaseCullBuffer(m_CullHandle);
                m_CullHandle = 0;
                m_CullCapacity = 0;
                m_CullWorkCapacity = 0;
            }
            if (wantCull && m_CullHandle == 0)
            {
                m_CullHandle = MeshShaderNative.CreateCullBuffer(count, work);
                m_CullCapacity = m_CullHandle > 0 ? count : 0;
                m_CullWorkCapacity = m_CullHandle > 0 ? work : 0;
            }
            return true;
        }

        /// <summary>
        /// M8-4 LOD 청크 작업 영역 크기 (항목 수): 인스턴스 수 × 서브메시 최대 청크 수, 상한 2^22. LOD 데이터가 없으면 0.
        /// (lodMode 를 껐다 켜도 버퍼를 다시 만들지 않도록 lodMode 와 무관하게 에셋 기준)
        /// </summary>
        internal static int LodChunkWorkCapacity(MeshletGpuAsset gpu, int instanceCount)
        {
            if (gpu == null || !gpu.hasLod || gpu.maxLodChunksPerSubmesh <= 0 || instanceCount <= 0)
                return 0;
            return (int)Math.Min((long)instanceCount * gpu.maxLodChunksPerSubmesh, MeshShaderNative.k_MaxLodWork);
        }

        void ReleaseInstances()
        {
            MeshShaderNative.ReleaseInstanceBuffer(m_InstanceHandle);
            m_InstanceHandle = 0;
            m_InstanceInfo = default;
            m_InstanceSeq = 0;
            m_InstanceSetCount = 0;
            MeshShaderNative.ReleaseCullBuffer(m_CullHandle);
            m_CullHandle = 0;
            m_CullCapacity = 0;
            m_CullWorkCapacity = 0;
            MarkInstancesDirty(false); // 다시 켜면 순간이동으로 본다
        }

        struct InstanceBatch
        {
            public int offset, count;
            public bool mirrored; // 음수 행렬식 범위
        }

        /// <summary>
        /// 행렬식 부호 범위 [0, positive), [positive, count) 를 DispatchMesh 한도 안으로 쪼갠다.
        /// 한도: 차원마다 65535, X(meshlet 그룹) × Y(인스턴스) ≤ 2^22.
        /// </summary>
        static void BuildBatches(int maxGroups, int positiveCount, int instanceCount, List<InstanceBatch> batches)
        {
            batches.Clear();
            int chunk = (int)Math.Min(k_MaxDispatchDim, k_MaxDispatchGroups / Math.Max(1, maxGroups));
            void AddRange(int start, int end, bool mirrored)
            {
                for (int s = start; s < end && batches.Count < k_MaxBatches; s += chunk)
                    batches.Add(new InstanceBatch { offset = s, count = Math.Min(chunk, end - s), mirrored = mirrored });
            }
            AddRange(0, positiveCount, false);
            AddRange(positiveCount, instanceCount, true);
        }

        /// <summary>플러그인 readback 링에서 GPU 가 끝낸 최신 통계를 가져온다 (새 값일 때만 갱신).</summary>
        void PollStats()
        {
            if (m_StatsSlot <= 0 || !MeshShaderNative.TryReadStats(m_StatsSlot, m_StatsValues, out ulong fence) || fence == m_LastStatsFence)
                return;
            m_LastStatsFence = fence;
            var d = m_StatsValues;
            lastStats = new MeshletGpuStats
            {
                tested = d[0], frustumCulled = d[1], coneCulled = d[2], drawn = d[3], triangles = d[4], vertices = d[5],
                instancesTested = d[6], instancesCulled = d[7],
                instancesOccluded = d[8], instancesRecovered = d[9], meshletsOccluded = d[10], instancesDistanceCulled = d[11],
                frame = Time.frameCount, valid = true,
            };
        }

        public void ClearFrozenCulling() => m_Frozen = false;

        // ------------------------------------------------------------------
        // 패스 주입
        // ------------------------------------------------------------------

        /// <summary>
        /// 카메라마다 패스를 넣는다 (MeshletBatcher 가 beginCameraRendering 에서 호출 — 렌더러는 직접 구독하지 않는다).
        /// group != null 이면 이 렌더러가 그 배칭 그룹의 리더로서 그룹 전체를 그린다 (그룹 인스턴스 버퍼는 배처가 이미 준비).
        /// </summary>
        internal void BeginCamera(ScriptableRenderContext context, Camera camera, MeshletBatcher.Group group)
        {
            using var cpu = MeshletCpu.RendererBegin.Auto();
            m_ActiveGroup = group;
            m_HiZHandle = 0;
            m_HiZSeq = 0;
            m_HiZCamera = null;
            m_SplitCamera = null;
            m_RtCamera = null;
            if (m_Pass == null || !isActiveAndEnabled)
                return;
            bool game = camera.cameraType == CameraType.Game;
            if (!game && !(renderInSceneView && camera.cameraType == CameraType.SceneView))
                return;
            if ((camera.cullingMask & (1 << gameObject.layer)) == 0)
                return; // 카메라 컬링 마스크 (일반 렌더러와 같게, 2026-11-26)
            if (game)
                PollStats();
            UpdateTransformHistory();
            if (!EnsureBuffers())
                return;
            if (group == null)
                EnsureInstances();
            else if (!group.hasInstances)
                return;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;

            if (!freezeCulling)
                m_Frozen = false;
            else if (!m_Frozen && game)
                Freeze(camera);

            // 인스턴스 거리 컬링 (2026-12-01): 모든 인스턴스가 거리 밖이면 이 카메라의 패스 (그림자 포함) 를 넣지 않는다.
            // GPU 도 인스턴스마다 같은 규칙으로 모두 버리므로 결과는 같고, 빈 컬링 CS / Direct 의 AS 그룹 / 패스 비용을 아낀다.
            bool beyond = group == null && AllInstancesBeyondCullDistance(camera);
            if (game)
                allInstancesBeyondCullDistance = beyond;
            if (beyond)
                return;

            // 투명 머티리얼 (2026-12-02): 보이는 서브메시의 불투명 / 투명 (Lit 뷰). 투명만이면 그림자도 없다 (URP 투명과 같음)
            UpdateSurfaceKinds();
            // 그림자: URP 메인 라이트 섀도 패스 바로 뒤 (같은 아틀라스에 이어서 쓴다)
            if (shadowCasting != ShadowCastingMode.Off && m_HasOpaque)
            {
                if (shadowProxyCaster)
                    SubmitShadowProxy(camera); // 이 카메라의 컬링 전에 (URP 캐스터가 없어도 섀도맵이 만들어지게)
                m_ShadowPass.renderPassEvent = RenderPassEvent.AfterRenderingShadows;
                data.scriptableRenderer.EnqueuePass(m_ShadowPass);
            }
            if (shadowCasting == ShadowCastingMode.ShadowsOnly)
                return; // 색 / 깊이 텍스처 갱신 / 모션 벡터 없음
            // 카메라 프러스텀 (6 평면) 밖이면 색 / 깊이 텍스처 갱신 / 모션 벡터 패스를 넣지 않는다 (그림자 패스는 위에서 — 화면 밖 캐스터도 그림자를 드리운다).
            // GPU 인스턴스 컬링은 측면 4 평면만 보므로 원평면 너머의 렌더러는 여기서 거른다 (2026-11-27)
            // (통계는 그대로 둔다 — 그린 마지막 카메라 것. 여기서 0 으로 덮으면 같은 프레임의 다른 카메라가 읽은 readback 을 지운다)
            if (TryGetWorldBounds(out Bounds viewBounds) && !MeshletBatcher.InCameraFrustum(viewBounds))
                return;
            // URP 가 화면 (백버퍼) 에 바로 그리려는 카메라면 중간 텍스처를 쓰게 한다 (2026-12-25, 플러그인은 백버퍼에 그릴 수 없다)
            m_Pass.requiresIntermediateTexture = m_GBufferPass.requiresIntermediateTexture = MeshletUrpFeatures.RequiresIntermediateTexture(camera);
            // 투명 머티리얼 (2026-12-02): 불투명 서브메시는 아래 색 패스, 투명 서브메시는 투명 패스 (배처가 카메라 거리로 정렬해 넣는다)
            if (m_HasTransparent)
            {
                Vector3 sortCenter = TryGetWorldBounds(out Bounds sortBounds) ? sortBounds.center : transform.position;
                MeshletBatcher.AddTransparent(this, data.scriptableRenderer, MeshletBatcher.TransparentSortKey(camera, sortCenter));
            }
            if (!m_HasOpaque)
            {
                // 투명만: 투명 패스뿐. 그림자 / 깊이 프리패스 / 모션 벡터 / HiZ / 깊이 텍스처 갱신 없음 (URP 투명과 같음)
                SetSsaoStatus(camera, "넣지 않음: 투명 머티리얼만 (URP 처럼 프리패스에 그리지 않음)");
                SetRayTracingStatus(camera, "받지 않음: 투명 머티리얼만");
                return;
            }

            // SSAO 프리패스 (2026-11-27): URP SSAO (BeforeRenderingOpaques) 가 읽는 깊이 / 노멀 텍스처에 meshlet 을 먼저 더한다
            // 레이트레이싱 그림자 (2026-11-28): 그림자 패스가 깊이 텍스처의 meshlet 픽셀에서 레이를 쏘므로 같은 프리패스를 깊이 제한 없이 넣는다
            bool rayTraced = WantsRayTracing(camera, out string rtReason);
            // 셰이딩 경로 (2026-12-24): Deferred 카메라면 색 패스 대신 G 버퍼
            // split = G 버퍼에 넣을 수 없는 서브메시가 섞여 있다 → 그것만 색 패스가 Deferred 조명 뒤에 그린다 (URP 의 Forward 전용 물체와 같음)
            bool gbuffer = WantsGBuffer(camera, rayTraced, out bool split, out string pathReason);
            if (!gbuffer)
                SetShadingPathStatus(camera, "Forward: " + pathReason); // G 버퍼면 그 패스가 쓴다
            else if (rayTraced)
            {
                rayTraced = false;
                rtReason = "받지 않음: G 버퍼에 그림 (Deferred 조명은 섀도맵을 읽음)";
            }
            if (rayTraced)
            {
                m_RtCamera = camera;
                MeshletRayTracing.Request(camera);
            }
            else
                SetRayTracingStatus(camera, rtReason);
            // 깊이 프리패스의 최대 깊이 = 넣는 이유들 (SSAO / 데칼 / URP 화면 공간 기능) 중 가장 먼 값. 레이트레이싱 그림자는 제한 없음
            m_PrepassMaxDepth = float.PositiveInfinity;
            m_PrepassForDecals = m_PrepassToShadowDistance = false;
            m_PrepassFeatures = string.Empty;
            bool prepass = rayTraced;
            float prepassDepth = rayTraced ? float.PositiveInfinity : 0f; // 0 = 아직 이유 없음
            bool haveBounds = TryGetWorldBounds(out Bounds prepassBounds);
            // SSR / Screen Space Shadows / Surface Cache GI (2026-12-25): 깊이, 노멀, 스무스니스를 읽는 URP 기능이 켜진 카메라
            if (WantsFeaturePrepass(camera, gbuffer && !split, out string features, out float featureDepth, out bool shadowDistance))
            {
                prepass = true;
                prepassDepth = Mathf.Max(prepassDepth, featureDepth);
                m_PrepassToShadowDistance = shadowDistance;
                m_PrepassFeatures = features;
            }
            if (WantsSsaoPrepass(data.scriptableRenderer, camera, out string ssaoReason, out float ssaoMaxDepth))
            {
                if (!prepass && haveBounds && MeshletSsao.BeyondDepth(camera, prepassBounds, ssaoMaxDepth))
                    SetSsaoStatus(camera, $"넣지 않음: 렌더러가 SSAO Falloff 너머 (깊이 > {ssaoMaxDepth:0.#} m)");
                else
                {
                    prepassDepth = Mathf.Max(prepassDepth, MeshletSsao.limitDepth && !camera.orthographic ? ssaoMaxDepth : float.PositiveInfinity);
                    prepass = true;
                }
            }
            else
                SetSsaoStatus(camera, prepass ? $"{ssaoReason} (프리패스는 {(rayTraced ? "레이트레이싱 그림자" : m_PrepassFeatures)}용으로 넣음)" : ssaoReason);
            // DBuffer 데칼 (2026-12-02): URP 데칼 투영기가 meshlet 깊이 / 노멀 (/ 렌더링 레이어) 를 보도록 같은 프리패스를 보이는 데칼 깊이까지
            if (WantsDecals(camera, out string decalReason, out float decalMaxDepth))
            {
                if (!rayTraced && haveBounds && MeshletDecals.BeyondDepth(camera, prepassBounds, decalMaxDepth))
                    m_DecalPrepassText = $"프리패스 넣지 않음: 렌더러가 보이는 데칼보다 멀다 (깊이 > {decalMaxDepth:0.#} m)";
                else
                {
                    prepassDepth = Mathf.Max(prepassDepth, decalMaxDepth);
                    prepass = true;
                    m_PrepassForDecals = true;
                    m_DecalPrepassText = "프리패스: " + decalReason;
                }
            }
            else
                m_DecalPrepassText = "프리패스 없음: " + decalReason;
            if (prepass)
                m_PrepassMaxDepth = camera.orthographic ? float.PositiveInfinity : prepassDepth;
            if (prepass)
            {
                m_DepthNormalsPass.renderPassEvent = MeshletSsao.k_PrepassEvent;
                data.scriptableRenderer.EnqueuePass(m_DepthNormalsPass);
                MeshletSsao.RequestDepthCopy(camera);
            }

            if (gbuffer)
            {
                m_GBufferPass.renderPassEvent = MeshletGBuffer.k_Event;
                data.scriptableRenderer.EnqueuePass(m_GBufferPass);
            }
            // 나눠 그리면 색 패스는 Deferred 조명 뒤 (그 앞이면 조명이 덮고, HiZ 2차 전이면 Indirect 컬링 버퍼의 보류 목록도 지운다)
            RenderPassEvent forwardEvent = split ? (RenderPassEvent)Mathf.Max((int)passEvent, (int)RenderPassEvent.AfterRenderingDeferredLights) : passEvent;
            if (!gbuffer || split)
            {
                if (split)
                    m_SplitCamera = camera;
                m_Pass.renderPassEvent = forwardEvent;
                data.scriptableRenderer.EnqueuePass(m_Pass);
                MeshletMsaaResolve.Request(camera, forwardEvent); // MSAA 카메라: 뒤에서 색을 읽는 패스 (SSR 등) 에 meshlet 이 보이게
            }
            RenderPassEvent colorEvent = gbuffer && !split ? MeshletGBuffer.k_Event : forwardEvent; // 불투명 서브메시를 다 그린 이벤트
            // HiZ 2 단계 참여 (HiZ 이벤트의 색 패스 또는 G 버퍼 패스). Indirect 는 HiZ 를 만들게 하고, Direct / 인스턴싱 끔은 만드는 카메라에서만
            // meshlet 단위로 함께 쓴다 (MeshletHiZ.buildForDirect). 2차 패스는 MeshletHiZ.EndCamera 가 HiZ 빌드 뒤에 넣는다
            if (occlusionCulling && (gbuffer || passEvent == MeshletHiZ.k_Event) && !m_Frozen)
            {
                DrawSource src = CurrentSource();
                bool indirect = src.mode == MeshletInstancingMode.Indirect && src.cullHandle > 0 && src.instanceHandle != 0 && src.instanceCount > 0;
                if ((indirect || MeshletHiZ.meshletLists) &&
                    MeshletHiZ.TryJoin(camera, gbuffer, indirect || MeshletHiZ.buildForDirect, out m_HiZHandle, out m_HiZSeq))
                    m_HiZCamera = camera;
            }
            if (gbuffer)
                MeshletGBuffer.RequestDepthCopy(camera);
            if ((!gbuffer || split) && refreshDepthTexture)
                MeshletDepthRefreshPass.Enqueue(data.scriptableRenderer, camera, forwardEvent);

            // 모션 벡터: URP 가 모션 벡터를 그린 뒤(가장 늦게는 투명 뒤), 후처리(TAA/DLSS/모션 블러)가 읽기 전.
            // 같은 이벤트면 먼저 넣은 색 패스가 먼저 실행된다 (URP 는 안정 정렬).
            // 레이트레이싱 그림자의 디노이즈가 모션 벡터로 다시 투영할 때 (2026-11-30): 이 렌더러가 깊이 프리패스를 그렸으면 모션 벡터 패스를
            // 그 바로 뒤 (같은 이벤트, 나중에 넣음 → 그림자 패스보다 먼저) 로 당긴다. URP 는 이미 프리패스 직후에 모션 벡터를 그렸고, 깊이는
            // 프리패스가 쓴 대상으로 테스트한다. 모션 벡터를 쓰는 카메라 (TAA 등) 면 늘, 아니면 이 렌더러가 움직일 때만 그린다.
            UpdateMotionState();
            m_MotionEarly = m_MotionForFeatures = false;
            if (motionVectors != MeshletMotionVectorMode.Off)
            {
                // SSR / Surface Cache GI (2026-12-25): 이전 프레임으로 다시 투영하므로 움직이지 않는 렌더러도 그린다 (URP 의 카메라 모션 벡터는 meshlet 이
                // 없는 깊이로 계산됐다). 불투명 앞에서 읽으면 프리패스 뒤로 당기고, After Opaque SSR 이면 그 패스 바로 앞에 그린다
                bool early = prepass && MeshletUrpFeatures.WantsEarlyMotion(camera);
                bool beforeSsr = MeshletUrpFeatures.WantsMotionBefore(camera, out RenderPassEvent ssrEvent) && debugMode == MeshletDebugMode.Lit;
                m_MotionForFeatures = early || beforeSsr;
                m_MotionEarly = early || (prepass && game && MeshletRayTracing.WantsMotionVectors(camera));
                m_MotionPass.renderPassEvent = m_MotionEarly ? MeshletSsao.k_PrepassEvent
                    : (RenderPassEvent)Mathf.Max((int)(beforeSsr ? ssrEvent : RenderPassEvent.BeforeRenderingPostProcessing), (int)colorEvent);
                m_MotionPass.ConfigureInput(motionVectors == MeshletMotionVectorMode.Always && game
                    ? ScriptableRenderPassInput.Motion : ScriptableRenderPassInput.None);
                data.scriptableRenderer.EnqueuePass(m_MotionPass);
            }
        }

        /// <summary>
        /// 이 카메라의 HiZ 를 쓰는가 (BeginCamera 에서 참여했고, HiZ 를 만들게 하지 않는 참여면 다른 렌더러가 만들 때만). 패스 기록 시점에만 맞다.
        /// </summary>
        bool JoinedHiZ(Camera camera) => m_HiZHandle > 0 && camera == m_HiZCamera && MeshletHiZ.willBuild;

        /// <summary>
        /// HiZ: 이번 프레임에 이미 만든 HiZ 로 판정만 하는 드로우로 바꾼다 (모션 벡터 패스, G 버퍼 단계에서 HiZ 를 만든 카메라의 Forward 색 패스).
        /// 가려진 것은 깊이 테스트로 어차피 안 남는다. 빌드 번호가 다르면 (빌드 안 됨) 플러그인이 판정을 끈다.
        /// Indirect 는 인스턴스와 meshlet, Direct / 인스턴싱 끔은 meshlet 만 판정한다.
        /// </summary>
        void TestHiZ(MeshletDrawParams[] draws)
        {
            for (int i = 0; i < draws.Length; i++)
            {
                if (draws[i].instancingMode != (uint)MeshletInstancingMode.Indirect && !MeshletHiZ.meshletLists)
                    continue;
                draws[i].hizHandle = (uint)m_HiZHandle;
                draws[i].hizMode = MeshletDrawParams.k_HiZModeTest;
                draws[i].hizSeq = m_HiZSeq;
            }
        }

        /// <summary>
        /// HiZ: 1차 드로우에 Main 모드를 넣고 (제자리), 2차 드로우들을 돌려준다: 보류 meshlet (List 모드, 1차 드로우마다) → 보류 인스턴스 (Post 모드, Indirect 만).
        /// 통계: 1차 첫 드로우가 슬롯을 0 으로, 2차 마지막 드로우가 readback (1차 마지막의 복사는 같은 프레임 기록이라 덮어써진다).
        /// 2차가 없으면 (Direct / 인스턴싱 끔인데 meshlet 단위 판정을 못 쓸 때) null.
        /// </summary>
        MeshletDrawParams[] SplitHiZ(MeshletDrawParams[] draws)
        {
            using var cpu = MeshletCpu.Split.Auto();
            bool lists = MeshletHiZ.meshletLists;
            var second = new List<MeshletDrawParams>(draws.Length * 2);
            var post = new List<MeshletDrawParams>(draws.Length);
            for (int i = 0; i < draws.Length; i++)
            {
                bool indirect = draws[i].instancingMode == (uint)MeshletInstancingMode.Indirect;
                if (!indirect && !lists)
                    continue;
                uint listId = lists ? MeshletHiZ.NextListId() << MeshletDrawParams.k_HiZListIdShift : 0u;
                draws[i].hizHandle = (uint)m_HiZHandle;
                draws[i].hizSeq = m_HiZSeq;
                draws[i].hizMode = MeshletDrawParams.k_HiZModeMain | listId;
                MeshletDrawParams p = draws[i];
                p.statsFlags = 0u;
                if (lists)
                {
                    p.hizMode = MeshletDrawParams.k_HiZModeList | listId;
                    second.Add(p);
                }
                if (indirect)
                {
                    p.hizMode = MeshletDrawParams.k_HiZModePost;
                    post.Add(p);
                }
            }
            second.AddRange(post);
            if (second.Count == 0)
                return null;
            MeshletDrawParams last = second[second.Count - 1];
            last.statsFlags = draws[draws.Length - 1].statsFlags & 2u;
            second[second.Count - 1] = last;
            return second.ToArray();
        }

        bool m_MotionEarly;          // 이번 카메라: 모션 벡터 패스를 깊이 프리패스 바로 뒤에 그린다 (레이트레이싱 디노이즈, SSR, Surface Cache GI)
        bool m_MotionForFeatures;    // 이번 카메라: SSR / Surface Cache GI 가 모션 벡터를 읽는다 → 움직이지 않아도 그린다
        int m_MotionStateFrame = -1;
        ulong m_MotionSeq, m_MotionSeqPrevious;

        /// <summary>프레임마다 한 번: 인스턴스 버퍼의 업로드 번호를 기억한다 (지난 프레임과 다르면 인스턴스가 움직였다).</summary>
        void UpdateMotionState()
        {
            int frame = Time.frameCount;
            if (m_MotionStateFrame == frame)
            {
                m_MotionSeq = instanceUploadSeq; // 같은 프레임의 나중 카메라: 그 사이의 업로드 반영
                return;
            }
            m_MotionStateFrame = frame;
            m_MotionSeqPrevious = m_MotionSeq;
            m_MotionSeq = instanceUploadSeq;
        }

        /// <summary>
        /// 이 렌더러 (또는 이끄는 배칭 그룹) 가 지난 프레임과 다른 자리에 있는가: 렌더러 변환, 그룹 멤버의 변환, 인스턴스 버퍼의 업로드.
        /// 인스턴스가 멈춘 다음 프레임도 한 번은 true 다 (플러그인이 이전 = 현재로 맞추는 업로드) — 모션 0 을 한 번 더 그릴 뿐이다.
        /// </summary>
        bool IsMovingForMotion()
        {
            if (m_ActiveGroup != null)
                return m_ActiveGroup.anyMemberMoving;
            return m_PrevLocalToWorld != m_CurrLocalToWorld || m_MotionSeq != m_MotionSeqPrevious;
        }

        /// <summary>
        /// 렌더러 localToWorld 이력 (모션 벡터의 "이전" 변환). Unity MeshRenderer 의 이전 행렬처럼 "지난 프레임이 끝날 때의 변환"을 쓴다:
        /// 카메라를 그릴 때마다 그때의 변환을 기억하고(m_CurrLocalToWorld = 마지막으로 그린 변환), Time.frameCount 가 바뀐 첫 카메라에서
        /// 그 값을 이전으로 넘긴다. (프레임의 첫 카메라 시점 값을 쓰면, 같은 프레임 안에서 첫 카메라 뒤에 움직인 경우 이전 값이
        /// 두 단계 전 것이 된다 — 2026-11-25 검증에서 발견.) 켜진 직후 첫 프레임은 이전 = 현재.
        /// </summary>
        void UpdateTransformHistory()
        {
            int frame = Time.frameCount;
            Matrix4x4 now = transform.localToWorldMatrix;
            if (m_TransformFrame != frame)
            {
                m_PrevLocalToWorld = m_TransformFrame >= 0 ? m_CurrLocalToWorld : now;
                m_TransformFrame = frame;
            }
            m_CurrLocalToWorld = now;
        }

        void Freeze(Camera camera)
        {
            GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * camera.worldToCameraMatrix, m_Planes);
            m_FrozenPlane0 = ToVector(m_Planes[0]);
            m_FrozenPlane1 = ToVector(m_Planes[1]);
            m_FrozenPlane2 = ToVector(m_Planes[2]);
            m_FrozenPlane3 = ToVector(m_Planes[3]);
            m_FrozenCameraPos = camera.transform.position;
            m_FrozenCameraToWorld = camera.transform.localToWorldMatrix;
            m_FrozenFov = camera.fieldOfView;
            m_FrozenAspect = camera.aspect;
            m_FrozenNear = camera.nearClipPlane;
            m_FrozenFar = Mathf.Min(camera.farClipPlane, 500f);
            m_Frozen = true;
        }

        static Vector4 ToVector(Plane p) => new Vector4(p.normal.x, p.normal.y, p.normal.z, p.distance);

        MeshletConstants BuildConstants(UniversalCameraData cameraData, in DrawSource src)
        {
            Camera camera = cameraData.camera;
            Matrix4x4 o2w = src.localToWorld;

            var c = new MeshletConstants
            {
                // 중간 RT 에 그리므로 renderIntoTexture = true. TAA/DLSS 지터 포함 투영.
                viewProj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix(),
                objectToWorld0 = o2w.GetRow(0),
                objectToWorld1 = o2w.GetRow(1),
                objectToWorld2 = o2w.GetRow(2),
                selectedMeshlet = (uint)Mathf.Clamp(selectedMeshlet, 0, Mathf.Max(0, asset.meshletCount - 1)),
            };

            var flags = MeshletDrawFlags.None;
            if (frustumCulling) flags |= MeshletDrawFlags.FrustumCull;
            if (coneCulling) flags |= MeshletDrawFlags.ConeCull;
            if (wireframe) flags |= MeshletDrawFlags.Wireframe;
            if (highlightSelected) flags |= MeshletDrawFlags.Highlight;
            if (wantsStats && m_StatsSlot > 0 && camera.cameraType == CameraType.Game) flags |= MeshletDrawFlags.Stats;
            c.flags = MeshletConstants.PackFlags(flags, asset.maxVertices, asset.maxTriangles, debugMode);
            return c; // meshletOffset / meshletCount 는 서브메시마다 채운다
        }

        /// <summary>컬링 + 조명 (모든 서브메시 공통). 머티리얼 필드는 서브메시마다 MeshletMaterialInfo.ApplyTo 로 채운다.</summary>
        MeshletDrawData BuildDrawData(UniversalCameraData cameraData, UniversalLightData lightData, in DrawSource src)
        {
            Camera camera = cameraData.camera;
            var d = new MeshletDrawData
            {
                maxScale = src.maxScale,
                cameraPos = cameraData.worldSpaceCameraPos,
                mainLightDir = Vector3.up,
                // URP 전역 밉 바이어스 (2026-12-02): 네이티브 그림자 / 프리패스 / 모션 벡터의 텍스처 샘플이 URP 패스와 같은 밉을 읽게
                mipBias = MeshletUrpLighting.GlobalMipBias(cameraData),
            };

            if (m_Frozen)
            {
                d.cullPlane0 = m_FrozenPlane0;
                d.cullPlane1 = m_FrozenPlane1;
                d.cullPlane2 = m_FrozenPlane2;
                d.cullPlane3 = m_FrozenPlane3;
                d.cullCameraPos = m_FrozenCameraPos;
            }
            else
            {
                GeometryUtility.CalculateFrustumPlanes(camera.projectionMatrix * camera.worldToCameraMatrix, m_Planes);
                d.cullPlane0 = ToVector(m_Planes[0]);
                d.cullPlane1 = ToVector(m_Planes[1]);
                d.cullPlane2 = ToVector(m_Planes[2]);
                d.cullPlane3 = ToVector(m_Planes[3]);
                d.cullCameraPos = camera.transform.position;
            }
            // 인스턴스 거리 컬링 (2026-12-01): cullCameraPos 기준. 이 렌더러 자신의 인스턴스일 때만 (배칭 그룹 소스면 0)
            d.instanceCullDistance = m_ActiveGroup == null ? effectiveInstanceCullDistance : 0f;

            // Meshlet LOD (M8-2): 이 카메라 기준 컷. 색 / 모션 벡터 / 그림자 패스가 모두 이 함수를 거치므로 같은 컷을 쓴다
            // (그림자 캐스터 형상 = 보이는 형상). 컬링 고정이면 고정한 카메라 기준 (고정 후 둘러보며 컷 확인).
            if (lodActive)
            {
                float tau = Mathf.Max(0.01f, lodPixelError);
                float height = Mathf.Max(1, camera.pixelHeight);
                if (camera.orthographic)
                {
                    d.lodScale = height / (2f * Mathf.Max(1e-6f, camera.orthographicSize)) / tau;
                    d.lodFlags |= MeshletDrawData.k_LodFlagOrtho;
                }
                else
                {
                    float fov = m_Frozen ? m_FrozenFov : camera.fieldOfView;
                    d.lodScale = height * 0.5f / Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad) / tau;
                }
                d.lodCameraPos = m_Frozen ? m_FrozenCameraPos : camera.transform.position;
                d.lodNear = Mathf.Max(1e-4f, m_Frozen ? m_FrozenNear : camera.nearClipPlane);
                if (lodForceLevel >= 0)
                    d.lodFlags |= MeshletDrawData.k_LodFlagForceLevel | (uint)Mathf.Min(lodForceLevel, 255);
                // LOD 크로스페이드 (2026-12-01): 픽셀 디더 k 의 임계 τ_k = τ_e·2^(-w·(k+0.5)/N) — 셰이더가 K(E) = floor(-log2(E/τ_e)·N/w - 0.5) 로.
                // 구간 [τ_e·2^-w, τ_e] 의 위치: τ_e = τ·2^(위치·w) — 기본 1 = [τ, τ·2^w] (Unity LODGroup 처럼 전환 거리 앞에서 거친 레벨이 섞여 든다)
                if (lodCrossFadeActive)
                {
                    float w = Mathf.Clamp(lodCrossFadeWidth, 0.01f, 8f);
                    d.lodScale *= Mathf.Pow(2f, -Mathf.Clamp01(lodCrossFadeBandPosition) * w);
                    d.lodFadeScale = MeshletDrawData.k_LodFadeLevels / w;
                    d.lodFadeMin = Mathf.Pow(2f, -w);
                    if (lodCrossFadeDebugDither >= 0)
                        d.lodFadeDither = (uint)Mathf.Min(lodCrossFadeDebugDither, MeshletDrawData.k_LodFadeLevels - 1) + 1u;
                }
            }

            // URP 메인 라이트 (UniversalLightData.mainLightIndex → _MainLightPosition / _MainLightColor 와 같은 값)
            if (lightData != null && lightData.mainLightIndex >= 0 && lightData.mainLightIndex < lightData.visibleLights.Length)
            {
                VisibleLight light = lightData.visibleLights[lightData.mainLightIndex];
                d.mainLightDir = -((Vector3)light.localToWorldMatrix.GetColumn(2)).normalized;
                Color lc = light.finalColor;
                d.mainLightColor = new Vector3(lc.r, lc.g, lc.b);
            }

            // 앰비언트 프로브 → SH L0/L1. 축 ±방향 6개를 평가하면 L2 항은 합/차에서 상쇄되어 L0/L1 이 정확히 나온다.
            RenderSettings.ambientProbe.Evaluate(s_ShDirections, s_ShSamples);
            d.shR = ShChannel(0);
            d.shG = ShChannel(1);
            d.shB = ShChannel(2);
            return d;
        }

        static Vector4 ShChannel(int ch)
        {
            float px = s_ShSamples[0][ch], nx = s_ShSamples[1][ch];
            float py = s_ShSamples[2][ch], ny = s_ShSamples[3][ch];
            float pz = s_ShSamples[4][ch], nz = s_ShSamples[5][ch];
            return new Vector4((px - nx) * 0.5f, (py - ny) * 0.5f, (pz - nz) * 0.5f, (px + nx + py + ny + pz + nz) / 6f);
        }

        /// <summary>
        /// Unity 앞면(노멀 쪽) = !SV_IsFrontFace 인가. GPU 투영(renderIntoTexture)의 Y 뒤집힘, 음수 행렬식, 노멀과 반대인 와인딩이 각각 뒤집는다.
        /// </summary>
        bool FlipFacing(in DrawSource src)
        {
            bool flip = SystemInfo.graphicsUVStartsAtTop; // GL.GetGPUProjectionMatrix(.., true) 가 Y 를 뒤집는 플랫폼
            if (src.localToWorld.determinant < 0f) flip = !flip;
            if (asset.faceNormalsFlipped) flip = !flip;
            return flip;
        }

        // ------------------------------------------------------------------
        // 드로우 목록 (색 / 모션 벡터 패스 공용)
        // ------------------------------------------------------------------

        /// <summary>색 패스가 그리는 서브메시: 불투명 전부 / 투명 / G 버퍼에 넣을 수 없는 불투명 (같은 카메라의 G 버퍼 패스가 나머지를 그림).</summary>
        enum Surfaces { Opaque, Transparent, ForwardOnly }

        /// <summary>
        /// 배치 × 보이는 서브메시 드로우 목록.
        /// Color = 색 + 깊이 (통계). Motion = 모션 벡터 패스 (통계 없음, 모션 행렬 포함). 래스터 컬링·알파 클립·인스턴스 컬링이
        /// 색 패스와 같다 → 모션 벡터가 색 패스에서 보였던 픽셀에만 기록된다.
        /// Shadow = 그림자 캐스터 템플릿 (통계·콘 컬링 없음, 단면 머티리얼은 뒷면 컬링). viewProj / 컬링 평면 / 바이어스 / 뷰포트는
        /// 그림자 패스가 캐스케이드마다 덮어쓴다.
        /// Indirect 는 모든 패스(캐스케이드)가 배치의 첫 서브메시에서 컬링 CS 를 다시 돌린다 (패스 간 상태 공유 없음).
        /// surfaces = 색 패스가 그리는 서브메시. G 버퍼 패스는 늘 G 버퍼로 나타낼 수 있는 것만, 나머지 패스는 불투명 전부.
        /// 그릴 것이 없으면 null.
        /// </summary>
        MeshletDrawParams[] BuildDraws(UniversalCameraData cameraData, UniversalLightData lightData, MeshletPassKind pass, out InstanceUpload upload,
            Surfaces surfaces = Surfaces.Opaque)
        {
            using var cpu = MeshletCpu.BuildDraws.Auto();
            bool transparentPass = surfaces == Surfaces.Transparent;
            // 인스턴싱: Off = 배치 1개 (인스턴스 버퍼 없음). Direct/Indirect = 행렬식 부호 × DispatchMesh 한도로 나눈 배치들.
            // 배칭 그룹 리더면 그룹 소스 (단위 변환 + 멤버 월드 행렬 인스턴스), 아니면 이 렌더러
            DrawSource src = CurrentSource();
            upload = default;
            MeshletInstancingMode mode = src.mode;
            if (mode != MeshletInstancingMode.Off && (src.instanceHandle == 0 || src.instanceCount == 0))
                return null; // 인스턴스 0 개
            if (mode != MeshletInstancingMode.Off)
                upload = new InstanceUpload { handle = src.instanceHandle, seq = src.instanceSeq }; // 패스가 드로우 앞에 업로드 이벤트
            if (mode == MeshletInstancingMode.Indirect && src.cullHandle <= 0)
                mode = MeshletInstancingMode.Direct; // Indirect 미지원/컬링 버퍼 생성 실패 → Direct 로 대체
            bool motion = pass == MeshletPassKind.Motion;
            bool shadow = pass == MeshletPassKind.Shadow;
            bool depthNormals = pass == MeshletPassKind.DepthNormals; // SSAO 프리패스: 색 패스와 같은 컷 / 컬링 / 래스터 컬링 / 알파 클립
            bool gbuffer = pass == MeshletPassKind.GBuffer;
            bool shaded = pass == MeshletPassKind.Color || gbuffer;   // 머티리얼을 다 읽는 패스 (색 = Forward, G 버퍼 = 색 패스 대신)
            bool instanced = mode != MeshletInstancingMode.Off;
            bool indirect = mode == MeshletInstancingMode.Indirect;
            // LOD 켬: 서브메시의 모든 레벨 meshlet 을 디스패치 (AS 가 컷을 고른다), 끔: 레벨 0 만
            bool lod = lodActive;
            int maxGroups = 1;
            for (int s = 0; s < asset.submeshCount; s++)
            {
                MeshletSubmesh sm = asset.GetSubmesh(s);
                maxGroups = Mathf.Max(maxGroups, (int)(((lod ? sm.totalMeshletCount : sm.meshletCount) + 31) / 32));
            }
            var batches = new List<InstanceBatch>();
            if (instanced)
                BuildBatches(maxGroups, src.positiveCount, src.instanceCount, batches);
            else
                batches.Add(new InstanceBatch { offset = 0, count = 1 });
            if (shaded || (shadow && shadowCasting == ShadowCastingMode.ShadowsOnly))
            {
                effectiveInstancing = mode;
                batchCount = batches.Count;
            }

            // 보이는 서브메시마다 DispatchMesh 한 번 (meshlet 범위가 서브메시별로 연속). 먼저 서브메시 템플릿을 만들고
            // 배치마다 복제한다 (머티리얼 읽기/텍스처 조회는 서브메시당 한 번).
            MeshletCpu.DrawData.Begin();
            MeshletConstants constants = BuildConstants(cameraData, src);
            constants.assetSphere = m_AssetSphere;
            if (instanced)
                constants.flags |= (uint)MeshletDrawFlags.Instanced | (indirect ? (uint)MeshletDrawFlags.Indirect : 0u);
            if (!shaded)
                constants.flags &= ~(uint)MeshletDrawFlags.Stats; // 통계는 색 / G 버퍼 패스만
            if (shadow) // 콘 컬링은 카메라 위치 기준이라 빛에는 맞지 않는다. 와이어/하이라이트는 PS 전용
                constants.flags &= ~(uint)(MeshletDrawFlags.ConeCull | MeshletDrawFlags.Wireframe | MeshletDrawFlags.Highlight);
            MeshletDrawData drawData = BuildDrawData(cameraData, lightData, src);
            if (motion)
            {
                UrpMotion.GetViewProjections(cameraData, out drawData.nonJitteredViewProj, out drawData.prevViewProj);
                drawData.prevObjectToWorld0 = src.prevLocalToWorld.GetRow(0);
                drawData.prevObjectToWorld1 = src.prevLocalToWorld.GetRow(1);
                drawData.prevObjectToWorld2 = src.prevLocalToWorld.GetRow(2);
            }
            MeshletCpu.DrawData.End();
            // MainLightShadow 뷰는 Lit 과 같은 래스터 컬링 / 알파 클립 / 그림자 받기 (URP 수신자와 같은 픽셀을 비교하도록)
            bool lit = debugMode == MeshletDebugMode.Lit || debugMode == MeshletDebugMode.MainLightShadow;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool urpLighting = shaded && debugMode == MeshletDebugMode.Lit && MeshletUrpLighting.available;
            bool baseFlip = FlipFacing(src);
            // 투명 머티리얼 (2026-12-02): Lit 뷰에서만 따로 (디버그 뷰는 예전처럼 불투명). 색 패스는 불투명 / 투명 패스가 나눠 그리고,
            // 깊이 프리패스 / 모션 벡터 / 그림자는 URP 처럼 투명을 그리지 않는다 (URP 는 렌더 큐 2500 넘는 물체를 섀도 캐스터에서 뺀다 — 확인 2026-12-02)
            bool routeTransparent = debugMode == MeshletDebugMode.Lit;
            bool anyOpaque = false;
            var templates = new List<(MeshletDrawParams p, bool cullBack)>(asset.submeshCount);
            for (int s = 0; s < asset.submeshCount; s++)
            {
                MeshletSubmesh sub = asset.GetSubmesh(s);
                if (sub.meshletCount == 0 || !IsSubmeshVisible(s))
                    continue;
                MeshletCpu.Material.Begin();
                MeshletMaterialInfo material = MeshletMaterialReader.Read(GetMaterial(s));
                MeshletCpu.Material.End();
                bool transparentSub = routeTransparent && material.transparent;
                anyOpaque |= !transparentSub;
                if (pass == MeshletPassKind.Color ? transparentSub != transparentPass : transparentSub)
                    continue;
                if ((gbuffer || surfaces == Surfaces.ForwardOnly) && MeshletMaterialReader.FitsGBuffer(GetMaterial(s)) != gbuffer)
                    continue; // Deferred 카메라에서 나눠 그림: G 버퍼 패스 = 넣을 수 있는 것, 색 패스 = 나머지
                MeshletConstants c = constants;
                uint dispatchCount = lod ? sub.totalMeshletCount : sub.meshletCount;
                c.meshletOffset = sub.meshletOffset;
                c.meshletCount = dispatchCount;
                if (material.doubleSided)
                    c.flags &= ~(uint)MeshletDrawFlags.ConeCull; // 뒷면도 보여야 하므로 백페이스(콘) 컬링 불가
                MeshletDrawData d = drawData;
                material.ApplyTo(ref d);
                bool materialClip = lit && material.alphaClip;
                bool lodFade = lod && drawData.lodFadeScale > 0f;
                // M8-4 계층 컬링: Indirect + LOD 면 청크 컬링 CS 가 (인스턴스, 청크) 를 LOD 로 먼저 거른다 (플러그인이 작업 영역을 확인).
                // 그림자 패스는 제외: 캐스케이드 × 서브메시마다 CS 2 개 + 배리어가 붙는데, 캐스케이드 안 인스턴스가 적어 아낄 AS 가 적다
                // (Gate 1만 그림자 패스 측정: 평평 ≈ 0.4 ms, 청크 ≈ 1.1 ms — 2026-11-27).
                if (lod && indirect && !shadow && lodChunkCulling && s < m_Gpu.lodChunkCount.Length && m_Gpu.lodChunkCount[s] > 0)
                {
                    d.lodFlags |= MeshletDrawData.k_LodFlagChunks;
                    d.lodChunkOffset = m_Gpu.lodChunkOffset[s];
                    d.lodChunkCount = m_Gpu.lodChunkCount[s];
                }
                if (m_Gpu.isPacked)
                {
                    MeshletVertexDecode decode = m_Gpu.VertexDecode(s);
                    d.positionOrigin = decode.positionOrigin;
                    d.positionStep = decode.positionStep;
                    d.uvOrigin = decode.uvOrigin;
                    d.uvStep = decode.uvStep;
                }

                var p = new MeshletDrawParams
                {
                    vertices = m_Gpu.verticesPtr,
                    meshlets = m_Gpu.meshletsPtr,
                    meshletVertices = m_Gpu.meshletVerticesPtr,
                    meshletTriangles = m_Gpu.meshletTrianglesPtr,
                    bounds = m_Gpu.boundsPtr,
                    instances = instanced ? (IntPtr)src.instanceHandle : IntPtr.Zero,
                    drawFlags = instanced ? MeshletDrawParams.k_DrawFlagInstanceHandle : 0u,
                    instancingMode = (uint)mode,
                    cullHandle = indirect ? (uint)src.cullHandle : 0u,
                    passKind = (uint)pass,
                    reversedZ = SystemInfo.usesReversedZBuffer ? 1u : 0u,
                    dispatchGroups = (dispatchCount + 31) / 32,
                    lods = lod ? m_Gpu.lodsPtr : IntPtr.Zero,
                    // 알파 테스트 PSO (discard): 머티리얼 알파 클립 (Lit 계열 뷰) 또는 LOD 크로스페이드 (모든 뷰 / 패스, 2026-12-01)
                    alphaTest = materialClip || lodFade ? 1u : 0u,
                    constants = c,
                    drawData = d,
                };
                // 출력 정점 64 선언 PSO (2026-12-03): 이 드로우가 디스패치하는 meshlet (LOD 켬 = 모든 레벨) 이 모두 정점 64 이하일 때
                if (m_Gpu.MaxMeshletVertices(s, lod) <= 64)
                    p.drawFlags |= MeshletDrawParams.k_DrawFlagSmallMeshlets;
                if (m_Gpu.isPacked)
                    p.drawFlags |= MeshletDrawParams.k_DrawFlagPackedVertices;
                // PS 의 머티리얼 클립 여부 = MAT_ALPHA_CLIP (크로스페이드만으로 알파 테스트 PSO 를 쓰는 드로우 / 디버그 뷰는 클립하지 않는다)
                if (!materialClip)
                    p.drawData.materialFlags &= ~(uint)MeshletMaterialFlags.AlphaClip;
                // 투명: 투명 색 패스만 블렌드 / 투명 플래그 (그림자 / 디버그 뷰는 불투명과 같게)
                if (transparentSub && pass == MeshletPassKind.Color)
                    p.blendState = material.blendState;
                else
                    p.drawData.materialFlags &= ~(uint)(MeshletMaterialFlags.Transparent | MeshletMaterialFlags.AlphaPremultiply |
                                                        MeshletMaterialFlags.AlphaModulate);
                if (shadow && SystemInfo.usesReversedZBuffer)
                    p.drawData.materialFlags |= (uint)MeshletMaterialFlags.ReversedZ;
                // 그림자 받기: 색 패스의 Lit 계열 뷰, 렌더러 + 머티리얼 설정 (Unlit 은 URP 처럼 받지 않음). 실제 블록은 색 패스 렌더 함수가 붙인다
                if (pass == MeshletPassKind.Color && lit && receiveShadows && material.receiveShadows &&
                    (material.flags & MeshletMaterialFlags.Unlit) == 0)
                    p.drawFlags |= MeshletDrawParams.k_DrawFlagReceiveShadows;
                // G 버퍼 패스: 그림자는 Deferred 조명이 읽으므로 받지 않는 것만 머티리얼 플래그로 알린다
                if (gbuffer && !(receiveShadows && material.receiveShadows))
                    p.drawData.urpFlags |= MeshletDrawData.k_UrpFlagGBufferShadowsOff;
                if (material.screenSpaceReflectionsOff && (shaded || depthNormals))
                    p.drawData.urpFlags |= MeshletDrawData.k_UrpFlagReflectionOff;
                // URP Lit PS (2026-11-26): Lit 뷰의 색 패스 (MainLightShadow 디버그 뷰는 예전 PS). 카메라 블록과
                // UnityPerDraw 는 색 패스 렌더 함수가 붙이고, 캐스케이드 수(그림자 받기)는 색 패스가 urpFlags 에 쓴다.
                // Unlit 머티리얼도 (2026-12-02): 같은 PS 의 URP Unlit 분기 (포그 / SSAO / 데칼 / 알파 투 커버리지 — 예전 PS 는 베이스 색 + 이미션만)
                if (urpLighting)
                {
                    p.drawFlags |= MeshletDrawParams.k_DrawFlagUrpLit;
                    if ((material.flags & MeshletMaterialFlags.SpecularSetup) != 0)
                        p.drawFlags |= MeshletDrawParams.k_DrawFlagUrpSpecular;
                    if (material.alphaToMask) // MSAA 타깃이면 플러그인이 알파 투 커버리지 PSO 를 고른다 (URP AlphaToMask)
                        p.drawFlags |= MeshletDrawParams.k_DrawFlagAlphaToCoverage;
                    p.drawData.fogMode = MeshletUrpLighting.fogMode;
                }
                // 텍스처는 Lit 모드에서만 바인딩 (디버그 뷰는 null SRV). 모션 벡터 / 그림자 패스는 알파 클립에 베이스 맵만 쓴다.
                // SSAO 프리패스는 노멀 (노멀맵 + 디테일 마스크 / 노멀), 알파 클립용 베이스 맵, 패럴랙스 높이 맵 (URP DepthNormals 도 UV 를 옮긴다),
                // SSR 이 읽는 스무스니스의 메탈릭 맵 (2026-12-25).
                // 커스텀 셰이더는 슬롯의 의미가 셰이더마다 다르므로 (알파 / 노멀이 어느 슬롯을 읽을지 모른다) 모든 패스에 전부 바인딩한다.
                bool customShader = material.shaderId != 0;
                MeshletCpu.Textures.Begin();
                if (lit && (shaded || depthNormals || material.alphaClip))
                {
                    for (int t = 0; t < MeshletTextureSlots.k_Count; t++)
                    {
                        var slot = (MeshletTextureSlot)t;
                        bool wanted = customShader || shaded ||
                                      (depthNormals
                                          ? slot == MeshletTextureSlot.Base || slot == MeshletTextureSlot.Normal ||
                                            slot == MeshletTextureSlot.DetailMask || slot == MeshletTextureSlot.DetailNormal ||
                                            slot == MeshletTextureSlot.Parallax || slot == MeshletTextureSlot.MetallicGloss
                                          : slot == MeshletTextureSlot.Base);
                        if (!wanted)
                            continue;
                        Texture tex = material.GetTexture(slot);
                        if (tex == null)
                            continue;
                        p.SetTexture(slot, MeshletTextureCache.Get(tex));
                        if (linear && tex.isDataSRGB)
                            p.textureSRGBMask |= 1u << t;
                        if (tex.wrapMode == TextureWrapMode.Clamp)
                            p.drawData.textureClampMask |= 1u << t; // MeshletRender.hlsl D.textureClampMask (2026-12-02 전에는 materialFlags bit 16+)
                    }
                }
                MeshletCpu.Textures.End();
                // 정점 색: 정점 색을 읽는 커스텀 셰이더 + 에셋에 정점 색이 있을 때만 (PS 가 삼각형의 정점 색을 읽어 보간 — 색 / SSAO 프리패스).
                // 없으면 플래그가 꺼져 셰이더가 흰색을 쓴다 (정점 색 없는 메시에 Unity 가 주는 값)
                if (lit && material.usesVertexColor && m_Gpu.vertexColorsPtr != IntPtr.Zero && (shaded || depthNormals))
                {
                    p.vertexColors = m_Gpu.vertexColorsPtr;
                    p.drawData.materialFlags |= (uint)MeshletMaterialFlags.VertexColor;
                }
                // 번호 없는 MS 출력 (2026-12-03): PS 가 meshlet / 인스턴스 번호를 쓰지 않는 드로우 — 표준 셰이더 (커스텀 셰이더는 MeshletPixel 로 번호를 받는다),
                // 정점 색 없음 (MeshletVertexColor 가 meshlet 번호로 읽는다), Lit 뷰 색 / G 버퍼 패스의 하이라이트 없음 또는 SSAO 프리패스.
                // 인스턴스 틴트는 플러그인이 따진다 (틴트를 쓴 적 있는 버퍼면 번호 있는 PSO)
                if (!customShader && (p.drawData.materialFlags & (uint)MeshletMaterialFlags.VertexColor) == 0 &&
                    (depthNormals || (shaded && debugMode == MeshletDebugMode.Lit &&
                                      (p.constants.flags & (uint)MeshletDrawFlags.Highlight) == 0)))
                    p.drawFlags |= MeshletDrawParams.k_DrawFlagNoIds;
                // 하드웨어 뒷면 컬링: 색/모션 = Lit 모드의 단면 머티리얼 (디버그 뷰는 컬링 없음, CPU 디버그 메시 비교 유지).
                // 그림자 = 단면 머티리얼이면 디버그 모드와 관계없이 (URP ShadowCaster Cull[_Cull]), TwoSided 면 없음.
                bool cullBack = shadow ? !material.doubleSided && shadowCasting != ShadowCastingMode.TwoSided : lit && !material.doubleSided;
                // 단면 캐스터: 빛을 등진 meshlet 은 하드웨어 뒷면 컬링으로 어차피 안 그려지므로 AS 에서 미리 버린다 (빛 방향 콘 컬링)
                if (shadow && cullBack && s_ShadowLightConeCulling)
                    p.constants.passFlags |= MeshletConstants.k_PassFlagLightConeCull;
                templates.Add((p, cullBack));
            }
            if (templates.Count == 0)
                return null;
            // 통계: 불투명 패스가 세고, 투명 패스는 불투명 서브메시가 없는 렌더러만 (슬롯을 0 으로 지우고 다시 세므로 둘 다 세면 투명만 남는다).
            // G 버퍼와 나눠 그리면 G 버퍼 패스만 센다 (Indirect 는 패스마다 컬링 CS 를 돌려 인스턴스를 두 번 세게 된다)
            if ((transparentPass && anyOpaque) || surfaces == Surfaces.ForwardOnly)
                constants.flags &= ~(uint)MeshletDrawFlags.Stats;

            // 배치 × 서브메시. 배치의 첫 서브메시가 Indirect 컬링 CS 를 돌리고 (나머지는 그 결과를 재사용),
            // Direct 에서는 인스턴스 통계를 센다 (색 패스만).
            bool stats = (constants.flags & (uint)MeshletDrawFlags.Stats) != 0;
            if (!stats)
                for (int t = 0; t < templates.Count; t++)
                {
                    var tp = templates[t];
                    tp.p.constants.flags &= ~(uint)MeshletDrawFlags.Stats;
                    templates[t] = tp;
                }
            using var cpuExpand = MeshletCpu.Expand.Auto();
            var draws = new List<MeshletDrawParams>(batches.Count * templates.Count);
            for (int b = 0; b < batches.Count; b++)
            {
                InstanceBatch batch = batches[b];
                // 거울상 배치는 앞/뒷면이 뒤집힌다. Unity 뒷면 = (flip ? SV 앞면 : SV 뒷면)
                bool flip = baseFlip ^ batch.mirrored;
                for (int t = 0; t < templates.Count; t++)
                {
                    MeshletDrawParams p = templates[t].p;
                    p.instanceCount = (uint)batch.count;
                    p.constants.instanceOffset = (uint)batch.offset;
                    p.constants.instanceCount = (uint)batch.count;
                    p.constants.cullBatch = (uint)b;
                    if (flip)
                        p.drawData.materialFlags |= (uint)MeshletMaterialFlags.FlipFacing;
                    p.rasterCull = templates[t].cullBack ? (flip ? 1u : 2u) : 0u;
                    if (t == 0)
                    {
                        if (indirect)
                            p.cullFlags = 1u;
                        else if (instanced && stats)
                            p.constants.flags |= (uint)MeshletDrawFlags.InstanceStats;
                    }
                    draws.Add(p);
                }
            }

            // 통계: 플러그인 소유 슬롯에 서브메시 디스패치들이 누적. 첫 이벤트 전에 0, 마지막 이벤트 후 readback.
            if (stats && m_StatsSlot > 0)
            {
                for (int i = 0; i < draws.Count; i++)
                {
                    var p = draws[i];
                    p.statsSlot = (uint)m_StatsSlot;
                    p.statsFlags = (i == 0 ? 1u : 0u) | (i == draws.Count - 1 ? 2u : 0u);
                    draws[i] = p;
                }
            }
            return draws.ToArray();
        }

        /// <summary>이 카메라에 모션 벡터를 기록할지 (Auto = URP 가 모션 벡터를 그리는 카메라만).</summary>
        bool WantsMotionVectors(UniversalCameraData cameraData, out string reason)
        {
            switch (motionVectors)
            {
                case MeshletMotionVectorMode.Off:
                    reason = "Off";
                    return false;
                case MeshletMotionVectorMode.Always:
                    reason = "Always";
                    return cameraData.camera.cameraType == CameraType.Game;
                default:
                    if (UrpMotion.IsTemporalAAEnabled(cameraData))
                    {
                        reason = "Auto: TAA / 시간적 업스케일러";
                        return true;
                    }
                    if (UrpMotion.IsObjectMotionBlurActive(cameraData))
                    {
                        reason = "Auto: 오브젝트 모션 블러";
                        return true;
                    }
                    reason = "Auto: 이 카메라는 모션 벡터를 쓰지 않음 (TAA/업스케일러/모션 블러 없음)";
                    return false;
            }
        }

        /// <summary>두 패스가 같이 쓰는 RenderGraph 데이터.</summary>
        class PassData
        {
            public TextureHandle color;
            public TextureHandle depth;
            public MeshletDrawParams[] draws;
            public InstanceUpload upload; // 인스턴싱: 드로우 앞에 넣을 동적 인스턴스 업로드 (handle 0 = 없음)
            public MeshletPrepare.Phase prepare; // Indirect: 같은 단계의 패스들과 함께 컬링한다 (없으면 null)
            public bool forceLinear; // 모션 벡터 텍스처 (sRGB 뷰 금지)
            // 그림자 받기 (색 패스): URP 섀도 아틀라스 + 수신 상수. 섀도맵 크기가 다르면(빈 1×1 등) 받지 않는다
            public bool receive;
            public TextureHandle shadowMap;
            public MeshletShadowReceiver receiver;
            public int shadowWidth, shadowHeight;
            // URP Lit (색 패스): UnityPerDraw 바이트 + 카메라 텍스처 (SSAO / 추가 라이트 섀도맵, 없으면 무효 핸들)
            public bool urp;
            public byte[] urpPerDraw;
            public TextureHandle ssao, additionalShadowMap;
            public TextureHandle rtShadow; // 레이트레이싱 그림자 (없으면 무효 핸들)
            public RenderTexture probeAtlas;
            public readonly TextureHandle[] dbuffer = new TextureHandle[3]; // URP DBuffer 데칼 (2026-12-02, 없으면 무효 핸들)
            public TextureHandle exposure; // URP 노출 배율 (2026-12-23, 없으면 무효 핸들)
            public MeshletScreenTextures screen; // SSR / Surface Cache GI (2026-12-25)
        }

        /// <summary>공용 렌더 함수: 대상 색/깊이 버퍼를 채워 드로우마다 플러그인 이벤트를 넣는다.</summary>
        /// <summary>
        /// RenderTexture 의 네이티브 렌더 버퍼 (플러그인 TextureFromRenderBuffer 용). RenderGraph 가 이번 프레임에 새로 만든 RT 는
        /// IsCreated() 인데도 GetNativeRenderBufferPtr() 가 0 을 돌려준다 (네이티브 서피스가 렌더 스레드에서 아직 안 만들어짐).
        /// 그때만 GetNativeTexturePtr() 로 렌더 스레드와 동기화해 서피스를 만들게 한 뒤 다시 읽는다.
        /// (2026-11-26 확인: 도메인 리로드/새 크기 카메라의 첫 렌더에서 색 버퍼 0 → 플러그인이 조용히 건너뛰어 meshlet 이 빠짐 —
        ///  M3-1 / P0 의 "첫 캡처가 빈 화면" 원인.)
        /// </summary>
        internal static IntPtr NativeRenderBuffer(RenderTexture rt, bool depth)
        {
            IntPtr ptr = depth ? rt.depthBuffer.GetNativeRenderBufferPtr() : rt.colorBuffer.GetNativeRenderBufferPtr();
            if (ptr != IntPtr.Zero)
                return ptr;
            if (depth)
                rt.GetNativeDepthBufferPtr();
            else
                rt.GetNativeTexturePtr();
            return depth ? rt.depthBuffer.GetNativeRenderBufferPtr() : rt.colorBuffer.GetNativeRenderBufferPtr();
        }

        /// <summary>렌더 함수에서: 색 / 깊이 RTHandle → 네이티브 렌더 버퍼 (색이 없으면 false).</summary>
        internal static bool ResolveTargets(TextureHandle colorHandle, TextureHandle depthHandle, bool forceLinear,
            out IntPtr colorBuffer, out IntPtr depthBuffer, out uint srgb)
        {
            colorBuffer = depthBuffer = IntPtr.Zero;
            srgb = 0;
            RTHandle color = colorHandle;
            RTHandle depth = depthHandle.IsValid() ? (RTHandle)depthHandle : null;
            if (color == null || color.rt == null)
                return false;
            colorBuffer = NativeRenderBuffer(color.rt, false);
            depthBuffer = depth != null && depth.rt != null ? NativeRenderBuffer(depth.rt, true) : IntPtr.Zero;
            srgb = !forceLinear && color.rt.sRGB ? 1u : 0u;
            return colorBuffer != IntPtr.Zero;
        }

        static void ExecuteDraws(PassData data, UnsafeGraphContext ctx)
        {
            if (!ResolveTargets(data.color, data.depth, data.forceLinear, out IntPtr colorBuffer, out IntPtr depthBuffer, out uint srgb))
                return;
            // Unity 가 다루는 리소스 작업(SetBufferData/AsyncReadback)을 플러그인 이벤트와 섞지 않는다.
            CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
            MeshletPrepare.Issue(cmd, data.prepare, data.upload);
            IssueDraws(cmd, colorBuffer, depthBuffer, srgb, data.draws, data.receive, data.receiver, data.shadowWidth, data.shadowHeight, data.shadowMap,
                data.urp, data.urpPerDraw, data.probeAtlas, data.ssao, data.additionalShadowMap, data.rtShadow, data.dbuffer, data.exposure, data.screen);
        }

        static IntPtr ColorBuffer(TextureHandle handle)
        {
            RTHandle texture = handle.IsValid() ? (RTHandle)handle : null;
            return texture != null && texture.rt != null ? NativeRenderBuffer(texture.rt, false) : IntPtr.Zero;
        }

        /// <summary>
        /// 드로우 목록의 플러그인 이벤트 (렌더 함수 안에서). 그림자 받기 블록 / URP Lit 카메라 블록 + UnityPerDraw 를 이벤트 링에 쓰고
        /// 드로우마다 붙인다. 색 패스 · 모션 벡터 패스 · HiZ 2차 패스 (MeshletHiZ, 렌더러들의 1차 패스가 준비한 값) · G 버퍼 패스
        /// (gbuffer = MeshletGBufferParams 블록, colorBuffer 는 쓰지 않음) 공용.
        /// </summary>
        internal static void IssueDraws(CommandBuffer cmd, IntPtr colorBuffer, IntPtr depthBuffer, uint srgb, MeshletDrawParams[] draws,
            bool receive, in MeshletShadowReceiver receiverData, int shadowWidth, int shadowHeight, TextureHandle shadowMapHandle,
            bool urp, byte[] urpPerDrawBytes, RenderTexture probeAtlas, TextureHandle ssaoHandle, TextureHandle additionalShadowHandle,
            TextureHandle rtShadowHandle, TextureHandle[] dbufferHandles, TextureHandle exposureHandle, in MeshletScreenTextures screen,
            IntPtr gbuffer = default)
        {
            using var cpu = MeshletCpu.Issue.Auto();
            // 그림자 받기 블록: 카메라(패스)마다 1개를 이벤트 링에 쓰고 받는 드로우들이 같이 가리킨다
            IntPtr receiver = IntPtr.Zero;
            if (receive)
            {
                RTHandle shadowMap = shadowMapHandle;
                if (shadowMap != null && shadowMap.rt != null && shadowMap.rt.width == shadowWidth && shadowMap.rt.height == shadowHeight)
                {
                    MeshletShadowReceiver r = receiverData;
                    r.shadowMap = NativeRenderBuffer(shadowMap.rt, true);
                    if (r.shadowMap != IntPtr.Zero)
                        receiver = NativeEventRing.Write(r);
                }
            }

            // URP Lit: 카메라 블록 (스냅샷 버퍼 + 섀도맵 / SSAO / 환경 큐브맵 / 추가 라이트 섀도맵) + UnityPerDraw
            IntPtr urpFrame = IntPtr.Zero, urpPerDraw = IntPtr.Zero;
            if (urp && urpPerDrawBytes != null)
            {
                var textures = new MeshletUrpLighting.FrameTextures { probeAtlas = probeAtlas };
                if ((receive || gbuffer != IntPtr.Zero) && shadowMapHandle.IsValid())
                {
                    RTHandle sm = shadowMapHandle;
                    if (sm != null && sm.rt != null)
                        textures.mainShadowmap = NativeRenderBuffer(sm.rt, true);
                }
                if (additionalShadowHandle.IsValid())
                {
                    RTHandle asm = additionalShadowHandle;
                    if (asm != null && asm.rt != null)
                        textures.additionalShadowmap = NativeRenderBuffer(asm.rt, true);
                }
                if (ssaoHandle.IsValid())
                {
                    RTHandle ao = ssaoHandle;
                    if (ao != null && ao.rt != null)
                        textures.ssao = NativeRenderBuffer(ao.rt, false);
                }
                if (rtShadowHandle.IsValid())
                {
                    RTHandle rtShadow = rtShadowHandle;
                    if (rtShadow != null && rtShadow.rt != null)
                        textures.rtShadow = NativeRenderBuffer(rtShadow.rt, false);
                    // 추가 라이트 그림자: 이 카메라의 그림자 패스가 방금 쓴 텍스처 (없으면 흰 텍스처 — 슬롯이 전부 -1)
                    RenderTexture additional = MeshletRayTracing.executedAdditionalShadows;
                    if (additional != null)
                        textures.rtAdditionalShadow = NativeRenderBuffer(additional, false);
                }
                // DBuffer 데칼 (2026-12-02): URP DBuffer 패스가 그린 텍스처 (드로우의 urpFlags 텍스처 수만큼 셰이더가 읽는다)
                if (dbufferHandles != null)
                {
                    for (int i = 0; i < dbufferHandles.Length && i < 3; i++)
                    {
                        if (!dbufferHandles[i].IsValid())
                            break;
                        RTHandle db = dbufferHandles[i];
                        if (db == null || db.rt == null)
                            break;
                        IntPtr ptr = NativeRenderBuffer(db.rt, false);
                        if (i == 0) { textures.dbuffer0 = ptr; textures.dbuffer0Srgb = db.rt.sRGB; }
                        else if (i == 1) textures.dbuffer1 = ptr;
                        else textures.dbuffer2 = ptr;
                    }
                }
                if (exposureHandle.IsValid())
                {
                    RTHandle exposure = exposureHandle;
                    if (exposure != null && exposure.rt != null)
                        textures.exposure = NativeRenderBuffer(exposure.rt, false);
                }
                textures.reflection = ColorBuffer(screen.reflection);
                textures.reflectionDistance = ColorBuffer(screen.reflectionDistance);
                textures.irradiance = ColorBuffer(screen.irradiance);
                urpFrame = MeshletUrpLighting.WriteFrame(textures);
                urpPerDraw = MeshletUrpLighting.WritePerDraw(urpPerDrawBytes);
            }

            for (int i = 0; i < draws.Length; i++)
            {
                var p = draws[i];
                p.colorBuffer = colorBuffer;
                p.colorBuffer1 = gbuffer;
                p.depthBuffer = depthBuffer;
                p.colorSRGB = srgb;
                p.shadowReceiver = (p.drawFlags & MeshletDrawParams.k_DrawFlagReceiveShadows) != 0 ? receiver : IntPtr.Zero;
                if ((p.drawFlags & MeshletDrawParams.k_DrawFlagUrpLit) != 0)
                {
                    p.urpFrame = urpFrame;
                    p.urpPerDraw = urpPerDraw;
                }
                MeshletCpu.Ring.Begin();
                IntPtr slot = NativeEventRing.Write(p);
                MeshletCpu.Ring.End();
                cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.meshletEventId, slot);
            }
        }

        /// <summary>
        /// 이 카메라에서 불투명 서브메시를 G 버퍼에 그리는가 (아니면 전부 Forward 색 패스, reason = 그 이유). split = G 버퍼로 나타낼 수 없는
        /// 서브메시 (Unlit / 클리어코트) 가 섞여 있어 그것만 색 패스가 따로 그린다.
        /// </summary>
        bool WantsGBuffer(Camera camera, bool rayTraced, out bool split, out string reason)
        {
            split = false;
            if (shadingPath == MeshletShadingPath.Forward) { reason = "설정"; return false; }
            if (!MeshletGBuffer.IsActive(camera, out reason)) return false;
            if (debugMode != MeshletDebugMode.Lit || wireframe || highlightSelected) { reason = "디버그 뷰 / 와이어프레임 / meshlet 강조"; return false; }
            if (rayTraced && shadingPath == MeshletShadingPath.Auto) { reason = "레이트레이싱 그림자를 받음"; return false; }
            if (!MeshShaderNative.supportsUrpGBuffer) { reason = "플러그인 DLL 이 예전 버전 (G 버퍼 없음)"; return false; }
            if (!MeshletUrpLighting.available) { reason = "URP Lit 셰이딩을 쓸 수 없음"; return false; }
            bool fits = false, forwardOnly = false;
            for (int s = 0; s < asset.submeshCount; s++)
            {
                if (!IsSubmeshVisible(s) || asset.GetSubmesh(s).meshletCount == 0)
                    continue;
                Material m = GetMaterial(s);
                if (MeshletMaterialReader.IsTransparent(m))
                    continue;
                if (MeshletMaterialReader.FitsGBuffer(m))
                    fits = true;
                else
                    forwardOnly = true;
            }
            if (forwardOnly && !fits) { reason = "불투명 머티리얼이 모두 Unlit / 클리어코트"; return false; }
            split = forwardOnly;
            return true;
        }

        void SetShadingPathStatus(Camera camera, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (camera.cameraType != CameraType.Game)
                return;
            shadingPathStatus = $"{text} — {camera.name}";
            shadingPathFrame = Time.frameCount;
        }

        /// <summary>이 카메라에 SSAO 프리패스를 넣을지 (Lit 뷰 + Auto + 전역 스위치 + 카메라 렌더러에 SSAO 기능 + 새 DLL).</summary>
        bool WantsSsaoPrepass(ScriptableRenderer renderer, Camera camera, out string reason, out float maxDepth)
        {
            maxDepth = float.PositiveInfinity;
            if (screenSpaceAmbientOcclusion == MeshletSsaoMode.Off) { reason = "Off"; return false; }
            if (!MeshletSsao.enabled) { reason = "Off (전역 스위치 MeshletSsao.enabled)"; return false; }
            if (debugMode != MeshletDebugMode.Lit) { reason = "Lit 뷰가 아님"; return false; }
            if (!MeshShaderNative.supportsDepthNormals) { reason = "플러그인 DLL 이 예전 버전 (SSAO 프리패스 없음)"; return false; }
            return MeshletSsao.IsActive(renderer, camera, out reason, out maxDepth);
        }

        /// <summary>
        /// 이 카메라에 URP 화면 공간 기능 (SSR / Screen Space Shadows / Surface Cache GI) 용 프리패스를 넣을지 (2026-12-25). deferredOnly = 불투명 서브메시가
        /// 모두 G 버퍼에 그려진다. 기능과 최대 깊이는 MeshletUrpFeatures 가 정한다.
        /// </summary>
        bool WantsFeaturePrepass(Camera camera, bool deferredOnly, out string features, out float maxDepth, out bool shadowDistance)
        {
            features = string.Empty;
            maxDepth = 0f;
            shadowDistance = false;
            return debugMode == MeshletDebugMode.Lit && MeshShaderNative.supportsDepthNormals &&
                   MeshletUrpFeatures.WantsPrepass(camera, deferredOnly, out maxDepth, out shadowDistance, out features);
        }

        /// <summary>
        /// 이 카메라에 데칼용 깊이 프리패스를 넣을지 (2026-12-02): Lit 뷰 + 새 DLL + MeshletDecals (전역 스위치, 카메라 렌더러가 DBuffer 데칼, 보이는 데칼).
        /// maxDepth = 보이는 데칼 상자의 최대 선형 깊이 (제한 없음 = 무한대).
        /// </summary>
        bool WantsDecals(Camera camera, out string reason, out float maxDepth)
        {
            maxDepth = float.PositiveInfinity;
            if (debugMode != MeshletDebugMode.Lit) { reason = "Lit 뷰가 아님"; return false; }
            if (!MeshShaderNative.supportsDepthNormals) { reason = "플러그인 DLL 이 예전 버전 (깊이 프리패스 없음)"; return false; }
            return MeshletDecals.WantsPrepass(camera, out maxDepth, out reason);
        }

        void SetDecalStatus(Camera camera, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (camera.cameraType != CameraType.Game)
                return;
            decalStatus = $"{text} — {camera.name}";
            decalFrame = Time.frameCount;
        }

        /// <summary>
        /// 이 카메라에서 메인 라이트 그림자를 레이트레이싱으로 받을지 (rayTracing + Receive Shadows + Lit 뷰 + 그림자 패스 뒤에 그리는 색 패스
        /// + MeshletRayTracing 조건: 전역 스위치, 장치, URP Lit PS, 원근 카메라).
        /// </summary>
        bool WantsRayTracing(Camera camera, out string reason)
        {
            if (!rayTracing) { reason = "Off"; return false; }
            if (!receiveShadows) { reason = "받지 않음: Receive Shadows 가 꺼짐"; return false; }
            if (debugMode != MeshletDebugMode.Lit) { reason = "받지 않음: Lit 뷰가 아님"; return false; }
            if (passEvent <= MeshletRayTracing.k_Event) { reason = $"받지 않음: passEvent 가 {MeshletRayTracing.k_Event} 이하 (그림자 패스보다 먼저 그림)"; return false; }
            if (!MeshletRayTracing.IsAvailable(camera, out reason)) { reason = "받지 않음: " + reason; return false; }
            return true;
        }

        void SetRayTracingStatus(Camera camera, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (camera.cameraType != CameraType.Game)
                return;
            rayTracingStatus = $"{text} — {camera.name}";
            rayTracingFrame = Time.frameCount;
        }

        void SetSsaoStatus(Camera camera, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (camera.cameraType != CameraType.Game)
                return;
            ssaoStatus = $"{text} — {camera.name}";
            ssaoFrame = Time.frameCount;
        }

        const string k_DeferredReceiveText = "URP 의 Deferred 조명이 계산";

        void SetReceiveStatus(UniversalCameraData cameraData, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (cameraData.camera.cameraType != CameraType.Game)
                return;
            shadowReceiveStatus = $"{text} — {cameraData.camera.name}";
            shadowReceiveFrame = Time.frameCount;
        }

        /// <summary>
        /// 색 + 깊이 패스 (passEvent, 기본 AfterRenderingOpaques). 그림자 받기면 URP 섀도 아틀라스를 읽는다.
        /// HiZ 에 참여하면 드로우를 1차 (Main) 로 그리고, 같은 드로우의 2차 사본 + 이 패스가 계산한 그림자 받기 / URP 값을
        /// MeshletHiZ 에 넘긴다 (카메라당 2차 패스 1개가 HiZ 빌드 뒤에 한꺼번에 그린다).
        /// </summary>
        sealed class MeshletPass : ScriptableRenderPass
        {
            readonly MeshletRenderer m_Owner;
            readonly bool m_Transparent;   // 투명 머티리얼 패스 (2026-12-02): 투명 서브메시만, 블렌드, HiZ / 레이트레이싱 그림자 / 통계 상태 없음
            readonly string m_Name;
            readonly MeshletShadowCascade[] m_Cascades = new MeshletShadowCascade[MeshletShadows.k_MaxCascades];

            public MeshletPass(MeshletRenderer owner, bool transparent)
            {
                m_Owner = owner;
                m_Transparent = transparent;
                m_Name = transparent ? owner.m_SamplerName + " Transparent" : owner.m_SamplerName;
                profilingSampler = new ProfilingSampler(m_Name);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordColor.Auto();
                var o = m_Owner;
                if (o == null || o.asset == null || !o.hasGpuAsset)
                    return;
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return; // 중간 텍스처(단일 뷰)만 지원

                var lightData = frameData.Get<UniversalLightData>();
                bool split = !m_Transparent && o.m_SplitCamera == cameraData.camera; // G 버퍼 패스가 나머지 불투명 서브메시를 이미 그렸다
                MeshletDrawParams[] draws = o.BuildDraws(cameraData, lightData, MeshletPassKind.Color, out InstanceUpload upload,
                    m_Transparent ? Surfaces.Transparent : split ? Surfaces.ForwardOnly : Surfaces.Opaque);
                if (draws == null)
                    return;
                // HiZ: 1차 / 2차 드로우로 나눈다 (이 카메라에서 참여했을 때 — 불투명 패스만). 이번 HiZ 가 G 버퍼 단계에서 이미 만들어졌으면 판정만 한다
                MeshletDrawParams[] postDraws = null;
                if (!m_Transparent && o.JoinedHiZ(cameraData.camera))
                {
                    if (MeshletHiZ.builtInGBufferStage)
                        o.TestHiZ(draws);
                    else if (!split) // 나눠 그리는 렌더러는 G 버퍼 패스가 참여한 것이고, 이 패스의 이벤트는 HiZ 빌드 앞이라는 보장이 없다
                        postDraws = o.SplitHiZ(draws);
                }

                // 그림자 받기: 받는 드로우가 있고 URP 가 실제 섀도맵을 그리는 카메라일 때 (빈 섀도맵이면 URP 수신자도 그림자 없음)
                bool wantsReceive = false;
                foreach (var d in draws)
                    wantsReceive |= (d.drawFlags & MeshletDrawParams.k_DrawFlagReceiveShadows) != 0;
                bool receive = false;
                MeshletShadowReceiver receiver = default;
                int shadowWidth = 0, shadowHeight = 0;
                // 상태 줄은 불투명 패스가 쓴다 (투명 패스는 불투명 서브메시가 없을 때만)
                bool writeStatus = !m_Transparent || !o.m_HasOpaque;
                string receiveText;
                if (!wantsReceive)
                    receiveText = o.receiveShadows ? "받지 않음: Lit / Main Light Shadow 뷰가 아니거나 머티리얼이 끔" : "Off";
                else if (!MeshShaderNative.supportsShadowReceive)
                    receiveText = "받지 않음: 플러그인 DLL 이 예전 버전 (그림자 받기 없음)";
                else if (!MeshletShadows.TryGetReceiver(frameData.Get<UniversalRenderingData>(), cameraData, lightData, frameData.Get<UniversalShadowData>(),
                             m_Cascades, out receiver, out shadowWidth, out shadowHeight, out string reason))
                    receiveText = "받지 않음: " + reason;
                else if (!resourceData.mainShadowsTexture.IsValid())
                    receiveText = "받지 않음: mainShadowsTexture 없음";
                else
                {
                    receive = true;
                    receiveText = $"캐스케이드 {receiver.cascadeCount}, 소프트 품질 {receiver.shadowParams.y:0}, 강도 {receiver.shadowParams.x:0.##} " +
                                  $"(아틀라스 {shadowWidth}×{shadowHeight})";
                }
                if (writeStatus)
                    o.SetReceiveStatus(cameraData, split ? $"{(o.receiveShadows ? k_DeferredReceiveText : "Off")} / Forward 서브메시: {receiveText}" : receiveText);

                // URP Lit 드로우: 그림자를 받으면 캐스케이드 수 (URP _MAIN_LIGHT_SHADOWS(_CASCADE) 키워드 대신), UnityPerDraw (렌더러별 SH 등)
                // + 추가 라이트 유무 (추가 라이트 루프를 직접 도는 커스텀 셰이더가 없을 때 건너뛴다)
                uint lightFlags = MeshletUrpLighting.GetLightFlags(cameraData, lightData);
                // DBuffer 데칼 (2026-12-02): URP DBuffer 패스가 이번 카메라에 만든 텍스처 수 (_DBUFFER_MRT1..3) → 셰이더가 그만큼 읽는다.
                // 색 패스가 DBuffer 패스 (AfterRenderingPrePasses + 1) 보다 먼저면 아직 없다 (0)
                int dbufferCount = MeshletDecals.GetDBuffer(resourceData, o.m_DBuffer);
                lightFlags |= (uint)dbufferCount << MeshletDrawData.k_UrpFlagDBufferShift;
                // 노출 (Use Exposure, 2026-12-23): 이 카메라의 노출 텍스처가 있으면 셰이더가 곱한다
                TextureHandle exposure = MeshletUrpLighting.GetExposureTexture(resourceData);
                if (exposure.IsValid())
                    lightFlags |= MeshletDrawData.k_UrpFlagExposure;
                MeshletScreenTextures screen = MeshletUrpFeatures.GetTextures(resourceData, m_Transparent);
                lightFlags |= screen.urpFlags;
                bool urp = false, urpShaded = false;   // urpShaded = Unlit 이 아닌 URP 드로우 (그림자를 받을 수 있는 것)
                for (int i = 0; i < draws.Length; i++)
                {
                    if ((draws[i].drawFlags & MeshletDrawParams.k_DrawFlagUrpLit) == 0)
                        continue;
                    urp = true;
                    if ((draws[i].drawData.materialFlags & (uint)MeshletMaterialFlags.Unlit) == 0)
                        urpShaded = true;
                    bool drawReceives = receive && (draws[i].drawFlags & MeshletDrawParams.k_DrawFlagReceiveShadows) != 0;
                    draws[i].drawData.urpFlags |= (drawReceives ? Math.Min(receiver.cascadeCount, 7u) : 0u) | lightFlags;
                }
                // 레이트레이싱 그림자: 이 카메라의 그림자 패스가 기록됐으면 그림자를 받는 URP Lit 드로우가 섀도맵 대신 그 텍스처를 읽는다
                TextureHandle rtShadow = TextureHandle.nullHandle;
                uint rtFlag = 0;
                if (!m_Transparent && o.m_RtCamera == cameraData.camera)   // 투명은 섀도맵으로 받는다 (RT 그림자 텍스처 = 불투명 깊이의 값)
                {
                    if (!urpShaded)
                        o.SetRayTracingStatus(cameraData.camera, "받지 않음: URP Lit 드로우가 없음 (Unlit 머티리얼 등)");
                    else if (!MeshletRayTracing.TryGetShadowTexture(cameraData.camera, out rtShadow))
                        o.SetRayTracingStatus(cameraData.camera, "받지 않음: 그림자 패스가 돌지 않음 (" + MeshletRayTracing.status + ")");
                    else
                    {
                        rtFlag = MeshletDrawData.k_UrpFlagRtShadow;
                        for (int i = 0; i < draws.Length; i++)
                            if ((draws[i].drawFlags & (MeshletDrawParams.k_DrawFlagUrpLit | MeshletDrawParams.k_DrawFlagReceiveShadows)) ==
                                (MeshletDrawParams.k_DrawFlagUrpLit | MeshletDrawParams.k_DrawFlagReceiveShadows))
                                draws[i].drawData.urpFlags |= rtFlag;
                        // MeshletRayTracing.status 끝의 카메라 이름은 뗀다 (SetRayTracingStatus 가 붙인다)
                        string detail = MeshletRayTracing.status;
                        int cut = detail.LastIndexOf(" — ", StringComparison.Ordinal);
                        o.SetRayTracingStatus(cameraData.camera, "받는 중 (" + (cut > 0 ? detail.Substring(0, cut) : detail) + ")");
                    }
                }
                if (writeStatus)
                    o.SetDecalStatus(cameraData.camera, o.m_DecalPrepassText + (split ? " / G 버퍼 패스와 색 패스: " : " / 색 패스: ") +
                        (!urp ? "URP Lit 드로우 없음" : m_Transparent ? "투명 (URP 처럼 데칼 없음)" : dbufferCount > 0 ? $"DBuffer {dbufferCount}장 읽음" : "DBuffer 없음"));
                if (urp)
                {
                    o.m_UrpPerDraw ??= new byte[MeshletUrpLayout.UnityPerDrawSize];
                    Vector3 probePosition = o.TryGetWorldBounds(out Bounds wb) ? wb.center : o.transform.position;
                    MeshletCpu.PerDraw.Begin();
                    MeshletUrpLighting.FillPerDraw(o.m_UrpPerDraw, probePosition, o.CurrentSource().localToWorld, o.effectiveRenderingLayers);
                    MeshletCpu.PerDraw.End();
                }
                RenderTexture probeAtlas = urp ? MeshletUrpLighting.GetProbeAtlas(cameraData) : null;
                if (postDraws != null)
                {
                    // 2차 드로우도 같은 캐스케이드 수 + 이 패스의 값 (UnityPerDraw 배열은 이 카메라를 다 그릴 때까지 바뀌지 않는다)
                    for (int i = 0; i < postDraws.Length; i++)
                        if ((postDraws[i].drawFlags & MeshletDrawParams.k_DrawFlagUrpLit) != 0)
                            postDraws[i].drawData.urpFlags |= (receive && (postDraws[i].drawFlags & MeshletDrawParams.k_DrawFlagReceiveShadows) != 0
                                ? Math.Min(receiver.cascadeCount, 7u) : 0u) | lightFlags |
                                ((postDraws[i].drawFlags & MeshletDrawParams.k_DrawFlagReceiveShadows) != 0 ? rtFlag : 0u);
                    MeshletHiZ.AddPostRecord(cameraData.camera, new MeshletHiZ.PostRecord
                    {
                        draws = postDraws, receive = receive, receiver = receiver, shadowWidth = shadowWidth, shadowHeight = shadowHeight,
                        urp = urp, urpPerDraw = urp ? o.m_UrpPerDraw : null, probeAtlas = probeAtlas,
                    });
                }

                using (MeshletCpu.AddPass.Auto())
                using (var builder = renderGraph.AddUnsafePass<PassData>(m_Name, out var passData, profilingSampler))
                {
                    passData.color = resourceData.activeColorTexture;
                    passData.depth = resourceData.activeDepthTexture;
                    passData.draws = draws;
                    passData.upload = upload;
                    passData.prepare = MeshletPrepare.Join(MeshletPassKind.Color, renderPassEvent, draws, upload);
                    passData.forceLinear = false;
                    passData.urp = urp;
                    passData.urpPerDraw = urp ? o.m_UrpPerDraw : null;
                    passData.probeAtlas = probeAtlas;
                    passData.ssao = urp && resourceData.ssaoTexture.IsValid() ? resourceData.ssaoTexture : TextureHandle.nullHandle;
                    passData.additionalShadowMap = urp && resourceData.additionalShadowsTexture.IsValid() ? resourceData.additionalShadowsTexture : TextureHandle.nullHandle;
                    if (passData.ssao.IsValid())
                        builder.UseTexture(passData.ssao, AccessFlags.Read);
                    if (passData.additionalShadowMap.IsValid())
                        builder.UseTexture(passData.additionalShadowMap, AccessFlags.Read);
                    passData.rtShadow = rtFlag != 0 ? rtShadow : TextureHandle.nullHandle;
                    if (passData.rtShadow.IsValid())
                        builder.UseTexture(passData.rtShadow, AccessFlags.Read);
                    for (int i = 0; i < passData.dbuffer.Length; i++)
                    {
                        passData.dbuffer[i] = urp && i < dbufferCount ? o.m_DBuffer[i] : TextureHandle.nullHandle;
                        if (passData.dbuffer[i].IsValid())
                            builder.UseTexture(passData.dbuffer[i], AccessFlags.Read);
                    }
                    passData.exposure = urp ? exposure : TextureHandle.nullHandle;
                    if (passData.exposure.IsValid())
                        builder.UseTexture(passData.exposure, AccessFlags.Read);
                    passData.screen = urp ? screen : default;
                    passData.screen.UseTextures(builder);
                    passData.receive = receive;
                    passData.receiver = receiver;
                    passData.shadowMap = receive ? resourceData.mainShadowsTexture : TextureHandle.nullHandle;
                    passData.shadowWidth = shadowWidth;
                    passData.shadowHeight = shadowHeight;

                    builder.UseTexture(passData.color, AccessFlags.ReadWrite);
                    if (passData.depth.IsValid())
                        builder.UseTexture(passData.depth, AccessFlags.ReadWrite);
                    if (receive)
                        builder.UseTexture(passData.shadowMap, AccessFlags.Read); // URP + meshlet 캐스터가 다 그린 뒤
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) => ExecuteDraws(data, ctx));
                }
            }
        }

        class GBufferPassData : PassData
        {
            public readonly TextureHandle[] targets = new TextureHandle[MeshletGBufferParams.k_TargetCount]; // 번호 = MeshletGBufferTarget
        }

        /// <summary>
        /// G 버퍼 패스 (MeshletGBuffer.k_Event, 2026-12-23): 색 패스 대신 URP Deferred 의 G 버퍼 + 카메라 깊이 / 스텐실에 URP LitGBufferPass 와 같은 값을
        /// 쓴다. 직접광 / 그림자 / SSAO / 포그는 URP 의 Deferred 조명이 계산한다. HiZ 에 참여하면 1차 드로우만 그리고 2차 사본을 MeshletHiZ 에 넘긴다.
        /// </summary>
        sealed class MeshletGBufferPass : ScriptableRenderPass
        {
            readonly MeshletRenderer m_Owner;
            readonly string m_Name;

            public MeshletGBufferPass(MeshletRenderer owner)
            {
                m_Owner = owner;
                m_Name = owner.m_SamplerName + " GBuffer";
                profilingSampler = new ProfilingSampler(m_Name);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordGBuffer.Auto();
                var o = m_Owner;
                if (o == null || o.asset == null || !o.hasGpuAsset)
                    return;
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return;
                if (!MeshletGBuffer.HasTargets(resourceData))
                {
                    o.SetShadingPathStatus(cameraData.camera, "그리지 않음: 카메라에 G 버퍼가 없음");
                    return;
                }
                var lightData = frameData.Get<UniversalLightData>();
                MeshletDrawParams[] draws = o.BuildDraws(cameraData, lightData, MeshletPassKind.GBuffer, out InstanceUpload upload);
                if (draws == null)
                    return;

                using (MeshletCpu.AddPass.Auto())
                using (var builder = renderGraph.AddUnsafePass<GBufferPassData>(m_Name, out var passData, profilingSampler))
                {
                    int targetCount = MeshletGBuffer.UseTargets(builder, renderGraph, resourceData, passData.targets);
                    bool octNormals = MeshletGBuffer.IsOctNormals(renderGraph, passData.targets[(int)MeshletGBufferTarget.Normal]);
                    int dbufferCount = MeshletDecals.GetDBuffer(resourceData, o.m_DBuffer);
                    TextureHandle exposure = MeshletUrpLighting.GetExposureTexture(resourceData);
                    uint urpFlags = MeshletUrpLighting.GetLightFlags(cameraData, lightData) | (uint)dbufferCount << MeshletDrawData.k_UrpFlagDBufferShift;
                    if (exposure.IsValid())
                        urpFlags |= MeshletDrawData.k_UrpFlagExposure;
                    if (octNormals)
                        urpFlags |= MeshletDrawData.k_UrpFlagGBufferNormalsOct;
                    MeshletScreenTextures screen = MeshletUrpFeatures.GetTextures(resourceData, false);
                    urpFlags |= screen.urpFlags;
                    uint layers = o.effectiveRenderingLayers & MeshletDecals.renderingLayerMaxInt;
                    for (int i = 0; i < draws.Length; i++)
                    {
                        draws[i].drawData.urpFlags |= urpFlags;
                        draws[i].drawData.renderingLayers = layers;
                    }
                    o.m_UrpPerDraw ??= new byte[MeshletUrpLayout.UnityPerDrawSize];
                    Vector3 probePosition = o.TryGetWorldBounds(out Bounds wb) ? wb.center : o.transform.position;
                    MeshletCpu.PerDraw.Begin();
                    MeshletUrpLighting.FillPerDraw(o.m_UrpPerDraw, probePosition, o.CurrentSource().localToWorld, o.effectiveRenderingLayers);
                    MeshletCpu.PerDraw.End();
                    RenderTexture probeAtlas = MeshletUrpLighting.GetProbeAtlas(cameraData);

                    // HiZ: 1차 / 2차 드로우로 나눈다 (위에서 정한 값까지 복사된다)
                    MeshletDrawParams[] postDraws = o.JoinedHiZ(cameraData.camera) && MeshletHiZ.builtInGBufferStage ? o.SplitHiZ(draws) : null;
                    if (postDraws != null)
                        MeshletHiZ.AddPostRecord(cameraData.camera, new MeshletHiZ.PostRecord
                        {
                            draws = postDraws, urp = true, urpPerDraw = o.m_UrpPerDraw, probeAtlas = probeAtlas,
                        });

                    passData.depth = resourceData.activeDepthTexture;
                    passData.draws = draws;
                    passData.upload = upload;
                    passData.prepare = MeshletPrepare.Join(MeshletPassKind.GBuffer, renderPassEvent, draws, upload);
                    passData.urpPerDraw = o.m_UrpPerDraw;
                    passData.probeAtlas = probeAtlas;
                    for (int i = 0; i < passData.dbuffer.Length; i++)
                    {
                        passData.dbuffer[i] = i < dbufferCount ? o.m_DBuffer[i] : TextureHandle.nullHandle;
                        if (passData.dbuffer[i].IsValid())
                            builder.UseTexture(passData.dbuffer[i], AccessFlags.Read);
                    }
                    // 섀도맵: G 버퍼 셰이더는 읽지 않지만, 이미션에 라이트를 직접 더하는 커스텀 셰이더 (VegetationSSS 등) 는 색 패스처럼 읽는다
                    passData.shadowMap = resourceData.mainShadowsTexture;
                    if (passData.shadowMap.IsValid())
                        builder.UseTexture(passData.shadowMap, AccessFlags.Read);
                    passData.additionalShadowMap = resourceData.additionalShadowsTexture;
                    if (passData.additionalShadowMap.IsValid())
                        builder.UseTexture(passData.additionalShadowMap, AccessFlags.Read);
                    passData.exposure = exposure;
                    if (exposure.IsValid())
                        builder.UseTexture(exposure, AccessFlags.Read);
                    passData.screen = screen;
                    screen.UseTextures(builder);
                    builder.UseTexture(passData.depth, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (GBufferPassData data, UnsafeGraphContext ctx) => ExecuteGBufferDraws(data, ctx));

                    o.SetShadingPathStatus(cameraData.camera, $"G 버퍼: 타깃 {targetCount}장{(octNormals ? ", 옥타헤드럴 노멀" : "")}{(postDraws != null ? ", HiZ 2 단계" : "")}" +
                        (o.m_SplitCamera == cameraData.camera ? ", Unlit / 클리어코트 서브메시는 Forward (통계 제외)" : ""));
                    o.SetReceiveStatus(cameraData, o.receiveShadows ? k_DeferredReceiveText : "Off");
                    o.SetDecalStatus(cameraData.camera, o.m_DecalPrepassText + " / G 버퍼 패스: " + (dbufferCount > 0 ? $"DBuffer {dbufferCount}장 읽음" : "DBuffer 없음"));
                }
            }

            static void ExecuteGBufferDraws(GBufferPassData data, UnsafeGraphContext ctx)
            {
                if (!MeshletGBuffer.ResolveTargets(data.targets, data.depth, out IntPtr targets, out IntPtr depthBuffer))
                    return;
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                MeshletPrepare.Issue(cmd, data.prepare, data.upload);
                IssueDraws(cmd, IntPtr.Zero, depthBuffer, 0u, data.draws, false, default, 0, 0, data.shadowMap,
                    true, data.urpPerDraw, data.probeAtlas, TextureHandle.nullHandle, data.additionalShadowMap, TextureHandle.nullHandle,
                    data.dbuffer, data.exposure, data.screen, targets);
            }
        }

        /// <summary>
        /// 모션 벡터 패스 (BeforeRenderingPostProcessing 이후): URP 모션 벡터 텍스처의 meshlet 픽셀을 덮어쓴다.
        /// 깊이 = 카메라 깊이(색 패스가 meshlet 깊이를 쓴 것)에 테스트만 → 보였던 픽셀만. URP 의 카메라/오브젝트 모션 벡터는
        /// 그 밖의 픽셀에 그대로 남는다.
        /// </summary>
        sealed class MeshletMotionPass : ScriptableRenderPass
        {
            readonly MeshletRenderer m_Owner;
            readonly string m_Name;

            public MeshletMotionPass(MeshletRenderer owner)
            {
                m_Owner = owner;
                m_Name = owner.m_SamplerName + " MotionVectors";
                profilingSampler = new ProfilingSampler(m_Name);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordOther.Auto();
                var o = m_Owner;
                if (o == null || o.asset == null || !o.hasGpuAsset)
                    return;
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return;
                bool wanted = o.WantsMotionVectors(cameraData, out string reason);
                if (!wanted && o.m_MotionForFeatures)
                {
                    wanted = true;
                    reason = "SSR / Surface Cache GI";
                }
                if (!wanted && o.m_MotionEarly && o.IsMovingForMotion())
                {
                    // 모션 벡터를 쓰는 후처리는 없지만 레이트레이싱 그림자의 디노이즈가 쓴다 — 움직이는 렌더러만
                    wanted = true;
                    reason = "레이트레이싱 그림자 디노이즈 (움직이는 렌더러)";
                }
                if (!wanted)
                {
                    // 같은 프레임에 이미 기록한 카메라가 있으면 그 상태를 유지 (필요 없는 카메라가 덮어쓰지 않게)
                    if (cameraData.camera.cameraType == CameraType.Game && o.motionVectorFrame != Time.frameCount)
                        o.motionVectorStatus = $"{reason} — {cameraData.camera.name}";
                    return;
                }
                // 모션 벡터 텍스처는 MSAA 가 없다 → 깊이도 단일 샘플이어야 테스트할 수 있다 (TAA/업스케일러는 MSAA 를 끈다).
                // 당겨 그릴 때는 프리패스의 단일 샘플 깊이에 테스트하므로 MSAA 카메라에서도 그린다
                if ((cameraData.cameraTargetDescriptor.msaaSamples > 1 && !o.m_MotionEarly) || !resourceData.motionVectorColor.IsValid() ||
                    !resourceData.activeDepthTexture.IsValid())
                {
                    o.motionVectorStatus = "건너뜀: MSAA 또는 모션 벡터/깊이 텍스처 없음";
                    return;
                }

                // 깊이: 평소에는 카메라 깊이 첨부 (불투명 패스 뒤). 당겨 그릴 때는 이 렌더러의 깊이 프리패스가 쓴 대상
                TextureHandle depthTarget = resourceData.activeDepthTexture;
                if (o.m_MotionEarly)
                {
                    if (!MeshletSsao.TryGetTargets(renderGraph, resourceData, cameraData, out _, out depthTarget, out _, out _, out _, out string why))
                    {
                        o.motionVectorStatus = "건너뜀: 프리패스 깊이 대상 없음 (" + why + ")";
                        return;
                    }
                    reason += ", 깊이 프리패스 뒤";
                }

                MeshletDrawParams[] draws = o.BuildDraws(cameraData, frameData.Get<UniversalLightData>(), MeshletPassKind.Motion, out InstanceUpload upload);
                if (draws == null)
                    return;
                // HiZ (2026-11-27): 이 카메라의 이번 HiZ (색 / G 버퍼 패스에서 참여했을 때) 로 판정만
                if (o.JoinedHiZ(cameraData.camera) && !o.m_MotionEarly) // 당겨 그릴 때는 이번 HiZ 가 아직 없다
                    o.TestHiZ(draws);
                if (cameraData.camera.cameraType == CameraType.Game || o.motionVectorFrame != Time.frameCount) // Scene 뷰 (SSR / GI) 가 게임 카메라의 상태를 덮지 않게
                {
                    o.motionVectorFrame = Time.frameCount;
                    o.motionVectorStatus = $"{reason} — {cameraData.camera.name}" + (UrpMotion.usesUrpData ? "" : " (URP 카메라 이력 대신 자체 계산)");
                }

                using (MeshletCpu.AddPass.Auto())
                using (var builder = renderGraph.AddUnsafePass<PassData>(m_Name, out var passData, profilingSampler))
                {
                    passData.color = resourceData.motionVectorColor;
                    passData.depth = depthTarget;
                    passData.draws = draws;
                    passData.upload = upload;
                    passData.prepare = MeshletPrepare.Join(MeshletPassKind.Motion, renderPassEvent, draws, upload);
                    passData.forceLinear = true;
                    passData.receive = false; // PassData 는 RenderGraph 가 재사용한다 (색 패스 값이 남지 않게)
                    passData.shadowMap = TextureHandle.nullHandle;
                    passData.urp = false;
                    passData.urpPerDraw = null;
                    passData.probeAtlas = null;
                    passData.ssao = TextureHandle.nullHandle;
                    passData.additionalShadowMap = TextureHandle.nullHandle;
                    passData.rtShadow = TextureHandle.nullHandle;
                    for (int i = 0; i < passData.dbuffer.Length; i++)
                        passData.dbuffer[i] = TextureHandle.nullHandle;
                    passData.exposure = TextureHandle.nullHandle;
                    passData.screen = default;

                    builder.UseTexture(passData.color, AccessFlags.ReadWrite); // URP 가 그린 나머지 픽셀은 유지
                    builder.UseTexture(passData.depth, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) => ExecuteDraws(data, ctx));
                }
            }
        }

        /// <summary>SSAO 프리패스 RenderGraph 데이터.</summary>
        class DepthNormalsPassData
        {
            public TextureHandle normals; // 무효면 깊이만 (SSAO 소스 = 깊이)
            public TextureHandle depth;
            public TextureHandle layers;  // URP 렌더링 레이어 텍스처 (2026-12-02 데칼 레이어, 무효면 쓰지 않음)
            public MeshletDrawParams[] draws;
            public InstanceUpload upload;
            public MeshletPrepare.Phase prepare;
        }

        /// <summary>
        /// SSAO 프리패스 (AfterRenderingPrePasses, 2026-11-27): URP DepthNormals 프리패스가 그린 _CameraNormalsTexture / 깊이에 meshlet 을 더한다
        /// → URP SSAO (BeforeRenderingOpaques) 가 meshlet 을 가리개 / 받는 면으로 본다 (meshlet 색 패스는 URP SSAO 텍스처를 이미 읽는다).
        /// 깊이 대상 = 깊이 포맷 _CameraDepthTexture (프라이밍 없음, URP 프리패스가 직접 그린 것) 또는 카메라 깊이 첨부 (깊이 프라이밍 —
        /// Deferred 도 같다. _CameraDepthTexture 는 R32F 복사본이라 MeshletSsao 의 공용 패스가 모든 프리패스 뒤에 다시 복사한다). 드로우 = 색 패스와 같은
        /// 컷 / 컬링 / 래스터 컬링 / 알파 클립 (HiZ 없음, 통계 없음). 깊이가 색 패스와 비트 단위로 같아 (MSMeshlet) 프라이밍 첨부에 미리
        /// 써도 색 패스 깊이 테스트 (GREATER_EQUAL) 를 통과한다.
        /// </summary>
        sealed class MeshletDepthNormalsPass : ScriptableRenderPass
        {
            readonly MeshletRenderer m_Owner;
            readonly string m_Name;

            public MeshletDepthNormalsPass(MeshletRenderer owner)
            {
                m_Owner = owner;
                m_Name = owner.m_SamplerName + " SSAO Prepass";
                profilingSampler = new ProfilingSampler(m_Name);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordOther.Auto();
                var o = m_Owner;
                if (o == null || o.asset == null || !o.hasGpuAsset)
                    return;
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return;
                float maxDepth = o.m_PrepassMaxDepth;
                if (o.m_PrepassToShadowDistance) // Screen Space Shadows (2026-12-25)
                {
                    maxDepth = Mathf.Max(maxDepth, MeshletSsao.limitDepth ? cameraData.maxShadowDistance : float.PositiveInfinity);
                    if (o.TryGetWorldBounds(out Bounds bounds) && MeshletSsao.BeyondDepth(cameraData.camera, bounds, maxDepth))
                    {
                        o.SetSsaoStatus(cameraData.camera, $"넣지 않음: 렌더러가 그림자 거리 너머 (깊이 > {maxDepth:0.#} m) ({o.m_PrepassFeatures})");
                        return;
                    }
                }
                if (!MeshletSsao.TryGetTargets(renderGraph, resourceData, cameraData, out TextureHandle normals, out TextureHandle depth,
                        out bool copy, out bool snorm, out bool oct, out string targets))
                {
                    o.SetSsaoStatus(cameraData.camera, "건너뜀: " + targets);
                    return;
                }
                MeshletDrawParams[] draws = o.BuildDraws(cameraData, frameData.Get<UniversalLightData>(), MeshletPassKind.DepthNormals, out InstanceUpload upload);
                if (draws == null)
                    return;
                // 렌더링 레이어 (2026-12-02, 데칼 레이어): URP 깊이-노멀 프리패스가 렌더링 레이어 텍스처를 그렸으면 (DBuffer + Decal Layers 등)
                // meshlet 도 같은 텍스처에 렌더러 레이어를 쓴다 (MRT — URP LitDepthNormalsPass 의 _WRITE_RENDERING_LAYERS 와 같은 값)
                TextureHandle layersTarget = normals.IsValid() && resourceData.renderingLayersTexture.IsValid()
                    ? resourceData.renderingLayersTexture : TextureHandle.nullHandle;
                uint layerValue = (uint)o.renderingLayerMask & MeshletDecals.renderingLayerMaxInt;
                bool limited = !float.IsInfinity(maxDepth);
                bool smoothness = normals.IsValid() && MeshletUrpFeatures.WritesSmoothness(frameData.Get<UniversalRenderingData>()); // SSR (2026-12-25)
                for (int i = 0; i < draws.Length; i++)
                {
                    if (snorm)
                        draws[i].drawFlags |= MeshletDrawParams.k_DrawFlagColorSNorm;
                    if (limited)
                    {
                        // SSAO Falloff / 보이는 데칼 너머는 컬링 (AS / 인스턴스 컬링 CS 의 구 판정, 최대 깊이는 그림자 바이어스 자리)
                        draws[i].constants.passFlags |= MeshletConstants.k_PassFlagMaxDepth;
                        draws[i].drawData.shadowDepthBias = maxDepth;
                    }
                    draws[i].drawData.renderingLayers = layerValue;
                    if (oct)
                        draws[i].drawData.urpFlags |= MeshletDrawData.k_UrpFlagGBufferNormalsOct;
                    if (smoothness)
                        draws[i].drawData.urpFlags |= MeshletDrawData.k_UrpFlagWriteSmoothness;
                }
                if (copy)
                    MeshletSsao.MarkAttachmentWritten(cameraData.camera);
                o.SetSsaoStatus(cameraData.camera, targets + (layersTarget.IsValid() ? " + 렌더링 레이어" : "") +
                                                   (limited ? $", 깊이 ≤ {maxDepth:0.#} m" : "") + (o.m_PrepassForDecals ? " (데칼 포함)" : "") +
                                                   (smoothness ? " + 스무스니스" : "") + (o.m_PrepassFeatures.Length > 0 ? $" ({o.m_PrepassFeatures})" : ""));

                using (MeshletCpu.AddPass.Auto())
                using (var builder = renderGraph.AddUnsafePass<DepthNormalsPassData>(m_Name, out var passData, profilingSampler))
                {
                    passData.normals = normals;
                    passData.depth = depth;
                    passData.layers = layersTarget;
                    passData.draws = draws;
                    passData.upload = upload;
                    passData.prepare = MeshletPrepare.Join(MeshletPassKind.DepthNormals, renderPassEvent, draws, upload);
                    if (normals.IsValid())
                        builder.UseTexture(normals, AccessFlags.ReadWrite); // URP 프리패스가 그린 노멀에 이어서 쓴다
                    if (layersTarget.IsValid())
                        builder.UseTexture(layersTarget, AccessFlags.ReadWrite);
                    builder.UseTexture(depth, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (DepthNormalsPassData data, UnsafeGraphContext ctx) => ExecuteDepthNormalsDraws(data, ctx));
                }
            }

            static void ExecuteDepthNormalsDraws(DepthNormalsPassData data, UnsafeGraphContext ctx)
            {
                RTHandle depth = data.depth;
                if (depth == null || depth.rt == null)
                    return;
                IntPtr depthBuffer = NativeRenderBuffer(depth.rt, true);
                if (depthBuffer == IntPtr.Zero)
                    return;
                IntPtr colorBuffer = IntPtr.Zero;
                if (data.normals.IsValid())
                {
                    RTHandle normals = data.normals;
                    if (normals == null || normals.rt == null)
                        return; // 노멀을 써야 하는데 못 찾으면 깊이만 쓰지 않는다 (SSAO 가 깊이 / 노멀이 어긋난 meshlet 을 보게 됨)
                    colorBuffer = NativeRenderBuffer(normals.rt, false);
                    if (colorBuffer == IntPtr.Zero)
                        return;
                }
                IntPtr layersBuffer = IntPtr.Zero;
                if (colorBuffer != IntPtr.Zero && data.layers.IsValid())
                {
                    RTHandle layers = data.layers;
                    if (layers != null && layers.rt != null)
                        layersBuffer = NativeRenderBuffer(layers.rt, false); // 0 이면 노멀 / 깊이만 (플러그인이 크기 / 포맷도 확인)
                }
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                MeshletPrepare.Issue(cmd, data.prepare, data.upload);
                for (int i = 0; i < data.draws.Length; i++)
                {
                    var p = data.draws[i];
                    p.colorBuffer = colorBuffer; // 0 = 깊이 전용
                    p.colorBuffer1 = layersBuffer;
                    p.depthBuffer = depthBuffer;
                    p.colorSRGB = 0;
                    IntPtr slot = NativeEventRing.Write(p);
                    cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.meshletEventId, slot);
                }
            }
        }

        void SetShadowStatus(UniversalCameraData cameraData, string text)
        {
            using var cpu = MeshletCpu.Status.Auto();
            if (cameraData.camera.cameraType != CameraType.Game)
                return;
            shadowStatus = $"{text} — {cameraData.camera.name}";
            shadowFrame = Time.frameCount;
        }

        /// <summary>그림자 패스 RenderGraph 데이터.</summary>
        class ShadowPassData
        {
            public TextureHandle shadowMap;
            public MeshletDrawParams[] draws;
            public InstanceUpload upload;
            public MeshletPrepare.Phase prepare;
            public int width, height; // URP 가 만든 섀도맵 크기 (다르면 빈 섀도맵 등 → 그리지 않음)
        }

        /// <summary>
        /// 그림자 캐스터 패스 (AfterRenderingShadows): URP 메인 라이트 섀도 아틀라스(resourceData.mainShadowsTexture)에
        /// 캐스케이드 타일마다 깊이를 쓴다. 슬라이스 = URP 와 같은 공개 API 계산 (MeshletShadows.TryGetCascades).
        /// 드로우 = BuildDraws(Shadow) 템플릿 × 캐스케이드 (viewProj / 컬링 평면 / 바이어스 / 뷰포트만 다름).
        /// </summary>
        sealed class MeshletShadowPass : ScriptableRenderPass
        {
            readonly MeshletRenderer m_Owner;
            readonly string m_Name, m_AdditionalName;
            readonly ProfilingSampler m_AdditionalSampler;
            readonly MeshletShadowCascade[] m_Cascades = new MeshletShadowCascade[MeshletShadows.k_MaxCascades];
            readonly List<MeshletShadowCascade> m_Additional = new List<MeshletShadowCascade>(); // 추가 라이트 (점 / 스폿) 슬라이스
            readonly List<MeshletShadowCascade> m_Used = new List<MeshletShadowCascade>();       // 컬링을 통과한 슬라이스

            public MeshletShadowPass(MeshletRenderer owner)
            {
                m_Owner = owner;
                m_Name = owner.m_SamplerName + " Shadows";
                m_AdditionalName = owner.m_SamplerName + " Additional Shadows";
                profilingSampler = new ProfilingSampler(m_Name);
                m_AdditionalSampler = new ProfilingSampler(m_AdditionalName);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordShadow.Auto();
                var o = m_Owner;
                if (o == null || o.asset == null || !o.hasGpuAsset)
                    return;
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (cameraData.xr.enabled)
                    return; // XR (캐시된 섀도맵 경로 포함) 미지원 — 색 패스와 같음
                var lightData = frameData.Get<UniversalLightData>();
                var shadowData = frameData.Get<UniversalShadowData>();
                bool haveBounds = o.TryGetWorldBounds(out Bounds worldBounds);
                // URP 그림자 컬링의 렌더링 레이어 테스트 (파이프라인이 렌더링 레이어를 쓸 때만): 라이트의 그림자 레이어와 겹치지 않으면 드리우지 않는다
                uint layers = o.effectiveRenderingLayers;
                bool layerTest = UniversalRenderPipeline.asset != null && UniversalRenderPipeline.asset.useRenderingLayers;
                MeshletDrawParams[] templates = null;
                InstanceUpload upload = default;
                bool templatesBuilt = false;
                MeshletDrawParams[] Templates()
                {
                    if (!templatesBuilt)
                    {
                        templatesBuilt = true;
                        templates = o.BuildDraws(cameraData, lightData, MeshletPassKind.Shadow, out upload);
                    }
                    return templates;
                }

                // ---- 메인 라이트 (방향광 캐스케이드) ----
                string status;
                if (!MeshletShadows.TryGetCascades(frameData.Get<UniversalRenderingData>(), cameraData, lightData, shadowData,
                        m_Cascades, out int cascadeCount, out int width, out int height, out Vector3 lightDirection, out string reason))
                    status = "건너뜀: " + reason;
                else if (!resourceData.mainShadowsTexture.IsValid())
                    status = "건너뜀: mainShadowsTexture 없음";
                else
                {
                    // CPU 캐스케이드 컬링 (M3-3): 렌더러 바운드(인스턴스 포함)가 그림자를 드리울 수 없는 캐스케이드는 드로우를 만들지 않는다.
                    // 섀도 거리 밖이면 전부 빠진다. GPU 결과는 같다 (AS 가 어차피 전부 컬링하던 것) — 이벤트·AS 디스패치·Indirect 컬링 CS 절약.
                    m_Used.Clear();
                    for (int c = 0; c < cascadeCount; c++)
                        if ((!layerTest || (m_Cascades[c].shadowLayerMask & layers) != 0) &&
                            (!s_ShadowCascadeCulling || !haveBounds || m_Cascades[c].Overlaps(worldBounds.center, worldBounds.extents.magnitude)))
                            m_Used.Add(m_Cascades[c]);
                    if (m_Used.Count == 0)
                        status = $"캐스케이드 0/{cascadeCount}: 렌더러가 섀도 거리 밖이거나 라이트의 그림자 레이어와 겹치지 않음 (드로우 없음)";
                    else if (Templates() == null)
                        return;
                    else
                    {
                        status = $"캐스케이드 {m_Used.Count}/{cascadeCount} × 드로우 {templates.Length} (아틀라스 {width}×{height})";
                        AddSlicePass(renderGraph, m_Name, profilingSampler, renderPassEvent, resourceData.mainShadowsTexture, templates, upload, m_Used, lightDirection, width, height);
                    }
                }

                // ---- 추가 라이트 (점 / 스폿, 2026-11-27): URP 추가 라이트 섀도 아틀라스의 슬라이스마다 ----
                if (MeshShaderNative.supportsPunctualShadows && resourceData.additionalShadowsTexture.IsValid() &&
                    MeshletShadows.TryGetAdditionalSlices(cameraData, lightData, shadowData, m_Additional, out int addWidth, out int addHeight, out _))
                {
                    m_Used.Clear();
                    foreach (var slice in m_Additional)
                        if ((!layerTest || (slice.shadowLayerMask & layers) != 0) &&
                            (!s_ShadowCascadeCulling || !haveBounds || slice.Overlaps(worldBounds.center, worldBounds.extents.magnitude)))
                            m_Used.Add(slice);
                    if (m_Used.Count > 0 && Templates() != null)
                    {
                        status += $" + 추가 라이트 슬라이스 {m_Used.Count}/{m_Additional.Count} (아틀라스 {addWidth}×{addHeight})";
                        AddSlicePass(renderGraph, m_AdditionalName, m_AdditionalSampler, renderPassEvent, resourceData.additionalShadowsTexture, templates, upload, m_Used,
                            lightDirection, addWidth, addHeight);
                    }
                }
                o.SetShadowStatus(cameraData, status);
            }

            /// <summary>슬라이스 (캐스케이드 / 추가 라이트 타일) × 템플릿 드로우를 한 아틀라스에 그리는 Unsafe 패스.</summary>
            static void AddSlicePass(RenderGraph renderGraph, string name, ProfilingSampler sampler, RenderPassEvent passEvent, TextureHandle shadowMap,
                MeshletDrawParams[] templates, InstanceUpload upload, List<MeshletShadowCascade> slices, Vector3 lightDirection, int width, int height)
            {
                var draws = new MeshletDrawParams[templates.Length * slices.Count];
                for (int u = 0; u < slices.Count; u++)
                {
                    MeshletShadowCascade slice = slices[u];
                    for (int i = 0; i < templates.Length; i++)
                    {
                        MeshletDrawParams p = templates[i];
                        p.constants.viewProj = slice.gpuViewProj;
                        p.drawData.cullPlane0 = slice.plane0;
                        p.drawData.cullPlane1 = slice.plane1;
                        p.drawData.cullPlane2 = slice.plane2;
                        p.drawData.cullPlane3 = slice.plane3;
                        p.drawData.mainLightDir = slice.punctual ? slice.lightPosition : lightDirection;
                        p.drawData.shadowDepthBias = slice.shadowBias.x;
                        p.drawData.shadowNormalBias = slice.shadowBias.y;
                        p.blendState = (uint)Mathf.RoundToInt(slice.slopeBias * MeshletDrawParams.k_ShadowSlopeUnit);
                        p.viewportX = (uint)slice.slice.offsetX;
                        p.viewportY = (uint)slice.slice.offsetY;
                        p.viewportWidth = (uint)slice.slice.resolution;
                        p.viewportHeight = (uint)slice.slice.resolution;
                        if (slice.punctual)
                        {
                            // 점 / 스폿: 빛 방향이 정점마다 다르고 (셰이더가 위치로 계산) 근평면 클램프가 없다. 방향광용 빛 방향 콘 컬링은 끈다
                            p.constants.passFlags |= MeshletConstants.k_PassFlagPunctualShadow;
                            p.constants.passFlags &= ~MeshletConstants.k_PassFlagLightConeCull;
                        }
                        if (slice.flipWinding && p.rasterCull != 0)
                            p.rasterCull = 3 - p.rasterCull; // 손잡이가 반대인 슬라이스 (점 라이트 큐브 면): 단면 캐스터의 컬링 면을 뒤집는다
                        draws[u * templates.Length + i] = p;
                    }
                }

                using (MeshletCpu.AddPass.Auto())
                using (var builder = renderGraph.AddUnsafePass<ShadowPassData>(name, out var passData, sampler))
                {
                    passData.shadowMap = shadowMap;
                    passData.draws = draws;
                    passData.upload = upload;
                    passData.prepare = MeshletPrepare.Join(MeshletPassKind.Shadow, passEvent, draws, upload);
                    passData.width = width;
                    passData.height = height;
                    builder.UseTexture(shadowMap, AccessFlags.ReadWrite); // URP 캐스터가 그린 깊이에 이어서 쓴다
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (ShadowPassData data, UnsafeGraphContext ctx) => ExecuteShadowDraws(data, ctx));
                }
            }

            static void ExecuteShadowDraws(ShadowPassData data, UnsafeGraphContext ctx)
            {
                RTHandle shadow = data.shadowMap;
                if (shadow == null || shadow.rt == null || shadow.rt.width != data.width || shadow.rt.height != data.height)
                    return;
                IntPtr depthBuffer = NativeRenderBuffer(shadow.rt, true);
                if (depthBuffer == IntPtr.Zero)
                    return;
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                MeshletPrepare.Issue(cmd, data.prepare, data.upload);
                for (int i = 0; i < data.draws.Length; i++)
                {
                    var p = data.draws[i];
                    p.colorBuffer = IntPtr.Zero; // 깊이 전용
                    p.depthBuffer = depthBuffer;
                    p.colorSRGB = 0;
                    IntPtr slot = NativeEventRing.Write(p);
                    cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.meshletEventId, slot);
                }
            }
        }

        /// <summary>
        /// 카메라 깊이 텍스처 갱신 (모든 MeshletRenderer 공용, 카메라 렌더당 1회). URP 는 깊이 텍스처(_CameraDepthTexture)를
        /// 깊이 프리패스/프라이밍 때 meshlet 보다 먼저 만들 수 있다 (PC_High: Depth Priming Forced → 2026-11-25 측정에서
        /// meshlet 픽셀 10~13% 가 깊이 텍스처에 없음). 모든 meshlet 색 패스 뒤(가장 늦은 passEvent + 1)에 카메라 깊이를
        /// URP CopyDepthPass 로 다시 복사한다. 이후에 URP 가 직접 복사하면(After Transparents 등) 같은 내용으로 덮어쓰므로 무해.
        /// </summary>
        sealed class MeshletDepthRefreshPass : ScriptableRenderPass
        {
            static MeshletDepthRefreshPass s_Instance;
            static CopyDepthPass s_Copy;
            Camera m_Camera; // 이번 렌더에 이미 넣은 카메라 (endCameraRendering 에서 해제 → 같은 카메라를 다시 그리면 다시 넣는다)

            public static void Enqueue(ScriptableRenderer renderer, Camera camera, RenderPassEvent colorPassEvent)
            {
                if (s_Instance == null)
                {
                    s_Instance = new MeshletDepthRefreshPass();
                    RenderPipelineManager.endCameraRendering += (ctx, cam) =>
                    {
                        if (s_Instance != null && s_Instance.m_Camera == cam)
                            s_Instance.m_Camera = null;
                    };
                }
                var p = s_Instance;
                var evt = (RenderPassEvent)((int)colorPassEvent + 1); // 같은 이벤트의 색 패스들보다 뒤
                if (p.m_Camera != camera)
                {
                    p.m_Camera = camera;
                    p.renderPassEvent = evt;
                    renderer.EnqueuePass(p);
                }
                else if (evt > p.renderPassEvent)
                    p.renderPassEvent = evt; // 정렬은 모든 beginCameraRendering 뒤에 일어나므로 가장 늦은 값이 적용된다
            }

            MeshletDepthRefreshPass()
            {
                profilingSampler = new ProfilingSampler("Meshlet Depth Refresh");
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var cpu = MeshletCpu.RecordOther.Auto();
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return;
                if (!resourceData.cameraDepthTexture.IsValid() || !resourceData.activeDepthTexture.IsValid())
                    return;
                if (s_Copy == null)
                {
                    if (!GraphicsSettings.TryGetRenderPipelineSettings<UniversalRendererResources>(out var resources) || resources.copyDepthPS == null)
                        return;
                    s_Copy = new CopyDepthPass(RenderPassEvent.AfterRenderingOpaques, resources.copyDepthPS);
                }
                // bindAsCameraDepth = false: URP 가 이미 같은 텍스처를 _CameraDepthTexture 로 바인딩했고, 읽는 패스가 없으면 RenderGraph 가 생략
                s_Copy.Render(renderGraph, frameData, resourceData.cameraDepthTexture, resourceData.activeDepthTexture, false, "Meshlet Depth Refresh");
            }
        }

        /// <summary>
        /// URP 내부 모션 데이터 접근. URP 오브젝트 모션 벡터와 정확히 같은 행렬을 쓰기 위해 카메라의
        /// UniversalAdditionalCameraData.motionVectorsPersistentData(internal)를 리플렉션으로 읽는다 (URP 가 RecordRenderGraph 전에
        /// 이번 프레임 값으로 갱신). 멤버가 없으면(URP 버전 변경) 같은 식으로 직접 계산한 카메라별 이력으로 대체.
        /// </summary>
        static class UrpMotion
        {
            const BindingFlags k_Internal = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            static readonly PropertyInfo s_PersistentData = typeof(UniversalAdditionalCameraData).GetProperty("motionVectorsPersistentData", k_Internal);
            static readonly PropertyInfo s_ViewProjection = s_PersistentData?.PropertyType.GetProperty("viewProjection", k_Internal);
            static readonly PropertyInfo s_PrevViewProjection = s_PersistentData?.PropertyType.GetProperty("previousViewProjection", k_Internal);
            static readonly MethodInfo s_IsTaaEnabled = typeof(UniversalCameraData).GetMethod("IsTemporalAAEnabled", k_Internal, null, Type.EmptyTypes, null);
            static readonly MethodInfo s_NoJitterProjection = typeof(UniversalCameraData).GetMethod("GetProjectionMatrixNoJitter", k_Internal, null, new[] { typeof(int) }, null);

            struct History { public int frame; public Matrix4x4 vp, prevVp; }
            static readonly Dictionary<Camera, History> s_Fallback = new Dictionary<Camera, History>();

            public static bool usesUrpData => s_ViewProjection != null && s_PrevViewProjection != null;

            public static void GetViewProjections(UniversalCameraData cameraData, out Matrix4x4 viewProj, out Matrix4x4 prevViewProj)
            {
                Camera camera = cameraData.camera;
                if (usesUrpData && camera.TryGetComponent(out UniversalAdditionalCameraData additional))
                {
                    object data = s_PersistentData.GetValue(additional);
                    if (data != null)
                    {
                        viewProj = (Matrix4x4)s_ViewProjection.GetValue(data);
                        prevViewProj = (Matrix4x4)s_PrevViewProjection.GetValue(data);
                        return;
                    }
                }
                // 대체: URP MotionVectorsPersistentData.Update 와 같은 식, Time.frameCount 마다 한 번
                Matrix4x4 proj = s_NoJitterProjection != null ? (Matrix4x4)s_NoJitterProjection.Invoke(cameraData, new object[] { 0 }) : camera.projectionMatrix;
                Matrix4x4 vp = GL.GetGPUProjectionMatrix(proj, true) * cameraData.GetViewMatrix();
                bool known = s_Fallback.TryGetValue(camera, out History h);
                if (!known || h.frame != Time.frameCount)
                {
                    h.prevVp = known ? h.vp : vp;
                    h.vp = vp;
                    h.frame = Time.frameCount;
                    s_Fallback[camera] = h;
                }
                viewProj = h.vp;
                prevViewProj = h.prevVp;
            }

            /// <summary>URP UniversalCameraData.IsTemporalAAEnabled (TAA 또는 DLSS/STP 등 시간적 업스케일러가 실제로 동작).</summary>
            public static bool IsTemporalAAEnabled(UniversalCameraData cameraData)
            {
                if (s_IsTaaEnabled != null)
                    return (bool)s_IsTaaEnabled.Invoke(cameraData, null);
                return cameraData.antialiasing == AntialiasingMode.TemporalAntiAliasing && cameraData.postProcessEnabled &&
                       cameraData.cameraTargetDescriptor.msaaSamples == 1;
            }

            /// <summary>URP 가 오브젝트 모션 블러 때문에 모션 벡터를 그리는가 (UniversalRenderer.AddRequirementsOfInternalFeatures 와 같은 조건).</summary>
            public static bool IsObjectMotionBlurActive(UniversalCameraData cameraData)
            {
                if (!cameraData.postProcessEnabled || VolumeManager.instance?.stack == null)
                    return false;
                var blur = VolumeManager.instance.stack.GetComponent<MotionBlur>();
                return blur != null && blur.IsActive() && blur.mode.value == MotionBlurMode.CameraAndObjects;
            }
        }

        // ------------------------------------------------------------------
        // 기즈모
        // ------------------------------------------------------------------

        void OnDrawGizmos()
        {
            if (!m_Frozen)
                return;
            // 고정된 컬링 프러스텀
            Gizmos.color = new Color(1f, 0.6f, 0.1f, 0.9f);
            Gizmos.matrix = Matrix4x4.TRS(m_FrozenCameraToWorld.GetColumn(3), m_FrozenCameraToWorld.rotation, Vector3.one);
            Gizmos.DrawFrustum(Vector3.zero, m_FrozenFov, m_FrozenFar, m_FrozenNear, m_FrozenAspect);
            Gizmos.matrix = Matrix4x4.identity;
            float distance = effectiveInstanceCullDistance;
            if (distance > 0f)
                DrawFrozenCullDistanceGizmo(distance);
        }

        /// <summary>
        /// 고정된 인스턴스 거리 컬링 범위 (2026-12-01): 고정한 카메라 위치가 중심, 반지름 = instanceCullDistance 인 구 = GPU 판정과 같은 경계
        /// (인스턴스 바운딩 구가 이 구에 닿거나 안에 있으면 그린다). 바닥면과의 교선은 그리지 않는다 — 판정이 인스턴스 구 중심 높이와 반지름을
        /// 포함하므로 바닥 원 밖의 인스턴스도 그려져 오해를 부른다. 어떤 인스턴스가 잘리는지는 선택 시 인스턴스 기즈모 (거리 밖 = 회색) 로 본다.
        /// </summary>
        void DrawFrozenCullDistanceGizmo(float distance)
        {
            Gizmos.color = new Color(0.3f, 0.75f, 1f, 0.9f);
            Gizmos.DrawWireSphere(m_FrozenCameraPos, distance);
        }

        // 컬링 고정 중 인스턴스 기즈모 색 (선택 시): 그려짐 = 인스턴스 색 (진하게), 거리 밖 = 회색, 프러스텀 밖 = 빨간색 (둘 다 옅게)
        static readonly Color k_DistanceCulledGizmo = new Color(0.5f, 0.5f, 0.5f, 0.15f);
        static readonly Color k_FrustumCulledGizmo = new Color(1f, 0.15f, 0.1f, 0.3f);

        /// <summary>고정된 측면 4 평면 밖인가 (MeshletRender.hlsl SphereInFrustum 과 같은 판정: dot(n, c) + d &lt; −r).</summary>
        bool OutsideFrozenFrustum(Vector3 c, float r)
        {
            static bool Out(Vector4 p, Vector3 c, float r) => p.x * c.x + p.y * c.y + p.z * c.z + p.w < -r;
            return Out(m_FrozenPlane0, c, r) || Out(m_FrozenPlane1, c, r) || Out(m_FrozenPlane2, c, r) || Out(m_FrozenPlane3, c, r);
        }

        void OnDrawGizmosSelected()
        {
            if (asset == null || !asset.isValid)
                return;
            if (instancing != MeshletInstancingMode.Off && drawInstanceGizmos && m_InstanceHandle != 0 && m_InstanceInfo.count > 0)
            {
                // 플러그인 미러의 슬롯 순서 (= GPU 버퍼, InstanceId 뷰 색과 같은 인덱스). 숨긴 인스턴스는 그리지 않는다
                int n = Mathf.Min((int)m_InstanceInfo.count, gizmoLimit);
                if (m_GizmoInstances.Length < n)
                    m_GizmoInstances = new MeshletInstance[n];
                n = MeshShaderNative.ReadInstances(m_InstanceHandle, 0, m_GizmoInstances.AsSpan(0, n));
                // 컬링 고정 중: GPU 와 같은 순서 / 규칙으로 인스턴스 컬링 결과를 색으로 — 거리 밖 (고정 위치에서 인스턴스 구의 가장 가까운 점까지
                // > 거리) = 회색, 그 다음 고정 프러스텀 측면 4 평면 밖 = 빨간색, 나머지 (그려짐) = 인스턴스 색을 진하게. HiZ 는 고정 중 꺼져 있다
                float cullDistance = m_Frozen ? effectiveInstanceCullDistance : 0f;
                bool frustumTest = m_Frozen && frustumCulling;
                Vector3 ls = transform.lossyScale;
                float rendererMaxScale = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                for (int i = 0; i < n; i++)
                {
                    if (m_GizmoInstances[i].hidden)
                        continue;
                    Matrix4x4 m = transform.localToWorldMatrix * m_GizmoInstances[i].matrix;
                    Color c = MeshletDebugColors.Hash((uint)i ^ 0x5BD1E995u); // MeshletRender.hlsl MODE_INSTANCE
                    c.a = m_Frozen ? 0.85f : 0.5f;
                    if (cullDistance > 0f || frustumTest)
                    {
                        Vector3 center = m.MultiplyPoint3x4(m_AssetSphere);
                        float radius = m_AssetSphere.w * m_GizmoInstances[i].maxScale * rendererMaxScale;
                        if (cullDistance > 0f && Vector3.Distance(center, m_FrozenCameraPos) - radius > cullDistance)
                            c = k_DistanceCulledGizmo;
                        else if (frustumTest && OutsideFrozenFrustum(center, radius))
                            c = k_FrustumCulledGizmo;
                    }
                    Gizmos.matrix = m;
                    Gizmos.color = c;
                    Gizmos.DrawWireSphere(m_AssetSphere, m_AssetSphere.w);
                }
            }
            Gizmos.matrix = transform.localToWorldMatrix;
            int count = Mathf.Min(asset.meshletCount, gizmoLimit);

            if (drawBoundsGizmos)
            {
                for (int i = 0; i < count; i++)
                {
                    int sub = asset.SubmeshOf(i);
                    if (!IsSubmeshVisible(sub) || !asset.IsBaseMeshlet(i))
                        continue;
                    Color c = debugMode == MeshletDebugMode.SubmeshId ? MeshletDebugColors.Submesh((uint)sub) : MeshletDebugColors.Hash((uint)i);
                    c.a = 0.6f;
                    Gizmos.color = c;
                    Gizmos.DrawWireSphere(asset.bounds[i].center, asset.bounds[i].radius);
                }
            }
            if (drawConeGizmos)
            {
                for (int i = 0; i < count; i++)
                {
                    MeshletBounds b = asset.bounds[i];
                    if (b.coneCutoff >= 1f || !IsSubmeshVisible(asset.SubmeshOf(i)) || !asset.IsBaseMeshlet(i))
                        continue;
                    Gizmos.color = MeshletDebugColors.Heat(1f - b.coneCutoff);
                    Gizmos.DrawLine(b.center, b.center + b.coneAxis * b.radius);
                }
            }
            if (drawSelectedMeshletGizmo && asset.meshletCount > 0)
            {
                int m = Mathf.Clamp(selectedMeshlet, 0, asset.meshletCount - 1);
                MeshletDesc d = asset.meshlets[m];
                Gizmos.color = Color.yellow;
                for (int t = 0; t < d.triangleCount; t++)
                {
                    asset.GetTriangle(m, t, out int a, out int b, out int c);
                    Vector3 pa = asset.vertices[a].position, pb = asset.vertices[b].position, pc = asset.vertices[c].position;
                    Gizmos.DrawLine(pa, pb);
                    Gizmos.DrawLine(pb, pc);
                    Gizmos.DrawLine(pc, pa);
                }
                MeshletBounds bb = asset.bounds[m];
                Gizmos.color = new Color(1f, 1f, 0f, 0.5f);
                Gizmos.DrawWireSphere(bb.center, bb.radius);
                if (bb.coneCutoff < 1f)
                {
                    Gizmos.color = Color.cyan;
                    Gizmos.DrawLine(bb.coneApex, bb.coneApex + bb.coneAxis * bb.radius * 1.5f);
                }
            }
            Gizmos.matrix = Matrix4x4.identity;
        }
    }
}
