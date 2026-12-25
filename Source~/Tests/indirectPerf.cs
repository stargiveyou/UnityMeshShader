// Indirect 인스턴싱의 GPU 시간이 어디서 나오는가 (2026-12-25, PLAY mode, script eval 로 실행)
// 같은 장면을 같은 DLL 의 스위치 / 진단 플래그로 번갈아 그린다. 기본값은 패스 앞에서 한꺼번에 컬링한다 (MeshletPrepare). O / P 는 그 전 방식 (드로우마다 컬링):
//   I  지금 기본값 (HiZ 2 단계 + 청크 컬링)            H  HiZ 끔 (MeshletHiZ.enabled)            L  HiZ 인스턴스 단위만 (meshletCulling 끔)
//   K  HiZ 끔 + 청크 컬링 끔 (lodChunkCulling)        D  HiZ 끔 + Direct 경로로 (진단 플래그 1)
//   O  I 를 드로우마다 컬링으로                        P  H 를 드로우마다 컬링으로
//   E  meshlet 없음 → 뺄 값
// 내용: 0 Gate 40 렌더러 × 25    1 Cliff 40 × 25 (서브메시 1개)    2 Gate 1 × 1000    3 Gate 10 × 100    4 Gate 200 × 5
//       5 Cherry 77 × 40 (서브메시 1개)    6 = 5 + 그림자 4 캐스케이드    7 = 0 + 그림자    8 Cherry 77 × 40 (모든 서브메시) + 그림자
//       9 Cherry 76 × 43 (모든 서브메시, LOD 끔 → 청크 없는 경로)    10 = 9 + 그림자    (LOD 데이터가 없는 에셋의 배치. 여기서는 K = H)
// 측정값 = Recorder GPU 시간 p10 (카메라 전체) + manual=1 이면 Camera.Render 의 메인 스레드 시간 (중앙값). 활성 URP 에셋의 메모리 사본을 쓰고 끝나면 되돌린다.
// 옵션 %TEMP%/hms-indirect/options.txt (key=value): contents=0,1,2,3,4,5,6,7,8,9,10 views=0,1 variants=O,I,P,H,L,K,D,E reps=5 warmup=12 frames=20 res=1920x1080
//   path=forward|deferred  manual=1 = 카메라를 끄고 프레임마다 Camera.Render (-batchmode)  tag=run
// 출력 %TEMP%/hms-indirect/perf_<tag>.txt (끝 줄 DONE), .csv. 첫 반복에서 I 와 나머지의 화면이 같은지도 적는다.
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-indirect") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3,4,5,6,7,8,9,10", ["views"] = "0,1", ["variants"] = "O,I,P,H,L,K,D,E", ["reps"] = "5", ["warmup"] = "12",
                                           ["frames"] = "20", ["res"] = "1920x1080", ["path"] = "forward", ["manual"] = "0", ["tag"] = "run" };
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
var csv = new StringBuilder("content,view,variant,rep,camera_p10,camera_mean,samples,cpu_ms\n");
var temps = new List<Object>();
var disabled = new List<Behaviour>();
ulong fails0 = MeshShaderNative.failCount;
string[] viewNames = { "overview", "ground" };
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
void Restore()
{
    MeshShaderNative.SetDebugFlags(0);
    MeshletHiZ.enabled = MeshletHiZ.meshletCulling = MeshletRenderer.lodChunkCulling = MeshletPrepare.enabled = true;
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
        var volume = Temp(new GameObject("HMS_IndirectVolume")).AddComponent<Volume>();
        volume.isGlobal = true; volume.priority = 1000f; volume.sharedProfile = profile;
    }

    foreach (Camera c in Camera.allCameras) if (c.enabled) { c.enabled = false; disabled.Add(c); }
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) if (l.enabled) { l.enabled = false; disabled.Add(l); }
    rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_IndirectCam"));
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    cam.enabled = !manual;
    var camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    sun = Temp(new GameObject("HMS_IndirectSun")).AddComponent<Light>();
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
    void Grid(string name, string assetName, int count, int perRenderer, float spacing, float scale, MeshletInstancingMode mode, bool shadows, bool oneSubmesh = false, bool lod = true)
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
        var root = Temp(new GameObject("HMS_Indirect_" + contents.Count));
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
            var go = new GameObject($"HMS_Indirect_{contents.Count}_{rs.Count}") { hideFlags = HideFlags.DontSave };
            go.transform.SetParent(root.transform, false);
            if (perRenderer == 1) { go.transform.SetPositionAndRotation(p, q); go.transform.localScale = Vector3.one * scale; }
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = a; r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.batching = false;
            r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
            r.shadowCasting = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f;
            r.instancing = mode;
            if (perRenderer > 1)
            {
                r.instanceSource = MeshletInstanceSource.Matrices;
                r.SetInstances((Matrix4x4[])matrices.Clone(), false);
            }
            r.SyncSubmeshVisibility();
            for (int sub = 1; oneSubmesh && sub < a.submeshCount; sub++) r.SetSubmeshVisible(sub, false);
            rs.Add(r);
        }
        float S = n * spacing;
        contents.Add((name, root, rs, shadows, new[]
        {
            (new Vector3(0f, 0.5f * S, -0.85f * S), new Vector3(0f, 0f, -0.05f * S), 3f * S),
            (new Vector3(0f, 1.7f, -0.45f * S), new Vector3(0f, 1.7f, 0f), 2f * S),
        }));
        log.AppendLine($"content {name}: {rs.Count} renderers x {perRenderer} instances, {(oneSubmesh ? 1 : a.submeshCount)} of {a.submeshCount} submeshes -> {rs.Count * (oneSubmesh ? 1 : a.submeshCount)} color draws, spacing {spacing:0.0}, materials from {from}");
    }
    const string gate = "Gate_400_01_LOD0_Meshlets", cliff = "Cliff_02_LOD0_Meshlets", cherry = "CherryTree_01_LOD0_Meshlets";
    const MeshletInstancingMode indirect = MeshletInstancingMode.Indirect;
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("0 Gate 40x25", gate, 40, 25, 24f, 0.01f, indirect, false); break;
            case 1: Grid("1 Cliff 40x25, 1 submesh", cliff, 40, 25, 0f, 1f, indirect, false, true); break;
            case 2: Grid("2 Gate 1x1000", gate, 1, 1000, 24f, 0.01f, indirect, false); break;
            case 3: Grid("3 Gate 10x100", gate, 10, 100, 24f, 0.01f, indirect, false); break;
            case 4: Grid("4 Gate 200x5", gate, 200, 5, 24f, 0.01f, indirect, false); break;
            case 5: Grid("5 Cherry 77x40, 1 submesh", cherry, 77, 40, 0f, 1f, indirect, false, true); break;
            case 6: Grid("6 Cherry 77x40, 1 submesh + shadows", cherry, 77, 40, 0f, 1f, indirect, true, true); break;
            case 7: Grid("7 Gate 40x25 + shadows", gate, 40, 25, 24f, 0.01f, indirect, true); break;
            case 8: Grid("8 Cherry 77x40 + shadows", cherry, 77, 40, 0f, 1f, indirect, true); break;
            case 9: Grid("9 Cherry 76x43, no LOD", cherry, 76, 43, 0f, 1f, indirect, false, false, false); break;
            case 10: Grid("10 Cherry 76x43, no LOD + shadows", cherry, 76, 43, 0f, 1f, indirect, true, false, false); break;
            default: throw new Exception("unknown content " + c);
        }
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed: " + e.Message;
}
log.Insert(0, $"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} unity={Application.unityVersion} {W}x{H} path={opt["path"]} reps={reps} warmup={warmup} frames={measureFrames} manual={manual} batchmode={Application.isBatchMode}\n");

