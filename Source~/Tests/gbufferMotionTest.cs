// Motion vectors of meshlets drawn into the G-buffer (unity script eval, EDIT mode, 2026-12-24). No scene or project assets.
// MeshRenderers (camera A) against a MeshletRenderer (camera B) at the same place in a Deferred+ camera, separated by layers. Camera, object and
// instances move between frames. Same idea as mvTest.cs (Forward), but with its own mesh and pipeline copy. Instanced steps run with HiZ on.
// URP and the meshlets keep their history per frame, so an EditorApplication.update state machine renders one step per frame:
// the script returns "RUNNING", the result is written to %TEMP%/hms-gbuffermotion/report.txt at the end (started with -executeMethod: the editor
// exits then, 0 = PASS, 1 = FAIL, 2 = SKIP).
// URP 17.7 counts frames with the engine's motion vector frame index instead of Time.frameCount, and so does the engine for the MeshRenderers'
// previous matrices. It only advances when an editor view repaints, so the test repaints a SceneView between the steps. With -batchmode it stays 0
// even with a SceneView (7000.0.0b2, 6000.7.1f1): nothing can be judged, the result is "SKIP". Start the editor with a window instead.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using Object = UnityEngine.Object;

class HmsMotionCopy : ScriptableRenderPass
{
    public RTHandle target;
    public bool valid;
    public HmsMotionCopy()
    {
        renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
        ConfigureInput(ScriptableRenderPassInput.Motion);
    }
    class D { public TextureHandle src, dst; public HmsMotionCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var resources = frameData.Get<UniversalResourceData>();
        if (!resources.motionVectorColor.IsValid()) return;
        TextureHandle dst = rg.ImportTexture(target);
        using (var b = rg.AddUnsafePass<D>("HMS Motion Copy", out var d))
        {
            d.owner = this; d.src = resources.motionVectorColor; d.dst = dst;
            b.UseTexture(d.src, AccessFlags.Read);
            b.UseTexture(d.dst, AccessFlags.Write);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd).CopyTexture(data.src, data.dst);
                data.owner.valid = true;
            });
        }
    }
}

const int W = 640, H = 360, LayerA = 30, LayerB = 31;

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
if (!MeshShaderNative.supportsUrpGBuffer)
    return $"FAIL {MeshShaderNative.dllName} has no URP G-buffer shaders (old DLL - run build.bat)";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
if (urpAsset == null)
    return "FAIL the active render pipeline is not URP";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData r in urpAsset.rendererDataList)
    if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active URP asset has no Universal Renderer";

Func<int> engineFrame = null; // null = 이 URP 는 Time.frameCount 를 쓴다
foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
{
    Type bridge = a.GetType("Unity.RenderPipelines.Core.Runtime.Shared.RendererUpdateManagerBridge") ?? a.GetType("UnityEngine.Rendering.RendererUpdateManagerBridge");
    var get = bridge?.GetMethod("GetMotionVectorFrameIndex", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic) ??
              bridge?.GetProperty("motionVectorFrameIndex", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetGetMethod(true);
    if (get != null) engineFrame = () => Convert.ToInt32(get.Invoke(null, null));
}
if (engineFrame != null && Application.isBatchMode)
    return "SKIP this URP counts motion vector frames with the engine's index, which does not advance with -batchmode: run this in an editor with a window";

string outDir = Path.Combine(Path.GetTempPath(), "hms-gbuffermotion") + "/";
Directory.CreateDirectory(outDir);
File.Delete(outDir + "report.txt");
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}

var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation;

// 활성 URP 에셋 / 렌더러의 임시 사본 (렌더러 기능 없음)
var rendererData = Temp(Object.Instantiate(sourceRenderer));
var so = new SerializedObject(rendererData);
so.FindProperty("m_RendererFeatures").arraySize = 0;
so.FindProperty("m_RendererFeatureMap").arraySize = 0;
so.ApplyModifiedPropertiesWithoutUndo();
rendererData.renderingMode = RenderingMode.DeferredPlus;
var pipeline = Temp(Object.Instantiate(urpAsset));
so = new SerializedObject(pipeline);
so.FindProperty("m_RendererDataList").arraySize = 1;
so.FindProperty("m_RendererDataList").GetArrayElementAtIndex(0).objectReferenceValue = rendererData;
so.FindProperty("m_DefaultRendererIndex").intValue = 0;
so.FindProperty("m_RenderScale").floatValue = 1f;
so.FindProperty("m_MSAA").intValue = 1;
SerializedProperty residentDrawer = so.FindProperty("m_GPUResidentDrawerMode");
if (residentDrawer != null) residentDrawer.intValue = 0;
so.ApplyModifiedPropertiesWithoutUndo();

