// 카메라 하나에서 모든 렌더러가 똑같이 쓰는 값 (2026-12-25)
//
// 렌더러마다 패스가 따로 있으므로, 예전에는 그림자 캐스케이드, 머티리얼 속성, 밉 바이어스, 라이트, URP 텍스처 블록을 렌더러 × 패스마다 다시 구했다.
// 드로우 준비 시간의 절반이 여기였다 (나무 76 그룹 + 그림자: 메인 스레드 8.6 ms 중 캐스케이드 2.6, 머티리얼 1.5). 지금은 처음 묻는 패스가 구하고 나머지는 그대로 쓴다.
//   MeshletCameraCache  — 카메라의 행렬 / 컬링 / 라이트 / 그림자 / 모션 벡터 값과 머티리얼. RecordRenderGraph 안에서 Get.
//   MeshletMaterialEntry — 머티리얼 하나의 셰이딩 값 + 네이티브 텍스처.
//   MeshletPassInputs   — 같은 이벤트에 그리는 같은 종류의 패스들이 함께 쓰는 URP 텍스처 핸들과, 렌더 함수가 한 번만 만드는 네이티브 블록.
// 값은 카메라가 시작할 때마다 (MeshletBatcher.OnBeginCamera) 버린다 → 설정과 머티리얼의 변경은 다음 카메라부터 보인다 (예전과 같음). 메인 스레드에서만 쓴다.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    internal sealed class MeshletCameraCache
    {
        static readonly MeshletCameraCache s_Instance = new MeshletCameraCache();
        static uint s_Begun = 1;
        static Camera s_NameCamera;
        static string s_Name;

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera).</summary>
        internal static void BeginCamera()
        {
            s_Begun++;
            s_NameCamera = null;
        }

        /// <summary>상태 줄에 쓰는 카메라 이름 (Camera.name 은 부를 때마다 문자열을 만든다).</summary>
        internal static string NameOf(Camera camera)
        {
            if (!ReferenceEquals(s_NameCamera, camera))
            {
                s_NameCamera = camera;
                s_Name = camera.name;
            }
            return s_Name;
        }

        /// <summary>패스 기록 (RecordRenderGraph) 에서: 지금 카메라의 값. 다른 카메라의 것이 남아 있으면 비우고 시작한다.</summary>
        internal static MeshletCameraCache Get(UniversalCameraData cameraData)
        {
            MeshletCameraCache c = s_Instance;
            if (c.m_Begun != s_Begun || !ReferenceEquals(c.camera, cameraData.camera))
                c.Reset(cameraData);
            return c;
        }

        uint m_Begun;

        /// <summary>이 카메라의 값이 새로 채워진 번호. 렌더러가 카메라마다 한 번 구하는 값의 유효 여부를 이것으로 가린다 (0 은 쓰지 않는다).</summary>
        public uint generation { get; private set; }

        public Camera camera { get; private set; }
        public bool isGame { get; private set; }
        public bool linear { get; private set; }
        public bool reversedZ { get; private set; }
        /// <summary>GL.GetGPUProjectionMatrix(.., true) 가 Y 를 뒤집는 플랫폼.</summary>
        public bool flipY { get; private set; }
        /// <summary>파이프라인이 렌더링 레이어를 쓴다.</summary>
        public bool renderingLayers { get; private set; }

        // LOD 컷이 읽는 카메라 값
        public bool orthographic;
        public float orthographicSize, fieldOfView, nearClipPlane, pixelHeight;

        /// <summary>중간 RT 에 그리므로 renderIntoTexture = true. TAA/DLSS 지터 포함 투영.</summary>
        public Matrix4x4 viewProj;

        /// <summary>카메라가 정하는 DrawData: 카메라 위치, 컬링 평면, 메인 라이트, 앰비언트, 밉 바이어스 (나머지는 0).</summary>
        public MeshletDrawData drawData;

        static readonly Plane[] s_Planes = new Plane[6];
        static readonly Vector3[] s_ShDirections = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        static readonly Color[] s_ShSamples = new Color[6];

        void Reset(UniversalCameraData cameraData)
        {
            m_Begun = s_Begun;
            generation = generation == uint.MaxValue ? 1u : generation + 1u;
            Camera c = camera = cameraData.camera;
            isGame = c.cameraType == CameraType.Game;
            linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            reversedZ = SystemInfo.usesReversedZBuffer;
            flipY = SystemInfo.graphicsUVStartsAtTop;
            UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
            renderingLayers = asset != null && asset.useRenderingLayers;
            orthographic = c.orthographic;
            orthographicSize = c.orthographicSize;
            fieldOfView = c.fieldOfView;
            nearClipPlane = c.nearClipPlane;
            pixelHeight = c.pixelHeight;
            viewProj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix();

            GeometryUtility.CalculateFrustumPlanes(c.projectionMatrix * c.worldToCameraMatrix, s_Planes);
            drawData = new MeshletDrawData
            {
                cameraPos = cameraData.worldSpaceCameraPos,
                cullPlane0 = ToVector(s_Planes[0]),
                cullPlane1 = ToVector(s_Planes[1]),
                cullPlane2 = ToVector(s_Planes[2]),
                cullPlane3 = ToVector(s_Planes[3]),
                cullCameraPos = c.transform.position,
                mainLightDir = Vector3.up,
                // URP 전역 밉 바이어스 (2026-12-02): 네이티브 그림자 / 프리패스 / 모션 벡터의 텍스처 샘플이 URP 패스와 같은 밉을 읽게
                mipBias = MeshletUrpLighting.GlobalMipBias(cameraData),
            };
            // 앰비언트 프로브 → SH L0/L1. 축 ±방향 6개를 평가하면 L2 항은 합/차에서 상쇄되어 L0/L1 이 정확히 나온다.
            RenderSettings.ambientProbe.Evaluate(s_ShDirections, s_ShSamples);
            drawData.shR = ShChannel(0);
            drawData.shG = ShChannel(1);
            drawData.shB = ShChannel(2);

            m_HasLight = m_HasMainShadow = m_HasReceiver = m_HasSlices = m_HasMotion = m_HasMotionWish = false;
            m_InputCount = 0;
            m_MaterialCamera++;
            if ((m_MaterialCamera & 63) == 0)
                PurgeMaterials();
        }

        static Vector4 ToVector(Plane p) => new Vector4(p.normal.x, p.normal.y, p.normal.z, p.distance);

        static Vector4 ShChannel(int ch)
        {
            float px = s_ShSamples[0][ch], nx = s_ShSamples[1][ch];
            float py = s_ShSamples[2][ch], ny = s_ShSamples[3][ch];
            float pz = s_ShSamples[4][ch], nz = s_ShSamples[5][ch];
            return new Vector4((px - nx) * 0.5f, (py - ny) * 0.5f, (pz - nz) * 0.5f, (px + nx + py + ny + pz + nz) / 6f);
        }

        // ---- 메인 라이트 ----
        bool m_HasLight;

        /// <summary>drawData 에 URP 메인 라이트 (UniversalLightData.mainLightIndex → _MainLightPosition / _MainLightColor 와 같은 값) 를 채운다.</summary>
        public void EnsureLight(UniversalLightData lightData)
        {
            if (m_HasLight)
                return;
            m_HasLight = true;
            if (lightData == null || lightData.mainLightIndex < 0 || lightData.mainLightIndex >= lightData.visibleLights.Length)
                return;
            VisibleLight light = lightData.visibleLights[lightData.mainLightIndex];
            drawData.mainLightDir = -((Vector3)light.localToWorldMatrix.GetColumn(2)).normalized;
            Color lc = light.finalColor;
            drawData.mainLightColor = new Vector3(lc.r, lc.g, lc.b);
        }

        // ---- 메인 라이트 그림자 ----
        bool m_HasMainShadow, m_MainShadowValid;

        public readonly MeshletShadowCascade[] cascades = new MeshletShadowCascade[MeshletShadows.k_MaxCascades];
        public int cascadeCount, shadowWidth, shadowHeight;
        public Vector3 lightDirection;
        /// <summary>그림자가 없는 이유 (TryGetMainShadow 가 false 일 때).</summary>
        public string shadowReason;

        /// <summary>
        /// MeshletShadows.TryGetCascades 의 결과 (cascades, cascadeCount, shadowWidth / Height, lightDirection). 컬링 평면은 화면에 그림자를 드리울 수 있는
        /// 캐스터만 남기는 것으로 바꿔 둔다 (MeshletShadowCulling).
        /// </summary>
        public bool TryGetMainShadow(ContextContainer frameData, UniversalCameraData cameraData)
        {
            if (!m_HasMainShadow)
            {
                m_HasMainShadow = true;
                var lightData = frameData.Get<UniversalLightData>();
                var shadowData = frameData.Get<UniversalShadowData>();
                m_MainShadowValid = MeshletShadows.TryGetCascades(frameData.Get<UniversalRenderingData>(), cameraData, lightData, shadowData,
                    cascades, out cascadeCount, out shadowWidth, out shadowHeight, out lightDirection, out shadowReason);
                if (m_MainShadowValid)
                    MeshletShadows.receiverCullingSkipped = MeshletShadowCulling.Apply(cameraData, lightData, shadowData, cascades, cascadeCount, lightDirection);
            }
            return m_MainShadowValid;
        }

        bool m_HasReceiver;

        /// <summary>그림자 받기 상수 (TryGetReceiver 가 true 일 때). shadowMap 은 렌더 함수가 채운다.</summary>
        public MeshletShadowReceiver receiver;

        public bool TryGetReceiver(ContextContainer frameData, UniversalCameraData cameraData)
        {
            if (!TryGetMainShadow(frameData, cameraData))
                return false;
            if (!m_HasReceiver)
            {
                m_HasReceiver = true;
                MeshletShadows.BuildReceiver(cameraData, frameData.Get<UniversalLightData>(), frameData.Get<UniversalShadowData>(), cascades, cascadeCount,
                    shadowWidth, shadowHeight, out receiver);
            }
            return true;
        }

        // ---- 추가 라이트 그림자 ----
        bool m_HasSlices, m_SlicesValid;
        readonly List<MeshletShadowCascade> m_SliceList = new List<MeshletShadowCascade>();

        public MeshletShadowCascade[] slices = Array.Empty<MeshletShadowCascade>();
        public int sliceCount, sliceWidth, sliceHeight;

        /// <summary>MeshletShadows.TryGetAdditionalSlices 의 결과 (slices 의 앞 sliceCount 개, sliceWidth / Height).</summary>
        public bool TryGetSlices(ContextContainer frameData, UniversalCameraData cameraData)
        {
            if (!m_HasSlices)
            {
                m_HasSlices = true;
                m_SlicesValid = MeshletShadows.TryGetAdditionalSlices(cameraData, frameData.Get<UniversalLightData>(), frameData.Get<UniversalShadowData>(),
                    m_SliceList, out sliceWidth, out sliceHeight, out _);
                sliceCount = m_SliceList.Count;
                if (slices.Length < sliceCount)
                    slices = new MeshletShadowCascade[Mathf.NextPowerOfTwo(sliceCount)];
                m_SliceList.CopyTo(slices);
            }
            return m_SlicesValid;
        }

        // ---- 모션 벡터 ----
        bool m_HasMotion, m_HasMotionWish, m_WantsMotion;
        string m_MotionReason;
        Matrix4x4 m_MotionViewProj, m_MotionPrevViewProj;

        public void GetMotionMatrices(UniversalCameraData cameraData, out Matrix4x4 viewProjection, out Matrix4x4 previous)
        {
            if (!m_HasMotion)
            {
                m_HasMotion = true;
                MeshletRenderer.UrpMotion.GetViewProjections(cameraData, out m_MotionViewProj, out m_MotionPrevViewProj);
            }
            viewProjection = m_MotionViewProj;
            previous = m_MotionPrevViewProj;
        }

        /// <summary>URP 가 이 카메라에서 모션 벡터를 그리는가 (MeshletMotionVectorMode.Auto 의 판단).</summary>
        public bool WantsMotion(UniversalCameraData cameraData, out string reason)
        {
            if (!m_HasMotionWish)
            {
                m_HasMotionWish = true;
                m_WantsMotion = true;
                if (MeshletRenderer.UrpMotion.IsTemporalAAEnabled(cameraData))
                    m_MotionReason = "Auto: TAA / 시간적 업스케일러";
                else if (MeshletRenderer.UrpMotion.IsObjectMotionBlurActive(cameraData))
                    m_MotionReason = "Auto: 오브젝트 모션 블러";
                else
                {
                    m_WantsMotion = false;
                    m_MotionReason = "Auto: 이 카메라는 모션 벡터를 쓰지 않음 (TAA/업스케일러/모션 블러 없음)";
                }
            }
            reason = m_MotionReason;
            return m_WantsMotion;
        }

        // ---- 머티리얼 ----
        sealed class MaterialComparer : IEqualityComparer<Material>
        {
            public bool Equals(Material a, Material b) => ReferenceEquals(a, b);
            public int GetHashCode(Material m) => RuntimeHelpers.GetHashCode(m);
        }

        const uint k_MaterialKeepCameras = 256; // 이만큼의 카메라 동안 쓰이지 않은 머티리얼은 버린다
        readonly Dictionary<Material, MeshletMaterialEntry> m_Materials = new Dictionary<Material, MeshletMaterialEntry>(new MaterialComparer());
        readonly MeshletMaterialEntry m_NoMaterial = new MeshletMaterialEntry();
        readonly List<Material> m_Unused = new List<Material>();
        uint m_MaterialCamera;

        /// <summary>머티리얼의 셰이딩 값 (null = 회색 기본값). 카메라마다 처음 한 번 읽는다.</summary>
        public MeshletMaterialEntry GetMaterial(Material material)
        {
            MeshletMaterialEntry entry = m_NoMaterial;
            if (!ReferenceEquals(material, null) && !m_Materials.TryGetValue(material, out entry))
                m_Materials.Add(material, entry = new MeshletMaterialEntry());
            if (entry.camera != m_MaterialCamera)
            {
                entry.camera = m_MaterialCamera;
                entry.Read(material, linear);
            }
            return entry;
        }

        /// <summary>마지막 렌더러가 꺼질 때: 머티리얼과 텍스처를 붙잡고 있지 않게 비운다.</summary>
        internal static void ReleaseAll()
        {
            s_Instance.m_Materials.Clear();
            s_Instance.m_Begun = 0; // 남은 값을 쓰지 않는다
            s_Instance.camera = null;
            s_NameCamera = null;
        }

        void PurgeMaterials()
        {
            m_Unused.Clear();
            foreach (var kv in m_Materials)
                if (m_MaterialCamera - kv.Value.camera > k_MaterialKeepCameras)
                    m_Unused.Add(kv.Key);
            foreach (Material m in m_Unused)
                m_Materials.Remove(m);
            m_Unused.Clear();
        }

        // ---- 패스 입력 ----
        readonly List<MeshletPassInputs> m_Inputs = new List<MeshletPassInputs>();
        int m_InputCount;

        /// <summary>
        /// 같은 종류, 같은 이벤트의 패스들이 함께 쓰는 입력. created = 처음이라 부르는 쪽이 핸들을 채워야 한다. 배처가 렌더러들의 패스를 이어서 넣으므로
        /// (MeshletBatcher.OnBeginCamera) 그 사이에 URP 의 텍스처가 바뀌지 않는다.
        /// </summary>
        public MeshletPassInputs GetInputs(MeshletPassInputs.Use use, RenderPassEvent passEvent, out bool created)
        {
            for (int i = 0; i < m_InputCount; i++)
                if (m_Inputs[i].use == use && m_Inputs[i].passEvent == passEvent)
                {
                    created = false;
                    return m_Inputs[i];
                }
            if (m_InputCount == m_Inputs.Count)
                m_Inputs.Add(new MeshletPassInputs());
            MeshletPassInputs inputs = m_Inputs[m_InputCount++];
            inputs.Reset(use, passEvent);
            created = true;
            return inputs;
        }
    }

    /// <summary>머티리얼 하나에서 카메라마다 한 번 읽은 값.</summary>
    internal sealed class MeshletMaterialEntry
    {
        public MeshletMaterialInfo info;
        /// <summary>G 버퍼로 나타낼 수 있는가 (MeshletMaterialReader.FitsGBuffer).</summary>
        public bool fitsGBuffer;
        /// <summary>텍스처 슬롯마다의 네이티브 텍스처와, 슬롯 비트: 텍스처가 있음 / sRGB 로 읽음 / Clamp.</summary>
        public readonly IntPtr[] textures = new IntPtr[MeshletTextureSlots.k_Count];
        public uint textureMask, srgbMask, clampMask;

        internal uint camera; // 마지막으로 읽은 카메라 (MeshletCameraCache)
        Material m_Material;
        bool m_Linear, m_TexturesRead;

        internal void Read(Material material, bool linear)
        {
            m_Material = material;
            m_Linear = linear;
            m_TexturesRead = false;
            info = MeshletMaterialReader.Read(material);
            fitsGBuffer = MeshletMaterialReader.FitsGBuffer(material);
        }

        /// <summary>텍스처를 쓰는 첫 드로우에서: 네이티브 텍스처와 비트를 읽는다.</summary>
        internal void EnsureTextures()
        {
            if (m_TexturesRead)
                return;
            m_TexturesRead = true;
            textureMask = srgbMask = clampMask = 0;
            for (int t = 0; t < textures.Length; t++)
            {
                Texture texture = info.GetTexture((MeshletTextureSlot)t);
                if (texture == null)
                    continue;
                textures[t] = MeshletTextureCache.Get(texture);
                textureMask |= 1u << t;
                if (m_Linear && texture.isDataSRGB)
                    srgbMask |= 1u << t;
                if (texture.wrapMode == TextureWrapMode.Clamp)
                    clampMask |= 1u << t;
            }
        }
    }

    /// <summary>같은 이벤트에 그리는 같은 종류의 패스들이 함께 쓰는 것: 기록할 때의 핸들과 렌더 함수에서 처음 한 번 만드는 네이티브 값.</summary>
    internal sealed class MeshletPassInputs
    {
        internal enum Use { Color, Transparent, GBuffer, HiZPost, Motion, DepthNormals, Shadow, AdditionalShadow }

        public Use use { get; private set; }
        public RenderPassEvent passEvent { get; private set; }

        // ---- 기록할 때 채우는 것 ----
        public TextureHandle color, depth;      // 그리는 대상 (색이 없는 패스는 무효 핸들)
        public TextureHandle layers;            // 프리패스: URP 렌더링 레이어 텍스처
        public readonly TextureHandle[] targets = new TextureHandle[MeshletGBufferParams.k_TargetCount]; // G 버퍼 (번호 = MeshletGBufferTarget)
        public bool forceLinear;                // 모션 벡터 텍스처 (sRGB 뷰 금지)
        public int width, height;               // 그림자 패스: 섀도맵이 이 크기여야 한다
        // URP Lit 이 읽는 것 (없으면 무효 핸들)
        public TextureHandle shadowMap, additionalShadowMap, ssao, exposure;
        public TextureHandle rtShadow;          // 레이트레이싱 그림자
        public readonly TextureHandle[] dbuffer = new TextureHandle[3]; // URP DBuffer 데칼 (2026-12-02), 앞의 dbufferCount 개
        public int dbufferCount;
        public MeshletScreenTextures screen;    // SSR / Surface Cache GI (2026-12-25)
        public RenderTexture probeAtlas;
        public uint urpFlags;                   // 위의 것들과 이 카메라의 라이트가 정하는 MeshletDrawData.urpFlags
        public string text;                     // 상태 줄에 쓰는 설명 (쓰는 패스가 정한다)
        public bool snorm, octNormals, smoothness, copyDepth; // 프리패스 / G 버퍼의 노멀 형식 등
        public uint layerMask;                  // 렌더링 레이어 텍스처에 쓸 수 있는 비트 (MeshletDecals.renderingLayerMaxInt)
        public MeshletShadowReceiver receiver;  // 그림자 받기 상수 (받는 패스가 처음 채운다)
        public int receiverWidth, receiverHeight;

        public bool isGBuffer => targets[0].IsValid();

        // ---- 렌더 함수에서 처음 한 번 ----
        bool m_Resolved;
        MeshletDrawTargets m_Targets;
        bool m_ReceiverWritten;
        IntPtr m_Receiver;
        readonly IntPtr[] m_Frames = new IntPtr[4]; // bit0 = 그림자 받기, bit1 = 레이트레이싱 그림자

        internal void Reset(Use newUse, RenderPassEvent newEvent)
        {
            use = newUse;
            passEvent = newEvent;
            color = depth = layers = shadowMap = additionalShadowMap = ssao = exposure = rtShadow = TextureHandle.nullHandle;
            for (int i = 0; i < targets.Length; i++)
                targets[i] = TextureHandle.nullHandle;
            for (int i = 0; i < dbuffer.Length; i++)
                dbuffer[i] = TextureHandle.nullHandle;
            forceLinear = snorm = octNormals = smoothness = copyDepth = false;
            width = height = dbufferCount = receiverWidth = receiverHeight = 0;
            screen = default;
            probeAtlas = null;
            urpFlags = layerMask = 0;
            text = null;
            m_Resolved = m_ReceiverWritten = false;
            m_Targets = default;
            m_Receiver = IntPtr.Zero;
            Array.Clear(m_Frames, 0, m_Frames.Length);
        }

        /// <summary>
        /// 색 / G 버퍼 / HiZ 2차 패스의 URP 입력: 이 카메라에 URP 가 만든 텍스처와 그것을 읽게 하는 urpFlags. 섀도맵은 받는 패스가 따로 넣는다.
        /// </summary>
        internal void SetUrpInputs(UniversalResourceData resourceData, UniversalCameraData cameraData, UniversalLightData lightData, bool transparent, bool gbuffer)
        {
            // 추가 라이트 유무 (추가 라이트 루프를 직접 도는 커스텀 셰이더가 없을 때 건너뛴다) / 라이트 레이어
            urpFlags = MeshletUrpLighting.GetLightFlags(cameraData, lightData);
            // DBuffer 데칼 (2026-12-02): URP DBuffer 패스가 이번 카메라에 만든 텍스처 수 (_DBUFFER_MRT1..3) → 셰이더가 그만큼 읽는다.
            // 색 패스가 DBuffer 패스 (AfterRenderingPrePasses + 1) 보다 먼저면 아직 없다 (0)
            dbufferCount = MeshletDecals.GetDBuffer(resourceData, dbuffer);
            urpFlags |= (uint)dbufferCount << MeshletDrawData.k_UrpFlagDBufferShift;
            // 노출 (Use Exposure, 2026-12-23): 이 카메라의 노출 텍스처가 있으면 셰이더가 곱한다
            exposure = MeshletUrpLighting.GetExposureTexture(resourceData);
            if (exposure.IsValid())
                urpFlags |= MeshletDrawData.k_UrpFlagExposure;
            screen = MeshletUrpFeatures.GetTextures(resourceData, transparent);
            urpFlags |= screen.urpFlags;
            // SSAO / 레이트레이싱 그림자는 G 버퍼 셰이더가 읽지 않는다 (URP 의 Deferred 조명이 계산)
            if (!gbuffer && resourceData.ssaoTexture.IsValid())
                ssao = resourceData.ssaoTexture;
            if (resourceData.additionalShadowsTexture.IsValid())
                additionalShadowMap = resourceData.additionalShadowsTexture;
            probeAtlas = MeshletUrpLighting.GetProbeAtlas(cameraData);
        }

        /// <summary>패스마다: SetUrpInputs 가 찾은 텍스처를 읽는다고 선언한다.</summary>
        internal void UseUrpInputs(IUnsafeRenderGraphBuilder builder)
        {
            if (ssao.IsValid())
                builder.UseTexture(ssao, AccessFlags.Read);
            if (additionalShadowMap.IsValid())
                builder.UseTexture(additionalShadowMap, AccessFlags.Read);
            for (int i = 0; i < dbufferCount; i++)
                builder.UseTexture(dbuffer[i], AccessFlags.Read);
            if (exposure.IsValid())
                builder.UseTexture(exposure, AccessFlags.Read);
            screen.UseTextures(builder);
        }

        internal void SetReceiver(MeshletCameraCache cache)
        {
            receiver = cache.receiver;
            receiverWidth = cache.shadowWidth;
            receiverHeight = cache.shadowHeight;
        }

        /// <summary>렌더 함수에서: 그리는 대상의 네이티브 버퍼. 그릴 수 없으면 false (다음 패스가 다시 찾는다).</summary>
        internal bool ResolveTargets(out MeshletDrawTargets result)
        {
            if (!m_Resolved)
            {
                m_Targets = default;
                switch (use)
                {
                    case Use.Shadow:
                    case Use.AdditionalShadow:
                    {
                        RTHandle map = depth;
                        if (map != null && map.rt != null && map.rt.width == width && map.rt.height == height)
                            m_Targets.depthBuffer = MeshletRenderer.NativeRenderBuffer(map.rt, true);
                        m_Resolved = m_Targets.depthBuffer != IntPtr.Zero;
                        break;
                    }
                    case Use.DepthNormals:
                        m_Resolved = ResolvePrepass();
                        break;
                    default:
                        // G 버퍼 (1차 / HiZ 2차): 타깃 블록. 나머지: 색 + 깊이
                        if (isGBuffer)
                            m_Resolved = MeshletGBuffer.ResolveTargets(targets, depth, out m_Targets.colorBuffer1, out m_Targets.depthBuffer);
                        else
                            m_Resolved = MeshletRenderer.ResolveTargets(color, depth, forceLinear, out m_Targets.colorBuffer, out m_Targets.depthBuffer, out m_Targets.srgb);
                        break;
                }
            }
            result = m_Targets;
            return m_Resolved;
        }

        bool ResolvePrepass()
        {
            RTHandle depthTexture = depth;
            if (depthTexture == null || depthTexture.rt == null)
                return false;
            m_Targets.depthBuffer = MeshletRenderer.NativeRenderBuffer(depthTexture.rt, true);
            if (m_Targets.depthBuffer == IntPtr.Zero)
                return false;
            if (!color.IsValid())
                return true; // 깊이 전용
            RTHandle normals = color;
            if (normals == null || normals.rt == null)
                return false; // 노멀을 써야 하는데 못 찾으면 깊이만 쓰지 않는다 (SSAO 가 깊이 / 노멀이 어긋난 meshlet 을 보게 됨)
            m_Targets.colorBuffer = MeshletRenderer.NativeRenderBuffer(normals.rt, false);
            if (m_Targets.colorBuffer == IntPtr.Zero)
                return false;
            m_Targets.colorBuffer1 = NativeColor(layers); // 0 이면 노멀 / 깊이만 (플러그인이 크기 / 포맷도 확인)
            return true;
        }

        static IntPtr NativeColor(TextureHandle handle)
        {
            RTHandle texture = handle.IsValid() ? (RTHandle)handle : null;
            return texture != null && texture.rt != null ? MeshletRenderer.NativeRenderBuffer(texture.rt, false) : IntPtr.Zero;
        }

        static IntPtr NativeDepth(TextureHandle handle)
        {
            RTHandle texture = handle.IsValid() ? (RTHandle)handle : null;
            return texture != null && texture.rt != null ? MeshletRenderer.NativeRenderBuffer(texture.rt, true) : IntPtr.Zero;
        }

        /// <summary>렌더 함수에서: 그림자 받기 블록. 섀도맵 크기가 다르면 (빈 1×1 등) 0 = 받지 않는다.</summary>
        internal IntPtr ReceiverBlock()
        {
            if (!m_ReceiverWritten)
            {
                m_ReceiverWritten = true;
                RTHandle map = shadowMap.IsValid() ? (RTHandle)shadowMap : null;
                if (map != null && map.rt != null && map.rt.width == receiverWidth && map.rt.height == receiverHeight)
                {
                    receiver.shadowMap = MeshletRenderer.NativeRenderBuffer(map.rt, true);
                    if (receiver.shadowMap != IntPtr.Zero)
                        m_Receiver = NativeEventRing.Write(receiver);
                }
            }
            return m_Receiver;
        }

        /// <summary>
        /// 렌더 함수에서: URP Lit 카메라 블록 (스냅샷 버퍼 + 섀도맵 / SSAO / 환경 큐브맵 / 추가 라이트 섀도맵 등). mainShadowMap = 그림자를 받는 패스
        /// (G 버퍼는 섀도맵이 있으면 늘: 이미션에 라이트를 직접 더하는 커스텀 셰이더가 읽는다), rayTraced = 레이트레이싱 그림자를 읽는 패스.
        /// </summary>
        internal IntPtr FrameBlock(bool mainShadowMap, bool rayTraced)
        {
            int variant = (mainShadowMap ? 1 : 0) | (rayTraced ? 2 : 0);
            if (m_Frames[variant] == IntPtr.Zero)
            {
                var textures = new MeshletUrpLighting.FrameTextures
                {
                    probeAtlas = probeAtlas,
                    mainShadowmap = mainShadowMap ? NativeDepth(shadowMap) : IntPtr.Zero,
                    additionalShadowmap = NativeDepth(additionalShadowMap),
                    ssao = NativeColor(ssao),
                    exposure = NativeColor(exposure),
                    reflection = NativeColor(screen.reflection),
                    reflectionDistance = NativeColor(screen.reflectionDistance),
                    irradiance = NativeColor(screen.irradiance),
                };
                if (rayTraced && rtShadow.IsValid())
                {
                    textures.rtShadow = NativeColor(rtShadow);
                    // 추가 라이트 그림자: 이 카메라의 그림자 패스가 방금 쓴 텍스처 (없으면 흰 텍스처 — 슬롯이 전부 -1)
                    RenderTexture additional = MeshletRayTracing.executedAdditionalShadows;
                    if (additional != null)
                        textures.rtAdditionalShadow = MeshletRenderer.NativeRenderBuffer(additional, false);
                }
                // DBuffer 데칼 (2026-12-02): URP DBuffer 패스가 그린 텍스처 (드로우의 urpFlags 텍스처 수만큼 셰이더가 읽는다)
                for (int i = 0; i < dbufferCount; i++)
                {
                    RTHandle db = dbuffer[i];
                    if (db == null || db.rt == null)
                        break;
                    IntPtr ptr = MeshletRenderer.NativeRenderBuffer(db.rt, false);
                    if (i == 0) { textures.dbuffer0 = ptr; textures.dbuffer0Srgb = db.rt.sRGB; }
                    else if (i == 1) textures.dbuffer1 = ptr;
                    else textures.dbuffer2 = ptr;
                }
                m_Frames[variant] = MeshletUrpLighting.WriteFrame(textures);
            }
            return m_Frames[variant];
        }
    }

    /// <summary>드로우가 그리는 대상 (네이티브 렌더 버퍼). 색이 0 이면 깊이만, G 버퍼면 colorBuffer1 이 타깃 블록 (MeshletGBufferParams).</summary>
    internal struct MeshletDrawTargets
    {
        public IntPtr colorBuffer, colorBuffer1, depthBuffer;
        public uint srgb;
    }
}
