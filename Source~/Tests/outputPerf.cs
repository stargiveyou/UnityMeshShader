// 남는 메시 셰이더 출력 빼기 (2026-12-26) 의 GPU 시간 (PLAY mode, script eval 로 실행)
// 같은 DLL 에서 HMS_SetPerfDiag 로 번갈아 그린다 (화면은 셋 모두 같아야 한다 — 첫 반복에서 확인):
//   N  지금 기본값            T  탄젠트는 그대로 (페이드 출력만 뺌, 15)            B  둘 다 예전 그대로 (14)            E  meshlet 없음 → 뺄 값
//   B → T = 페이드 출력의 몫, T → N = 탄젠트 출력의 몫
// 내용 (모두 렌더러 1 개 × 인스턴스):
//   0 나무, 알파 클립, LOD 끔 + 그림자        1 = 0, LOD 켬          2 = 0, 노멀맵도 (탄젠트는 못 뺀다)        3 = 0, 원본 머티리얼 (커스텀 셰이더 — 있을 때만, 그림자 / 모션만 줄어든다)
//   4 Gate, 불투명, 노멀맵 없음, LOD 끔        5 = 4, LOD 켬          6 = 4 + 그림자
// 측정값 = Recorder GPU 시간 p10: 카메라 전체, 색 (또는 G 버퍼) 패스, 그림자 패스 (캐스케이드 4 개), 모션 벡터 패스 (motion=1).
// 옵션 %TEMP%/hms-output/options.txt (key=value): contents=0,1,2,3,4,5,6 views=0,1 variants=N,T,B,E reps=6 warmup=10 frames=20 res=1920x1080
//   path=forward|deferred  mode=indirect|direct  hiz=1  packing=1  motion=0  manual=1 = 카메라를 끄고 프레임마다 Camera.Render (-batchmode)  tag=run
// 출력 %TEMP%/hms-output/perf_<tag>.txt (끝 줄 DONE), .csv
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Object = UnityEngine.Object;

// 진단 export 는 지금 로드된 DLL 에서 찾는다 (msBottleneckDiag.cs 와 같은 이유)
static class HmsOutputPerfDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetFn(int v);
    static SetFn s_Fn;
    public static int Set(int variant)
    {
        if (s_Fn == null)
        {
            IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetPerfDiag");
            if (p == IntPtr.Zero) throw new Exception($"HMS_SetPerfDiag not found in {MeshShaderNative.dllName}");
            s_Fn = Marshal.GetDelegateForFunctionPointer<SetFn>(p);
        }
        return s_Fn(variant);
    }
}

// motion=1: 카메라가 모션 벡터 텍스처를 만들게 하는 빈 패스
class HmsOutputMotionRequest : ScriptableRenderPass
{
    public HmsOutputMotionRequest() { renderPassEvent = RenderPassEvent.AfterRenderingOpaques; ConfigureInput(ScriptableRenderPassInput.Motion); }
    public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData) { }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-output") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3,4,5,6", ["views"] = "0,1", ["variants"] = "N,T,B,E", ["reps"] = "6", ["warmup"] = "10", ["frames"] = "20",
                                           ["res"] = "1920x1080", ["path"] = "forward", ["mode"] = "indirect", ["hiz"] = "1", ["packing"] = "1", ["motion"] = "0",
                                           ["manual"] = "0", ["tag"] = "run" };
