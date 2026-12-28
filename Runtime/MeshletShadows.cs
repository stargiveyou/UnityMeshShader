// URP 메인 라이트(방향광) 섀도 캐스케이드를 URP 17.6 과 같은 공개 API 로 다시 계산한다 (MeshletRenderer 그림자 패스용).
//
// URP 는 ShadowCulling.CullShadowCasters 에서 캐스케이드마다 ShadowUtils.ExtractDirectionalLightMatrix 를 호출해
// UniversalShadowData.visibleLightsShadowCullingInfos(internal) 에 저장하고, MainLightShadowCasterPass 가 그 슬라이스로 캐스터를 그린다.
// 같은 함수를 같은 입력으로 호출하면 같은 슬라이스가 나온다. internal 입력 3개는 공개 필드에서 같은 식으로 계산한다
// (UniversalRenderPipeline.cs: mainLightShadowResolution / mainLightRenderTargetWidth / mainLightRenderTargetHeight).
// URP 가 빈 섀도맵(1×1 기본 텍스처)을 쓰는 경우(MainLightShadowCasterPass.Setup)는 false 를 돌려 그리지 않는다.
// 그림자 받기 (M3-2): TryGetReceiver 가 URP MainLightShadowCasterPass.SetupMainLightShadowReceiverConstants 와 같은 수신 상수를 만든다
// (internal 함수 GetScaleAndBiasForLinearDistanceFade / SoftShadowQualityToShaderProperty 는 같은 식으로 옮김, 파이프라인 소프트 섀도
// 품질만 리플렉션 — 없으면 URP 기본값 Medium).
// 자세한 조사: Docs/CG-DEV-Study/Meshlet/dev-plan-3-shadows.md