Mesh Torus(int rings, int sides, float radius, float tube)
{
    int stride = sides + 1;
    var v = new List<Vector3>(); var n = new List<Vector3>(); var tri = new List<int>();
    for (int i = 0; i <= rings; i++)
        for (int j = 0; j <= sides; j++)
        {
            float a = 2f * Mathf.PI * (i % rings) / rings, b = 2f * Mathf.PI * (j % sides) / sides;
            var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            Vector3 normal = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
            v.Add(outward * radius + normal * tube);
            n.Add(normal);
        }
    for (int i = 0; i < rings; i++)
        for (int j = 0; j < sides; j++)
        {
            int a = i * stride + j, b = a + stride;
            tri.AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
        }
    var m = Temp(new Mesh { name = "HMS GBuffer Motion Torus" });
    m.SetVertices(v); m.SetNormals(n); m.SetTriangles(tri, 0);
    m.RecalculateBounds();
    return m;
}
Mesh mesh = Torus(64, 28, 1.8f, 0.7f);
var asset = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
asset.name = mesh.name;
asset.SetData(MeshletBuilder.Build(mesh, new MeshletBuildSettings()));
var material = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit")));
material.SetColor("_BaseColor", new Color(0.8f, 0.8f, 0.8f));
material.EnableKeyword("_EMISSION"); // 물체 픽셀을 검은 배경과 구분 (빛을 받지 않아도)
material.SetColor("_EmissionColor", new Color(0.3f, 0.3f, 0.3f));

var cameras = new Camera[2];
var copies = new HmsMotionCopy[2];
var motion = new RenderTexture[2];
var color = new RenderTexture[2];
for (int i = 0; i < 2; i++)
{
    var go = Temp(new GameObject("HMS_GBufferMotion_Camera" + (i == 0 ? "A" : "B")));
    Camera c = cameras[i] = go.AddComponent<Camera>();
    c.enabled = false; c.clearFlags = CameraClearFlags.SolidColor; c.backgroundColor = Color.black; c.cullingMask = 1 << (i == 0 ? LayerA : LayerB);
    c.fieldOfView = 45f; c.nearClipPlane = 0.3f; c.farClipPlane = 60f;
    var data = go.AddComponent<UniversalAdditionalCameraData>();
    data.renderPostProcessing = false; data.antialiasing = AntialiasingMode.None;
    color[i] = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32));
    color[i].Create();
    c.targetTexture = color[i];
    motion[i] = Temp(new RenderTexture(W, H, 0, GraphicsFormat.R16G16_SFloat));
    motion[i].Create();
    copies[i] = new HmsMotionCopy { target = RTHandles.Alloc(motion[i]) };
}
void OnBegin(ScriptableRenderContext ctx, Camera c)
{
    int i = Array.IndexOf(cameras, c);
    if (i >= 0) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(copies[i]);
}

var rootA = Temp(new GameObject("HMS_GBufferMotion_A"));
var rootB = Temp(new GameObject("HMS_GBufferMotion_B"));
rootB.SetActive(false);
rootB.layer = LayerB;
var meshlets = rootB.AddComponent<MeshletRenderer>();
meshlets.asset = asset; meshlets.materials = new List<Material> { material }; meshlets.renderInSceneView = false; meshlets.collectStats = false;
meshlets.debugMode = MeshletDebugMode.Lit; meshlets.motionVectors = MeshletMotionVectorMode.Always;
rootB.SetActive(true);
var children = new List<GameObject>();
void Instances(Matrix4x4[] local, MeshletInstancingMode mode, bool keepMotion)
{
    while (children.Count < local.Length)
    {
        var c = Temp(new GameObject("HMS_GBufferMotion_A" + children.Count) { layer = LayerA });
        c.transform.SetParent(rootA.transform, false);
        c.AddComponent<MeshFilter>().sharedMesh = mesh;
        var r = c.AddComponent<MeshRenderer>();
        r.sharedMaterial = material;
        r.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
        children.Add(c);
    }
    for (int i = 0; i < children.Count; i++)
    {
        children[i].SetActive(i < local.Length);
        if (i >= local.Length) continue;
        children[i].transform.localPosition = local[i].GetColumn(3);
        children[i].transform.localRotation = local[i].rotation;
        children[i].transform.localScale = local[i].lossyScale;
    }
    meshlets.instancing = mode;
    if (mode != MeshletInstancingMode.Off) meshlets.SetInstances(local, keepMotion);
}
void Aim(Vector3 position, Vector3 euler)
{
    foreach (Camera c in cameras) c.transform.SetPositionAndRotation(position, Quaternion.Euler(euler));
}
void Place(Vector3 position, float yaw)
{
    rootA.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
    rootB.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
}