if (File.Exists(outDir + "options.txt"))
    foreach (string line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int[] viewSel = opt["views"].Split(',').Select(int.Parse).ToArray();
char[] variants = opt["variants"].Split(',').Select(s => s.Trim()[0]).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
int W = int.Parse(opt["res"].Split('x')[0]), H = int.Parse(opt["res"].Split('x')[1]);
bool manual = opt["manual"] == "1", deferred = opt["path"] == "deferred", motion = opt["motion"] == "1";
string tag = opt["tag"], outFile = outDir + $"perf_{tag}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
UniversalRendererData sourceRenderer = null;
if (urpAsset != null)
    foreach (ScriptableRendererData r in urpAsset.rendererDataList)
        if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active render pipeline is not URP with a Universal Renderer";
if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin: " + reason;
if (HmsOutputPerfDiag.Set(15) < 0)
    return $"FAIL {MeshShaderNative.dllName} does not know variants 14 / 15 (old DLL - run build.bat)";
HmsOutputPerfDiag.Set(0);

var inv = CultureInfo.InvariantCulture;
var log = new StringBuilder();
var csv = new StringBuilder("content,view,variant,rep,camera,color,shadow,motion,samples\n");
var temps = new List<Object>();
var disabled = new List<Behaviour>();
ulong fails0 = MeshShaderNative.failCount;
string[] viewNames = { "overview", "ground" };
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool hizWas = MeshletHiZ.enabled, packingWas = MeshletVertexPacking.enabled;
Action<ScriptableRenderContext, Camera> motionHook = null;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
void Restore()
{
    HmsOutputPerfDiag.Set(0);
    MeshletHiZ.enabled = hizWas;
    MeshletVertexPacking.enabled = packingWas;
    if (motionHook != null) RenderPipelineManager.beginCameraRendering -= motionHook;
    QualitySettings.renderPipeline = pipelineWas;
    foreach (Behaviour b in disabled) if (b) b.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}

Camera cam = null;
RenderTexture rt = null;
Light sun = null;
var contents = new List<(string name, MeshletRenderer r, bool shadows, (Vector3 pos, Vector3 look, float far)[] views)>();
try
{
    MeshletHiZ.enabled = opt["hiz"] != "0";
    MeshletVertexPacking.enabled = opt["packing"] != "0";
    var data = Temp(Object.Instantiate(sourceRenderer));
    var rso = new SerializedObject(data);
    rso.FindProperty("m_RendererFeatures").arraySize = 0;
    rso.FindProperty("m_RendererFeatureMap").arraySize = 0;
    rso.ApplyModifiedPropertiesWithoutUndo();
    data.renderingMode = deferred ? RenderingMode.DeferredPlus : RenderingMode.ForwardPlus;
    data.depthPrimingMode = DepthPrimingMode.Disabled;
    var pipeline = Temp(Object.Instantiate(urpAsset));
    var pso = new SerializedObject(pipeline);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = pso.FindProperty(property);
        if (p != null) set(p);
        else log.AppendLine($"note: the pipeline asset has no {property}");
    }
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = data; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_MainLightShadowsSupported", p => p.boolValue = true);
    Set("m_MainLightShadowmapResolution", p => p.intValue = 4096);
    Set("m_ShadowCascadeCount", p => p.intValue = 4);
    Set("m_ShadowDistance", p => p.floatValue = 150f);
    pso.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;
    // Unity 7: 그림자 거리와 캐스케이드 수는 볼륨 (ShadowsVolumeOverride) 이 정한다. 이 클래스가 없는 버전도 있어 이름으로 찾는다
    Type shadowVolume = TypeCache.GetTypesDerivedFrom<VolumeComponent>().FirstOrDefault(t => t.Name == "ShadowsVolumeOverride");
    if (shadowVolume != null)
    {
        var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
        var shadowSettings = Temp(profile.Add(shadowVolume));
        void Override(string field, object value)
        {
            object parameter = shadowVolume.GetField(field)?.GetValue(shadowSettings) ?? shadowVolume.GetProperty(field)?.GetValue(shadowSettings);
            var method = parameter?.GetType().GetMethod("Override", new[] { value.GetType() });
            if (method != null) method.Invoke(parameter, new[] { value });
            else log.AppendLine($"note: ShadowsVolumeOverride has no {field}");
        }
        Override("maxShadowDistance", 150f);
        Override("cascadeCount", 4);
        var volume = Temp(new GameObject("HMS_OutputVolume")).AddComponent<Volume>();
        volume.isGlobal = true; volume.priority = 1000f; volume.sharedProfile = profile;
    }

    foreach (Camera c in Camera.allCameras) if (c.enabled) { c.enabled = false; disabled.Add(c); }
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) if (l.enabled) { l.enabled = false; disabled.Add(l); }
    rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_OutputCam"));
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    cam.enabled = !manual;
    var camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    if (motion)
    {
        var request = new HmsOutputMotionRequest();
        motionHook = (ctx, c) => { if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(request); };
        RenderPipelineManager.beginCameraRendering += motionHook;
    }
    sun = Temp(new GameObject("HMS_OutputSun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 1.5f;
    sun.transform.rotation = Quaternion.Euler(45f, 40f, 0f);

    Texture2D Tex(bool linear, Func<float, float, Color> f)
    {
        const int S = 256;
        var t = Temp(new Texture2D(S, S, TextureFormat.RGBA32, true, linear) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 });
        var px = new Color[S * S];
        for (int i = 0; i < px.Length; i++) px[i] = f((i % S + 0.5f) / S, (i / S + 0.5f) / S);
        t.SetPixels(px); t.Apply(true);
        return t;
    }
    Texture2D albedo = Tex(false, (x, y) => new Color(0.3f + 0.4f * x, 0.5f, 0.3f + 0.2f * y, Mathf.Clamp01(0.7f - 0.6f * Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI))));
    Texture2D normal = Tex(true, (x, y) =>
    {
        Vector3 n = new Vector3(0.4f * Mathf.Sin(x * 12f * Mathf.PI), 0.4f * Mathf.Cos(y * 8f * Mathf.PI), 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
    });
    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    Material Mat(bool clip, bool normalMap)
    {
        var m = Temp(new Material(lit));
        m.SetTexture("_BaseMap", albedo); m.SetFloat("_Smoothness", 0.4f);
        if (normalMap) { m.SetTexture("_BumpMap", normal); m.EnableKeyword("_NORMALMAP"); }
        if (clip)
        {
            m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
            m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        }
        return m;
    }
    var ground = Temp(GameObject.CreatePrimitive(PrimitiveType.Plane));
    ground.transform.position = new Vector3(0f, -0.05f, 0f);
    ground.transform.localScale = Vector3.one * 200f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = Mat(false, false);
    ground.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
    var box = Temp(GameObject.CreatePrimitive(PrimitiveType.Cube)); // URP 섀도 캐스터가 있어야 섀도맵을 만든다
    box.transform.position = new Vector3(0f, 1f, 0f);
    box.GetComponent<MeshRenderer>().sharedMaterial = ground.GetComponent<MeshRenderer>().sharedMaterial;

    void Grid(string name, string assetName, int count, float spacing, float scale, bool lod, bool shadows, Material material)
    {
        string path = $"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset";
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (a == null) throw new Exception("asset not found: " + path);
        List<Material> mats = material != null ? Enumerable.Repeat(material, a.submeshCount).ToList()
                                               : MeshletEditorUtility.FindSourceMaterials(a, null, out _)?.Take(a.submeshCount).ToList();
        if (mats == null) { log.AppendLine($"note: {name} skipped, this project has no source materials of {assetName}"); return; }
        if (spacing <= 0f) spacing = a.localBounds.extents.magnitude * 2.2f * scale;
        int n = Mathf.CeilToInt(Mathf.Sqrt(count));
        var rng = new System.Random(5);
        float Next() => (float)rng.NextDouble();
        var matrices = new Matrix4x4[count];
        for (int i = 0; i < count; i++)
            matrices[i] = Matrix4x4.TRS(new Vector3((i % n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing, 0f, (i / n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing),
                                        Quaternion.Euler(0f, Next() * 360f, 0f), Vector3.one * scale);
        var go = Temp(new GameObject($"HMS_Output_{contents.Count}"));
        go.SetActive(false);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.batching = false;
        r.motionVectors = motion ? MeshletMotionVectorMode.Always : MeshletMotionVectorMode.Off;
        r.debugMode = MeshletDebugMode.Lit; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
        r.shadowCasting = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f; r.lodCrossFade = false;
        r.instancing = opt["mode"] == "direct" ? MeshletInstancingMode.Direct : MeshletInstancingMode.Indirect;
        r.instanceSource = MeshletInstanceSource.Matrices;
        r.SetInstances(matrices, false);
        r.SyncSubmeshVisibility();
        float S = n * spacing;
        contents.Add((name, r, shadows, new[]
        {
            (new Vector3(0f, 0.5f * S, -0.85f * S), new Vector3(0f, 0f, -0.05f * S), 3f * S),
            (new Vector3(0f, 1.7f, -0.45f * S), new Vector3(0f, 1.7f, 0f), 2f * S),
        }));
        log.AppendLine($"content {name}: {count} instances, {a.submeshCount} submeshes, material {(material != null ? "test" : string.Join(" / ", mats.Select(m => m ? m.shader.name : "none").Distinct()))}");
    }
    const string gate = "Gate_400_01_LOD0_Meshlets", cherry = "CherryTree_01_LOD0_Meshlets";
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("0 tree 1000, alpha clip, no LOD + shadows", cherry, 1000, 0f, 1f, false, true, Mat(true, false)); break;
            case 1: Grid("1 tree 3000, alpha clip, LOD + shadows", cherry, 3000, 0f, 1f, true, true, Mat(true, false)); break;
            case 2: Grid("2 tree 1000, alpha clip + normal map, no LOD + shadows", cherry, 1000, 0f, 1f, false, true, Mat(true, true)); break;
            case 3: Grid("3 tree 1000, source materials, no LOD + shadows", cherry, 1000, 0f, 1f, false, true, null); break;
            case 4: Grid("4 gate 1000, opaque, no LOD", gate, 1000, 24f, 0.01f, false, false, Mat(false, false)); break;
            case 5: Grid("5 gate 1000, opaque, LOD", gate, 1000, 24f, 0.01f, true, false, Mat(false, false)); break;
            case 6: Grid("6 gate 1000, opaque, no LOD + shadows", gate, 1000, 24f, 0.01f, false, true, Mat(false, false)); break;
            default: throw new Exception("unknown content " + c);
        }
    if (contents.Count == 0) throw new Exception("nothing to measure");
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed: " + e.Message;
}
log.Insert(0, $"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} unity={Application.unityVersion} {W}x{H} path={opt["path"]} mode={opt["mode"]} hiz={opt["hiz"]} packing={opt["packing"]} motion={motion} reps={reps} warmup={warmup} frames={measureFrames} manual={manual} batchmode={Application.isBatchMode}\n");

var steps = new List<(int c, int v, int rep, char k)>();
for (int c = 0; c < contents.Count; c++)
    foreach (int v in viewSel)
    {
        steps.Add((c, v, -1, variants[0])); // 내용 / 시점이 바뀐 직후의 첫 측정은 버린다
        for (int r = 0; r < reps; r++)
            foreach (char k in r % 2 == 0 ? variants : Enumerable.Reverse(variants).ToArray()) steps.Add((c, v, r, k));
    }
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
string[] SamplerNames(int c)
{
    string meshlet = contents[c].r.samplerName;
    return new[] { camSampler, deferred ? meshlet + " GBuffer" : meshlet, meshlet + " Shadows", meshlet + " MotionVectors" };
}
// Recorder.Get 이 먼저 이름을 등록하면 GPU 시간이 0 으로 나온다 → GPU 샘플러를 먼저 만든다
var samplers = new List<ProfilingSampler>();
for (int c = 0; c < contents.Count; c++)
    foreach (string n in SamplerNames(c)) samplers.Add(new ProfilingSampler(n));
var recs = new Dictionary<string, UnityEngine.Profiling.Recorder>();
UnityEngine.Profiling.Recorder Rec(string name)
{
    if (!recs.TryGetValue(name, out var rec) || !rec.isValid) { rec = UnityEngine.Profiling.Recorder.Get(name); rec.enabled = true; recs[name] = rec; }
    return rec;
}
string[] quantity = { "카메라", deferred ? "G 버퍼" : "색", "그림자", "모션" };
var samples = new List<double>[4];
for (int q = 0; q < 4; q++) samples[q] = new List<double>();
var results = new Dictionary<(int c, int v, char k, int q), List<double>>();
var images = new Dictionary<char, Color32[]>();
var imageNotes = new Dictionary<(int c, int v), string>();
int step = 0, frames = 0, lastFrame = Time.frameCount, bad = 0;
double Median(IEnumerable<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? double.NaN : (s[(s.Count - 1) / 2] + s[s.Count / 2]) / 2; }
double P10(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 10]; }
string F(double x) => x.ToString("0.000", inv);

