// 화면에 보일 그림자만 캐스케이드에 그리기 (2026-12-27, MeshletShadowCulling) 의 GPU 시간 (PLAY mode, script eval 로 실행)
// 같은 프레임 구성에서 MeshletShadows.receiverCulling 을 번갈아 켜고 끈다 (화면은 같아야 한다 — 첫 반복에서 확인):
//   N  켬 (지금 기본값)            B  끔 (예전)            E  meshlet 그림자 없음 → 그림자의 몫
// 내용: 0 나무 1,000 그루, 알파 클립, LOD 끔    1 나무 3,000 그루, LOD 켬    2 Gate 1,000 개, 불투명, LOD 끔    3 Gate 400 개를 렌더러 400 개로 (배칭 끔, 카메라 시간만)
// 시점: 0 전체를 내려다봄    1 지면, 숲 끝에서 안쪽으로    2 지면, 숲 한가운데    3 공중 40 m, 살짝 아래로
// 측정값 = Recorder GPU 시간 p10: 카메라 전체, 그림자 패스 (캐스케이드 4 개).
// 옵션 %TEMP%/hms-shadowcull/options.txt (key=value): contents=0,1,2,3 views=0,1,2,3 variants=N,B,E reps=6 warmup=10 frames=20 res=1920x1080
//   path=forward|deferred  mode=indirect|direct  distance=150  cascades=4  sun=45 (고도)  manual=1 = 카메라를 끄고 프레임마다 Camera.Render (-batchmode)  tag=run
// 출력 %TEMP%/hms-shadowcull/perf_<tag>.txt (끝 줄 DONE), .csv
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-shadowcull") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3", ["views"] = "0,1,2,3", ["variants"] = "N,B,E", ["reps"] = "6", ["warmup"] = "10", ["frames"] = "20",
                                           ["res"] = "1920x1080", ["path"] = "forward", ["mode"] = "indirect", ["distance"] = "150", ["cascades"] = "4", ["sun"] = "45",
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
bool manual = opt["manual"] == "1", deferred = opt["path"] == "deferred";
float shadowDistance = float.Parse(opt["distance"], CultureInfo.InvariantCulture);
int cascades = int.Parse(opt["cascades"]);
string tag = opt["tag"], outFile = outDir + $"perf_{tag}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
UniversalRendererData sourceRenderer = null;
if (urpAsset != null)
    foreach (ScriptableRendererData r in urpAsset.rendererDataList.ToArray())
        if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active render pipeline is not URP with a Universal Renderer";
if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin: " + reason;

var inv = CultureInfo.InvariantCulture;
var log = new StringBuilder();
var csv = new StringBuilder("content,view,variant,rep,camera,shadow,samples\n");
var temps = new List<Object>();
var disabled = new List<Behaviour>();
ulong fails0 = MeshShaderNative.failCount;
string[] viewNames = { "overview", "ground, edge", "ground, middle", "40 m" };
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool cullingWas = MeshletShadows.receiverCulling;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
void Restore()
{
    MeshletShadows.receiverCulling = cullingWas;
    QualitySettings.renderPipeline = pipelineWas;
    foreach (Behaviour b in disabled) if (b) b.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}