using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>캐스케이드 하나 (URP ShadowSliceData + 이 플러그인이 쓰는 파생 값).</summary>
    public struct MeshletShadowCascade
    {
        public ShadowSliceData slice;      // URP 와 같은 값 (view / projection(GL 규약) / splitData / offset / resolution / shadowTransform)
        public Matrix4x4 gpuViewProj;      // GL.GetGPUProjectionMatrix(projection, true) * view — Unity 가 렌더 텍스처에 그릴 때 쓰는 값
        public Vector4 plane0, plane1, plane2, plane3; // 컬링 평면, xyz·p + w >= 0 이면 안쪽. TryGetCascades / TryGetAdditionalSlices 는 슬라이스의 측면
                                                       // (좌, 우, 아래, 위), 메인 라이트를 그릴 때는 MeshletShadowCulling 이 고른 4 개
        public Vector4 farPlane;           // 슬라이스 먼 평면 (빛에서 가장 먼 쪽). 근평면은 쓰지 않는다 (빛 쪽 캐스터는 근평면에 붙여 그림)
        public Vector4 shadowBias;         // URP _ShadowBias (x 깊이, y 노멀 — 월드 단위)
        public float slopeBias;            // 하드웨어 경사 바이어스 (URP 17.7+ 는 라이트마다, 2026-12-23). 0 = 예전 고정값 2.5
        // ---- 추가 라이트 (점 / 스폿) 슬라이스 (2026-11-27, TryGetAdditionalSlices) ----
        public bool punctual;              // 점 / 스폿 라이트 (원근 슬라이스, 빛 방향 = 라이트 위치 − 정점, 근평면 클램프 없음)
        public Vector3 lightPosition;      // URP _LightPosition
        public bool flipWinding;           // 슬라이스 viewProj 의 손잡이가 카메라 렌더와 반대 (점 라이트 큐브 면) → 단면 캐스터의 컬링 면을 뒤집는다
        public uint shadowLayerMask;       // 이 라이트가 그림자를 드리우게 하는 렌더링 레이어 (URP 그림자 컬링의 레이어 테스트)

        /// <summary>
        /// 월드 구가 이 캐스케이드에 그림자를 드리울 수 있는가 (CPU 렌더러 단위 컬링, 2026-11-26 M3-3).
        /// plane0..3 + 먼 평면 밖이면 false. 근평면 밖(빛 쪽)은 셰이더가 근평면에 붙여 그리므로 안쪽으로 본다.
        /// </summary>
        public bool Overlaps(Vector3 center, float radius)
        {
            return Inside(plane0) && Inside(plane1) && Inside(plane2) && Inside(plane3) && Inside(farPlane);
            bool Inside(Vector4 p) => p.x * center.x + p.y * center.y + p.z * center.z + p.w >= -radius;
        }
    }

    public static class MeshletShadows
    {
        /// <summary>
        /// 전역 스위치 (기본 켬): 메인 라이트 캐스케이드마다 화면에 보이는 곳에 그림자를 드리울 수 있는 캐스터만 그린다 (MeshletShadowCulling.cs). 화면은 끈 것과
        /// 같다. 직접 만든 패스가 섀도맵을 화면 밖의 점이나 URP 보다 넓은 필터로 읽으면 끈다.
        /// </summary>
        public static bool receiverCulling = true;

        /// <summary>마지막으로 그린 카메라에서 receiverCulling 을 쓰지 못한 이유 (null = 썼다). 진단용.</summary>
        public static string receiverCullingSkipped { get; internal set; }

        // 경사 바이어스 (URP 17.7+, 2026-12-23): Depth Bias Mode 가 Slope Scale 이면 URP 캐스터는 라이트의 바이어스와 소프트 섀도 커널 크기로 구한 값을 쓴다.
        // 17.6 이하에는 함수가 없고 항상 2.5 다 (0 을 돌려주면 플러그인이 2.5 를 쓴다)
        delegate float SlopeBiasFunction(ref VisibleLight light, UniversalShadowData shadowData, int visibleLightIndex);
        static readonly SlopeBiasFunction s_SlopeBias = CreateSlopeBiasFunction();

        static SlopeBiasFunction CreateSlopeBiasFunction()
        {
            var method = typeof(ShadowUtils).GetMethod("GetSlopeScaleDepthBias", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(VisibleLight).MakeByRefType(), typeof(UniversalShadowData), typeof(int) }, null);
            return method != null && method.ReturnType == typeof(float)
                ? (SlopeBiasFunction)Delegate.CreateDelegate(typeof(SlopeBiasFunction), method) : null;
        }

        /// <summary>경사 바이어스 설정이 없는 URP 이거나, 있으면 그 값을 구할 수 있다 (MeshletUrpReflection 의 경고용).</summary>
        internal static bool canReadSlopeBias => s_SlopeBias != null ||
            typeof(ShadowUtils).Assembly.GetType("UnityEngine.Rendering.Universal.ShadowDepthBiasMode") == null;

        static float SlopeBias(ref VisibleLight light, UniversalShadowData shadowData, int visibleLightIndex) =>
            s_SlopeBias != null ? s_SlopeBias(ref light, shadowData, visibleLightIndex) : 0f;

        public const int k_MaxCascades = 4;
        static readonly Plane[] s_Planes = new Plane[6];

        /// <summary>
        /// 이번 카메라에서 URP 가 실제 메인 라이트 섀도맵을 그리면 캐스케이드를 채우고 true.
        /// atlasWidth/Height = 섀도맵 렌더 타깃 크기 (캐스케이드 2개면 높이 절반), lightDirection = URP _LightDirection (빛을 향함).
        /// </summary>
        public static bool TryGetCascades(UniversalRenderingData renderingData, UniversalCameraData cameraData, UniversalLightData lightData,
            UniversalShadowData shadowData, MeshletShadowCascade[] cascades, out int cascadeCount, out int atlasWidth, out int atlasHeight,
            out Vector3 lightDirection, out string reason)
        {
            using var cpu = MeshletCpu.Shadows.Auto();
            cascadeCount = atlasWidth = atlasHeight = 0;
            lightDirection = Vector3.up;
            if (renderingData == null || cameraData == null || lightData == null || shadowData == null)
            {
                reason = "프레임 데이터 없음";
                return false;
            }
            if (!shadowData.supportsMainLightShadows)
            {
                reason = "URP 메인 라이트 그림자 꺼짐 (에셋/카메라 설정)";
                return false;
            }
            int lightIndex = lightData.mainLightIndex;
            if (lightIndex < 0 || lightIndex >= lightData.visibleLights.Length)
            {
                reason = "메인 라이트 없음";
                return false;
            }
            Camera camera = cameraData.camera;
            if (camera.targetTexture != null && camera.targetTexture.format == RenderTextureFormat.Depth)
            {
                reason = "깊이 전용 카메라";
                return false;
            }
            if (CoreUtils.IsSceneLightingDisabled(camera))
            {
                reason = "Scene 뷰 조명 꺼짐";
                return false;
            }
            VisibleLight visibleLight = lightData.visibleLights[lightIndex];
            Light light = visibleLight.light;
            if (light == null || light.shadows == LightShadows.None)
            {
                reason = "메인 라이트 그림자 None";
                return false;
            }
            if (visibleLight.lightType != LightType.Directional)
            {
                reason = "메인 라이트가 방향광이 아님";
                return false;
            }
            CullingResults cullResults = renderingData.cullResults;
            if (!cullResults.GetShadowCasterBounds(lightIndex, out _))
            {
                reason = "URP 섀도 캐스터가 없음 → URP 가 빈 섀도맵 사용 (meshlet 만 있는 장면의 한계)";
                return false;
            }

            int count = Mathf.Clamp(shadowData.mainLightShadowCascadesCount, 1, k_MaxCascades);
            int width = shadowData.mainLightShadowmapWidth;
            int height = count == 2 ? shadowData.mainLightShadowmapHeight >> 1 : shadowData.mainLightShadowmapHeight;
            int resolution = ShadowUtils.GetMaxTileResolutionInAtlas(shadowData.mainLightShadowmapWidth, shadowData.mainLightShadowmapHeight, count);
            for (int c = 0; c < count; c++)
            {
                if (!ShadowUtils.ExtractDirectionalLightMatrix(ref cullResults, shadowData, lightIndex, c, width, height, resolution,
                        light.shadowNearPlane, out _, out ShadowSliceData slice))
                {
                    reason = $"캐스케이드 {c} 슬라이스 무효 (URP 도 빈 섀도맵)";
                    return false;
                }
                GeometryUtility.CalculateFrustumPlanes(slice.projectionMatrix * slice.viewMatrix, s_Planes);
                cascades[c] = new MeshletShadowCascade
                {
                    slice = slice,
                    gpuViewProj = GL.GetGPUProjectionMatrix(slice.projectionMatrix, true) * slice.viewMatrix,
                    plane0 = ToVector(s_Planes[0]),
                    plane1 = ToVector(s_Planes[1]),
                    plane2 = ToVector(s_Planes[2]),
                    plane3 = ToVector(s_Planes[3]),
                    farPlane = ToVector(s_Planes[5]),
                    shadowBias = ShadowUtils.GetShadowBias(ref visibleLight, lightIndex, shadowData, slice.projectionMatrix, slice.resolution),
                    slopeBias = SlopeBias(ref visibleLight, shadowData, lightIndex),
                    shadowLayerMask = (uint)light.renderingLayerMask,
                };
            }
            // URP ShadowUtils.SetupShadowCasterConstantBuffer 와 같은 값 (정규화하지 않음)
            lightDirection = -(Vector3)visibleLight.localToWorldMatrix.GetColumn(2);
            cascadeCount = count;
            atlasWidth = width;
            atlasHeight = height;
            reason = null;
            return true;
        }

        static Vector4 ToVector(Plane p) => new Vector4(p.normal.x, p.normal.y, p.normal.z, p.distance);

        // ------------------------------------------------------------------
        // 추가 라이트 (점 / 스폿) 섀도 슬라이스 (2026-11-27)
        // ------------------------------------------------------------------
        // URP AdditionalLightsShadowCasterPass 는 아틀라스 배치 (UniversalShadowData.shadowAtlasLayout, internal) 와 라이트별 슬라이스
        // (visibleLightsShadowCullingInfos, internal) 로 m_AdditionalLightsShadowSlices 를 채운 뒤 그 슬라이스로 캐스터를 그린다.
        // 공개 API 로 같은 배치를 다시 계산할 수 없어 (요청 정렬 / 축소 / 빼기가 모두 internal) 패스의 private 필드를 리플렉션으로 읽는다.
        // 패스 Setup 은 그림자 패스들 기록 전에 끝나므로 AfterRenderingShadows 의 RecordRenderGraph 에서는 이번 카메라 값이다.
        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        // 패스 위치: URP 17.6 = UniversalRenderer.m_AdditionalLightsShadowCasterPass. URP 17.7+ (Unity 6.7 / 7, 2026-12-23) 는 카메라 스택 순번별
        // ShadowPassGroup 으로 옮겼고, 이번 카메라의 묶음을 UniversalShadowData.shadowPassGroup 에 넣는다.
        static readonly FieldInfo s_AdditionalPass = typeof(UniversalRenderer).GetField("m_AdditionalLightsShadowCasterPass", k_Any);
        static readonly FieldInfo s_ShadowPassGroup = typeof(UniversalShadowData).GetField("shadowPassGroup", k_Any);
        static readonly PropertyInfo s_GroupAdditionalPass = s_ShadowPassGroup?.FieldType.GetProperty("additionalLightShadowmapPass", k_Any);
        static FieldInfo s_AddSlices, s_AddSliceToLight, s_AddLightToVisible, s_AddShadowParams, s_AddEmpty, s_AddMode, s_AddWidth, s_AddHeight;

        static object GetAdditionalPass(UniversalRenderer renderer, UniversalShadowData shadowData)
        {
            if (s_AdditionalPass != null)
                return s_AdditionalPass.GetValue(renderer);
            object group = s_ShadowPassGroup?.GetValue(shadowData);
            return group != null ? s_GroupAdditionalPass?.GetValue(group) : null;
        }
        static bool s_AddFieldsResolved;
        static float s_ReferenceHandedness;

        /// <summary>
        /// 카메라 렌더 (렌더 텍스처에 그리는 Unity 표준 뷰 · 투영) 의 GPU viewProj 행렬식 부호. 슬라이스의 부호가 이와 다르면 화면에서의
        /// 삼각형 감김 방향이 반대다 — Unity 는 뷰 행렬의 손잡이를 컬링 상태에 반영하지 않으므로 (투영 뒤집힘 / 오브젝트 음수 스케일만)
        /// URP 캐스터도 그 슬라이스에서는 반대 면이 컬링된다. URP 는 점 라이트 큐브 면의 뷰 행렬 y 행을 뒤집는다 (ExtractPointLightMatrix).
        /// </summary>
        static float referenceHandedness
        {
            get
            {
                if (s_ReferenceHandedness == 0f)
                {
                    Matrix4x4 vp = GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(60f, 1f, 0.1f, 100f), true) * Matrix4x4.Scale(new Vector3(1f, 1f, -1f));
                    s_ReferenceHandedness = Mathf.Sign(vp.determinant);
                }
                return s_ReferenceHandedness;
            }
        }

        static bool ResolveAdditionalFields(Type passType)
        {
            if (!s_AddFieldsResolved)
            {
                s_AddFieldsResolved = true;
                s_AddSlices = passType.GetField("m_AdditionalLightsShadowSlices", k_Any);
                s_AddSliceToLight = passType.GetField("m_ShadowSliceToAdditionalLightIndex", k_Any);
                s_AddLightToVisible = passType.GetField("m_AdditionalLightIndexToVisibleLightIndex", k_Any);
                s_AddShadowParams = passType.GetField("m_AdditionalLightIndexToShadowParams", k_Any);
                s_AddEmpty = passType.GetField("m_CreateEmptyShadowmap", k_Any);
                s_AddMode = passType.GetField("m_ShadowPassMode", k_Any); // URP 17.7+: m_CreateEmptyShadowmap 대신 (DrawGeometry / ReuseCachedAtlas / Empty)
                s_AddWidth = passType.GetField("renderTargetWidth", k_Any) ?? passType.GetField("m_RenderTargetWidth", k_Any); // 뒤의 것 = Unity 7 이름
                s_AddHeight = passType.GetField("renderTargetHeight", k_Any) ?? passType.GetField("m_RenderTargetHeight", k_Any);
            }
            return s_AddSlices != null && s_AddSliceToLight != null && s_AddLightToVisible != null && s_AddShadowParams != null &&
                   (s_AddEmpty != null || s_AddMode != null) && s_AddWidth != null && s_AddHeight != null;
        }

        /// <summary>추가 라이트 섀도 슬라이스를 읽는 데 필요한 URP 멤버가 모두 있는가 (MeshletUrpReflection 점검).</summary>
        internal static bool canReadAdditionalSlices =>
            (s_AdditionalPass != null || s_GroupAdditionalPass != null) &&
            ResolveAdditionalFields(typeof(UnityEngine.Rendering.Universal.Internal.AdditionalLightsShadowCasterPass));

        /// <summary>
        /// 이번 카메라에서 URP 가 그리는 추가 라이트 섀도 슬라이스 (스폿 1개 / 점 6개씩, 아틀라스 타일) 를 채운다. 없으면 false.
        /// atlasWidth/Height = URP 가 만든 아틀라스 크기 (렌더 텍스처가 이 크기여야 한다 — 빈 1×1 섀도맵이면 그리지 않음).
        /// 슬라이스: gpuViewProj, 측면 4 평면 + 먼 평면, URP _ShadowBias, 라이트 위치, 감김 방향, 라이트의 그림자 렌더링 레이어.
        /// </summary>
        public static bool TryGetAdditionalSlices(UniversalCameraData cameraData, UniversalLightData lightData, UniversalShadowData shadowData,
            System.Collections.Generic.List<MeshletShadowCascade> slices, out int atlasWidth, out int atlasHeight, out string reason)
        {
            slices.Clear();
            atlasWidth = atlasHeight = 0;
            if (cameraData == null || lightData == null || shadowData == null)
            {
                reason = "프레임 데이터 없음";
                return false;
            }
            if (!shadowData.supportsAdditionalLightShadows)
            {
                reason = "URP 추가 라이트 그림자 꺼짐 (에셋/카메라 설정)";
                return false;
            }
            if (cameraData.renderer is not UniversalRenderer renderer || GetAdditionalPass(renderer, shadowData) is not object pass)
            {
                reason = "URP 추가 라이트 섀도 패스를 찾을 수 없음 (URP 버전)";
                return false;
            }
            if (!ResolveAdditionalFields(pass.GetType()))
            {
                reason = "URP 추가 라이트 섀도 패스의 필드를 읽을 수 없음 (URP 버전)";
                return false;
            }
            string mode = s_AddMode?.GetValue(pass)?.ToString();
            if (mode == "ReuseCachedAtlas")
            {
                reason = "URP 가 앞 카메라 패스의 추가 라이트 섀도 아틀라스를 다시 씀 (XR 쿼드 뷰 — 지원 안 함)";
                return false;
            }
            if (mode == "Empty" || (s_AddEmpty != null && (bool)s_AddEmpty.GetValue(pass)))
            {
                reason = "URP 가 빈 추가 라이트 섀도맵 사용 (그림자 라이트 / 캐스터 없음)";
                return false;
            }
            var urpSlices = s_AddSlices.GetValue(pass) as ShadowSliceData[];
            var sliceToLight = s_AddSliceToLight.GetValue(pass) as System.Collections.Generic.List<short>;
            var lightToVisible = s_AddLightToVisible.GetValue(pass) as short[];
            var shadowParams = s_AddShadowParams.GetValue(pass) as Vector4[];
            if (urpSlices == null || sliceToLight == null || lightToVisible == null || shadowParams == null)
            {
                reason = "URP 추가 라이트 슬라이스 없음";
                return false;
            }
            var visibleLights = lightData.visibleLights;
            for (int g = 0; g < sliceToLight.Count && g < urpSlices.Length; g++)
            {
                int additionalIndex = sliceToLight[g];
                if (additionalIndex < 0 || additionalIndex >= shadowParams.Length || additionalIndex >= lightToVisible.Length)
                    continue;
                // URP RenderAdditionalShadowmapAtlas 와 같은 조건: 강도 0 / 슬라이스 없음 (-1) 은 그리지 않는다
                Vector4 sp = shadowParams[additionalIndex];
                if (Mathf.Abs(sp.x) < 1e-6f || Mathf.Abs(sp.w + 1f) < 1e-6f)
                    continue;
                int visibleIndex = lightToVisible[additionalIndex];
                if (visibleIndex < 0 || visibleIndex >= visibleLights.Length)
                    continue;
                VisibleLight visibleLight = visibleLights[visibleIndex];
                Light light = visibleLight.light;
                if (light == null)
                    continue;
                ShadowSliceData slice = urpSlices[g];
                if (slice.resolution <= 0)
                    continue;
                GeometryUtility.CalculateFrustumPlanes(slice.projectionMatrix * slice.viewMatrix, s_Planes);
                Matrix4x4 gpuViewProj = GL.GetGPUProjectionMatrix(slice.projectionMatrix, true) * slice.viewMatrix;
                slices.Add(new MeshletShadowCascade
                {
                    slice = slice,
                    gpuViewProj = gpuViewProj,
                    plane0 = ToVector(s_Planes[0]),
                    plane1 = ToVector(s_Planes[1]),
                    plane2 = ToVector(s_Planes[2]),
                    plane3 = ToVector(s_Planes[3]),
                    farPlane = ToVector(s_Planes[5]),
                    shadowBias = ShadowUtils.GetShadowBias(ref visibleLight, visibleIndex, shadowData, slice.projectionMatrix, slice.resolution),
                    slopeBias = SlopeBias(ref visibleLight, shadowData, visibleIndex),
                    punctual = true,
                    lightPosition = visibleLight.localToWorldMatrix.GetColumn(3),
                    flipWinding = Mathf.Sign(gpuViewProj.determinant) != referenceHandedness,
                    shadowLayerMask = (uint)light.renderingLayerMask,
                });
            }
            atlasWidth = (int)s_AddWidth.GetValue(pass);
            atlasHeight = (int)s_AddHeight.GetValue(pass);
            if (slices.Count == 0)
            {
                reason = "그릴 추가 라이트 슬라이스 없음";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>
        /// 그림자 받기 상수 (URP SetupMainLightShadowReceiverConstants 와 같은 값). URP 가 실제 섀도맵을 그리는 카메라에서만 true.
        /// receiver.shadowMap 은 비워 둔다 (렌더 함수에서 섀도맵 렌더 버퍼로 채움). atlasWidth/Height = 섀도맵이 이 크기여야 한다.
        /// </summary>
        public static bool TryGetReceiver(UniversalRenderingData renderingData, UniversalCameraData cameraData, UniversalLightData lightData,
            UniversalShadowData shadowData, MeshletShadowCascade[] cascades, out MeshletShadowReceiver receiver, out int atlasWidth, out int atlasHeight,
            out string reason)
        {
            receiver = default;
            if (!TryGetCascades(renderingData, cameraData, lightData, shadowData, cascades, out int count, out atlasWidth, out atlasHeight, out _, out reason))
                return false;
            BuildReceiver(cameraData, lightData, shadowData, cascades, count, atlasWidth, atlasHeight, out receiver);
            return true;
        }

        /// <summary>TryGetCascades 가 채운 캐스케이드로 수신 상수를 만든다 (shadowMap 은 렌더 함수가 채운다).</summary>
        internal static void BuildReceiver(UniversalCameraData cameraData, UniversalLightData lightData, UniversalShadowData shadowData,
            MeshletShadowCascade[] cascades, int count, int atlasWidth, int atlasHeight, out MeshletShadowReceiver receiver)
        {
            receiver = default;
            VisibleLight visibleLight = lightData.visibleLights[lightData.mainLightIndex];
            Light light = visibleLight.light;
            bool reversedZ = SystemInfo.usesReversedZBuffer;

            receiver.cascadeCount = (uint)count;
            receiver.receiverFlags = reversedZ ? MeshletShadowReceiver.k_ReversedZ : 0u;
            // 캐스케이드 수 이후는 no-op 행렬 (ComputeCascadeIndex 가 4 를 돌려줄 수 있음 — URP 와 같은 값)
            Matrix4x4 noOp = Matrix4x4.zero;
            noOp.m22 = reversedZ ? 1f : 0f;
            for (int i = 0; i <= k_MaxCascades; i++)
                receiver.SetWorldToShadow(i, i < count ? cascades[i].slice.shadowTransform : noOp);
            if (count > 1)
            {
                // URP 는 캐스케이드 2개 이상일 때만 분할 구를 설정한다 (Clear() 로 나머지는 0 → 반지름² 0 이라 선택되지 않음)
                Vector4 radii = Vector4.zero;
                for (int i = 0; i < k_MaxCascades; i++)
                {
                    Vector4 sphere = i < count ? cascades[i].slice.splitData.cullingSphere : Vector4.zero;
                    receiver.SetSplitSphere(i, sphere);
                    radii[i] = sphere.w * sphere.w;
                }
                receiver.splitSphereRadii = radii;
            }

            bool softShadows = light.shadows == LightShadows.Soft && shadowData.supportsSoftShadows;
            float maxShadowDistanceSq = cameraData.maxShadowDistance * cameraData.maxShadowDistance;
            GetScaleAndBiasForLinearDistanceFade(maxShadowDistanceSq, shadowData.mainLightShadowCascadeBorder, out float fadeScale, out float fadeBias);
            receiver.shadowParams = new Vector4(light.shadowStrength, SoftShadowQualityToShaderProperty(light, softShadows), fadeScale, fadeBias);

            float invWidth = 1f / atlasWidth, invHeight = 1f / atlasHeight;
            float invHalfWidth = 0.5f * invWidth, invHalfHeight = 0.5f * invHeight;
            receiver.shadowOffset0 = new Vector4(-invHalfWidth, -invHalfHeight, invHalfWidth, -invHalfHeight);
            receiver.shadowOffset1 = new Vector4(-invHalfWidth, invHalfHeight, invHalfWidth, invHalfHeight);
            receiver.shadowmapSize = new Vector4(invWidth, invHeight, atlasWidth, atlasHeight);
        }

        /// <summary>URP ShadowUtils.GetScaleAndBiasForLinearDistanceFade (internal) 와 같은 식. fadeDistance = 최대 섀도 거리².</summary>
        public static void GetScaleAndBiasForLinearDistanceFade(float fadeDistance, float border, out float scale, out float bias)
        {
            if (border < 0.0001f)
            {
                const float multiplier = 1000f;
                scale = multiplier;
                bias = -fadeDistance * multiplier;
                return;
            }
            border = 1 - border;
            border *= border;
            float distanceFadeNear = border * fadeDistance;
            scale = 1.0f / (fadeDistance - distanceFadeNear);
            bias = -distanceFadeNear / (fadeDistance - distanceFadeNear);
        }

        /// <summary>
        /// URP ShadowUtils.SoftShadowQualityToShaderProperty (internal) 와 같은 식: 소프트가 아니면 0, 라이트 설정(또는 파이프라인 설정)의
        /// 품질 Low 1 / Medium 2 / High 3. UniversalAdditionalLightData 가 없으면 1 (URP 와 같음).
        /// </summary>
        public static float SoftShadowQualityToShaderProperty(Light light, bool softShadowsEnabled)
        {
            float softShadows = softShadowsEnabled ? 1.0f : 0.0f;
            if (light.TryGetComponent(out UniversalAdditionalLightData additionalLightData))
            {
                SoftShadowQuality quality = additionalLightData.softShadowQuality == SoftShadowQuality.UsePipelineSettings
                    ? pipelineSoftShadowQuality : additionalLightData.softShadowQuality;
                softShadows *= Math.Max((int)quality, (int)SoftShadowQuality.Low);
            }
            return softShadows;
        }

        // Main Light Shadows PCSS (Unity 7, internal 속성). 없는 URP 에는 기능도 없다
        static readonly Func<UniversalRenderPipelineAsset, bool> s_MainLightPCSS = CreateMainLightPCSSGetter();

        static Func<UniversalRenderPipelineAsset, bool> CreateMainLightPCSSGetter()
        {
            MethodInfo getter = typeof(UniversalRenderPipelineAsset).GetProperty("mainLightShadowsPCSS", k_Any)?.GetGetMethod(true);
            return getter != null && getter.ReturnType == typeof(bool)
                ? (Func<UniversalRenderPipelineAsset, bool>)Delegate.CreateDelegate(typeof(Func<UniversalRenderPipelineAsset, bool>), getter) : null;
        }

        internal static bool canReadMainLightPCSS => s_MainLightPCSS != null;

        /// <summary>현재 URP 에셋의 Main Light Shadows PCSS. 읽지 못하면 false.</summary>
        internal static bool mainLightPCSS => s_MainLightPCSS != null && UniversalRenderPipeline.asset != null && s_MainLightPCSS(UniversalRenderPipeline.asset);

        static readonly PropertyInfo s_AssetSoftShadowQuality =
            typeof(UniversalRenderPipelineAsset).GetProperty("softShadowQuality", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        /// <summary>현재 URP 에셋의 소프트 섀도 품질 (internal 속성 리플렉션). 읽지 못하면 URP 기본값 Medium.</summary>
        public static SoftShadowQuality pipelineSoftShadowQuality
        {
            get
            {
                var asset = UniversalRenderPipeline.asset;
                if (asset != null && s_AssetSoftShadowQuality != null && s_AssetSoftShadowQuality.GetValue(asset) is SoftShadowQuality q)
                    return q;
                return SoftShadowQuality.Medium;
            }
        }
    }
}