void Apply()
{
    var (c, v, rep, k) = steps[step];
    for (int i = 0; i < contents.Count; i++) contents[i].r.gameObject.SetActive(i == c && k != 'E');
    HmsOutputPerfDiag.Set(k == 'B' ? 14 : k == 'T' ? 15 : 0);
    sun.shadows = contents[c].shadows ? LightShadows.Soft : LightShadows.None;
    var view = contents[c].views[v];
    cam.transform.position = view.pos; cam.transform.LookAt(view.look); cam.farClipPlane = view.far;
    foreach (var l in samples) l.Clear();
}
void Compare(int c, int v, char k)
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
    RenderTexture.active = prev;
    images[k] = tex.GetPixels32();
    Object.DestroyImmediate(tex);
    if (k != variants[variants.Length - 1] || !images.TryGetValue('N', out var a)) return;
    string note = "";
    foreach (char o in variants.Where(x => x != 'N' && x != 'E'))
        if (images.TryGetValue(o, out var b))
        {
            int n = 0;
            for (int i = 0; i < a.Length; i++) if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b) n++;
            note += $" {o} " + (n == 0 ? "같음" : $"{n} px 다름") + ",";
        }
    imageNotes[(c, v)] = note;
    images.Clear();
}
void Report()
{
    foreach (var g in steps.Select(s => (s.c, s.v)).Distinct())
    {
        log.AppendLine($"\n== {contents[g.c].name} — {viewNames[g.v]}");
        List<double> R(char k, int q) => results.TryGetValue((g.c, g.v, k, q), out var l) ? l : null;
        foreach (char k in variants)
            for (int q = 0; q < 4; q++)
            {
                var l = R(k, q);
                if (l == null || l.All(x => x == 0)) continue;
                // 비는 같은 반복끼리 (순서를 번갈아 재므로 클록이 천천히 바뀌는 것이 상쇄된다)
                var b = R('B', q);
                string ratio = b != null && k != 'B' && k != 'E' ? $"   예전의 {F(Median(l.Select((x, i) => x / b[i])))} 배" : "";
                log.AppendLine($"   {k} {quantity[q],-4} {F(Median(l)),8} ms  [{string.Join(" / ", l.Select(F))}]{ratio}");
            }
        if (imageNotes.TryGetValue((g.c, g.v), out var note)) log.AppendLine("   화면 (N 대비):" + note);
    }
}