var steps = new List<(int c, int v, int rep, char k)>();
for (int c = 0; c < contents.Count; c++)
{
    steps.Add((c, viewSel[0], -1, variants[0])); // 내용이 바뀐 직후의 첫 측정은 버린다
    foreach (int v in viewSel)
        for (int r = 0; r < reps; r++)
            foreach (char k in r % 2 == 0 ? variants : Enumerable.Reverse(variants).ToArray()) steps.Add((c, v, r, k));
}
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
var keep = new ProfilingSampler(camSampler); // Recorder.Get 이 먼저 이름을 등록하면 GPU 시간이 0 으로 나온다
var rec = UnityEngine.Profiling.Recorder.Get(camSampler); rec.enabled = true;
var samples = new List<double>();
var cpuSamples = new List<double>();
var cpu = new Dictionary<(int c, int v, char k), List<double>>();
var watch = new System.Diagnostics.Stopwatch();
var results = new Dictionary<(int c, int v, char k), List<double>>();
var images = new Dictionary<char, Color32[]>();
var imageNotes = new Dictionary<(int c, int v), string>();
var drawCounts = new Dictionary<(int c, int v), double>();
var prepareMemory = new Dictionary<(int c, int v), (uint buffers, double mb)>(); // 모아서 준비한 버퍼 (I, 그리는 동안)
int step = 0, frames = 0, lastFrame = Time.frameCount, bad = 0;
ulong draws0 = 0;
double Median(IEnumerable<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? double.NaN : (s[(s.Count - 1) / 2] + s[s.Count / 2]) / 2; }
double P10(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 10]; }
string F(double x) => x.ToString("0.000", inv);

