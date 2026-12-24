// D3D12 Mesh Shader PoC — URP RenderGraph 에 Unsafe 패스를 주입해 네이티브 플러그인이
// Unity 의 커맨드 리스트에 AS/MS/PS 파이프라인 + DispatchMesh 를 기록하게 한다.
//
// - 렌더러 에셋을 수정하지 않도록 RenderPipelineManager.beginCameraRendering 에서 EnqueuePass 로 주입
// - 카메라 컬러/뎁스(URP 의 activeColorTexture / activeDepthTexture)에 직접 그리며 URP 지오메트리와 깊이 테스트
// - 모션벡터/그림자/URP 조명에는 참여하지 않는다 (PoC 범위)

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    [DisallowMultipleComponent]
    public sealed class MeshShaderPoC : MonoBehaviour
    {
        [Header("Grid (GPU 생성 큐브)")]
        public int gridX = 128;
        public int gridY = 128;
        public float spacing = 1.0f;
        public float cubeSize = 0.6f;
        public float waveAmplitude = 3f;
        public Vector3 gridOrigin = new Vector3(0f, 8f, 0f);

        [Header("Injection")]
        public bool drawEnabled = true;
        public RenderPassEvent passEvent = RenderPassEvent.AfterRenderingOpaques;
        public bool includeSceneView = false;

        const string k_SamplerName = "Husky Mesh Shader PoC";

        public string status { get; private set; } = string.Empty;

        MeshShaderPass m_Pass;

        void OnEnable()
        {
            if (!MeshShaderNative.TryInitialize(out string reason))
            {
                status = "비활성: " + reason;
                Debug.LogWarning("[MeshShaderPoC] " + status, this);
                return;
            }
            m_Pass = new MeshShaderPass(this);
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            status = $"활성: Tier {MeshShaderNative.meshShaderTier}, {MeshShaderNative.Info}";
            Debug.Log("[MeshShaderPoC] " + status, this);
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            m_Pass = null;
        }

        void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            if (m_Pass == null || !drawEnabled)
                return;
            bool ok = camera.cameraType == CameraType.Game || (includeSceneView && camera.cameraType == CameraType.SceneView);
            if (!ok)
                return;
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
                return;
            m_Pass.renderPassEvent = passEvent;
            m_Pass.requiresIntermediateTexture = MeshletUrpFeatures.CanUseIntermediateTexture(data.scriptableRenderer); // 화면에 바로 그리는 카메라 (2026-12-25)
            data.scriptableRenderer.EnqueuePass(m_Pass);
        }

        [ContextMenu("Log Status")]
        public void LogStatus()
        {
            Debug.Log($"[MeshShaderPoC] {status} | draws={MeshShaderNative.drawCount} fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'", this);
        }

        // ------------------------------------------------------------------
        // Benchmark: 그리드 크기별 프레임 GPU 시간 + 패스 자체 GPU 시간 (ProfilingSampler Recorder)
        // ------------------------------------------------------------------

        public bool benchmarking { get; private set; }

        [ContextMenu("Run Benchmark")]
        public void RunBenchmarkDefault() => StartBenchmark(new[] { 0, 128, 256, 512, 1024 });

        public void StartBenchmark(int[] gridSizes, float warmupSeconds = 1f, float measureSeconds = 3f)
        {
            if (!benchmarking && isActiveAndEnabled && m_Pass != null)
                StartCoroutine(RunBenchmark(gridSizes, warmupSeconds, measureSeconds));
        }

        System.Collections.IEnumerator RunBenchmark(int[] gridSizes, float warmupSeconds, float measureSeconds)
        {
            benchmarking = true;
            var recorder = UnityEngine.Profiling.Recorder.Get(k_SamplerName);
            recorder.enabled = true;
            int prevX = gridX, prevY = gridY;
            bool prevDraw = drawEnabled;
            var timings = new FrameTiming[1];
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"[MeshShaderPoC] 벤치마크 결과 ({Screen.width}x{Screen.height}, recorder={(recorder.isValid ? "OK" : "invalid")})");
            sb.AppendLine($"{"Cubes",10}{"Triangles",12}{"Frame GPU ms",14}{"Pass GPU ms",13}{"FPS",8}");

            foreach (int g in gridSizes)
            {
                drawEnabled = g > 0;
                gridX = gridY = Mathf.Max(1, g);
                for (float t = 0f; t < warmupSeconds; t += Time.unscaledDeltaTime)
                    yield return null;

                double gpu = 0, pass = 0;
                int frames = 0, gpuFrames = 0, passFrames = 0;
                float elapsed = 0f;
                while (elapsed < measureSeconds)
                {
                    yield return null;
                    elapsed += Time.unscaledDeltaTime;
                    frames++;
                    FrameTimingManager.CaptureFrameTimings();
                    if (FrameTimingManager.GetLatestTimings(1, timings) > 0 && timings[0].gpuFrameTime > 0)
                    {
                        gpu += timings[0].gpuFrameTime;
                        gpuFrames++;
                    }
                    if (drawEnabled && recorder.isValid && recorder.gpuElapsedNanoseconds > 0)
                    {
                        pass += recorder.gpuElapsedNanoseconds / 1e6;
                        passFrames++;
                    }
                }

                long cubes = drawEnabled ? (long)g * g : 0;
                string passText = passFrames > 0 ? (pass / passFrames).ToString("F3") : "-";
                string gpuText = gpuFrames > 0 ? (gpu / gpuFrames).ToString("F2") : "n/a";
                sb.AppendLine($"{cubes,10:N0}{cubes * 12,12:N0}{gpuText,14}{passText,13}{frames / elapsed,8:F0}");
            }

            gridX = prevX;
            gridY = prevY;
            drawEnabled = prevDraw;
            benchmarking = false;
            Debug.Log(sb.ToString(), this);
        }

        sealed class MeshShaderPass : ScriptableRenderPass
        {
            // 렌더 스레드가 읽는 동안 유지되어야 하므로 링 버퍼(해제하지 않는 정적 할당)를 쓴다.
            const int k_RingSize = 64;
            static IntPtr s_Ring;
            static uint s_RingIndex; // uint: 넘쳐도 나머지가 음수가 되지 않는다 (NativeEventRing 과 같음)
            static readonly int s_ParamSize = Marshal.SizeOf<MeshShaderDrawParams>();

            readonly MeshShaderPoC m_Owner;

            public MeshShaderPass(MeshShaderPoC owner)
            {
                m_Owner = owner;
                profilingSampler = new ProfilingSampler("Husky Mesh Shader PoC");
                if (s_Ring == IntPtr.Zero)
                    s_Ring = Marshal.AllocHGlobal(s_ParamSize * k_RingSize);
            }

            class PassData
            {
                public TextureHandle color;
                public TextureHandle depth;
                public MeshShaderDrawParams parameters;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                var cameraData = frameData.Get<UniversalCameraData>();
                if (resourceData.isActiveTargetBackBuffer || cameraData.xr.enabled)
                    return; // PoC: 중간 텍스처(단일 뷰)만 지원

                var o = m_Owner;
                int gx = Mathf.Max(1, o.gridX), gy = Mathf.Max(1, o.gridY);

                using (var builder = renderGraph.AddUnsafePass<PassData>("Husky Mesh Shader PoC", out var passData, profilingSampler))
                {
                    passData.color = resourceData.activeColorTexture;
                    passData.depth = resourceData.activeDepthTexture;
                    passData.parameters = new MeshShaderDrawParams
                    {
                        // 중간 RT 에 그리므로 renderIntoTexture = true (D3D Y 뒤집힘 반영). TAA/DLSS 지터 포함.
                        viewProj = GL.GetGPUProjectionMatrix(cameraData.GetProjectionMatrix(), true) * cameraData.GetViewMatrix(),
                        gridOrigin = o.gridOrigin,
                        time = Time.time,
                        spacing = o.spacing,
                        cubeSize = o.cubeSize,
                        waveAmp = o.waveAmplitude,
                        gridX = (uint)gx,
                        gridY = (uint)gy,
                        cubeCount = (uint)(gx * gy),
                        reversedZ = SystemInfo.usesReversedZBuffer ? 1u : 0u,
                    };

                    builder.UseTexture(passData.color, AccessFlags.ReadWrite);
                    if (passData.depth.IsValid())
                        builder.UseTexture(passData.depth, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);

                    builder.SetRenderFunc(static (PassData data, UnsafeGraphContext ctx) =>
                    {
                        RTHandle color = data.color;
                        RTHandle depth = data.depth.IsValid() ? (RTHandle)data.depth : null;
                        if (color == null || color.rt == null)
                            return;

                        var p = data.parameters;
                        p.colorBuffer = color.rt.colorBuffer.GetNativeRenderBufferPtr();
                        p.depthBuffer = depth != null && depth.rt != null ? depth.rt.depthBuffer.GetNativeRenderBufferPtr() : IntPtr.Zero;
                        p.colorSRGB = color.rt.sRGB ? 1u : 0u;

                        IntPtr slot = s_Ring + s_ParamSize * (int)(s_RingIndex++ % k_RingSize);
                        Marshal.StructureToPtr(p, slot, false);
                        CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd)
                            .IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.eventId, slot);
                    });
                }
            }
        }
    }
}
