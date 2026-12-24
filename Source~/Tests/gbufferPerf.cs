// 디퍼드 카메라에서 meshlet 을 G 버퍼로 그릴 때와 Forward 로 그릴 때의 GPU 시간 (디퍼드 지원 5 단계, 2026-12-24, PLAY mode, script eval 로 실행)
// 변형 (같은 장면 / 시점 / 라이트, 반복마다 순서를 뒤집어 번갈아 잰다):
//   G  Deferred+ 카메라, meshlet 은 G 버퍼 (shadingPath Auto = 기본값)
//   F  Deferred+ 카메라, meshlet 은 Forward (shadingPath Forward = 3 단계 이전의 방식)
//   P  Forward+ 카메라, 같은 meshlet
//   M  Deferred+ 카메라, 같은 물체를 MeshRenderer 로 (SRP Batcher, LOD 없는 내용만)
//   E  Deferred+ 카메라, 물체 없이 지면만      Q  Forward+ 카메라, 물체 없이 지면만  → 물체가 더하는 시간을 구할 때 뺀다
// 측정값 = Recorder GPU 시간 p10, 반복 사이는 중앙값 (G / F 는 반복별 비율의 중앙값): 카메라 전체 (디퍼드 조명, 깊이 복사, HiZ 가 모두 들어가야 견줄 수 있다) + 참고용 패스별 시간.
// 활성 URP 에셋의 메모리 사본 (렌더러 0 Deferred+, 1 Forward+, 렌더러 기능 없음, 렌더 스케일 1, MSAA 없음) 을 쓰고 끝나면 되돌린다.
//   방향광 1 개 (소프트 섀도, 드리우는 것은 상자 몇 개) + 점광원 N 개 (그림자 없음, 시점마다 화면 안에 고르게, 화면 높이의 약 1/4 크기).
//   meshlet 은 그림자를 드리우지 않고 받는다. 모션 벡터 / SSAO / 후처리 / AA 없음. HiZ 는 기본값 (켬).
// 옵션 %TEMP%/hms-gbufferperf/options.txt (key=value): contents=0,1,2,3 views=0,1,2 lights=0,64,200 variants=G,F,P,M,E,Q reps=3 warmup=12 frames=20
//   res=1920x1080 images=0 tag=run
//   sync=1 = 프레임마다 GPU 가 끝나기를 기다린다 (기본값). 기다리지 않으면 GPU 가 CPU 보다 느린 장면에서 Recorder 의 GPU 시간이 0 이거나 앞 장면의 값으로 나온다.
//            대신 가벼운 장면에서는 GPU 클럭이 내려가 ms 가 커진다 → 변형 사이의 비율로 본다.
//   manual=1 = 카메라를 끄고 프레임마다 Camera.Render 로 그린다 (-batchmode 에디터처럼 카메라가 스스로 그려지지 않는 곳). 첫 단계에 GPU 시간이 하나도 없으면 바로 끝낸다.
// 출력 %TEMP%/hms-gbufferperf/perf_<tag>.txt (끝 줄 DONE), .csv, 첫 반복 화면 img_<tag>_c<내용>_v<시점>_l<라이트>_<변형>.png (images=1 일 때)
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-gbufferperf") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3", ["views"] = "0,1,2", ["lights"] = "0,64,200", ["variants"] = "G,F,P,M,E,Q", ["reps"] = "3",
                                           ["warmup"] = "12", ["frames"] = "20", ["res"] = "1920x1080", ["images"] = "0", ["manual"] = "0", ["sync"] = "1", ["tag"] = "run" };