void Apply()
{
    var (c, v, rep, k) = steps[step];
    for (int i = 0; i < contents.Count; i++) contents[i].root.SetActive(i == c && k != 'E');
    MeshletPrepare.enabled = k != 'O' && k != 'P';
    MeshletHiZ.enabled = k == 'I' || k == 'L' || k == 'O';
    MeshletHiZ.meshletCulling = k != 'L';
    MeshletRenderer.lodChunkCulling = k != 'K';
    MeshShaderNative.SetDebugFlags(k == 'D' ? 1u : 0u);
    sun.shadows = contents[c].shadows ? LightShadows.Soft : LightShadows.None;
    var view = contents[c].views[v];
    cam.transform.position = view.pos; cam.transform.LookAt(view.look); cam.farClipPlane = view.far;
    samples.Clear();
    cpuSamples.Clear();
    draws0 = (ulong)MeshShaderNative.meshletDrawCount;
}
void Compare(int c, int v, char k)
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
    RenderTexture.active = prev;
    images[k] = tex.GetPixels32();
    Object.DestroyImmediate(tex);
    if (k != variants[variants.Length - 1] || !images.TryGetValue('I', out var a)) return;
    string note = "";
    foreach (char o in variants.Where(x => x != 'I' && x != 'E'))
        if (images.TryGetValue(o, out var b))
        {
            int n = 0, max = 0;
            for (int i = 0; i < a.Length; i++)
            {
                int d = Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b)));
                if (d > 0) { n++; max = Math.Max(max, d); }
            }
            note += $" {o} " + (n == 0 ? "같음" : $"{n} px 다름 (최대 {max})") + ",";
        }
    imageNotes[(c, v)] = note;
    images.Clear();
}
void Report()
{
    foreach (var g in steps.Select(s => (s.c, s.v)).Distinct())
    {
        log.AppendLine($"\n== {contents[g.c].name} — {viewNames[g.v]}  (프레임당 meshlet 드로우 {(drawCounts.TryGetValue((g.c, g.v), out double d) ? d : 0):0}" +
                       (prepareMemory.TryGetValue((g.c, g.v), out var m) ? $", 준비 버퍼 {m.buffers} 개 {m.mb:0.0} MB)" : ")"));
        List<double> R(char k) => results.TryGetValue((g.c, g.v, k), out var l) ? l : null;
        foreach (char k in variants)
        {
            var l = R(k);
            if (l == null) continue;
            string text = $"   {k}: 카메라 {F(Median(l)),8}  [{string.Join(" / ", l.Select(F))}]";
            var e = R('E');
            if (e != null && k != 'E') text += $"  meshlet 만 {F(Median(l.Select((x, i) => x - e[i])))} ms";
            if (cpu.TryGetValue((g.c, g.v, k), out var cl) && cl.Count > 0) text += $"  CPU {F(Median(cl))} ms";
            log.AppendLine(text);
        }
        if (imageNotes.TryGetValue((g.c, g.v), out var note)) log.AppendLine("   화면 (I 대비):" + note);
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
        if (manual)
        {
            watch.Restart();
            cam.Render();
            if (frames >= warmup) cpuSamples.Add(watch.Elapsed.TotalMilliseconds);
        }
        AsyncGPUReadback.Request(rt, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
        frames++;
        if (frames <= warmup) return;
        long ns = rec.gpuElapsedNanoseconds;
        if (ns > 0) samples.Add(ns / 1e6);
        if (frames < warmup + measureFrames) return;
        var (c, v, rep, k) = steps[step];
        if (k == 'I')
        {
            drawCounts[(c, v)] = ((ulong)MeshShaderNative.meshletDrawCount - draws0) / (double)frames;
            if (MeshShaderNative.TryGetPrepareInfo(out _, out _, out uint held, out ulong heldBytes)) prepareMemory[(c, v)] = (held, heldBytes / 1048576.0);
        }
        if (samples.Count == 0 && ++bad > 5) throw new Exception("no GPU times from the Recorder");
        if (rep >= 0)
        {
            if (!results.TryGetValue((c, v, k), out var l)) results[(c, v, k)] = l = new List<double>();
            l.Add(P10(samples));
            double cpuMs = cpuSamples.Count > 0 ? Median(cpuSamples) : 0;
            if (cpuSamples.Count > 0)
            {
                if (!cpu.TryGetValue((c, v, k), out var cl)) cpu[(c, v, k)] = cl = new List<double>();
                cl.Add(cpuMs);
            }
            csv.AppendLine($"\"{contents[c].name}\",{viewNames[v]},{k},{rep},{F(P10(samples))},{F(samples.Count > 0 ? samples.Average() : 0)},{samples.Count},{F(cpuMs)}");
            if (rep == 0) Compare(c, v, k);
        }
        step++; frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        MeshShaderNative.TryGetPrepareInfo(out ulong prepared, out ulong used, out _, out _);
        log.AppendLine($"\nprepared draws {prepared}, used {used}");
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