void Compare(string label, bool moving)
{
    var px = new Color32[2][];
    var mv = new Vector2[2][];
    for (int i = 0; i < 2; i++)
    {
        var request = AsyncGPUReadback.Request(color[i], 0, TextureFormat.RGBA32);
        request.WaitForCompletion();
        px[i] = request.GetData<Color32>().ToArray();
        request = AsyncGPUReadback.Request(motion[i], 0, TextureFormat.RGFloat);
        request.WaitForCompletion();
        mv[i] = request.GetData<Vector2>().ToArray();
    }
    var errors = new List<float>();
    int onlyOne = 0;
    double sum = 0, length = 0;
    for (int i = 0; i < W * H; i++)
    {
        bool a = px[0][i].r + px[0][i].g + px[0][i].b > 0, b = px[1][i].r + px[1][i].g + px[1][i].b > 0;
        if (a != b) onlyOne++;
        if (!a || !b) continue;
        float e = Vector2.Scale(mv[0][i] - mv[1][i], new Vector2(W, H)).magnitude;
        errors.Add(float.IsNaN(e) ? 1e9f : e);
        sum += e;
        length += Vector2.Scale(mv[0][i], new Vector2(W, H)).magnitude;
    }
    errors.Sort();
    int n = Math.Max(1, errors.Count);
    float p99 = errors.Count > 0 ? errors[(int)(errors.Count * 0.99)] : 1e9f, max = errors.Count > 0 ? errors[errors.Count - 1] : 1e9f;
    bool ok = copies[0].valid && copies[1].valid && errors.Count > W * H / 40 && onlyOne * 100 < errors.Count && p99 < 0.05f && (moving ? length / n > 0.5 : max < 0.05f);
    Check(ok, $"{label}: {errors.Count} px (covered by only one {onlyOne}), motion {length / n:0.00} px, error mean {sum / n:0.0000} p99 {p99:0.0000} max {max:0.000} px");
}

var grid = new List<Matrix4x4>();
for (int z = -2; z <= 2; z++)
    for (int x = -2; x <= 2; x++)
        grid.Add(Matrix4x4.TRS(new Vector3(1.3f * x, 0.1f * (x + z), 1.3f * z), Quaternion.Euler(15f * z, 23f * x, 0f), Vector3.one * 0.25f));
Matrix4x4[] Moved()
{
    var moved = new Matrix4x4[grid.Count];
    for (int i = 0; i < moved.Length; i++)
        moved[i] = Matrix4x4.TRS((Vector3)grid[i].GetColumn(3) + new Vector3(0.06f * (i % 3 - 1), 0.04f * (i % 2), 0.05f), grid[i].rotation * Quaternion.Euler(0f, 3f * (i % 5 - 2), 0f), Vector3.one * 0.25f);
    return moved;
}
var eye = new Vector3(0f, 3f, -8f);
var look = new Vector3(20f, 0f, 0f);
// compare: 0 = 비교 안 함, 1 = 움직임이 있어야 함, 2 = 움직임이 없어야 함
var steps = new List<(string name, int compare, Action act)>
{
    ("prime", 0, () => { Instances(new[] { Matrix4x4.identity }, MeshletInstancingMode.Off, false); Aim(eye, look); Place(Vector3.zero, 0f); }),
    ("settle", 0, () => { }),
    ("camera moves", 1, () => Aim(eye + new Vector3(0.12f, 0.05f, 0.1f), look + new Vector3(0.4f, -0.9f, 0f))),
    ("object moves", 1, () => Place(new Vector3(-0.1f, 0.03f, 0.08f), 2.5f)),
    ("camera and object move", 1, () => { Aim(eye + new Vector3(-0.05f, 0f, 0.2f), look + new Vector3(-0.3f, 0.6f, 0f)); Place(new Vector3(0.05f, 0f, 0.1f), -1.5f); }),
    ("nothing moves", 2, () => { }),
    ("prime instanced", 0, () => { Instances(grid.ToArray(), MeshletInstancingMode.Indirect, false); Aim(eye, look); Place(Vector3.zero, 0f); }),
    ("settle", 0, () => { }),
    ("instanced: camera and root move", 1, () => { Aim(eye + new Vector3(0.1f, 0.04f, 0.1f), look + new Vector3(0.3f, -0.5f, 0f)); Place(new Vector3(0.06f, 0f, -0.04f), 1.5f); }),
    ("instanced: instances move", 1, () => Instances(Moved(), MeshletInstancingMode.Indirect, true)),
    ("instanced: nothing moves", 2, () => { }),
};