Camera cam = null;
RenderTexture rt = null;
Light sun = null;
var contents = new List<(string name, MeshletRenderer[] renderers, (Vector3 pos, Vector3 look, float far)[] views)>();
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
    Set("m_ShadowCascadeCount", p => p.intValue = cascades);
    Set("m_ShadowDistance", p => p.floatValue = shadowDistance);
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
        Override("maxShadowDistance", shadowDistance);
        Override("cascadeCount", cascades);
        var volume = Temp(new GameObject("HMS_CullVolume")).AddComponent<Volume>();
        volume.isGlobal = true; volume.priority = 1000f; volume.sharedProfile = profile;
    }

    foreach (Camera c in Camera.allCameras) if (c.enabled) { c.enabled = false; disabled.Add(c); }
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) if (l.enabled) { l.enabled = false; disabled.Add(l); }
    rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_CullCam"));
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    cam.enabled = !manual;
    var camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    sun = Temp(new GameObject("HMS_CullSun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 1.5f; sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(float.Parse(opt["sun"], inv), 40f, 0f);

    Texture2D Tex(Func<float, float, Color> f)
    {
        const int S = 256;
        var t = Temp(new Texture2D(S, S, TextureFormat.RGBA32, true, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 });
        var px = new Color[S * S];
        for (int i = 0; i < px.Length; i++) px[i] = f((i % S + 0.5f) / S, (i / S + 0.5f) / S);
        t.SetPixels(px); t.Apply(true);
        return t;
    }
    Texture2D albedo = Tex((x, y) => new Color(0.3f + 0.4f * x, 0.5f, 0.3f + 0.2f * y, Mathf.Clamp01(0.7f - 0.6f * Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI))));
    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    Material Mat(bool clip)
    {
        var m = Temp(new Material(lit));
        m.SetTexture("_BaseMap", albedo); m.SetFloat("_Smoothness", 0.4f);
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
    ground.GetComponent<MeshRenderer>().sharedMaterial = Mat(false);
    ground.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;
    var box = Temp(GameObject.CreatePrimitive(PrimitiveType.Cube)); // URP 섀도 캐스터가 있어야 섀도맵을 만든다
    box.transform.position = new Vector3(0f, 1f, 0f);
    box.GetComponent<MeshRenderer>().sharedMaterial = ground.GetComponent<MeshRenderer>().sharedMaterial;

    void Grid(string name, string assetName, int count, float spacing, float scale, bool lod, bool separate, Material material)
    {
        string path = $"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset";
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (a == null) throw new Exception("asset not found: " + path);
        if (spacing <= 0f) spacing = a.localBounds.extents.magnitude * 2.2f * scale;
        int n = Mathf.CeilToInt(Mathf.Sqrt(count));
        var rng = new System.Random(5);
        float Next() => (float)rng.NextDouble();
        var matrices = new Matrix4x4[count];
        for (int i = 0; i < count; i++)
            matrices[i] = Matrix4x4.TRS(new Vector3((i % n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing, 0f, (i / n - (n - 1) * 0.5f + (Next() - 0.5f) * 0.4f) * spacing),
                                        Quaternion.Euler(0f, Next() * 360f, 0f), Vector3.one * scale);
        MeshletRenderer Add()
        {
            var go = Temp(new GameObject($"HMS_Cull_{contents.Count}"));
            go.SetActive(false);
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = a; r.materials = Enumerable.Repeat(material, a.submeshCount).ToList(); r.renderInSceneView = false; r.collectStats = false; r.batching = false;
            r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
            r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f; r.lodCrossFade = false;
            r.SyncSubmeshVisibility();
            return r;
        }
        MeshletRenderer[] renderers;
        if (separate)
            renderers = matrices.Select(m =>
            {
                MeshletRenderer r = Add();
                r.transform.SetPositionAndRotation(m.GetColumn(3), m.rotation);
                r.transform.localScale = m.lossyScale;
                return r;
            }).ToArray();
        else
        {
            renderers = new[] { Add() };
            renderers[0].instancing = opt["mode"] == "direct" ? MeshletInstancingMode.Direct : MeshletInstancingMode.Indirect;
            renderers[0].instanceSource = MeshletInstanceSource.Matrices;
            renderers[0].SetInstances(matrices, false);
        }
        float S = n * spacing;
        contents.Add((name, renderers, new[]
        {
            (new Vector3(0f, 0.5f * S, -0.85f * S), new Vector3(0f, 0f, -0.05f * S), 3f * S),
            (new Vector3(0f, 1.7f, -0.45f * S), new Vector3(0f, 1.7f, 0f), 2f * S),
            (new Vector3(0f, 1.7f, 0f), new Vector3(10f, 1.7f, 6f), 2f * S),
            (new Vector3(-0.2f * S, 40f, -0.2f * S), new Vector3(0f, 20f, 0f), 2f * S),
        }));
        log.AppendLine($"content {name}: {count} instances, {renderers.Length} renderers, {a.submeshCount} submeshes, {S:0} m wide");
    }
    const string gate = "Gate_400_01_LOD0_Meshlets", cherry = "CherryTree_01_LOD0_Meshlets";
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("0 tree 1000, alpha clip, no LOD", cherry, 1000, 0f, 1f, false, false, Mat(true)); break;
            case 1: Grid("1 tree 3000, alpha clip, LOD", cherry, 3000, 0f, 1f, true, false, Mat(true)); break;
            case 2: Grid("2 gate 1000, opaque, no LOD", gate, 1000, 24f, 0.01f, false, false, Mat(false)); break;
            case 3: Grid("3 gate 400 separate renderers, opaque, no LOD", gate, 400, 24f, 0.01f, false, true, Mat(false)); break;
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
log.Insert(0, $"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} unity={Application.unityVersion} {W}x{H} path={opt["path"]} mode={opt["mode"]} shadows={shadowDistance} m x {cascades} sun={opt["sun"]} reps={reps} warmup={warmup} frames={measureFrames} manual={manual} batchmode={Application.isBatchMode}\n");

var steps = new List<(int c, int v, int rep, char k)>();
for (int c = 0; c < contents.Count; c++)
    foreach (int v in viewSel)
    {
        steps.Add((c, v, -1, variants[0])); // 내용 / 시점이 바뀐 직후의 첫 측정은 버린다
        for (int r = 0; r < reps; r++)
            foreach (char k in r % 2 == 0 ? variants : Enumerable.Reverse(variants).ToArray()) steps.Add((c, v, r, k));
    }
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
string[] SamplerNames(int c) => contents[c].renderers.Length == 1 ? new[] { camSampler, contents[c].renderers[0].samplerName + " Shadows" } : new[] { camSampler };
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
string[] quantity = { "카메라", "그림자" };
var samples = new[] { new List<double>(), new List<double>() };
var results = new Dictionary<(int c, int v, char k, int q), List<double>>();
var images = new Dictionary<char, Color32[]>();
var imageNotes = new Dictionary<(int c, int v), string>();
string skippedReason = null;
int step = 0, frames = 0, lastFrame = Time.frameCount, bad = 0;
double Median(IEnumerable<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? double.NaN : (s[(s.Count - 1) / 2] + s[s.Count / 2]) / 2; }
double P10(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 10]; }
string F(double x) => x.ToString("0.000", inv);

void Apply()
{
    var (c, v, rep, k) = steps[step];
    for (int i = 0; i < contents.Count; i++)
        foreach (MeshletRenderer r in contents[i].renderers)
        {
            r.shadowCasting = k == 'E' ? ShadowCastingMode.Off : ShadowCastingMode.On;
            r.gameObject.SetActive(i == c);
        }
    MeshletShadows.receiverCulling = k != 'B';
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
            for (int q = 0; q < quantity.Length; q++)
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
        for (int q = 0; q < names.Length; q++)
        {
            long ns = Rec(names[q]).gpuElapsedNanoseconds;
            if (frames > warmup && ns > 0) samples[q].Add(ns / 1e6);
        }
        if (frames < warmup + measureFrames) return;
        if (samples[0].Count == 0 && ++bad > 5) throw new Exception("no GPU times from the Recorder");
        if (rep >= 0)
        {
            for (int q = 0; q < quantity.Length; q++)
            {
                if (!results.TryGetValue((c, v, k, q), out var l)) results[(c, v, k, q)] = l = new List<double>();
                l.Add(P10(samples[q]));
            }
            csv.AppendLine($"\"{contents[c].name}\",{viewNames[v]},{k},{rep},{string.Join(",", samples.Select(s => F(P10(s))))},{samples[0].Count}");
            if (rep == 0) Compare(c, v, k);
            if (k == 'N' && MeshletShadows.receiverCullingSkipped != null) skippedReason = MeshletShadows.receiverCullingSkipped;
        }
        step++; frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        if (skippedReason != null) log.AppendLine("\nFAIL culling skipped: " + skippedReason);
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
