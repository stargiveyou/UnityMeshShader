// MeshletRenderer 의 CPU 시간이 어디서 나오는가 (2026-12-25, PLAY mode, script eval 로 실행)
// 스크립팅 정의 HMS_CPU_TIMING 이 있으면 메인 스레드 구간 (MeshletCpu) 도 나눠 센다. 렌더 스레드는 플러그인이 센다 (MeshShaderNative.TryGetCpuTimes).
// 카메라를 끄고 프레임마다 Camera.Render 를 불러 그 메인 스레드 시간을 잰다. 다음 프레임 전에 GPU 가 끝나기를 기다리므로 렌더 스레드 / GPU 대기는 섞이지 않는다.
// 내용: 0 Gate 40 렌더러 × 25 Indirect    1 Gate 200 × 5 Indirect    2 Cherry 76 × 43 Indirect, LOD 끔 + 그림자 (LOD 데이터가 없는 나무 숲)
//       3 Gate 렌더러 60 개를 따로 (인스턴싱 / 배칭 끔) + 그림자        4 Gate 렌더러 1,000 개를 배칭 + 그림자
// 변형: I 기본    P 렌더러마다 패스 하나 (MeshletPasses.merge 끔)    H HiZ 끔    E meshlet 없음 → 뺄 값
// 옵션 %TEMP%/hms-cpu/options.txt (key=value): contents=0,1,2,3,4 variants=I,P,H,E reps=5 warmup=12 frames=30 res=1920x1080 path=forward|deferred motion=0|1 view=1 tag=run
// 출력 %TEMP%/hms-cpu/perf_<tag>.txt (끝 줄 DONE). 구간은 프레임당 µs [호출 수]. BeginCamera 는 Regroup / RendererBegin 을, Record* 는 BuildDraws 이하와 AddPass 를,
//   BuildDraws 는 DrawData (MipBias 포함) / Material / Textures / Expand 를, Issue 는 Ring 을 포함한다. "나머지" = 전체 - E - BeginCamera - Record* - Issue* =
//   패스마다 URP 와 RenderGraph 가 쓰는 시간. "렌더 스레드" = 카메라의 명령을 실행한 구간 전체 (이벤트마다 Unity 가 쓰는 시간과 메인 스레드를 기다린 시간까지) 이고,
//   플러그인 이벤트 구간은 그중 플러그인 안의 시간만이다.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-cpu") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3,4", ["variants"] = "I,P,H,E", ["reps"] = "5", ["warmup"] = "12", ["frames"] = "30",
                                           ["res"] = "1920x1080", ["path"] = "forward", ["motion"] = "0", ["view"] = "1", ["tag"] = "run" };