if (File.Exists(outDir + "options.txt"))
    foreach (string line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int[] viewSel = opt["views"].Split(',').Select(int.Parse).ToArray();
int[] lightSel = opt["lights"].Split(',').Select(int.Parse).ToArray();
char[] variants = opt["variants"].Split(',').Select(s => s.Trim()[0]).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
int W = int.Parse(opt["res"].Split('x')[0]), H = int.Parse(opt["res"].Split('x')[1]);
bool manual = opt["manual"] == "1", sync = opt["sync"] != "0";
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
if (!MeshShaderNative.TryInitialize(out string reason) || !MeshShaderNative.supportsUrpGBuffer)
    return $"FAIL the plugin has no URP G-buffer shaders: {reason} {MeshShaderNative.dllName}";

var inv = CultureInfo.InvariantCulture;
var log = new StringBuilder();
var csv = new StringBuilder("content,view,lights,variant,rep,camera_p10,camera_mean,meshlet,hiz_build,hiz_post,depth_copy,urp_gbuffer,deferred,opaque\n");
var temps = new List<Object>();
var disabled = new List<Behaviour>();
ulong fails0 = MeshShaderNative.failCount;
string[] viewNames = { "overview", "aerial", "ground" };
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
void Restore()
{
    QualitySettings.renderPipeline = pipelineWas;
    foreach (Behaviour b in disabled) if (b) b.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}

Camera cam = null;
UniversalAdditionalCameraData camData = null;
RenderTexture rt = null;
var points = new List<Light>();
var contents = new List<(string name, MeshletRenderer r, GameObject meshRenderers, (Vector3 pos, Vector3 look, float far)[] views)>();
Vector3 O = Vector3.zero; // 원점에서 멀면 URP 와 meshlet 의 깊이가 몇 픽셀에서 달라진다
try
{
    // ---- 파이프라인 ----
    UniversalRendererData Renderer(RenderingMode mode)
    {
        var data = Temp(Object.Instantiate(sourceRenderer));
        var so = new SerializedObject(data);
        so.FindProperty("m_RendererFeatures").arraySize = 0;
        so.FindProperty("m_RendererFeatureMap").arraySize = 0;
        so.ApplyModifiedPropertiesWithoutUndo();
        data.renderingMode = mode;
        data.depthPrimingMode = DepthPrimingMode.Disabled;
        return data;
    }
    UniversalRendererData[] renderers = { Renderer(RenderingMode.DeferredPlus), Renderer(RenderingMode.ForwardPlus) };
    var pipeline = Temp(Object.Instantiate(urpAsset));
    var pso = new SerializedObject(pipeline);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = pso.FindProperty(property);
        if (p != null) set(p);
        else log.AppendLine($"note: the pipeline asset has no {property}");
    }
    Set("m_RendererDataList", p => { p.arraySize = 2; for (int i = 0; i < 2; i++) p.GetArrayElementAtIndex(i).objectReferenceValue = renderers[i]; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_AdditionalLightsRenderingMode", p => p.intValue = 1); // 픽셀마다
    Set("m_MainLightShadowsSupported", p => p.boolValue = true);
    Set("m_SupportsHDR", p => p.boolValue = true);
    pso.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;

    // ---- 카메라, 라이트, 지면 ----
    foreach (Camera c in Camera.allCameras) if (c.enabled) { c.enabled = false; disabled.Add(c); }
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude)) if (l.enabled) { l.enabled = false; disabled.Add(l); }
    rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_GBufferPerfCam"));
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    cam.enabled = !manual;
    camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    var sun = Temp(new GameObject("HMS_GBufferPerfSun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.shadows = LightShadows.Soft; sun.intensity = 1.5f;
    sun.transform.rotation = Quaternion.Euler(45f, 40f, 0f);
    var rng = new System.Random(7);
    float Rand() => (float)rng.NextDouble();
    for (int i = 0; i < lightSel.Max(); i++)
    {
        var l = Temp(new GameObject("HMS_GBufferPerfLight" + i)).AddComponent<Light>();
        l.type = LightType.Point; l.shadows = LightShadows.None;
        l.color = Color.HSVToRGB(Rand(), 0.5f, 1f);
        l.enabled = false;
        points.Add(l);
    }
    var plain = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit")));
    plain.SetColor("_BaseColor", new Color(0.4f, 0.42f, 0.35f));
    var ground = Temp(GameObject.CreatePrimitive(PrimitiveType.Plane));
    ground.transform.position = O - new Vector3(0f, 0.05f, 0f);
    ground.transform.localScale = Vector3.one * 600f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = plain;
    ground.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.Off;

    // ---- 내용 (hizMeshletGain.cs / msBottleneckDiag.cs 와 같은 격자와 시점) ----
    void Grid(string name, string assetName, int n, float spacing, float scale, float eye, bool lod, bool withMeshRenderers)
    {
        string path = lod ? $"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset" : $"{MeshShaderPaths.Meshlets}/{assetName}.asset";
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (a == null) throw new Exception("asset not found: " + path);
        if (a.sourceMesh == null) throw new Exception("the source mesh of " + path + " is not in this project");
        var mats = MeshletEditorUtility.FindSourceMaterials(a, null, out string from).Take(a.sourceMesh.subMeshCount).ToList();
        if (spacing <= 0f) { float R = a.localBounds.extents.magnitude; spacing = R * 2.2f; eye = R * 0.3f; }
        var grid = new System.Random(5);
        float Next() => (float)grid.NextDouble();
        var matrices = new Matrix4x4[n * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                var p = new Vector3((i - (n - 1) * 0.5f + (Next() - 0.5f) * 0.5f) * spacing, 0f, (j - (n - 1) * 0.5f + (Next() - 0.5f) * 0.5f) * spacing);
                matrices[i * n + j] = Matrix4x4.TRS(p, Quaternion.Euler(0f, Next() * 360f, 0f), Vector3.one * scale);
            }
        var go = Temp(new GameObject("HMS_GBufferPerf_" + contents.Count));
        go.SetActive(false);
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = mats; r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = ShadowCastingMode.Off; r.receiveShadows = true; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
        r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f;
        r.instancing = MeshletInstancingMode.Indirect;
        r.instanceSource = MeshletInstanceSource.Matrices;
        r.SyncSubmeshVisibility();
        r.SetInstances(matrices, false);
        GameObject parent = null;
        if (withMeshRenderers)
        {
            parent = Temp(new GameObject(go.name + "_MR"));
            parent.SetActive(false);
            foreach (Matrix4x4 m in matrices)
            {
                var child = new GameObject("MR");
                child.transform.SetParent(parent.transform, false);
                child.transform.SetLocalPositionAndRotation(m.GetColumn(3), m.rotation);
                child.transform.localScale = m.lossyScale;
                child.AddComponent<MeshFilter>().sharedMesh = a.sourceMesh;
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterials = mats.ToArray();
                mr.shadowCastingMode = ShadowCastingMode.Off;
            }
        }
        float S = n * spacing;
        contents.Add((name, r, parent, new[]
        {
            (O + new Vector3(0f, 0.5f * S, -0.85f * S), O + new Vector3(0f, 0f, -0.05f * S), 3f * S),
            (O + new Vector3(0f, 0.08f * S, -0.45f * S), O + new Vector3(0f, 0f, -0.1f * S), 2f * S),
            (O + new Vector3(0f, eye, 0f), O + new Vector3(0f, eye, 0f) + Quaternion.Euler(2f, 30f, 0f) * Vector3.forward * 10f, S),
        }));
        log.AppendLine($"content {contentSel[contents.Count - 1]} {name}: {a.meshletCount} meshlets (all levels), {n * n} instances, spacing {spacing:0.0}, materials from {from}: " +
                       string.Join(", ", mats.Select(m => $"{m.shader.name} [{string.Join(" ", m.shaderKeywords)}]").Distinct()));
    }
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("Gate 2500, LOD", "Gate_400_01_LOD0_Meshlets", 50, 24f, 0.01f, 2f, true, false); break;
            case 1: Grid("Forest 14400, LOD", "CherryTree_01_LOD0_Meshlets", 120, 10f, 1f, 1.7f, true, false); break;
            case 2: Grid("Cliff 2500, LOD", "Cliff_02_LOD0_Meshlets", 50, 0f, 1f, 0f, true, false); break;
            case 3: Grid("Gate 2500, no LOD", "Gate_400_01_LOD0_Meshlets", 50, 24f, 0.01f, 2f, false, variants.Contains('M')); break;
            default: throw new Exception("unknown content " + c);
        }
    // 그림자를 드리우는 상자 (그림자를 받는 비용이 실제로 들게)
    for (int i = 0; i < 24; i++)
    {
        var box = Temp(GameObject.CreatePrimitive(PrimitiveType.Cube));
        box.transform.position = O + new Vector3((Rand() - 0.5f) * 80f, 9f, (Rand() - 0.5f) * 80f);
        box.transform.localScale = new Vector3(3f, 1f, 3f);
        box.GetComponent<MeshRenderer>().sharedMaterial = plain;
        box.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.ShadowsOnly;
    }
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed: " + e.Message;
}

log.Insert(0, $"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} unity={Application.unityVersion} {W}x{H} reps={reps} warmup={warmup} frames={measureFrames} manual={manual} sync={sync} batchmode={Application.isBatchMode} HiZ={MeshletHiZ.enabled}\n");
var steps = new List<(int c, int v, int l, int rep, char k)>();
for (int c = 0; c < contents.Count; c++)
{
    steps.Add((c, viewSel[0], lightSel[0], -1, variants[0])); // 내용이 바뀐 직후의 첫 측정은 느리게 나온다 → 한 번 재고 버린다
    foreach (int v in viewSel)
        foreach (int l in lightSel)
            for (int r = 0; r < reps; r++)
                foreach (char k in r % 2 == 0 ? variants : Enumerable.Reverse(variants).ToArray())
                    if (k != 'M' || contents[c].meshRenderers != null) steps.Add((c, v, l, r, k));
}

string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
string[] SamplerNames(int c, char k)
{
    string meshlet = "Meshlet " + contents[c].r.gameObject.name;
    return new[] { camSampler, k == 'G' ? meshlet + " GBuffer" : meshlet, "Meshlet HiZ Build", "Meshlet HiZ Post", "Meshlet GBuffer Depth Copy", "Draw GBuffer", "Render Deferred Lighting", "DrawOpaqueObjects" };
}
// Recorder.Get 이 먼저 이름을 등록하면 GPU 시간이 0 으로 나온다 → GPU 샘플러를 먼저 만든다
var samplers = new List<ProfilingSampler>();
for (int c = 0; c < contents.Count; c++)
    foreach (char k in new[] { 'G', 'F' })
        foreach (string n in SamplerNames(c, k)) samplers.Add(new ProfilingSampler(n));
var recs = new Dictionary<string, UnityEngine.Profiling.Recorder>();
UnityEngine.Profiling.Recorder Rec(string name)
{
    if (!recs.TryGetValue(name, out var rec) || !rec.isValid) { rec = UnityEngine.Profiling.Recorder.Get(name); rec.enabled = true; recs[name] = rec; }
    return rec;
}
const int kTimes = 8;
var samples = new List<double>[kTimes];
for (int i = 0; i < kTimes; i++) samples[i] = new List<double>();
var results = new Dictionary<(int c, int v, int l, char k), List<double[]>>();
var status = new Dictionary<(int c, char k), string>();
int step = 0, frames = 0, lastFrame = Time.frameCount, bad = 0;
double Median(IEnumerable<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? double.NaN : (s[(s.Count - 1) / 2] + s[s.Count / 2]) / 2; }
double P10(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 10]; }
string F(double x) => x.ToString("0.000", inv);

