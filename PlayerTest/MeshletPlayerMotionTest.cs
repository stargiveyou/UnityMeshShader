// 모션 벡터 비교 (플레이어 빌드, 2026-12-24): 같은 자리의 MeshRenderer (카메라 A) 와 MeshletRenderer (카메라 B) 가 쓴 URP 모션 벡터 텍스처를 견준다.
// HMS_PLAYER_TEST 정의가 있는 빌드에서만 컴파일된다. 빌드: Source~/Tests/gbufferMotionPlayer.cs
//
// 실행: MotionTest.exe -screen-fullscreen 0 -screen-width 320 -screen-height 180 -hmsMotion <출력 폴더> -logFile <log>
//   (-hmsMotion 이 없으면 아무것도 하지 않는다. -batchmode 플레이어는 카메라를 그리지 않아 SKIP)
//   결과: <출력 폴더>/report.txt, 종료 코드 0 = PASS, 1 = FAIL, 2 = SKIP
// 플레이어에서 하는 이유: URP 17.7 은 Time.frameCount 가 아니라 엔진의 모션 벡터 프레임 번호로 이전 프레임을 정한다. -batchmode 에디터에서는
//   이 번호가 0 에 머물러 견줄 수 없다. 번호가 단계마다 오르지 않으면 SKIP.
// 구성: 렌더러 0 = Deferred+ (meshlet 은 G 버퍼), 1 = Forward+, 2 / 3 = 같은 것 + Screen Space Reflection (2026-12-25, 모션 벡터를 프리패스 뒤에 그린다)  ×  인스턴싱 끔 / Direct / Indirect / 렌더러 배칭. HiZ 켬, 앞에 가리개 —
//   Direct 와 인스턴싱 끔도 모션 벡터 패스에서 meshlet 단위 HiZ 로 거르도록 MeshletHiZ.buildForDirect 를 켠다 (가려진 meshlet 이 있었는지도 확인).
//   단계마다 Update 에서 옮기고, 엔진이 두 카메라를 그린 다음 프레임의 Update 에서 읽는다 (실제 게임과 같은 순서).

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader.PlayerTest
{
    public sealed class MeshletPlayerMotionTest : MonoBehaviour
    {
        const int k_W = 640, k_H = 360, k_LayerBoth = 29, k_LayerA = 30, k_LayerB = 31;
        const int k_SettleFrames = 6;
        const float k_Timeout = 90f;

        enum Kind { Single, Direct, Indirect, Batched }

        struct Step
        {
            public string name;
            public int compare; // 0 = 비교 안 함, 1 = 움직임이 있어야 함, 2 = 움직임이 없어야 함
            public Action act;
        }

        sealed class CopyPass : ScriptableRenderPass
        {
            sealed class Data { public TextureHandle source, target; public CopyPass owner; }

            public RTHandle target;
            public bool valid;

            public CopyPass()
            {
                renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
                ConfigureInput(ScriptableRenderPassInput.Motion);
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                if (!resources.motionVectorColor.IsValid())
                    return;
                using var builder = renderGraph.AddUnsafePass<Data>("HMS Motion Copy", out var data);
                data.owner = this;
                data.source = resources.motionVectorColor;
                data.target = renderGraph.ImportTexture(target);
                builder.UseTexture(data.source, AccessFlags.Read);
                builder.UseTexture(data.target, AccessFlags.Write);
                builder.AllowPassCulling(false);
                builder.SetRenderFunc((Data d, UnsafeGraphContext context) =>
                {
                    CommandBufferHelpers.GetNativeCommandBuffer(context.cmd).CopyTexture(d.source, d.target);
                    d.owner.valid = true;
                });
            }
        }

        string m_OutDir;
        readonly StringBuilder m_Log = new StringBuilder();
        int m_Failed, m_Exceptions;
        bool m_Skipped, m_Done;
        ulong m_FailsBefore;

        readonly Camera[] m_Cameras = new Camera[2];
        readonly CopyPass[] m_Copies = new CopyPass[2];
        readonly RenderTexture[] m_Color = new RenderTexture[2], m_Motion = new RenderTexture[2];
        readonly int[] m_DrawnFrame = { -1, -1 }, m_DrawnEngineFrame = { -1, -1 };
        Func<int> m_EngineFrame; // null = 이 URP 는 Time.frameCount 를 쓴다

        Mesh m_Mesh;
        MeshletAsset m_Asset;
        Material m_Material;
        GameObject m_RootA, m_RootB, m_Occluder;
        MeshletRenderer m_Meshlets;
        readonly List<GameObject> m_PartsA = new List<GameObject>(), m_PartsB = new List<GameObject>();

        readonly List<Step> m_Steps = new List<Step>();
        int m_Step = -1, m_LastEngineFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-hmsMotion");
            if (i < 0 || i + 1 >= args.Length)
                return;
            new GameObject("HMS Motion Test").AddComponent<MeshletPlayerMotionTest>().m_OutDir = args[i + 1];
        }

        void Check(bool ok, string text)
        {
            if (!ok)
                m_Failed++;
            m_Log.AppendLine((ok ? "ok   " : "FAIL ") + text);
        }

        void OnLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert)
                return;
            if (m_Exceptions++ < 10)
                m_Log.AppendLine($"LOG  {type}: {condition} | {stackTrace?.Split('\n')[0]}");
        }

        void Finish()
        {
            if (m_Done)
                return;
            m_Done = true;
            Check(m_Exceptions == 0, $"errors in the log {m_Exceptions}");
            Check(MeshShaderNative.failCount == m_FailsBefore, $"plugin failures {MeshShaderNative.failCount - m_FailsBefore} '{MeshShaderNative.LastError}'");
            string report = (m_Failed > 0 ? $"FAIL ({m_Failed})" : m_Skipped ? "SKIP" : "PASS") + "\n" + m_Log;
            Directory.CreateDirectory(m_OutDir);
            File.WriteAllText(Path.Combine(m_OutDir, "report.txt"), report);
            Debug.Log("[HMS Motion Test] " + report);
            Application.Quit(m_Failed > 0 ? 1 : m_Skipped ? 2 : 0);
        }

        void Start()
        {
            Application.runInBackground = true;
            Application.logMessageReceived += OnLog;
            if (!MeshShaderNative.TryInitialize(out string reason))
            {
                Check(false, "plugin not available: " + reason);
                Finish();
                return;
            }
            m_FailsBefore = MeshShaderNative.failCount;
            MeshletHiZ.buildForDirect = true;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type bridge = assembly.GetType("Unity.RenderPipelines.Core.Runtime.Shared.RendererUpdateManagerBridge") ??
                              assembly.GetType("UnityEngine.Rendering.RendererUpdateManagerBridge");
                MethodInfo get = bridge?.GetMethod("GetMotionVectorFrameIndex", flags) ?? bridge?.GetProperty("motionVectorFrameIndex", flags)?.GetGetMethod(true);
                if (get != null)
                    m_EngineFrame = () => Convert.ToInt32(get.Invoke(null, null));
            }
            var pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            m_Log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, {SystemInfo.graphicsDeviceType}, pipeline {pipeline?.name}, " +
                             $"renderers {pipeline?.rendererDataList.Length}, batch mode {Application.isBatchMode}, frames counted by {(m_EngineFrame != null ? "the engine" : "Time.frameCount")}");

            // 빌드 스크립트가 씬에 둔 물체: URP Lit 머티리얼과 그 변형이 빌드에 들어가게 한다
            var template = GameObject.Find("HMS Motion Template");
            if (pipeline == null || template == null)
            {
                Check(false, "the scene or the pipeline is not the one of gbufferMotionPlayer.cs");
                Finish();
                return;
            }
            m_Material = template.GetComponent<MeshRenderer>().sharedMaterial;
            template.SetActive(false);
            m_Mesh = Torus(64, 28, 1.8f, 0.7f);
            m_Asset = ScriptableObject.CreateInstance<MeshletAsset>();
            m_Asset.name = m_Mesh.name;
            m_Asset.SetData(MeshletBuilder.Build(m_Mesh, new MeshletBuildSettings()));

            for (int i = 0; i < 2; i++)
            {
                m_Color[i] = new RenderTexture(k_W, k_H, 24, RenderTextureFormat.ARGB32);
                m_Color[i].Create();
                m_Motion[i] = new RenderTexture(k_W, k_H, 0, GraphicsFormat.R16G16_SFloat);
                m_Motion[i].Create();
                m_Copies[i] = new CopyPass { target = RTHandles.Alloc(m_Motion[i]) };
                var go = new GameObject("HMS Motion Camera " + "AB"[i]);
                Camera c = m_Cameras[i] = go.AddComponent<Camera>();
                c.clearFlags = CameraClearFlags.SolidColor;
                c.backgroundColor = Color.black;
                c.cullingMask = 1 << (i == 0 ? k_LayerA : k_LayerB) | 1 << k_LayerBoth;
                c.fieldOfView = 45f;
                c.nearClipPlane = 0.3f;
                c.farClipPlane = 60f;
                c.targetTexture = m_Color[i];
                var data = c.GetUniversalAdditionalCameraData();
                data.renderPostProcessing = false;
                data.antialiasing = AntialiasingMode.None;
            }
            RenderPipelineManager.beginCameraRendering += OnBegin;

            m_RootA = new GameObject("HMS Motion A");
            m_RootB = new GameObject("HMS Motion B") { layer = k_LayerB };
            m_Meshlets = AddMeshlets(m_RootB);
            m_Occluder = GameObject.CreatePrimitive(PrimitiveType.Cube);
            m_Occluder.layer = k_LayerBoth;
            m_Occluder.transform.SetPositionAndRotation(new Vector3(1.2f, 0.4f, -3f), Quaternion.identity);
            m_Occluder.transform.localScale = new Vector3(3.2f, 2f, 0.2f);
            m_Occluder.GetComponent<MeshRenderer>().sharedMaterial = m_Material;

            string[] paths = { "Deferred+", "Forward+", "Deferred+ SSR", "Forward+ SSR" }; // gbufferMotionPlayer.cs 의 renderers
            for (int r = 0; r < Mathf.Min(paths.Length, pipeline.rendererDataList.Length); r++)
                foreach (Kind kind in new[] { Kind.Single, Kind.Direct, Kind.Indirect, Kind.Batched })
                    AddSteps(r, paths[r], kind);
        }

        MeshletRenderer AddMeshlets(GameObject go)
        {
            go.SetActive(false);
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = m_Asset;
            r.materials = new List<Material> { m_Material };
            r.collectStats = MeshletRenderer.collectStatsInPlayer = true;
            r.debugMode = MeshletDebugMode.Lit;
            r.motionVectors = MeshletMotionVectorMode.Always;
            go.SetActive(true);
            return r;
        }

        static Mesh Torus(int rings, int sides, float radius, float tube)
        {
            int stride = sides + 1;
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var triangles = new List<int>();
            for (int i = 0; i <= rings; i++)
                for (int j = 0; j <= sides; j++)
                {
                    float a = 2f * Mathf.PI * (i % rings) / rings, b = 2f * Mathf.PI * (j % sides) / sides;
                    var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                    Vector3 normal = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
                    vertices.Add(outward * radius + normal * tube);
                    normals.Add(normal);
                }
            for (int i = 0; i < rings; i++)
                for (int j = 0; j < sides; j++)
                {
                    int a = i * stride + j, b = a + stride;
                    triangles.AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
                }
            var mesh = new Mesh { name = "HMS Motion Torus" };
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        // ------------------------------------------------------------------
        // 단계
        // ------------------------------------------------------------------

        void AddSteps(int renderer, string path, Kind kind)
        {
            var eye = new Vector3(0f, 3f, -8f);
            var look = new Vector3(20f, 0f, 0f);
            Matrix4x4[] parts = Parts(kind, false), moved = Parts(kind, true);
            void Add(string name, int compare, Action act) => m_Steps.Add(new Step { name = $"{path}, {kind}: {name}", compare = compare, act = act });

            Add("prime", 0, () =>
            {
                foreach (Camera c in m_Cameras)
                    c.GetUniversalAdditionalCameraData().SetRenderer(renderer);
                Arrange(kind, parts, false);
                Aim(eye, look);
                Place(Vector3.zero, 0f);
            });
            for (int i = 0; i < k_SettleFrames; i++)
                Add("settle", 0, null);
            Add("nothing moves", 2, null);
            Add("camera moves", 1, () => Aim(eye + new Vector3(0.12f, 0.05f, 0.1f), look + new Vector3(0.4f, -0.9f, 0f)));
            Add("object moves", 1, () => Place(new Vector3(-0.1f, 0.03f, 0.08f), 2.5f));
            Add("camera and object move", 1, () =>
            {
                Aim(eye + new Vector3(-0.05f, 0f, 0.2f), look + new Vector3(-0.3f, 0.6f, 0f));
                Place(new Vector3(0.05f, 0f, 0.1f), -1.5f);
            });
            if (kind != Kind.Single)
                Add("parts move", 1, () => Arrange(kind, moved, true));
            Add("nothing moves again", 2, null);
        }

        static Matrix4x4[] Parts(Kind kind, bool moved)
        {
            if (kind == Kind.Single)
                return new[] { Matrix4x4.identity };
            var parts = new List<Matrix4x4>();
            for (int z = -2; z <= 2; z++)
                for (int x = -2; x <= 2; x++)
                {
                    int i = parts.Count;
                    var position = new Vector3(1.3f * x, 0.1f * (x + z), 1.3f * z);
                    Quaternion rotation = Quaternion.Euler(15f * z, 23f * x, 0f);
                    if (moved)
                    {
                        position += new Vector3(0.06f * (i % 3 - 1), 0.04f * (i % 2), 0.05f);
                        rotation *= Quaternion.Euler(0f, 3f * (i % 5 - 2), 0f);
                    }
                    parts.Add(Matrix4x4.TRS(position, rotation, Vector3.one * 0.25f));
                }
            return parts.ToArray();
        }

        void Arrange(Kind kind, Matrix4x4[] parts, bool keepMotion)
        {
            SetParts(m_PartsA, m_RootA.transform, parts, k_LayerA, go =>
            {
                go.AddComponent<MeshFilter>().sharedMesh = m_Mesh;
                var r = go.AddComponent<MeshRenderer>();
                r.sharedMaterial = m_Material;
                r.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
            });
            SetParts(m_PartsB, m_RootB.transform, kind == Kind.Batched ? parts : Array.Empty<Matrix4x4>(), k_LayerB, go => AddMeshlets(go));
            m_Meshlets.enabled = kind != Kind.Batched;
            m_Meshlets.instancing = kind == Kind.Direct ? MeshletInstancingMode.Direct : kind == Kind.Indirect ? MeshletInstancingMode.Indirect : MeshletInstancingMode.Off;
            if (kind == Kind.Direct || kind == Kind.Indirect)
                m_Meshlets.SetInstances(parts, keepMotion);
        }

        static void SetParts(List<GameObject> list, Transform root, Matrix4x4[] parts, int layer, Action<GameObject> setup)
        {
            while (list.Count < parts.Length)
            {
                var go = new GameObject($"{root.name} {list.Count}") { layer = layer };
                go.transform.SetParent(root, false);
                setup(go);
                list.Add(go);
            }
            for (int i = 0; i < list.Count; i++)
            {
                list[i].SetActive(i < parts.Length);
                if (i >= parts.Length)
                    continue;
                list[i].transform.SetLocalPositionAndRotation(parts[i].GetColumn(3), parts[i].rotation);
                list[i].transform.localScale = parts[i].lossyScale;
            }
        }

        void Aim(Vector3 position, Vector3 euler)
        {
            foreach (Camera c in m_Cameras)
                c.transform.SetPositionAndRotation(position, Quaternion.Euler(euler));
        }

        void Place(Vector3 position, float yaw)
        {
            m_RootA.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
            m_RootB.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
        }

        // ------------------------------------------------------------------
        // 프레임
        // ------------------------------------------------------------------

        void OnBegin(ScriptableRenderContext context, Camera camera)
        {
            int i = Array.IndexOf(m_Cameras, camera);
            if (i < 0)
                return;
            m_DrawnFrame[i] = Time.frameCount;
            m_DrawnEngineFrame[i] = m_EngineFrame != null ? m_EngineFrame() : Time.frameCount;
            camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(m_Copies[i]);
        }

        void Update()
        {
            if (m_Done)
                return;
            if (Time.realtimeSinceStartup > k_Timeout)
            {
                Check(false, $"timeout at step {m_Step} of {m_Steps.Count}");
                Finish();
                return;
            }
            try
            {
                if (m_Step >= 0 && !Judge(m_Steps[m_Step]))
                    return;
                if (++m_Step == m_Steps.Count)
                {
                    Finish();
                    return;
                }
                foreach (CopyPass copy in m_Copies)
                    copy.valid = false;
                m_Steps[m_Step].act?.Invoke();
            }
            catch (Exception e)
            {
                Check(false, e.ToString());
                Finish();
            }
        }

        /// <summary>지난 프레임에 그린 결과를 본다. false = 끝냈다.</summary>
        bool Judge(in Step step)
        {
            if (m_DrawnFrame[0] != Time.frameCount - 1 || m_DrawnFrame[1] != Time.frameCount - 1)
            {
                m_Skipped = Application.isBatchMode;
                Check(m_Skipped, $"{step.name}: the cameras were not drawn in the last frame ({m_DrawnFrame[0]}, {m_DrawnFrame[1]}, now {Time.frameCount})" +
                                 (m_Skipped ? " - run without -batchmode" : ""));
                Finish();
                return false;
            }
            int engineFrame = m_DrawnEngineFrame[1];
            if (m_Step > 0 && engineFrame == m_LastEngineFrame)
            {
                m_Skipped = true;
                m_Log.AppendLine($"SKIP {step.name}: the engine's motion vector frame index stays {engineFrame} (step {m_Step}, Time.frameCount {Time.frameCount})");
                Finish();
                return false;
            }
            m_LastEngineFrame = engineFrame;
            if (step.compare != 0)
                Compare(step.name, step.compare == 1);
            return true;
        }

        void Compare(string label, bool moving)
        {
            var pixels = new Color32[2][];
            var motion = new Vector2[2][];
            for (int i = 0; i < 2; i++)
            {
                AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(m_Color[i], 0, TextureFormat.RGBA32);
                request.WaitForCompletion();
                pixels[i] = request.GetData<Color32>().ToArray();
                request = AsyncGPUReadback.Request(m_Motion[i], 0, TextureFormat.RGFloat);
                request.WaitForCompletion();
                motion[i] = request.GetData<Vector2>().ToArray();
            }
            var size = new Vector2(k_W, k_H);
            var errors = new List<float>();
            int onlyOne = 0;
            double sum = 0, length = 0;
            for (int i = 0; i < k_W * k_H; i++)
            {
                bool a = pixels[0][i].r + pixels[0][i].g + pixels[0][i].b > 0, b = pixels[1][i].r + pixels[1][i].g + pixels[1][i].b > 0;
                if (a != b)
                    onlyOne++;
                if (!a || !b)
                    continue;
                float error = Vector2.Scale(motion[0][i] - motion[1][i], size).magnitude;
                if (float.IsNaN(error))
                    error = 1e9f;
                errors.Add(error);
                sum += error;
                length += Vector2.Scale(motion[0][i], size).magnitude;
            }
            errors.Sort();
            int n = Math.Max(1, errors.Count);
            float p99 = errors.Count > 0 ? errors[(int)(errors.Count * 0.99)] : 1e9f, max = errors.Count > 0 ? errors[errors.Count - 1] : 1e9f;
            bool ok = m_Copies[0].valid && m_Copies[1].valid && errors.Count > k_W * k_H / 40 && onlyOne * 100 < errors.Count && p99 < 0.05f &&
                      (moving ? length / n > 0.5 : max < 0.05f);
            MeshletRenderer shown = m_Meshlets.enabled ? m_Meshlets : m_PartsB[0].GetComponent<MeshletRenderer>();
            Check(ok, $"{label}: {errors.Count} px (covered by only one {onlyOne}), motion {length / n:0.00} px, error mean {sum / n:0.0000} p99 {p99:0.0000} max {max:0.000} px" +
                      (ok ? "" : $", passes {m_Copies[0].valid} {m_Copies[1].valid}, shading '{shown.shadingPathStatus}', motion '{shown.motionVectorStatus}'"));
            if (label.EndsWith("nothing moves again")) // 통계는 몇 프레임 뒤에 읽히므로 마지막 단계에서 본다
            {
                MeshletGpuStats s = shown.lastStats;
                string text = $"{label}: HiZ occluded meshlets {s.meshletsOccluded} of {s.tested}, instances {s.instancesOccluded} of {s.instancesTested}";
                if (m_Meshlets.enabled && MeshShaderNative.supportsHiZMeshlets)
                    Check(s.valid && s.meshletsOccluded > 0, text);
                else
                    m_Log.AppendLine("     " + text);
            }
            if (label.EndsWith("nothing moves"))
                m_Log.AppendLine($"     {label}: shading '{shown.shadingPathStatus}', motion '{shown.motionVectorStatus}', batch '{shown.batchStatus}'");
        }

        void OnDestroy()
        {
            Application.logMessageReceived -= OnLog;
            RenderPipelineManager.beginCameraRendering -= OnBegin;
            foreach (CopyPass copy in m_Copies)
                copy?.target?.Release();
        }
    }
}