if (File.Exists(outDir + "options.txt"))
    foreach (string line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int view = int.Parse(opt["view"]);
char[] variants = opt["variants"].Split(',').Select(s => s.Trim()[0]).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
int W = int.Parse(opt["res"].Split('x')[0]), H = int.Parse(opt["res"].Split('x')[1]);
bool motion = opt["motion"] == "1", deferred = opt["path"] == "deferred";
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

var inv = CultureInfo.InvariantCulture;
var log = new StringBuilder();
var temps = new List<Object>();
var disabled = new List<Behaviour>();
ulong fails0 = MeshShaderNative.failCount;
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
void Restore()
{
    MeshShaderNative.SetDebugFlags(0);
    MeshletHiZ.enabled = true;
    MeshletPasses.merge = true;
    QualitySettings.renderPipeline = pipelineWas;
    foreach (Behaviour b in disabled) if (b) b.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}

Camera cam = null;
RenderTexture rt = null;
Light sun = null;
var contents = new List<(string name, GameObject root, List<MeshletRenderer> rs, bool shadows, (Vector3 pos, Vector3 look, float far)[] views)>();
try
{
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
    // Unity 7: 그림자 거리와 캐스케이드 수는 파이프라인 에셋이 아니라 볼륨 (ShadowsVolumeOverride) 이 정한다. 이 클래스가 없는 버전도 있어 이름으로 찾는다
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
        var volume = Temp(new GameObject("HMS_CpuVolume")).AddComponent<Volume>();
        volume.isGlobal = true; volume.priority = 1000f; volume.sharedProfile = profile;
    }

    foreach (Camera c in Camera.allCameras) if (c.enabled) { c.enabled = false; disabled.Add(c); }
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) if (l.enabled) { l.enabled = false; disabled.Add(l); }
    rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_CpuCam"));
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    cam.enabled = false;
    var camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    sun = Temp(new GameObject("HMS_CpuSun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 1.5f;
    sun.transform.rotation = Quaternion.Euler(45f, 40f, 0f);
    var plain = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit")));
    plain.SetColor("_BaseColor", new Color(0.4f, 0.42f, 0.35f));
    var ground = Temp(GameObject.CreatePrimitive(PrimitiveType.Plane));
    ground.transform.position = new Vector3(0f, -0.05f, 0f);
    ground.transform.localScale = Vector3.one * 200f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = plain;
    ground.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
    var box = Temp(GameObject.CreatePrimitive(PrimitiveType.Cube)); // URP 섀도 캐스터가 있어야 섀도맵을 만든다
    box.transform.position = new Vector3(0f, 1f, 0f);
    box.GetComponent<MeshRenderer>().sharedMaterial = plain;

    // 격자 n × n 자리를 렌더러 하나씩 (perRenderer = 1), 또는 perRenderer 개씩 인스턴스로 나눠 그린다
    void Grid(string name, string assetName, int count, int perRenderer, float spacing, float scale, MeshletInstancingMode mode, bool shadows, bool lod = true, bool batch = false)
    {
        string path = $"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset";
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (a == null) throw new Exception("asset not found: " + path);
        var mats = MeshletEditorUtility.FindSourceMaterials(a, null, out string from)?.Take(a.submeshCount).ToList();
        if (mats == null) // 원본 프리팹이 없는 프로젝트
        {
            mats = Enumerable.Range(0, a.submeshCount).Select(_ => Temp(new Material(plain))).ToList();
            from = "URP Lit";
        }
        if (spacing <= 0f) spacing = a.localBounds.extents.magnitude * 2.2f * scale;
        int total = count * perRenderer, n = Mathf.CeilToInt(Mathf.Sqrt(total));
        var rng = new System.Random(5);
        float Next() => (float)rng.NextDouble();
        var root = Temp(new GameObject("HMS_Cpu_" + contents.Count));
        root.SetActive(false);
        var rs = new List<MeshletRenderer>();
        var matrices = new Matrix4x4[perRenderer];
        for (int i = 0; i < total; i++)
        {
            var p = new Vector3((i % n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing, 0f, (i / n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing);
            Quaternion q = Quaternion.Euler(0f, Next() * 360f, 0f);
            matrices[i % perRenderer] = Matrix4x4.TRS(p, q, Vector3.one * scale);
            if (i % perRenderer != perRenderer - 1)
                continue;
            var go = new GameObject($"HMS_Cpu_{contents.Count}_{rs.Count}") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(root.transform, false);
            if (perRenderer == 1) { go.transform.SetPositionAndRotation(p, q); go.transform.localScale = Vector3.one * scale; }
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = a; r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.batching = batch;
            r.motionVectors = motion ? MeshletMotionVectorMode.Always : MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
            r.shadowCasting = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f;
            r.instancing = mode;
            if (perRenderer > 1)
            {
                r.instanceSource = MeshletInstanceSource.Matrices;
                r.SetInstances((Matrix4x4[])matrices.Clone(), false);
            }
            r.SyncSubmeshVisibility();
            rs.Add(r);
        }
        float S = n * spacing;
        contents.Add((name, root, rs, shadows, new[]
        {
            (new Vector3(0f, 0.5f * S, -0.85f * S), new Vector3(0f, 0f, -0.05f * S), 3f * S),
            (new Vector3(0f, 1.7f, -0.45f * S), new Vector3(0f, 1.7f, 0f), 2f * S),
        }));
        log.AppendLine($"content {name}: {rs.Count} renderers x {perRenderer} instances, {a.submeshCount} submeshes, spacing {spacing:0.0}, materials from {from}");
    }
    const string gate = "Gate_400_01_LOD0_Meshlets", cherry = "CherryTree_01_LOD0_Meshlets";
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("0 Gate 40x25 Indirect", gate, 40, 25, 24f, 0.01f, MeshletInstancingMode.Indirect, false); break;
            case 1: Grid("1 Gate 200x5 Indirect", gate, 200, 5, 24f, 0.01f, MeshletInstancingMode.Indirect, false); break;
            case 2: Grid("2 Cherry 76x43 Indirect, no LOD + shadows", cherry, 76, 43, 0f, 1f, MeshletInstancingMode.Indirect, true, false); break;
            case 3: Grid("3 Gate 60 separate + shadows", gate, 60, 1, 24f, 0.01f, MeshletInstancingMode.Off, true); break;
            case 4: Grid("4 Gate 1000 batched + shadows", gate, 1000, 1, 24f, 0.01f, MeshletInstancingMode.Off, true, true, true); break;
            default: throw new Exception("unknown content " + c);
        }
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed: " + e.Message;
}
var sectionTicks = typeof(MeshletCpu.Section).GetField("ticks");   // HMS_CPU_TIMING 이 없으면 null
var sectionCalls = typeof(MeshletCpu.Section).GetField("calls");
log.Insert(0, $"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} unity={Application.unityVersion} cpu={SystemInfo.processorType} {W}x{H} path={opt["path"]} " +
              $"motion={motion} view={view} reps={reps} warmup={warmup} frames={measureFrames} batchmode={Application.isBatchMode} sections={sectionTicks != null} " +
              $"codeOptimization={UnityEditor.Compilation.CompilationPipeline.codeOptimization} threading={SystemInfo.renderingThreadingMode}\n");

var steps = new List<(int c, int rep, char k)>();
for (int c = 0; c < contents.Count; c++)
{
    steps.Add((c, -1, variants[0])); // 내용이 바뀐 직후의 첫 측정은 버린다
    for (int r = 0; r < reps; r++)
        foreach (char k in r % 2 == 0 ? variants : Enumerable.Reverse(variants).ToArray()) steps.Add((c, r, k));
}
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
var keep = new ProfilingSampler(camSampler); // Recorder.Get 이 먼저 이름을 등록하면 GPU 시간이 0 으로 나온다
var rec = UnityEngine.Profiling.Recorder.Get(camSampler); rec.enabled = true;
var gcRec = UnityEngine.Profiling.Recorder.Get("GC.Alloc"); gcRec.enabled = true;
var results = new Dictionary<(int c, char k), Dictionary<string, List<double>>>(); // 이름 → 반복마다 프레임당 값
var order = new List<string>();
void Add(int c, char k, string name, double value)
{
    if (!results.TryGetValue((c, k), out var d)) results[(c, k)] = d = new Dictionary<string, List<double>>();
    if (!d.TryGetValue(name, out var l)) d[name] = l = new List<double>();
    l.Add(value);
    if (!order.Contains(name)) order.Add(name);
}
double Median(IEnumerable<double> l) { var s = l.Where(x => !double.IsNaN(x)).OrderBy(x => x).ToList(); return s.Count == 0 ? double.NaN : (s[(s.Count - 1) / 2] + s[s.Count / 2]) / 2; }
double Value(int c, char k, string name) => results.TryGetValue((c, k), out var d) && d.TryGetValue(name, out var l) ? Median(l) : double.NaN;
string F(double x) => x.ToString("0.000", inv);

var cpuSamples = new List<double>();
var gpuSamples = new List<double>();
var renderSamples = new List<double>();
var allocSamples = new List<double>();
var allocCounts = new List<double>();
var watch = new System.Diagnostics.Stopwatch();
double usPerTick = 1e6 / System.Diagnostics.Stopwatch.Frequency;
int step = 0, frames = 0, lastFrame = Time.frameCount;
ulong draws0 = 0;
ulong[] ns0 = null, calls0 = null;
void ResetCounters()
{
    draws0 = (ulong)MeshShaderNative.meshletDrawCount;
    MeshShaderNative.TryGetCpuTimes(out ns0, out calls0);
    if (sectionTicks != null)
        foreach (var s in MeshletCpu.all) { sectionTicks.SetValue(s, 0L); sectionCalls.SetValue(s, 0); }
}
void Apply()
{
    var (c, rep, k) = steps[step];
    for (int i = 0; i < contents.Count; i++) contents[i].root.SetActive(i == c && k != 'E');
    MeshletHiZ.enabled = k != 'H';
    MeshletPasses.merge = k != 'P';
    MeshShaderNative.SetDebugFlags(MeshShaderNative.k_DebugCpuTiming);
    sun.shadows = contents[c].shadows ? LightShadows.Soft : LightShadows.None;
    var v = contents[c].views[view];
    cam.transform.position = v.pos; cam.transform.LookAt(v.look); cam.farClipPlane = v.far;
    cpuSamples.Clear(); gpuSamples.Clear(); renderSamples.Clear(); allocSamples.Clear(); allocCounts.Clear();
}
void SaveImage(int c, char k)
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
    RenderTexture.active = prev;
    File.WriteAllBytes(outDir + $"image_{tag}_{contents[c].name.Substring(0, 1)}_{k}.png", tex.EncodeToPNG());
    Object.DestroyImmediate(tex);
}
void Report()
{
    for (int c = 0; c < contents.Count; c++)
    {
        log.AppendLine($"\n== {contents[c].name}");
        foreach (char k in variants)
            log.AppendLine($"   {k}: CPU {F(Value(c, k, "cpu"))} ms (- E = {F(Value(c, k, "cpu") - Value(c, 'E', "cpu"))})  [{string.Join(" / ", results[(c, k)]["cpu"].Select(F))}]  렌더 스레드 {F(Value(c, k, "render"))} ms (- E = {F(Value(c, k, "render") - Value(c, 'E', "render"))})  GPU {F(Value(c, k, "gpu"))} ms  " +
                           $"드로우 {Value(c, k, "draws"):0}  GC {Value(c, k, "allocKB"):0.0} KB, {Value(c, k, "allocs"):0} 번");
        foreach (char k in variants.Where(x => x != 'E'))
        {
            log.AppendLine($"   -- {k}: 메인 스레드, 프레임당 µs [호출 수]");
            if (sectionTicks != null)
            {
                double known = 0;
                foreach (var s in MeshletCpu.all)
                {
                    double us = Value(c, k, s.name), calls = Value(c, k, s.name + "#");
                    if (calls > 0) log.AppendLine($"      {s.name,-14} {us,9:0.0}  [{calls:0.#}]" + (calls > 0 ? $"  {us / calls:0.00} µs" : ""));
                    if (s.name == "BeginCamera" || s.name.StartsWith("Record") || s.name.StartsWith("Issue")) known += us;
                }
                double total = (Value(c, k, "cpu") - Value(c, 'E', "cpu")) * 1000;
                log.AppendLine($"      {"나머지",-12} {total - known,9:0.0}   (전체 {total:0.0})");
            }
            log.AppendLine($"   -- {k}: 렌더 스레드의 플러그인 이벤트, 프레임당 µs [횟수]");
            foreach (string name in MeshShaderNative.cpuPhaseNames)
                log.AppendLine($"      {name,-14} {Value(c, k, "rt " + name),9:0.0}  [{Value(c, k, "rt " + name + "#"):0.#}]");
        }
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
        if (frames == warmup) ResetCounters();
        long mono = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
        watch.Restart();
        cam.Render();
        double ms = watch.Elapsed.TotalMilliseconds;
        long monoAfter = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
        AsyncGPUReadback.Request(rt, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
        frames++;
        if (frames <= warmup) return;
        cpuSamples.Add(ms);
        if (monoAfter >= mono) allocSamples.Add((monoAfter - mono) / 1024.0); // 줄었으면 그 사이 GC 가 돌았다
        allocCounts.Add(gcRec.sampleBlockCount);
        long ns = rec.gpuElapsedNanoseconds;
        if (ns > 0) gpuSamples.Add(ns / 1e6);
        ns = rec.elapsedNanoseconds; // 커맨드 버퍼의 샘플이라 렌더 스레드에서 잰 시간이다
        if (ns > 0) renderSamples.Add(ns / 1e6);
        if (frames < warmup + measureFrames) return;
        var (c, rep, k) = steps[step];
        if (rep >= 0)
        {
            Add(c, k, "cpu", Median(cpuSamples));
            Add(c, k, "gpu", Median(gpuSamples));
            Add(c, k, "render", Median(renderSamples));
            Add(c, k, "allocKB", allocSamples.Count > 0 ? allocSamples.Average() : double.NaN);
            Add(c, k, "allocs", Median(allocCounts));
            Add(c, k, "draws", ((ulong)MeshShaderNative.meshletDrawCount - draws0) / (double)measureFrames);
            if (sectionTicks != null)
                foreach (var s in MeshletCpu.all)
                {
                    Add(c, k, s.name, (long)sectionTicks.GetValue(s) * usPerTick / measureFrames);
                    Add(c, k, s.name + "#", (int)sectionCalls.GetValue(s) / (double)measureFrames);
                }
            if (MeshShaderNative.TryGetCpuTimes(out ulong[] ns1, out ulong[] calls1))
                for (int i = 0; i < ns1.Length; i++)
                {
                    Add(c, k, "rt " + MeshShaderNative.cpuPhaseNames[i], (ns1[i] - ns0[i]) / 1000.0 / measureFrames);
                    Add(c, k, "rt " + MeshShaderNative.cpuPhaseNames[i] + "#", (calls1[i] - calls0[i]) / (double)measureFrames);
                }
            if (rep == 0 && k != 'E') SaveImage(c, k);
        }
        step++; frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        log.AppendLine($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
        Restore();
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