Apply();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (ShaderUtil.anythingCompiling) { frames = 0; return; }
        if (manual) cam.Render();
        AsyncGPUReadback.Request(rt, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
        frames++;
        var (c, v, rep, k) = steps[step];
        string[] names = SamplerNames(c);
        for (int q = 0; q < 4; q++)
        {
            long ns = Rec(names[q]).gpuElapsedNanoseconds;
            if (frames > warmup && ns > 0) samples[q].Add(ns / 1e6);
        }
        if (frames < warmup + measureFrames) return;
        if (samples[0].Count == 0 && ++bad > 5) throw new Exception("no GPU times from the Recorder");
        if (rep >= 0)
        {
            for (int q = 0; q < 4; q++)
            {
                if (!results.TryGetValue((c, v, k, q), out var l)) results[(c, v, k, q)] = l = new List<double>();
                l.Add(P10(samples[q]));
            }
            csv.AppendLine($"\"{contents[c].name}\",{viewNames[v]},{k},{rep},{string.Join(",", samples.Select(s => F(P10(s))))},{samples[0].Count}");
            if (rep == 0) Compare(c, v, k);
        }
        step++; frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        log.AppendLine($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
        Restore();
        File.WriteAllText(outDir + $"perf_{tag}.csv", csv.ToString());
        File.WriteAllText(outFile, log + "DONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Restore();
        File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return $"RUNNING {steps.Count} steps -> {outFile}";
