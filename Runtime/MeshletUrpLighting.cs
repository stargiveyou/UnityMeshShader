// URP Lit 셰이딩 지원 (2026-11-26). meshlet Lit 뷰의 PS 는 URP 17.6 라이팅 코드(MeshletUrpLit.hlsl)를 그대로 컴파일한 것이라
// URP 가 셰이더에 넘기는 값을 똑같이 받아야 한다. 값을 C# 에서 다시 계산하지 않고, URP 가 카메라마다 설정한 전역 값을
// Unity 컴퓨트(Resources/MeshletUrpSnapshot.compute, build.bat 이 PS 의 cbuffer 레이아웃으로 생성)로 버퍼에 복사해 쓴다.
//
//  - 스냅샷 패스: 카메라마다 1번, meshlet 색 패스들 앞 (MeshletBatcher 가 가장 이른 passEvent 에 먼저 넣는다).
//    $Globals (메인 라이트 / 카메라 / 포그 / SSAO / Forward+ 파라미터 ...), LightShadows, AdditionalLights, Forward+ 클러스터,
//    반사 프로브 데이터가 PS 레이아웃 그대로 GraphicsBuffer 에 들어간다 → 플러그인이 CBV 로 묶는다.
//  - UnityPerDraw: 렌더러별 (Unity 엔진이 MeshRenderer 마다 채우는 값). 라이트 프로브 / 앰비언트 SH, 렌더링 레이어, 라이트 데이터.
//  - 카메라 텍스처: 메인 라이트 섀도맵, SSAO, 환경 큐브맵 (ReflectionProbe.defaultTexture), 추가 라이트 섀도맵,
//    DBuffer 데칼 (2026-12-02, _DBufferTexture0..2 — 0 은 sRGB 뷰), 노출 배율 (2026-12-23, URP 17.7+ 의 Use Exposure),
//    SSR / Surface Cache GI 결과 (2026-12-25, MeshletUrpFeatures.cs).

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletUrpLighting
    {
        const string k_ComputeName = MeshletUrpLayout.SnapshotCompute;
        static ComputeShader s_Compute;
        static int s_Kernel = -1;
        static GraphicsBuffer s_Buffer;
        static IntPtr s_BufferPtr;
        static int s_State;            // 0 = 모름, 1 = 사용 가능, -1 = 사용 불가
        static string s_Reason = string.Empty;
        static readonly int k_SnapshotId = Shader.PropertyToID("_MeshletUrpSnapshot");

        /// <summary>전역 스위치: false 면 예전 근사 Lit PS 로 그린다 (비교 / 디버그용, 기본 켬 — 2026-11-26 검증).</summary>
        public static bool enabled = true;

        /// <summary>URP Lit PS 를 쓸 수 있는가 (DLL 과 생성 레이아웃 일치 + 스냅샷 컴퓨트). 아니면 예전 근사 PS 로 그린다.</summary>
        public static bool available
        {
            get
            {
                if (!enabled)
                    return false;
                if (s_State == 0)
                    Initialize();
                if (s_State > 0 && (s_Buffer == null || !s_Buffer.IsValid()))
                    CreateBuffer();
                return s_State > 0 && s_BufferPtr != IntPtr.Zero;
            }
        }

        public static string unavailableReason => s_Reason;
        public static IntPtr snapshotPtr => s_BufferPtr;

        static void Initialize()
        {
            s_State = -1;
            if (!MeshShaderNative.isLoaded)
            {
                s_State = 0; // 플러그인이 아직 — 다음에 다시
                s_Reason = "플러그인 미로드";
                return;
            }
            if (!MeshShaderNative.UrpLayoutMatches(out s_Reason))
                return;
            // PS 는 DLL 을 빌드한 프로젝트의 URP universal-config (MAX_VISIBLE_LIGHTS) 로 컴파일됐다. 값이 다르면 추가 라이트 배열, 타일당 라이트 수,
            // 타일 버퍼 / 반사 프로브 최대 수가 달라 라이트가 틀리게 나온다 → 예전 근사 PS 로 그린다 (2026-11-30 패키지 준비).
            int urpLights = UniversalRenderPipeline.maxVisibleAdditionalLights;
            if (urpLights != MeshletUrpLayout.MaxVisibleLights)
            {
                s_Reason = $"URP 최대 라이트 수 불일치 (프로젝트 {urpLights}, DLL {MeshletUrpLayout.MaxVisibleLights}) — " +
                           "universal-config 의 MAX_VISIBLE_LIGHT_COUNT_DESKTOP 을 DLL 과 맞추거나 이 프로젝트에서 build.bat 으로 DLL 을 다시 빌드하세요";
                Debug.LogWarning($"[UnityMeshShader] URP Lit 셰이딩을 끕니다 (근사 Lit 사용): {s_Reason}");
                return;
            }
            s_Compute = Resources.Load<ComputeShader>(k_ComputeName);
            if (s_Compute == null)
            {
                s_Reason = $"Resources/{k_ComputeName}.compute 없음 (build.bat 이 생성)";
                return;
            }
            s_Kernel = s_Compute.FindKernel("CSMeshletUrpSnapshot");
            CreateBuffer();
            s_State = s_BufferPtr != IntPtr.Zero ? 1 : -1;
            if (s_State < 0)
                s_Reason = "스냅샷 버퍼 생성 실패";
        }

        static void CreateBuffer()
        {
            s_Buffer?.Release();
            s_Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, MeshletUrpLayout.SnapshotSize / 4, 4) { name = "Meshlet URP Lighting Snapshot" };
            // 즉시 업로드로 한 번 채워 둔다: Unity 가 리소스(추적 객체 포함)를 커맨드 버퍼 밖에서 먼저 만들게
            // (2026-11-25 크래시는 새 Unity 버퍼를 커맨드 버퍼 안에서 처음 다루면서 플러그인이 상태를 요청할 때였다)
            s_Buffer.SetData(new uint[MeshletUrpLayout.SnapshotSize / 4]);
            s_BufferPtr = s_Buffer.GetNativeBufferPtr();
        }

        // ------------------------------------------------------------------
        // 카메라당 스냅샷 패스
        // ------------------------------------------------------------------

        sealed class SnapshotPass : ScriptableRenderPass
        {
            class PassData
            {
                public ComputeShader cs;
                public int kernel;
                public GraphicsBuffer buffer;
            }

            public SnapshotPass() { profilingSampler = new ProfilingSampler("Meshlet URP Lighting Snapshot"); }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                if (s_State <= 0 || s_Buffer == null)
                    return;
                using (var builder = renderGraph.AddUnsafePass<PassData>("Meshlet URP Lighting Snapshot", out var passData, profilingSampler))
                {
                    passData.cs = s_Compute;
                    passData.kernel = s_Kernel;
                    passData.buffer = s_Buffer;
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) =>
                    {
                        CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                        cmd.SetComputeBufferParam(data.cs, data.kernel, k_SnapshotId, data.buffer);
                        cmd.DispatchCompute(data.cs, data.kernel, MeshletUrpLayout.SnapshotGroups, 1, 1);
                    });
                }
            }
        }

        static SnapshotPass s_Pass;

        /// <summary>이 카메라의 meshlet 색 패스들보다 먼저 (같은 이벤트면 먼저 넣은 것이 먼저) 스냅샷을 찍는다.</summary>
        public static void EnqueueSnapshot(Camera camera, RenderPassEvent passEvent)
        {
            if (!available)
                return;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;
            s_Pass ??= new SnapshotPass();
            s_Pass.renderPassEvent = passEvent;
            data.scriptableRenderer.EnqueuePass(s_Pass);
        }

        // ------------------------------------------------------------------
        // UnityPerDraw (렌더러별)
        // ------------------------------------------------------------------

        static MaterialPropertyBlock s_ShBlock;
        static readonly SphericalHarmonicsL2[] s_ShSource = new SphericalHarmonicsL2[1];
        static SphericalHarmonicsL2 s_LastSh;
        static bool s_HasLastSh;
        static readonly Vector4[] s_ShVectors = new Vector4[7];
        static readonly string[] k_ShNames = { "unity_SHAr", "unity_SHAg", "unity_SHAb", "unity_SHBr", "unity_SHBg", "unity_SHBb", "unity_SHC" };
        static readonly int[] k_ShOffsets =
        {
            MeshletUrpLayout.unity_SHAr, MeshletUrpLayout.unity_SHAg, MeshletUrpLayout.unity_SHAb,
            MeshletUrpLayout.unity_SHBr, MeshletUrpLayout.unity_SHBg, MeshletUrpLayout.unity_SHBb, MeshletUrpLayout.unity_SHC,
        };

        /// <summary>
        /// MeshRenderer 처럼 UnityPerDraw 를 채운다: 라이트 프로브(있으면 probePosition 에서 보간, 없으면 앰비언트 프로브) SH 를
        /// 엔진과 같은 변환(MaterialPropertyBlock.CopySHCoefficientArraysFrom)으로 unity_SHAr..SHC 에, 렌더링 레이어
        /// (renderingLayerMask — URP 라이트 레이어: 라이트의 레이어와 겹치지 않으면 그 라이트를 받지 않는다. 기본 1 = Default),
        /// unity_LightData.z = 1 (메인 라이트가 이 오브젝트를 비춤), 변환 / 음수 스케일.
        /// </summary>
        public static void FillPerDraw(byte[] blob, Vector3 probePosition, Matrix4x4 objectToWorld, uint renderingLayerMask = 1u)
        {
            Array.Clear(blob, 0, blob.Length);
            SphericalHarmonicsL2 sh;
            var probes = LightmapSettings.lightProbes;
            if (probes != null && probes.count > 0)
                LightProbes.GetInterpolatedProbe(probePosition, null, out sh);
            else
                sh = RenderSettings.ambientProbe;
            if (!s_HasLastSh || sh != s_LastSh)
            {
                s_ShBlock ??= new MaterialPropertyBlock();
                s_ShSource[0] = sh;
                s_ShBlock.Clear();
                s_ShBlock.CopySHCoefficientArraysFrom(s_ShSource);
                for (int i = 0; i < 7; i++)
                {
                    var arr = s_ShBlock.GetVectorArray(k_ShNames[i]);
                    s_ShVectors[i] = arr != null && arr.Length > 0 ? arr[0] : Vector4.zero;
                }
                s_LastSh = sh;
                s_HasLastSh = true;
            }
            for (int i = 0; i < 7; i++)
                PutVector(blob, k_ShOffsets[i], s_ShVectors[i]);

            PutMatrix(blob, MeshletUrpLayout.unity_ObjectToWorld, objectToWorld);
            PutMatrix(blob, MeshletUrpLayout.unity_WorldToObject, objectToWorld.inverse);
            PutVector(blob, MeshletUrpLayout.unity_WorldTransformParams, new Vector4(0f, 0f, 0f, objectToWorld.determinant < 0f ? -1f : 1f));
            PutUInt(blob, MeshletUrpLayout.unity_RenderingLayer, renderingLayerMask); // asuint(unity_RenderingLayer.x) = Renderer.renderingLayerMask
            PutVector(blob, MeshletUrpLayout.unity_LightData, new Vector4(0f, 0f, 1f, 0f));
            PutVector(blob, MeshletUrpLayout.unity_ProbesOcclusion, Vector4.one);
        }

        static void PutFloat(byte[] b, int offset, float v)
        {
            int bits = BitConverter.SingleToInt32Bits(v);
            b[offset] = (byte)bits;
            b[offset + 1] = (byte)(bits >> 8);
            b[offset + 2] = (byte)(bits >> 16);
            b[offset + 3] = (byte)(bits >> 24);
        }

        static void PutUInt(byte[] b, int offset, uint v)
        {
            b[offset] = (byte)v;
            b[offset + 1] = (byte)(v >> 8);
            b[offset + 2] = (byte)(v >> 16);
            b[offset + 3] = (byte)(v >> 24);
        }

        static void PutVector(byte[] b, int offset, Vector4 v)
        {
            PutFloat(b, offset, v.x);
            PutFloat(b, offset + 4, v.y);
            PutFloat(b, offset + 8, v.z);
            PutFloat(b, offset + 12, v.w);
        }

        // column_major float4x4: 레지스터 k = 열 k
        static void PutMatrix(byte[] b, int offset, Matrix4x4 m)
        {
            for (int k = 0; k < 4; k++)
                PutVector(b, offset + 16 * k, m.GetColumn(k));
        }

        // ------------------------------------------------------------------
        // 카메라 블록 (네이티브 UrpFrameParams): 스냅샷 버퍼 + space1 SRV
        // ------------------------------------------------------------------

        const uint k_SrvNone = 0, k_SrvRenderBuffer = 1, k_SrvResource = 2;
        const uint k_SrvSrgb = 0x100; // 플러그인 kUrpSrvSrgb: typeless 리소스를 sRGB 뷰로 (sRGB 렌더 텍스처 — Unity 가 셰이더에 묶을 때처럼 읽으면 선형)

        /// <summary>네이티브 UrpFrameParams 크기 (포인터 1 + SRV 포인터 N + uint N, 8 정렬).</summary>
        public static int frameSize => (IntPtr.Size * (1 + MeshletUrpLayout.SrvCount) + 4 * MeshletUrpLayout.SrvCount + 7) & ~7;

        public struct FrameTextures
        {
            public IntPtr mainShadowmap;        // 깊이 렌더 버퍼 (없으면 0)
            public IntPtr additionalShadowmap;  // 깊이 렌더 버퍼
            public IntPtr ssao;                 // 색 렌더 버퍼 (없으면 흰 텍스처)
            public IntPtr rtShadow;             // 레이트레이싱 그림자 (색 렌더 버퍼, 없으면 흰 텍스처 — MeshletRayTracing)
            public IntPtr rtAdditionalShadow;   // 레이트레이싱 추가 라이트 그림자 (RGBA8 색 렌더 버퍼, 없으면 흰 텍스처)
            public RenderTexture probeAtlas;    // Forward+ 반사 프로브 아틀라스 (URP 내부, GetProbeAtlas)
            // DBuffer 데칼 (2026-12-02): URP DBuffer 패스가 이번 카메라에 그린 색 렌더 버퍼 (없으면 0 — 셰이더는 urpFlags 의 텍스처 수만큼만 읽는다)
            public IntPtr dbuffer0, dbuffer1, dbuffer2;
            public IntPtr exposure;             // URP 17.7+ _ExposureMultiplierTexture (1×1 RG32F, 없으면 0 — 셰이더는 urpFlags 의 노출 비트가 있을 때만 읽는다)
            public bool dbuffer0Srgb;           // _DBufferTexture0 이 sRGB 렌더 텍스처 (선형 색 공간: R8G8B8A8_SRGB)
            public IntPtr reflection, reflectionDistance; // SSR 색 / 광선 거리 (없으면 0 — 셰이더는 urpFlags 의 SSR 비트가 있을 때만 읽는다)
            public IntPtr irradiance;           // Surface Cache GI (Unity 7, 없으면 0 — urpFlags 의 GI 비트가 있을 때만 읽는다)
        }

        // Forward+ 반사 프로브 아틀라스: UniversalRenderer.m_ForwardLights (private) → ForwardLights.reflectionProbeManager (internal)
        // → ReflectionProbeManager.atlasRT. URP 가 이 카메라의 프로브를 이미 아틀라스에 그려 두고 urp_ReflProbes_* 를 설정한다 (스냅샷).
        static System.Reflection.FieldInfo s_ForwardLightsField;
        static System.Reflection.PropertyInfo s_ProbeManagerProperty, s_AtlasProperty;
        static bool s_ProbeReflectionFailed;

        public static RenderTexture GetProbeAtlas(UniversalCameraData cameraData)
        {
            if (s_ProbeReflectionFailed || !(cameraData.renderer is UniversalRenderer renderer))
                return null;
            try
            {
                const System.Reflection.BindingFlags k_Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                s_ForwardLightsField ??= typeof(UniversalRenderer).GetField("m_ForwardLights", k_Flags);
                object forwardLights = s_ForwardLightsField?.GetValue(renderer);
                if (forwardLights == null)
                    return null;
                s_ProbeManagerProperty ??= forwardLights.GetType().GetProperty("reflectionProbeManager", k_Flags);
                object manager = s_ProbeManagerProperty?.GetValue(forwardLights);
                if (manager == null)
                    return null;
                s_AtlasProperty ??= manager.GetType().GetProperty("atlasRT", k_Flags);
                return s_AtlasProperty?.GetValue(manager) as RenderTexture;
            }
            catch (Exception)
            {
                s_ProbeReflectionFailed = true; // URP 내부 구조가 바뀜 → 프로브 반사 없이 (스카이 큐브맵만)
                return null;
            }
        }

        // 노출 (URP 17.7+, 2026-12-23): UniversalResourceData.exposureMultiplier (internal). Use Exposure 가 꺼져 있으면 URP 가 만들지 않는다 (무효 핸들)
        static readonly Func<UniversalResourceData, TextureHandle> s_GetExposure = CreateExposureGetter();

        static readonly bool s_HasExposureSrv = MeshletUrpLayout.Srv_ExposureMultiplierTexture >= 0;

        static Func<UniversalResourceData, TextureHandle> CreateExposureGetter()
        {
            const BindingFlags k_Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            MethodInfo getter = typeof(UniversalResourceData).GetProperty("exposureMultiplier", k_Flags)?.GetGetMethod(true);
            return getter != null && getter.ReturnType == typeof(TextureHandle)
                ? (Func<UniversalResourceData, TextureHandle>)Delegate.CreateDelegate(typeof(Func<UniversalResourceData, TextureHandle>), getter)
                : null;
        }

        /// <summary>노출 기능이 없는 URP 이거나, 있으면 노출 텍스처를 찾을 수 있다 (MeshletUrpReflection 의 경고용).</summary>
        internal static bool canReadExposure =>
            s_GetExposure != null || typeof(UniversalResourceData).Assembly.GetType("UnityEngine.Rendering.Universal.URPExposureSettings") == null;

        /// <summary>색 패스 기록: 이 카메라의 노출 텍스처. 노출이 꺼져 있거나 DLL 의 셰이더에 노출이 없으면 무효 핸들.</summary>
        internal static TextureHandle GetExposureTexture(UniversalResourceData resourceData) =>
            s_GetExposure != null && s_HasExposureSrv ? s_GetExposure(resourceData) : TextureHandle.nullHandle;

        /// <summary>
        /// 색 / G 버퍼 패스 기록: 이 카메라의 라이트에 대한 urpFlags. 라이트 레이어의 조건은 URP 가 _LIGHT_LAYERS 키워드를 켜는 조건과 같다
        /// (꺼져 있으면 URP 가 라이트의 마스크를 0 으로 두므로 셰이더가 거르면 직접광이 모두 빠진다, 2026-12-23).
        /// </summary>
        internal static uint GetLightFlags(UniversalCameraData cameraData, UniversalLightData lightData)
        {
            uint flags = lightData.additionalLightsCount > 0 ? MeshletDrawData.k_UrpFlagAdditionalLights : 0u;
            if (lightData.supportsLightLayers && !CoreUtils.IsSceneLightingDisabled(cameraData.camera))
                flags |= MeshletDrawData.k_UrpFlagLightLayers;
            return flags;
        }

        /// <summary>렌더 함수에서: 카메라 블록을 이벤트 링에 쓴다.</summary>
        public static IntPtr WriteFrame(in FrameTextures t)
        {
            IntPtr block = NativeEventRing.Allocate();
            int n = MeshletUrpLayout.SrvCount;
            Marshal.WriteIntPtr(block, 0, s_BufferPtr);
            for (int i = 0; i < n; i++)
            {
                Marshal.WriteIntPtr(block, IntPtr.Size * (1 + i), IntPtr.Zero);
                Marshal.WriteInt32(block, IntPtr.Size * (1 + n) + 4 * i, (int)k_SrvNone);
            }
            void Set(int index, IntPtr ptr, uint kind)
            {
                if (index < 0 || index >= n || ptr == IntPtr.Zero)
                    return;
                Marshal.WriteIntPtr(block, IntPtr.Size * (1 + index), ptr);
                Marshal.WriteInt32(block, IntPtr.Size * (1 + n) + 4 * index, (int)kind);
            }
            Set(MeshletUrpLayout.Srv_GlossyEnvironmentCubeMap, MeshletTextureCache.Get(ReflectionProbe.defaultTexture), k_SrvResource);
            Set(MeshletUrpLayout.Srv_MainLightShadowmapTexture, t.mainShadowmap, k_SrvRenderBuffer);
            Set(MeshletUrpLayout.Srv_AdditionalLightsShadowmapTexture, t.additionalShadowmap, k_SrvRenderBuffer);
            if (t.probeAtlas != null && t.probeAtlas.IsCreated())
                Set(MeshletUrpLayout.Srvurp_ReflProbes_Atlas, t.probeAtlas.GetNativeTexturePtr(), k_SrvResource);
            if (t.ssao != IntPtr.Zero)
                Set(MeshletUrpLayout.Srv_ScreenSpaceOcclusionTexture, t.ssao, k_SrvRenderBuffer);
            else
                Set(MeshletUrpLayout.Srv_ScreenSpaceOcclusionTexture, MeshletTextureCache.Get(Texture2D.whiteTexture), k_SrvResource);
            // 레이트레이싱 그림자 (URP _ScreenSpaceShadowmapTexture 자리): 없으면 흰 텍스처 (읽는 드로우는 urpFlags bit4 를 켠 것뿐)
            if (t.rtShadow != IntPtr.Zero)
                Set(MeshletUrpLayout.Srv_ScreenSpaceShadowmapTexture, t.rtShadow, k_SrvRenderBuffer);
            else
                Set(MeshletUrpLayout.Srv_ScreenSpaceShadowmapTexture, MeshletTextureCache.Get(Texture2D.whiteTexture), k_SrvResource);
            // 레이트레이싱 추가 라이트 그림자 (2026-11-30, MeshletUrpLit.hlsl _MeshletRtAdditionalShadows): 없으면 흰 텍스처
            // (읽는 것은 _MeshletRtSlotLights 가 슬롯을 가리키는 라이트뿐)
            if (t.rtAdditionalShadow != IntPtr.Zero)
                Set(MeshletUrpLayout.Srv_MeshletRtAdditionalShadows, t.rtAdditionalShadow, k_SrvRenderBuffer);
            else
                Set(MeshletUrpLayout.Srv_MeshletRtAdditionalShadows, MeshletTextureCache.Get(Texture2D.whiteTexture), k_SrvResource);
            // DBuffer 데칼 (2026-12-02): 없는 칸은 null SRV 그대로 (urpFlags 의 텍스처 수가 0 이거나 그 칸을 읽지 않는다)
            Set(MeshletUrpLayout.Srv_DBufferTexture0, t.dbuffer0, k_SrvRenderBuffer | (t.dbuffer0Srgb ? k_SrvSrgb : 0u));
            Set(MeshletUrpLayout.Srv_DBufferTexture1, t.dbuffer1, k_SrvRenderBuffer);
            Set(MeshletUrpLayout.Srv_DBufferTexture2, t.dbuffer2, k_SrvRenderBuffer);
            Set(MeshletUrpLayout.Srv_ExposureMultiplierTexture, t.exposure, k_SrvRenderBuffer);
            // SSR / Surface Cache GI (2026-12-25)
            Set(MeshletUrpLayout.Srv_ScreenSpaceReflectionTexture, t.reflection, k_SrvRenderBuffer);
            Set(MeshletUrpLayout.Srv_ScreenSpaceReflectionRayDistanceTexture, t.reflectionDistance, k_SrvRenderBuffer);
            Set(MeshletUrpLayout.Srv_ScreenSpaceIrradiance, t.irradiance, k_SrvRenderBuffer);
            return block;
        }

        /// <summary>UnityPerDraw 바이트를 이벤트 링에 쓴다 (렌더 함수에서, 패스당 한 번).</summary>
        public static IntPtr WritePerDraw(byte[] blob)
        {
            IntPtr slot = NativeEventRing.Allocate();
            Marshal.Copy(blob, 0, slot, MeshletUrpLayout.UnityPerDrawSize);
            return slot;
        }

        /// <summary>URP 포그 키워드 (FOG_LINEAR / EXP / EXP2) 에 해당하는 모드. 0 = 포그 없음.</summary>
        public static uint fogMode => RenderSettings.fog ? (uint)RenderSettings.fogMode : 0u;

        // ------------------------------------------------------------------
        // 전역 밉 바이어스 (2026-12-02)
        // ------------------------------------------------------------------

        static FieldInfo s_UpscalingField, s_ImageScalingModeField, s_TaaSettingsField;
        static PropertyInfo s_ActiveUpscalerProperty, s_IsTemporalProperty, s_TaaMipBiasProperty;
        static MethodInfo s_CalculateMipBiasMethod;
        static bool s_MipBiasReflectionDone;
        static readonly object[] s_MipBiasArgs = new object[2];

        /// <summary>
        /// 이 카메라에 URP 가 넣는 _GlobalMipBias.x (ScriptableRenderer.SetPerCameraShaderVariables 와 같은 식).
        /// URP 셰이더의 SAMPLE_TEXTURE2D 는 이 값을 더한다 → 네이티브 PS 중 URP 라이브러리 없이 컴파일된 것 (그림자 / SSAO·데칼 프리패스 / 모션 벡터 /
        /// 근사 Lit) 이 DrawData.mipBias 로 같은 바이어스를 쓴다 (URP Lit 색 PS 는 스냅샷의 _GlobalMipBias 를 그대로 쓴다).
        ///   - 시간 업스케일러 (DLSS 등, URP 업스케일러 프레임워크) 가 선택돼 있고 카메라가 업스케일 모드면 업스케일러의 CalculateMipBias
        ///     (URP 는 게임 카메라를 후처리가 꺼져 있어도 업스케일 모드로 만든다 — DLSS Quality 면 2/3 해상도, 바이어스 −1.58).
        ///   - 아니면 min(−log2(카메라 폭 / 렌더 폭), TAA 밉 바이어스, 0).
        /// URP 내부 값은 리플렉션 — 읽지 못하면 두 번째 식 (TAA 바이어스 없이).
        /// </summary>
        public static float GlobalMipBias(UniversalCameraData cameraData)
        {
            using var cpu = MeshletCpu.MipBias.Auto();
            Camera camera = cameraData.camera;
            float scaledWidth = cameraData.cameraTargetDescriptor.width, scaledHeight = cameraData.cameraTargetDescriptor.height;
            // URP 는 오버레이 카메라면 베이스 카메라에서 물려받은 뷰포트 (internal cameraData.pixelWidth) 를 쓴다 — meshlet 은 베이스 카메라 기준
            float cameraWidth = camera.pixelWidth;
            float cameraHeight = camera.pixelHeight;
            if (scaledWidth <= 0f || cameraWidth <= 0f)
                return 0f;
            if (!s_MipBiasReflectionDone)
            {
                s_MipBiasReflectionDone = true;
                const BindingFlags k_Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                const BindingFlags k_Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                s_UpscalingField = typeof(UniversalRenderPipeline).GetField("upscaling", k_Static); // ENABLE_UPSCALER_FRAMEWORK 일 때만 있다
                s_ImageScalingModeField = typeof(UniversalCameraData).GetField("imageScalingMode", k_Instance);
                s_TaaSettingsField = typeof(UniversalCameraData).GetField("taaSettings", k_Instance);
                s_TaaMipBiasProperty = s_TaaSettingsField?.FieldType.GetProperty("mipBias", k_Instance);
            }
            try
            {
                object upscaling = s_UpscalingField?.GetValue(null);
                if (upscaling != null)
                {
                    s_ActiveUpscalerProperty ??= upscaling.GetType().GetProperty("activeUpscaler", BindingFlags.Instance | BindingFlags.Public);
                    object upscaler = s_ActiveUpscalerProperty?.GetValue(upscaling);
                    if (upscaler != null)
                    {
                        s_IsTemporalProperty ??= upscaler.GetType().GetProperty("isTemporal", BindingFlags.Instance | BindingFlags.Public);
                        bool temporal = s_IsTemporalProperty?.GetValue(upscaler) is bool b && b;
                        bool upscalingMode = s_ImageScalingModeField?.GetValue(cameraData)?.ToString() == "Upscaling";
                        if (temporal && upscalingMode)
                        {
                            var method = upscaler.GetType().GetMethod("CalculateMipBias", BindingFlags.Instance | BindingFlags.Public, null,
                                new[] { typeof(Vector2Int), typeof(Vector2Int) }, null);
                            if (method != null)
                            {
                                s_MipBiasArgs[0] = new Vector2Int((int)scaledWidth, (int)scaledHeight);
                                s_MipBiasArgs[1] = new Vector2Int((int)cameraWidth, (int)cameraHeight);
                                return (float)method.Invoke(upscaler, s_MipBiasArgs);
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // URP 내부 구조가 바뀜 → 아래 식
            }
            float mipBias = Math.Min((float)-Math.Log(cameraWidth / scaledWidth, 2.0f), 0.0f);
            if (s_TaaMipBiasProperty != null && s_TaaSettingsField.GetValue(cameraData) is object taa && s_TaaMipBiasProperty.GetValue(taa) is float taaMipBias)
                mipBias = Math.Min(mipBias, Math.Min(taaMipBias, 0.0f));
            return mipBias;
        }
    }
}
