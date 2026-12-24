// 플레이어 빌드 확인용 자동 테스트 (next-steps #2). HMS_PLAYER_TEST 정의가 있는 빌드에서만 컴파일된다
// (asmdef defineConstraints — Source~/Tests/playerBuild.cs 가 extraScriptingDefines 로 넣는다). 에디터·일반 빌드에는 없다.
//
// 실행: MeshletTest.exe -hmsTest <출력 폴더> [-hmsSoak <초, 기본 600>] [-hmsExpectReceivers 1] [-hmsRenderer <렌더러 번호>]
//         -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile <log>
//   -hmsTest 가 없으면 아무것도 하지 않는다.
// 씬: PlayerTest/Scene/MeshletPlayerTest.unity (Source~/Tests/playerTestScene.cs 가 만든다 — "HMS Template Tree / Gate", "HMS Ground").
//   그 이름의 오브젝트가 없으면 씬의 아무 MeshletRenderer 를 기본으로 쓰고 레이트레이싱 구간은 건너뛴다.
// 순서: 환경/플러그인 상태 기록 → 씬 그대로(Lit / MeshletId / MainLightShadow) → 테스트 구역에서 인스턴싱 Direct / Indirect / InstanceId
//   → 렌더러 배칭 25개 → 동적 인스턴스 (Burst 웨이브 예제, 틴트·숨김) → TAA(모션 벡터 Auto) + 카메라 이동 → 섀도 받기
//   → 레이트레이싱 그림자 (2026-11-30: 하드 / URP 수신자 + 섀도 거리 밖 / 소프트 + 디노이즈 vs 기준 / TAA 화면)
//   → soak (5초마다 구성 전환, 10초마다 프레임 시간·플러그인 카운터 기록) → report.txt 에 PASS/FAIL, 종료.
// 레이트레이싱 URP 수신자는 URP 가 _MAIN_LIGHT_SHADOWS_SCREEN 변형을 빌드에 남겼을 때만 동작한다 — 결과는 "RT RESULT" 줄에 따로 적는다.
//   변형이 없으면 MeshletRayTracing 이 탐침으로 알아내 경고하고 걸지 않아야 한다 ("STRIPPED (detected)" = 정상). 동작하지 않는데 탐침이
//   "있음" 이라고 하면 FAIL. -hmsExpectReceivers 1 이면 동작해야 PASS.
//   -hmsRenderer N: 레이트레이싱 구간부터 카메라가 파이프라인 에셋의 N 번 렌더러를 쓴다 (playerBuild.cs 의 sss 모드가 넣은 임시 렌더러 =
//   URP Screen Space Shadows 가 켜진 렌더러에서 공존하는지 볼 때).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HuskyLibs.Rendering.MeshShader.Samples;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader.PlayerTest
{
    public sealed class MeshletPlayerTestDriver : MonoBehaviour
    {
        string m_OutDir;
        float m_SoakSeconds = 600f;
        StreamWriter m_Report;
        int m_Errors, m_Warnings, m_Exceptions;
        readonly List<string> m_FirstErrors = new List<string>();
        int m_ShotIndex;

        Camera m_Camera;
        UniversalAdditionalCameraData m_CameraData;
        MeshletRenderer m_SceneRenderer;
        MeshletRenderer m_Instanced;
        readonly List<MeshletRenderer> m_Batch = new List<MeshletRenderer>();
        MeshletRenderer m_Dynamic;
        Vector3 m_Area = new Vector3(3000f, 0f, 3000f);
        float m_Size = 10f;      // 에셋 로컬 크기 (XZ 최대)
        float m_Height = 10f;
        bool m_Orbit;
        float m_OrbitAngle;
        float m_OrbitRadius;
        Vector3 m_OrbitCenter;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            string outDir = Arg("-hmsTest");
            if (string.IsNullOrEmpty(outDir))
                return;
            var go = new GameObject("HMS Player Test");
            DontDestroyOnLoad(go);
            var driver = go.AddComponent<MeshletPlayerTestDriver>();
            driver.m_OutDir = outDir;
            driver.m_ExpectReceivers = Arg("-hmsExpectReceivers") == "1";
            if (int.TryParse(Arg("-hmsRenderer"), out int rendererIndex))
                driver.m_RendererIndex = rendererIndex;
            string soak = Arg("-hmsSoak");
            if (soak != null && float.TryParse(soak, NumberStyles.Float, CultureInfo.InvariantCulture, out float s))
                driver.m_SoakSeconds = Mathf.Max(0f, s);
        }

        static string Arg(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            return null;
        }

        void Line(string text)
        {
            string line = $"[{Time.realtimeSinceStartup,8:0.00}s f{Time.frameCount,6}] {text}";
            m_Report?.WriteLine(line);
            Debug.Log("[HMS PlayerTest] " + text);
        }

        void OnLog(string condition, string stackTrace, LogType type)
        {
            if (condition.StartsWith("[HMS PlayerTest]", StringComparison.Ordinal))
                return;
            switch (type)
            {
                case LogType.Error:
                case LogType.Assert:
                    m_Errors++;
                    break;
                case LogType.Exception:
                    m_Exceptions++;
                    break;
                case LogType.Warning:
                    m_Warnings++;
                    if (condition.Contains("MeshletRenderer") || condition.Contains("UnityMeshShader") || condition.Contains("MeshletRayTracing"))
                        Remember("W " + condition);
                    return;
                default:
                    return;
            }
            Remember((type == LogType.Exception ? "X " : "E ") + condition + (string.IsNullOrEmpty(stackTrace) ? "" : " | " + stackTrace.Split('\n')[0]));
        }

        void Remember(string s)
        {
            if (m_FirstErrors.Count < 30)
                m_FirstErrors.Add(s);
            m_Report?.WriteLine("    LOG " + s);
        }

        void OnDestroy()
        {
            Application.logMessageReceived -= OnLog;
            m_Report?.Dispose();
            m_Report = null;
        }

        IEnumerator Start()
        {
            Application.runInBackground = true;
            MeshletRenderer.collectStatsInPlayer = true; // 보고서의 통계 (Direct / Indirect 비교)
            Directory.CreateDirectory(m_OutDir);
            m_Report = new StreamWriter(Path.Combine(m_OutDir, "report.txt"), false) { AutoFlush = true };
            Application.logMessageReceived += OnLog;

            Line($"device={SystemInfo.graphicsDeviceType} {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceVersion}) driver={SystemInfo.graphicsDeviceVendor}");
            Line($"unity={Application.unityVersion} quality={QualitySettings.names[QualitySettings.GetQualityLevel()]} pipeline={GraphicsSettings.currentRenderPipeline?.name} " +
                 $"colorSpace={QualitySettings.activeColorSpace} screen={Screen.width}x{Screen.height} fullscreen={Screen.fullScreenMode} vsync={QualitySettings.vSyncCount}");
            bool ok = MeshShaderNative.TryInitialize(out string reason);
            Line($"plugin init={ok} dll={MeshShaderNative.dllName} reason='{reason}' tier={MeshShaderNative.meshShaderTier} indirect={MeshShaderNative.supportsIndirect} " +
                 $"shadowReceive={MeshShaderNative.supportsShadowReceive}");
            Line($"plugin info='{MeshShaderNative.Info}' lastError='{MeshShaderNative.LastError}'");
            bool urpOk = MeshShaderNative.UrpLayoutMatches(out string urpReason);
            Line($"urp layout match={urpOk} '{urpReason}' urpLighting={MeshletUrpLighting.enabled}");

            m_Camera = Camera.main;
            m_CameraData = m_Camera != null ? m_Camera.GetUniversalAdditionalCameraData() : null;
            m_SceneRenderer = FindRenderer("HMS Template Tree");
            if (m_SceneRenderer == null)
                m_SceneRenderer = FindAnyObjectByType<MeshletRenderer>();
            if (m_Camera == null || m_SceneRenderer == null || m_SceneRenderer.asset == null)
            {
                Line($"FAIL: camera={m_Camera} sceneRenderer={m_SceneRenderer}");
                Finish();
                yield break;
            }
            Line($"scene renderer '{m_SceneRenderer.name}' asset={m_SceneRenderer.asset.name} meshlets={m_SceneRenderer.asset.meshletCount} " +
                 $"materials={string.Join("|", m_SceneRenderer.materials.ConvertAll(m => m != null ? m.name + ":" + m.shader.name : "null"))} status='{m_SceneRenderer.status}'");
            Bounds lb = m_SceneRenderer.asset.localBounds;
            m_Size = Mathf.Max(lb.size.x, lb.size.z);
            m_Height = lb.size.y;
            Line($"asset local bounds center={lb.center} size={lb.size}");

            // ---- 1. 씬 그대로 ----
            yield return Frames(60);
            yield return Shot("scene_lit", m_SceneRenderer);
            m_SceneRenderer.debugMode = MeshletDebugMode.MeshletId;
            yield return Frames(5);
            yield return Shot("scene_meshletid", m_SceneRenderer);
            m_SceneRenderer.debugMode = MeshletDebugMode.MainLightShadow;
            yield return Frames(5);
            yield return Shot("scene_mainlightshadow", m_SceneRenderer);
            m_SceneRenderer.debugMode = MeshletDebugMode.Lit;

            // ---- 2. 인스턴싱 (테스트 구역) ----
            float spacing = m_Size * 1.25f;
            int n = 8;
            float width = spacing * n;
            LookAtArea(width);
            m_Instanced = Create("HMS Instanced", m_Area, r =>
            {
                r.instancing = MeshletInstancingMode.Direct;
                r.instanceSource = MeshletInstanceSource.Grid;
                r.gridCount = new Vector3Int(n, 1, n);
                r.gridSpacing = new Vector3(spacing, spacing, spacing);
                r.gridRandomYaw = 180f;
                r.gridScaleRange = new Vector2(0.8f, 1.2f);
                r.gridMirrorRatio = 0.25f;
                r.gridSeed = 7;
            });
            yield return Frames(10);
            yield return Shot("inst_direct", m_Instanced);
            MeshletGpuStats direct = m_Instanced.lastStats;
            m_Instanced.instancing = MeshletInstancingMode.Indirect;
            yield return Frames(10);
            yield return Shot("inst_indirect", m_Instanced);
            MeshletGpuStats indirect = m_Instanced.lastStats;
            bool same = direct.drawn == indirect.drawn && direct.triangles == indirect.triangles && direct.frustumCulled == indirect.frustumCulled;
            Line($"Direct vs Indirect stats {(same ? "IDENTICAL" : "DIFFERENT")} (instances {m_Instanced.instanceCount}, mirrored {m_Instanced.mirroredInstanceCount})");
            m_Instanced.debugMode = MeshletDebugMode.InstanceId;
            yield return Frames(5);
            yield return Shot("inst_indirect_instanceid", m_Instanced);
            m_Instanced.debugMode = MeshletDebugMode.Lit;
            m_Instanced.gameObject.SetActive(false);

            // ---- 3. 렌더러 배칭 ----
            for (int z = 0; z < 5; z++)
                for (int x = 0; x < 5; x++)
                {
                    var pos = m_Area + new Vector3((x - 2) * spacing * 1.6f, 0f, (z - 2) * spacing * 1.6f);
                    m_Batch.Add(Create($"HMS Batch {x},{z}", pos, r => r.transform.rotation = Quaternion.Euler(0f, (x * 5 + z) * 37f, 0f)));
                }
            yield return Frames(10);
            yield return Shot("batch_25", m_Batch[0]);
            Line($"batch: leader status='{m_Batch[0].batchStatus}' groupSize={m_Batch[0].batchGroupSize}");
            foreach (var r in m_Batch)
                r.gameObject.SetActive(false);

            // ---- 4. 동적 인스턴스 (Burst 잡 + SetInstanceTransforms, 틴트, 숨김) ----
            m_Dynamic = Create("HMS Dynamic", m_Area, r => r.instancing = MeshletInstancingMode.Indirect, go =>
            {
                var wave = go.AddComponent<MeshletInstanceWaveSample>();
                wave.grid = new Vector2Int(16, 16);
                wave.spacing = spacing * 0.6f;
                wave.instanceScale = 0.5f;
                wave.amplitude = m_Height * 0.15f;
                wave.wavelength = spacing * 5f;
                wave.colorize = true;
                wave.hideEvery = 7;
            });
            yield return Frames(30);
            var waveSample = m_Dynamic.GetComponent<MeshletInstanceWaveSample>();
            yield return Shot("dynamic_wave", m_Dynamic);
            Line($"dynamic: instances={m_Dynamic.instanceCount} visible={m_Dynamic.visibleInstanceCount} job={waveSample.lastJobMs:0.000} ms set={waveSample.lastSetMs:0.000} ms " +
                 $"upload={MeshShaderNative.instanceUploadStats}");

            // ---- 5. TAA (모션 벡터 Auto) + 카메라 이동 ----
            if (m_CameraData != null)
                m_CameraData.antialiasing = AntialiasingMode.TemporalAntiAliasing;
            StartOrbit(width * 0.55f);
            yield return Frames(60);
            yield return Shot("dynamic_taa_orbit", m_Dynamic);
            Line($"motion vectors: status='{m_Dynamic.motionVectorStatus}' mvFrame={m_Dynamic.motionVectorFrame} now={Time.frameCount}");
            m_Dynamic.debugMode = MeshletDebugMode.MainLightShadow;
            yield return Frames(10);
            yield return Shot("dynamic_mainlightshadow", m_Dynamic);
            Line($"shadows: cast='{m_Dynamic.shadowStatus}' castFrame={m_Dynamic.shadowFrame} receive='{m_Dynamic.shadowReceiveStatus}' receiveFrame={m_Dynamic.shadowReceiveFrame} now={Time.frameCount}");
            m_Dynamic.debugMode = MeshletDebugMode.Lit;

            // ---- 6. soak ----
            yield return RayTracing();

            yield return Soak();
            Finish();
        }

        // ------------------------------------------------------------------
        // 레이트레이싱 그림자 (2026-11-30)
        // ------------------------------------------------------------------

        const int k_W = 1280, k_H = 720;
        bool m_ExpectReceivers;
        int m_RendererIndex = -1;
        string m_RtHard = "SKIPPED", m_RtSoft = "SKIPPED", m_RtReceivers = "SKIPPED";
        RenderTexture m_Rt;
        Texture2D m_Tex, m_ShadowTex;
        Color32[] m_Image;
        byte[] m_Shadow;
        int m_ShadowWidth, m_ShadowHeight;

        static MeshletRenderer FindRenderer(string name)
        {
            GameObject go = GameObject.Find(name);
            return go != null ? go.GetComponent<MeshletRenderer>() : null;
        }

        /// <summary>frames 프레임 뒤 카메라 RT 를 읽는다 (m_Image). png 이름을 주면 저장.</summary>
        IEnumerator Grab(int frames, string png)
        {
            yield return Frames(frames);
            yield return new WaitForEndOfFrame();
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = m_Rt;
            m_Tex.ReadPixels(new Rect(0, 0, k_W, k_H), 0, 0);
            m_Tex.Apply();
            RenderTexture.active = prev;
            m_Image = m_Tex.GetPixels32();
            if (png != null)
                File.WriteAllBytes(Path.Combine(m_OutDir, $"{++m_ShotIndex:00}_{png}.png"), m_Tex.EncodeToPNG());
        }

        /// <summary>이 카메라의 레이트레이싱 그림자 텍스처 (R8) 를 읽는다 (m_Shadow). 없으면 false.</summary>
        bool ReadShadow(string png)
        {
            RenderTexture s = MeshletRayTracing.GetShadowTexture(m_Camera);
            if (s == null)
                return false;
            if (m_ShadowTex == null || m_ShadowTex.width != s.width || m_ShadowTex.height != s.height)
                m_ShadowTex = new Texture2D(s.width, s.height, TextureFormat.R8, false, true);
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = s;
            m_ShadowTex.ReadPixels(new Rect(0, 0, s.width, s.height), 0, 0);
            m_ShadowTex.Apply();
            RenderTexture.active = prev;
            m_Shadow = m_ShadowTex.GetRawTextureData<byte>().ToArray();
            m_ShadowWidth = s.width;
            m_ShadowHeight = s.height;
            if (png != null)
                File.WriteAllBytes(Path.Combine(m_OutDir, $"{++m_ShotIndex:00}_{png}.png"), m_ShadowTex.EncodeToPNG());
            return true;
        }

        static float Lum(Color32 c) => (0.299f * c.r + 0.587f * c.g + 0.114f * c.b) / 255f;

        /// <summary>
        /// 이미지의 그림자 (그림자 없는 이미지보다 15 % 넘게 어두움) 와 그림자 텍스처 (&lt; 0.5) 의 일치 (빛 받는 픽셀 중 %).
        /// rtSceneReceiverTest.cs 와 같은 식.
        /// </summary>
        string Agreement(Color32[] image, Color32[] unshadowed, out float both, out float imageOnly)
        {
            int n = 0, nBoth = 0, nImage = 0, nRt = 0;
            for (int y = 0; y < k_H; y++)
            {
                int sy = Mathf.Min(m_ShadowHeight - 1, y * m_ShadowHeight / k_H);
                for (int x = 0; x < k_W; x++)
                {
                    int i = y * k_W + x;
                    float lu = Lum(unshadowed[i]);
                    if (lu < 0.25f)
                        continue;
                    n++;
                    bool inImage = Lum(image[i]) < lu * 0.85f;
                    bool inRt = m_Shadow[sy * m_ShadowWidth + Mathf.Min(m_ShadowWidth - 1, x * m_ShadowWidth / k_W)] < 128;
                    if (inImage && inRt) nBoth++;
                    else if (inImage) nImage++;
                    else if (inRt) nRt++;
                }
            }
            n = Mathf.Max(1, n);
            both = 100f * nBoth / n;
            imageOnly = 100f * nImage / n;
            return $"lit px {n}: both {both:0.00}%, image only {imageOnly:0.00}%, rt texture only {100f * nRt / n:0.00}%";
        }

        IEnumerator RayTracing()
        {
            MeshletRenderer tree = FindRenderer("HMS Template Tree"), gate = FindRenderer("HMS Template Gate");
            GameObject ground = GameObject.Find("HMS Ground");
            Line($"rt: supported={MeshletRayTracing.supported} reason='{MeshletRayTracing.unavailableReason}' supportsRayTracing={SystemInfo.supportsRayTracing} " +
                 $"inline={SystemInfo.supportsInlineRayTracing} tree={tree != null} gate={gate != null} ground={ground != null}");
            if (!MeshletRayTracing.supported || tree == null || ground == null || m_CameraData == null)
            {
                Line("rt: SKIPPED (no ray tracing support or no test scene objects)");
                yield break;
            }
            var targets = new List<MeshletRenderer> { tree };
            if (gate != null)
                targets.Add(gate);
            void SetRayTracing(bool on)
            {
                foreach (MeshletRenderer r in targets)
                    r.rayTracing = on;
            }

            // 테스트 구역의 것들은 끄고, 씬 카메라 자리에서 RT 로 그린다
            m_Dynamic.gameObject.SetActive(false);
            m_Orbit = false;
            m_CameraData.antialiasing = AntialiasingMode.None;
            m_Camera.transform.SetPositionAndRotation(m_SceneCamPos, m_SceneCamRot);
            if (m_RendererIndex >= 0)
            {
                m_CameraData.SetRenderer(m_RendererIndex);
                Line($"rt: camera uses renderer {m_RendererIndex} ({m_CameraData.scriptableRenderer?.GetType().Name})");
            }
            m_Rt = new RenderTexture(k_W, k_H, 24, RenderTextureFormat.ARGB32);
            m_Tex = new Texture2D(k_W, k_H, TextureFormat.RGBA32, false);
            m_Camera.targetTexture = m_Rt;
            var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            float shadowDistanceWas = urp != null ? urp.shadowDistance : 0f;
            int errorsBefore = m_Errors + m_Exceptions;

            // ---- 하드 섀도 ----
            MeshletRayTracing.lightAngularDiameter = 0f;
            MeshletRayTracing.sceneReceivers = false;
            SetRayTracing(false);
            m_CameraData.renderShadows = false;
            yield return Grab(8, "rt_no_shadows");
            Color32[] unshadowed = m_Image;
            m_CameraData.renderShadows = true;
            yield return Grab(8, "rt_shadowmap");
            Color32[] shadowMap = m_Image;
            SetRayTracing(true);
            yield return Grab(8, "rt_hard");
            Color32[] hard = m_Image;
            if (!ReadShadow("rt_hard_shadow_texture"))
            {
                m_RtHard = "FAIL (no shadow texture: " + MeshletRayTracing.status + ")";
                Line("rt hard: " + m_RtHard + " renderer='" + tree.rayTracingStatus + "'");
                m_Camera.targetTexture = null;
                yield break;
            }
            int dark = 0;
            foreach (byte b in m_Shadow)
                if (b < 128) dark++;
            float darkFraction = 100f * dark / Mathf.Max(1, m_Shadow.Length);
            bool receiving = tree.rayTracingStatus.StartsWith("받는 중", StringComparison.Ordinal);
            Line($"rt hard: renderer status='{tree.rayTracingStatus}' mode='{MeshletRayTracing.modeStatus}'");
            Line($"rt hard: {MeshletRayTracing.status}");
            Line($"rt hard: shadow texture {m_ShadowWidth}x{m_ShadowHeight}, shadowed {darkFraction:0.00}% | shadow map image: {Agreement(shadowMap, unshadowed, out _, out _)}");
            Line($"rt hard: receivers off: {Agreement(hard, unshadowed, out float nearOffBoth, out _)}");
            m_RtHard = receiving && darkFraction > 0.5f && m_Errors + m_Exceptions == errorsBefore ? "OK" : "FAIL";

            // ---- URP 수신자: 켬 / 섀도 거리 밖 켬 / 끔 ----
            MeshletRayTracing.sceneReceivers = true;
            yield return Grab(8, "rt_hard_receivers_on");
            ReadShadow(null);
            Line($"rt receivers on : {Agreement(m_Image, unshadowed, out float nearOnBoth, out float nearOnImageOnly)} [{MeshletRayTracing.sceneReceiverStatus}]");
            bool? variant = MeshletRayTracing.screenShadowVariantAvailable;
            Line($"rt variant probe: screenShadowVariantAvailable={(variant.HasValue ? variant.Value.ToString() : "null (not checked)")} warnings so far={m_Warnings}");
            Line($"rt keywords after frame: SCREEN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_SCREEN")} MAIN={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS")} " +
                 $"CASCADE={Shader.IsKeywordEnabled("_MAIN_LIGHT_SHADOWS_CASCADE")} _MainLightShadowParams={Shader.GetGlobalVector("_MainLightShadowParams")}");
            float farOnBoth = 0f, farOffBoth = 0f;
            if (urp != null)
            {
                float distance = Vector3.Distance(m_Camera.transform.position, tree.transform.position);
                urp.shadowDistance = distance * 0.35f; // 장면 전체가 섀도맵 밖
                yield return Grab(8, "rt_far_receivers_on");
                ReadShadow(null);
                Line($"rt far (shadowDistance {urp.shadowDistance:0.0} m, scene at {distance:0.0} m) receivers on : {Agreement(m_Image, unshadowed, out farOnBoth, out _)}");
                MeshletRayTracing.sceneReceivers = false;
                yield return Grab(8, "rt_far_receivers_off");
                ReadShadow(null);
                Line($"rt far receivers off: {Agreement(m_Image, unshadowed, out farOffBoth, out _)}");
                urp.shadowDistance = shadowDistanceWas;
                // 변형이 빌드에 있으면: 섀도 거리 밖에서도 그림자 영역이 그대로 (켬 ≈ 가까울 때 켬), 끄면 meshlet 것만 남는다
                bool works = farOnBoth > 0.9f * nearOnBoth && farOnBoth > farOffBoth * 1.2f && nearOnImageOnly < 0.05f;
                // 동작하지 않을 때: 탐침이 "변형 없음" 을 알아냈으면 (경고 + 걸지 않음) 예상한 결과, 아니면 실패
                m_RtReceivers = works ? "OK"
                    : variant == false ? $"STRIPPED (detected: far on {farOnBoth:0.00}% = far off {farOffBoth:0.00}%, status '{MeshletRayTracing.sceneReceiverStatus}')"
                    : $"FAIL (not working but probe says available={variant}: far on {farOnBoth:0.00}% vs near on {nearOnBoth:0.00}% / far off {farOffBoth:0.00}%)";
            }
            Line($"rt receivers: {m_RtReceivers} (near off {nearOffBoth:0.00}%, near on {nearOnBoth:0.00}%, far on {farOnBoth:0.00}%, far off {farOffBoth:0.00}%)");

            // ---- 소프트 섀도 + 디노이즈 vs 기준 (픽셀당 16 레이 × 32 프레임) ----
            MeshletRayTracing.sceneReceivers = true;
            MeshletRayTracing.lightAngularDiameter = 0.53f;
            MeshletRayTracing.samplesPerPixel = 16;
            MeshletRayTracing.denoise = false;
            yield return Frames(3);
            yield return new WaitForEndOfFrame();
            ReadShadow(null);
            var sum = new double[m_Shadow.Length];
            const int kReferenceFrames = 32;
            for (int f = 0; f < kReferenceFrames; f++)
            {
                yield return new WaitForEndOfFrame();
                ReadShadow(null);
                for (int i = 0; i < sum.Length && i < m_Shadow.Length; i++)
                    sum[i] += m_Shadow[i];
            }
            MeshletRayTracing.samplesPerPixel = 1;
            yield return Frames(2); // 디노이즈 끈 프레임 = 누적 초기화
            MeshletRayTracing.denoise = true;
            yield return Grab(60, "rt_soft_denoised");
            ReadShadow("rt_soft_shadow_texture");
            double all = 0, pen = 0;
            int penCount = 0, outsideBad = 0, count = Mathf.Min(sum.Length, m_Shadow.Length);
            for (int i = 0; i < count; i++)
            {
                double reference = sum[i] / kReferenceFrames / 255.0, d = m_Shadow[i] / 255.0 - reference;
                all += d * d;
                if (reference > 0.02 && reference < 0.98) { pen += d * d; penCount++; }
                else if (Math.Abs(d) > 0.1) outsideBad++;
            }
            double penRmse = Math.Sqrt(pen / Math.Max(1, penCount)) * 255.0;
            Line($"rt soft: mode='{MeshletRayTracing.modeStatus}' vs reference ({kReferenceFrames} x 16 rays): RMSE all {Math.Sqrt(all / Math.Max(1, count)) * 255.0:0.00}/255, " +
                 $"penumbra ({100.0 * penCount / Math.Max(1, count):0.0}% px) RMSE {penRmse:0.00}/255, outside penumbra |err| > 25/255: {100.0 * outsideBad / Math.Max(1, count):0.000}%");
            m_RtSoft = penCount > 0 && penRmse < 40.0 && 100.0 * outsideBad / Math.Max(1, count) < 0.5 && m_Errors + m_Exceptions == errorsBefore ? "OK" : "FAIL";

            // ---- 화면으로: TAA + 카메라 이동 (소프트 + 디노이즈 + URP 수신자) ----
            m_Camera.targetTexture = null;
            m_CameraData.antialiasing = AntialiasingMode.TemporalAntiAliasing;
            Vector3 orbitCenterWas = m_OrbitCenter;
            m_OrbitCenter = new Vector3(5f, 2.5f, 0f);
            StartOrbit(11f);
            yield return Frames(120);
            yield return Shot("rt_soft_taa_orbit_screen", tree);
            m_Orbit = false;
            m_OrbitCenter = orbitCenterWas;
            m_CameraData.antialiasing = AntialiasingMode.None;
            m_Camera.transform.SetPositionAndRotation(m_SceneCamPos, m_SceneCamRot);
            yield return Frames(30);
            yield return Shot("rt_soft_screen", tree);
            if (m_Errors + m_Exceptions != errorsBefore)
                m_RtSoft = "FAIL (errors during on-screen run)";
            Line($"RT RESULT hard={m_RtHard} soft={m_RtSoft} receivers={m_RtReceivers}");
            // soak 동안에도 레이트레이싱 (소프트 + 디노이즈 + URP 수신자) 을 켠 채로 둔다
        }

        IEnumerator Soak()
        {
            Line($"soak start: {m_SoakSeconds:0} s");
            float start = Time.realtimeSinceStartup;
            float nextSwitch = start, nextLog = start + 10f;
            int config = 0, frames = 0;
            float maxDt = 0f;
            ulong draws0 = MeshShaderNative.meshletDrawCount;
            long rtPasses0 = MeshletRayTracing.shadowPassCount, rtReceivers0 = MeshletRayTracing.receiverPassCount;
            var names = new[] { "direct", "indirect", "batch", "dynamic+taa", "dynamic", "scene" };
            while (Time.realtimeSinceStartup - start < m_SoakSeconds)
            {
                float now = Time.realtimeSinceStartup;
                if (now >= nextSwitch)
                {
                    ApplyConfig(config % names.Length);
                    config++;
                    nextSwitch = now + 5f;
                }
                frames++;
                maxDt = Mathf.Max(maxDt, Time.unscaledDeltaTime);
                if (now >= nextLog)
                {
                    ulong draws = MeshShaderNative.meshletDrawCount;
                    Line($"soak t={now - start,5:0}s cfg={names[(config - 1) % names.Length],-12} fps={frames / 10f,6:0.0} maxDt={maxDt * 1000f,6:0.0} ms " +
                         $"meshletDraws/s={(draws - draws0) / 10f,8:0} fails={MeshShaderNative.failCount} err={m_Errors} exc={m_Exceptions} " +
                         $"mono={GC.GetTotalMemory(false) / (1024 * 1024)} MB lastError='{MeshShaderNative.LastError}' " +
                         $"rtPasses/s={(MeshletRayTracing.shadowPassCount - rtPasses0) / 10f:0} rtReceiverPasses/s={(MeshletRayTracing.receiverPassCount - rtReceivers0) / 10f:0}");
                    rtPasses0 = MeshletRayTracing.shadowPassCount;
                    rtReceivers0 = MeshletRayTracing.receiverPassCount;
                    frames = 0;
                    maxDt = 0f;
                    draws0 = draws;
                    nextLog = now + 10f;
                }
                yield return null;
            }
            Line("soak end");
        }

        void ApplyConfig(int c)
        {
            bool scene = c == 5;
            m_Instanced.gameObject.SetActive(c == 0 || c == 1);
            m_Instanced.instancing = c == 1 ? MeshletInstancingMode.Indirect : MeshletInstancingMode.Direct;
            foreach (var r in m_Batch)
                r.gameObject.SetActive(c == 2);
            m_Dynamic.gameObject.SetActive(c == 3 || c == 4);
            if (m_CameraData != null)
                m_CameraData.antialiasing = c == 3 ? AntialiasingMode.TemporalAntiAliasing : AntialiasingMode.None;
            if (scene)
            {
                m_Orbit = false;
                m_Camera.transform.SetPositionAndRotation(m_SceneCamPos, m_SceneCamRot);
            }
            else if (!m_Orbit)
                StartOrbit(m_Size * 1.25f * 8f * 0.55f);
        }

        Vector3 m_SceneCamPos;
        Quaternion m_SceneCamRot;

        void LookAtArea(float width)
        {
            m_SceneCamPos = m_Camera.transform.position;
            m_SceneCamRot = m_Camera.transform.rotation;
            m_OrbitCenter = m_Area + Vector3.up * m_Height * 0.4f;
            var pos = m_Area + new Vector3(0f, width * 0.35f, -width * 0.9f);
            m_Camera.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(m_OrbitCenter - pos));
        }

        void StartOrbit(float radius)
        {
            m_Orbit = true;
            m_OrbitRadius = radius;
        }

        void Update()
        {
            if (!m_Orbit || m_Camera == null)
                return;
            m_OrbitAngle += Time.deltaTime * 20f;
            float a = m_OrbitAngle * Mathf.Deg2Rad;
            var pos = m_OrbitCenter + new Vector3(Mathf.Sin(a) * m_OrbitRadius * 1.6f, m_OrbitRadius * 0.6f, -Mathf.Cos(a) * m_OrbitRadius * 1.6f);
            m_Camera.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(m_OrbitCenter - pos));
        }

        MeshletRenderer Create(string name, Vector3 position, Action<MeshletRenderer> configure, Action<GameObject> addMore = null)
        {
            var go = new GameObject(name);
            go.SetActive(false);
            go.transform.position = position;
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = m_SceneRenderer.asset;
            r.materials = new List<Material>(m_SceneRenderer.materials);
            r.collectStats = true;
            r.debugMode = MeshletDebugMode.Lit;
            r.SyncSubmeshVisibility();
            configure?.Invoke(r);
            addMore?.Invoke(go);
            go.SetActive(true);
            return r;
        }

        IEnumerator Frames(int count)
        {
            for (int i = 0; i < count; i++)
                yield return null;
        }

        IEnumerator Shot(string label, MeshletRenderer statsFrom)
        {
            string file = Path.Combine(m_OutDir, $"{++m_ShotIndex:00}_{label}.png");
            ScreenCapture.CaptureScreenshot(file);
            yield return Frames(3);
            MeshletGpuStats s = statsFrom != null ? statsFrom.lastStats : default;
            Line($"shot {Path.GetFileName(file)}: stats valid={s.valid} tested={s.tested} frustum={s.frustumCulled} cone={s.coneCulled} drawn={s.drawn} tris={s.triangles} " +
                 $"inst={s.instancesTested}/{s.instancesCulled} | meshletDraws={MeshShaderNative.meshletDrawCount} fails={MeshShaderNative.failCount} " +
                 $"err={m_Errors} exc={m_Exceptions} status='{statsFrom?.status}'");
        }

        void Finish()
        {
            bool pass = MeshShaderNative.isLoaded && MeshShaderNative.meshletDrawCount > 0 && MeshShaderNative.failCount == 0 && m_Errors == 0 && m_Exceptions == 0;
            // 레이트레이싱: 건너뛴 것 (미지원 장치 / 예전 씬) 은 실패로 치지 않는다. URP 수신자는 -hmsExpectReceivers 1 일 때만
            pass &= !m_RtHard.StartsWith("FAIL", StringComparison.Ordinal) && !m_RtSoft.StartsWith("FAIL", StringComparison.Ordinal) &&
                    !m_RtReceivers.StartsWith("FAIL", StringComparison.Ordinal);
            if (m_ExpectReceivers)
                pass &= m_RtReceivers == "OK";
            Line($"RT RESULT hard={m_RtHard} soft={m_RtSoft} receivers={m_RtReceivers} (expectReceivers={m_ExpectReceivers})");
            Line($"RESULT {(pass ? "PASS" : "FAIL")}: meshletDraws={MeshShaderNative.meshletDrawCount} fails={MeshShaderNative.failCount} errors={m_Errors} exceptions={m_Exceptions} warnings={m_Warnings} " +
                 $"lastError='{MeshShaderNative.LastError}'");
            foreach (var e in m_FirstErrors)
                m_Report?.WriteLine("  first: " + e);
            m_Report?.Flush();
            Application.Quit(pass ? 0 : 1);
        }
    }
}