void Apply()
{
    var (c, v, l, rep, k) = steps[step];
    bool meshlets = k == 'G' || k == 'F' || k == 'P';
    for (int i = 0; i < contents.Count; i++)
    {
        contents[i].r.gameObject.SetActive(i == c && meshlets);
        if (contents[i].meshRenderers != null) contents[i].meshRenderers.SetActive(i == c && k == 'M');
    }
    contents[c].r.shadingPath = k == 'F' ? MeshletShadingPath.Forward : MeshletShadingPath.Auto;
    camData.SetRenderer(k == 'P' || k == 'Q' ? 1 : 0);
    var view = contents[c].views[v];
    cam.transform.position = view.pos; cam.transform.LookAt(view.look); cam.farClipPlane = view.far;
    // 점광원: 화면에 고르게 뿌린 점에서 지면과 만나는 곳 (하늘이면 임의 거리), 반경은 거리에 비례 → 화면에서 크기가 비슷하다
    var place = new System.Random(100 * c + v);
    for (int i = 0; i < points.Count; i++)
    {
        points[i].enabled = i < l;
        Ray ray = cam.ViewportPointToRay(new Vector3(0.05f + 0.9f * (float)place.NextDouble(), 0.05f + 0.9f * (float)place.NextDouble(), 0f));
        float d = Mathf.Lerp(5f, 0.3f * view.far, (float)place.NextDouble());
        if (ray.direction.y < -0.001f) d = Mathf.Min(d, (ray.origin.y - O.y) / -ray.direction.y);
        d = Mathf.Max(d, 3f);
        points[i].transform.position = ray.GetPoint(d) + Vector3.up * (0.02f * d);
        points[i].range = 0.15f * d;
        points[i].intensity = 0.02f * d * d;
    }
    foreach (string n in SamplerNames(c, k)) Rec(n);
    foreach (var s in samples) s.Clear();
}
void Report()
{
    foreach (var g in status.OrderBy(x => x.Key.c)) log.AppendLine($"path {contents[g.Key.c].name}, {g.Key.k}: {g.Value}");
    foreach (var g in steps.Select(s => (s.c, s.v)).Distinct())
    {
        log.AppendLine($"\n== {contents[g.c].name} — {viewNames[g.v]}");
        foreach (int l in lightSel)
        {
            double Time(char k) => results.TryGetValue((g.c, g.v, l, k), out var r) ? Median(r.Select(x => x[0])) : double.NaN;
            // G / F: 반복마다 구한 비율의 중앙값. 도중에 GPU 클럭이 바뀌면 중앙값끼리 나눈 값은 느릴 때의 G 와 빠를 때의 F 를 견주게 된다
            string Ratio(bool minusGround)
            {
                if (!results.TryGetValue((g.c, g.v, l, 'G'), out var a) || !results.TryGetValue((g.c, g.v, l, 'F'), out var b)) return "-";
                List<double[]> e = null;
                if (minusGround && !results.TryGetValue((g.c, g.v, l, 'E'), out e)) return "-";
                var ratios = Enumerable.Range(0, Math.Min(a.Count, b.Count)).Where(i => e == null || i < e.Count)
                                       .Select(i => ((a[i][0] - (e == null ? 0 : e[i][0])) / (b[i][0] - (e == null ? 0 : e[i][0])) - 1) * 100).ToList();
                string text = Median(ratios).ToString("+0.0;-0.0", inv) + " %";
                return minusGround ? text : text + " [" + string.Join(" / ", ratios.Select(x => x.ToString("+0.0;-0.0", inv))) + "]";
            }
            log.AppendLine($"  점광원 {l}: G 버퍼 {F(Time('G'))}  Forward {F(Time('F'))}  | G / F {Ratio(false)}, 지면 뺀 값 {F(Time('G') - Time('E'))} / {F(Time('F') - Time('E'))} ({Ratio(true)})" +
                           $"  | Forward+ 카메라 {F(Time('P'))}  MeshRenderer {F(Time('M'))}  지면만 {F(Time('E'))} / {F(Time('Q'))}");
            foreach (char k in variants)
                if (results.TryGetValue((g.c, g.v, l, k), out var r))
                    log.AppendLine($"     {k}: 카메라 {string.Join(" / ", r.Select(x => F(x[0])))}  meshlet {F(Median(r.Select(x => x[2])))}  HiZ 빌드 {F(Median(r.Select(x => x[3])))} 2차 {F(Median(r.Select(x => x[4])))}" +
                                   $"  깊이 복사 {F(Median(r.Select(x => x[5])))}  URP G 버퍼 {F(Median(r.Select(x => x[6])))}  디퍼드 조명 {F(Median(r.Select(x => x[7])))}  URP 불투명 {F(Median(r.Select(x => x[8])))}");
        }
    }
}

