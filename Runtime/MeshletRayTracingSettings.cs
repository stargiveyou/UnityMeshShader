// Meshlet 레이트레이싱 그림자의 전역 설정을 씬에 저장해 두는 컴포넌트 (2026-11-30).
// MeshletRayTracing 의 설정은 정적 필드라 도메인 리로드 / 재시작 때 기본값으로 돌아간다. 이 컴포넌트를 씬의 아무 오브젝트에 하나 두면
// 켜질 때 / 값을 바꿀 때 정적 필드에 써 넣고, 꺼질 때 기본값으로 되돌린다 (여러 개면 마지막에 켜진 것이 이긴다).
// 그림자 텍스처는 카메라마다 하나라 렌더러별 설정이 아니다 — 렌더러 쪽 스위치는 MeshletRenderer.rayTracing 하나.

using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    [ExecuteAlways, DisallowMultipleComponent]
    [AddComponentMenu("Rendering/Meshlet Ray Tracing Settings")]
    public sealed class MeshletRayTracingSettings : MonoBehaviour
    {
        [Header("Soft Shadows")]
        [Tooltip("메인 라이트의 각지름 (도). 0 = 하드 섀도 (픽셀당 레이 1개, 디노이즈 없음). 클수록 반그림자가 넓다 (가리개에서 멀수록 넓어진다). 태양 ≈ 0.53")]
        [Range(0f, 10f)] public float lightAngularDiameter = MeshletRayTracing.k_DefaultAngularDiameter;
        [Tooltip("소프트 섀도의 픽셀당 레이 수. 디노이즈를 켜면 1 로 충분하다 (레이 비용이 그만큼 는다)")]
        [Range(1, 16)] public int samplesPerPixel = 1;
        [Tooltip("편집 모드 (플레이 중이 아닐 때) 의 픽셀당 레이 수 최솟값. 편집 모드의 뷰는 바뀔 때만 한 번 그려 시간 누적이 쌓이지 않으므로 " +
                 "그 한 프레임의 노이즈를 레이 수로 줄인다. 플레이 모드 / 플레이어에는 영향 없음")]
        [Range(1, 16)] public int editModeSamples = MeshletRayTracing.k_DefaultEditModeSamples;

        [Header("Denoise")]
        [Tooltip("소프트 섀도 디노이즈: 시간 누적 + 공간 필터. 끄면 레이 결과 그대로 (노이즈)")]
        public bool denoise = true;
        [Tooltip("지난 프레임의 결과를 깊이로 다시 투영해 섞는다. 끄면 프레임마다 같은 표본 무늬 + 공간 필터만 (어른거리지 않지만 무늬가 조금 남는다)")]
        public bool temporalAccumulation = true;
        [Tooltip("시간 누적의 다시 투영에 모션 벡터를 쓴다 (Game 카메라): 움직이는 물체의 표면에서도 지난 프레임의 누적을 이어 쓴다.\n" +
                 "켜면 URP 모션 벡터 패스가 TAA 없는 카메라에서도 돌고, rayTracing 을 켠 MeshletRenderer 가운데 움직이는 것은 모션 벡터 패스를 " +
                 "깊이 프리패스 바로 뒤에 그린다 (Motion Vectors 가 Off 가 아닐 때)")]
        public bool motionVectorReprojection = true;
        [Tooltip("시간 누적의 최대 프레임 수. 클수록 매끈하고, 그림자가 움직일 때 늦게 따라온다")]
        [Range(1, 64)] public int maxHistoryFrames = MeshletRayTracing.k_DefaultHistoryFrames;
        [Tooltip("공간 필터 (5×5 à-trous) 반복 수. 간격 1, 2, 4 … (3 = 반경 약 14 픽셀). 0 = 공간 필터 없음")]
        [Range(0, 5)] public int filterIterations = MeshletRayTracing.k_DefaultFilterIterations;

        [Header("Casters / Receivers")]
        [Tooltip("씬의 일반 렌더러 (MeshRenderer 등) 도 가속 구조에 넣는다 — meshlet 이 그 그림자를 받는다. 끄면 meshlet 끼리만")]
        public bool includeSceneRenderers = true;
        [Tooltip("URP 의 불투명 렌더러 (MeshRenderer 등) 도 레이트레이싱 그림자를 받는다 (URP Screen Space Shadows 와 같은 경로, 투명은 섀도맵 그대로).\n" +
                 "rayTracing 을 켠 MeshletRenderer 가 하나라도 있는 동안 Game / Scene 카메라에 적용된다. Include Scene Renderers 가 켜져 있어야 한다.\n" +
                 "플레이어 빌드: 파이프라인 에셋의 Renderer List 에 든 렌더러 하나에 URP Screen Space Shadows 기능이 켜져 있어야 한다 (없으면 URP 가 필요한 " +
                 "셰이더 변형을 빌드에서 지운다 — 그때는 경고를 남기고 걸지 않는다). 카메라가 쓰는 렌더러에 켜도 된다")]
        public bool sceneReceivers;

        [Header("Additional Lights")]
        [Tooltip("추가 라이트 (점 / 스폿) 의 그림자도 레이트레이싱으로 받는다 (rayTracing 을 켠 MeshletRenderer 만 — URP 렌더러는 섀도맵 그대로).\n" +
                 "레이 1 개의 하드 섀도")]
        public bool additionalLights = true;
        [Tooltip("레이트레이싱 그림자를 받는 추가 라이트 수. 그림자를 드리우는 라이트 가운데 카메라에 가까운 것부터, 나머지는 섀도맵")]
        [Range(0, MeshletRayTracing.k_MaxAdditionalLights)] public int maxAdditionalLights = MeshletRayTracing.k_MaxAdditionalLights;

        [Header("Bias")]
        [Tooltip("레이 시작점 바이어스: 그 픽셀의 월드 크기 × 이 값 (LOD 화면 오차 τ 보다 약간 크게)")]
        [Min(0f)] public float shadowBiasPixels = 2f;
        [Tooltip("레이 시작점 바이어스 최솟값 (월드 단위)")]
        [Min(0f)] public float shadowBiasMin = 0.002f;

        static MeshletRayTracingSettings s_Active;

        void OnEnable()
        {
            s_Active = this;
            Apply();
        }

        void OnValidate()
        {
            if (isActiveAndEnabled && (s_Active == null || s_Active == this))
            {
                s_Active = this;
                Apply();
            }
        }

        void OnDisable()
        {
            if (s_Active != this)
                return;
            s_Active = null;
            ResetToDefaults();
        }

        /// <summary>이 컴포넌트의 값을 MeshletRayTracing 정적 필드에 쓴다 (스크립트로 값을 바꾼 뒤 부른다).</summary>
        public void Apply()
        {
            MeshletRayTracing.lightAngularDiameter = lightAngularDiameter;
            MeshletRayTracing.samplesPerPixel = samplesPerPixel;
            MeshletRayTracing.editModeSamples = editModeSamples;
            MeshletRayTracing.denoise = denoise;
            MeshletRayTracing.temporalAccumulation = temporalAccumulation;
            MeshletRayTracing.maxHistoryFrames = maxHistoryFrames;
            MeshletRayTracing.motionVectorReprojection = motionVectorReprojection;
            MeshletRayTracing.filterIterations = filterIterations;
            MeshletRayTracing.additionalLights = additionalLights;
            MeshletRayTracing.maxAdditionalLights = maxAdditionalLights;
            MeshletRayTracing.includeSceneRenderers = includeSceneRenderers;
            MeshletRayTracing.sceneReceivers = sceneReceivers;
            MeshletRayTracing.shadowBiasPixels = shadowBiasPixels;
            MeshletRayTracing.shadowBiasMin = shadowBiasMin;
        }

        /// <summary>MeshletRayTracing 정적 필드를 기본값으로 (설정 컴포넌트가 없을 때의 값).</summary>
        public static void ResetToDefaults()
        {
            MeshletRayTracing.lightAngularDiameter = MeshletRayTracing.k_DefaultAngularDiameter;
            MeshletRayTracing.samplesPerPixel = 1;
            MeshletRayTracing.editModeSamples = MeshletRayTracing.k_DefaultEditModeSamples;
            MeshletRayTracing.denoise = true;
            MeshletRayTracing.temporalAccumulation = true;
            MeshletRayTracing.maxHistoryFrames = MeshletRayTracing.k_DefaultHistoryFrames;
            MeshletRayTracing.motionVectorReprojection = true;
            MeshletRayTracing.filterIterations = MeshletRayTracing.k_DefaultFilterIterations;
            MeshletRayTracing.additionalLights = true;
            MeshletRayTracing.maxAdditionalLights = MeshletRayTracing.k_MaxAdditionalLights;
            MeshletRayTracing.includeSceneRenderers = true;
            MeshletRayTracing.sceneReceivers = false;
            MeshletRayTracing.shadowBiasPixels = 2f;
            MeshletRayTracing.shadowBiasMin = 0.002f;
        }
    }
}