SceneView view = null;
bool ownView = false, skipped = false;
if (engineFrame != null)
{
    view = SceneView.lastActiveSceneView;
    if (view == null) { view = EditorWindow.CreateWindow<SceneView>(); view.Show(); ownView = true; }
}

int step = 0, lastFrame = -1, lastEngineFrame = -1;
double waitSince = EditorApplication.timeSinceStartup;
ulong failsBefore = MeshShaderNative.failCount;
EditorApplication.CallbackFunction tick = null;
void Finish()
{
    EditorApplication.update -= tick;
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    QualitySettings.renderPipeline = pipelineWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    foreach (HmsMotionCopy c in copies) c.target?.Release();
    if (ownView) view.Close();
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    string report = (failed > 0 ? $"FAIL ({failed})" : skipped ? "SKIP" : "PASS") + "\n" + log;
    File.WriteAllText(outDir + "report.txt", report);
    Debug.Log("[HMS GBuffer motion] " + report);
    if (Array.IndexOf(Environment.GetCommandLineArgs(), "-executeMethod") >= 0) EditorApplication.Exit(failed > 0 ? 1 : skipped ? 2 : 0);
}
tick = () =>
{
    EditorApplication.QueuePlayerLoopUpdate(); // 편집 모드에서도 프레임 번호가 올라가게
    if (Time.frameCount == lastFrame) return;
    if (engineFrame != null && step > 0 && engineFrame() == lastEngineFrame)
    {
        if (EditorApplication.timeSinceStartup - waitSince > 30)
        {
            skipped = true;
            log.AppendLine($"SKIP the engine's motion vector frame index stays {lastEngineFrame} (step {step}): run this in an editor with a window");
            Finish();
        }
        else
            view.Repaint();
        return;
    }
    lastFrame = Time.frameCount;
    waitSince = EditorApplication.timeSinceStartup;
    try
    {
        if (step == steps.Count)
        {
            Check(meshlets.shadingPathStatus.StartsWith("G 버퍼"), $"shading path '{meshlets.shadingPathStatus}', motion '{meshlets.motionVectorStatus}'");
            Check(MeshShaderNative.failCount == failsBefore, $"plugin failures {MeshShaderNative.failCount - failsBefore}{(MeshShaderNative.failCount != failsBefore ? " '" + MeshShaderNative.LastError + "'" : "")}");
            Finish();
            return;
        }
        (string name, int compare, Action act) = steps[step++];
        act();
        foreach (HmsMotionCopy c in copies) c.valid = false;
        foreach (Camera c in cameras) c.Render();
        if (engineFrame != null) { lastEngineFrame = engineFrame(); view.Repaint(); }
        if (compare != 0) Compare(name, compare == 1);
    }
    catch (Exception e)
    {
        Check(false, e.ToString());
        Finish();
    }
};
log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, frames counted by {(engineFrame != null ? "the engine" : "Time.frameCount")}");
ShaderUtil.allowAsyncCompilation = false;
QualitySettings.renderPipeline = pipeline;
RenderPipelineManager.beginCameraRendering += OnBegin;
EditorApplication.update += tick;
return $"RUNNING, the result goes to {outDir}report.txt";