Apply();
EditorApplication.CallbackFunction tick = null;
void Stop(string extra)
{
    EditorApplication.update -= tick;
    Report();
    log.AppendLine($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}', wrong path {bad}{extra}");
    Restore();
    File.WriteAllText(outDir + $"perf_{tag}.csv", csv.ToString());
    File.WriteAllText(outFile, log + "DONE");
    Debug.Log("[HMS GBuffer perf] " + outFile);
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (manual) cam.Render();
        if (sync) AsyncGPUReadback.Request(rt, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
        if (ShaderUtil.anythingCompiling) { frames = 0; return; }
        if (++frames <= warmup) return;
        var (c, v, l, rep, k) = steps[step];
        string[] names = SamplerNames(c, k);
        for (int i = 0; i < kTimes; i++)
        {
            long ns = Rec(names[i]).gpuElapsedNanoseconds;
            if (ns > 0) samples[i].Add(ns / 1e6);
        }
        if (frames < warmup + measureFrames) return;
        if (step == 0 && samples[0].Count == 0) { Stop("\nNO GPU TIME for '" + camSampler + "'\n"); return; }

        if (k == 'G' || k == 'F' || k == 'P')
        {
            string path = contents[c].r.shadingPathStatus;
            status[(c, k)] = path;
            if (path.StartsWith("G 버퍼") != (k == 'G')) bad++;
        }
        bool hiz = k == 'G' || k == 'F' || k == 'P'; // 늦게 도착한 앞 변형의 시간이 섞이지 않게
        var row = new double[kTimes + 1];
        row[0] = P10(samples[0]);
        row[1] = samples[0].Count > 0 ? samples[0].Average() : 0;
        for (int i = 1; i < kTimes; i++) row[i + 1] = i <= 4 && !hiz ? 0 : P10(samples[i]);
        if (rep >= 0)
        {
            if (!results.TryGetValue((c, v, l, k), out var list)) results[(c, v, l, k)] = list = new List<double[]>();
            list.Add(row);
            csv.AppendLine($"\"{contents[c].name}\",{viewNames[v]},{l},{k},{rep},{string.Join(",", row.Select(F))}");
        }
        if (rep == 0 && opt["images"] == "1")
        {
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"img_{tag}_c{contentSel[c]}_v{v}_l{l}_{k}.png", ImageConversion.EncodeToPNG(tex));
            Object.DestroyImmediate(tex);
        }
        step++; frames = 0;
        if (step < steps.Count) Apply();
        else Stop("");
    }
    catch (Exception e)
    {
        Stop("\nEXCEPTION " + e + "\n");
    }
};
EditorApplication.update += tick;
return $"RUNNING {steps.Count} steps -> {outFile}";
