// Meshlet 단위 HiZ 의 이득 측정 (2026-12-24, PLAY mode, script eval 로 실행): 인스턴스 단위 HiZ 와 비교한다.
// 모드:
//   0 HiZ 끔
//   1 인스턴스 단위 HiZ (MeshletHiZ.meshletCulling = false — Indirect 만, Direct / 인스턴싱 끔은 HiZ 없음)
//   2 meshlet 단위 HiZ (기본값. Direct / 인스턴싱 끔 내용도 재려고 MeshletHiZ.buildForDirect 를 켠다 → HiZ 빌드 비용 포함)
//   4 HiZ 끔 + AS 만 (HMS_SetPerfDiag 5) → AS 전체의 비용 (그림 없음)
// 구현 전 상한 측정 (버린 meshlet 을 다시 보지 않는 진단 모드) 은 커밋 820d463 의 이 파일.
// 측정값 = Recorder GPU 시간 p10: 색 패스 ("Meshlet <오브젝트>") + HiZ 빌드 + HiZ 2차, 카메라 전체. 그림자 / 후처리 / 피처 / depth priming 끔.
// 옵션 %TEMP%/hms-hizgain/options.txt (key=value): contents=0,1,2,3,4,5,6 views=0,1,2 modes=0,1,2 reps=3 warmup=12 frames=20 res=1920x1080 yaw=0 tag=run
// yaw = 프레임마다 카메라를 돌리는 각도 (도, 20 도 안에서 왕복. 0 = 멈춤): 움직일 때의 2차 재판정 비용. 0 이 아니면 화면은 비교하지 않는다
// 출력 %TEMP%/hms-hizgain/gain_<tag>.txt, .csv, 첫 반복 화면 img_<tag>_c<내용>_v<시점>_m<모드>.png (0 과 다르거나 모드 0 일 때)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using MeshletLodBuilder = HuskyLibs.Rendering.MeshShader.Editor.MeshletLodBuilder;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using Object = UnityEngine.Object;

static class HmsHiZGainNative
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetFn(int v);
    static SetFn s_Perf;
    static SetFn Find(string export)
    {
        if (!MeshShaderNative.TryInitialize(out string reason)) throw new Exception("plugin not ready: " + reason);
        IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), export);
        if (p == IntPtr.Zero) throw new Exception($"{export} not found in {MeshShaderNative.dllName}");
        return Marshal.GetDelegateForFunctionPointer<SetFn>(p);
    }
    public static void SetPerfDiag(int v) { s_Perf ??= Find("HMS_SetPerfDiag"); if (s_Perf(v) < 0) throw new Exception("HMS_SetPerfDiag failed"); }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-hizgain") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1,2,3,4,5,6", ["views"] = "0,1,2", ["modes"] = "0,1,2", ["reps"] = "3",
                                           ["warmup"] = "12", ["frames"] = "20", ["res"] = "1920x1080", ["yaw"] = "0", ["tag"] = "run" };
if (File.Exists(outDir + "options.txt"))
    foreach (var line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int[] viewSel = opt["views"].Split(',').Select(int.Parse).ToArray();
int[] modes = opt["modes"].Split(',').Select(int.Parse).OrderBy(x => x).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
int W = int.Parse(opt["res"].Split('x')[0]), H = int.Parse(opt["res"].Split('x')[1]);
float yaw = float.Parse(opt["yaw"], CultureInfo.InvariantCulture);
string tag = opt["tag"], outFile = outDir + $"gain_{tag}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";

var inv = CultureInfo.InvariantCulture;
var log = new StringBuilder();
var csv = new StringBuilder("content,view,mode,rep,color_p10,color_mean,build_p10,post_p10,camera_p10\n");
var temps = new List<Object>();
var disabledCams = new List<Camera>();
var samplers = new List<ProfilingSampler>();
ulong fails0 = MeshShaderNative.failCount;
string[] modeNames = { "0 HiZ 끔", "1 인스턴스 HiZ", "2 meshlet HiZ", "3 -", "4 AS 만 (HiZ 끔)" };
string[] viewNames = { "overview", "aerial", "ground" };
var bf = BindingFlags.NonPublic | BindingFlags.Instance;
var statsField = typeof(MeshletRenderer).GetField("m_StatsValues", bf);

var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
var rendererList = urp.GetType().GetField("m_RendererDataList", bf).GetValue(urp) as ScriptableRendererData[];
var rendererData = rendererList[(int)urp.GetType().GetField("m_DefaultRendererIndex", bf).GetValue(urp)] as UniversalRendererData;
var origPriming = rendererData.depthPrimingMode;
var origFeatures = rendererData.rendererFeatures.Where(f => f != null).Select(f => (f, f.isActive)).ToList();
bool origHiZ = MeshletHiZ.enabled, origMeshlet = MeshletHiZ.meshletCulling, origDirect = MeshletHiZ.buildForDirect;
Camera cam = null;
RenderTexture rt = null;
var contents = new List<(string name, MeshletRenderer r, (Vector3 pos, Vector3 look, float far)[] views)>();

void Restore()
{
    try { HmsHiZGainNative.SetPerfDiag(0); } catch { }
    MeshletHiZ.enabled = origHiZ;
    MeshletHiZ.meshletCulling = origMeshlet; MeshletHiZ.buildForDirect = origDirect;
    if (rendererData.depthPrimingMode != origPriming) rendererData.depthPrimingMode = origPriming;
    foreach (var (f, a) in origFeatures) if (f.isActive != a) f.SetActive(a);
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
    if (rt) Object.DestroyImmediate(rt);
}

// 도시 메시 1개: 건물 n × n (상자, 벽을 grid m 간격으로 나누고 창문 모양 요철). 큰 단독 메시의 일부만 가려지는 경우
Mesh CityMesh(int n, float pitch, float grid)
{
    var pos = new List<Vector3>(); var uv = new List<Vector2>(); var idx = new List<int>();
    var rng = new System.Random(11);
    float half = (n - 1) * 0.5f * pitch;
    void Face(Vector3 o, Vector3 u, Vector3 v, Vector3 normal, float lu, float lv, bool relief)
    {
        int nu = Mathf.Max(1, Mathf.RoundToInt(lu / grid)), nv = Mathf.Max(1, Mathf.RoundToInt(lv / grid)), b = pos.Count;
        for (int j = 0; j <= nv; j++)
            for (int i = 0; i <= nu; i++)
            {
                bool inner = relief && i > 0 && i < nu && j > 0 && j < nv && i % 3 != 0 && j % 3 != 0;
                pos.Add(o + u * (lu * i / nu) + v * (lv * j / nv) - normal * (inner ? 0.35f : 0f));
                uv.Add(new Vector2(lu * i / nu, lv * j / nv) * 0.25f);
            }
        for (int j = 0; j < nv; j++)
            for (int i = 0; i < nu; i++)
            {
                int a = b + j * (nu + 1) + i;
                idx.Add(a); idx.Add(a + nu + 1); idx.Add(a + 1);
                idx.Add(a + 1); idx.Add(a + nu + 1); idx.Add(a + nu + 2);
            }
    }
    for (int z = 0; z < n; z++)
        for (int x = 0; x < n; x++)
        {
            float w = 16f + 8f * (float)rng.NextDouble(), d = 16f + 8f * (float)rng.NextDouble(), h = 15f + 45f * (float)rng.NextDouble();
            var c = new Vector3(x * pitch - half, 0f, z * pitch - half);
            Vector3 X = Vector3.right, Y = Vector3.up, Z = Vector3.forward;
            // 바깥에서 볼 때 시계 방향 (Unity 앞면): u × v = −normal 인 축을 고른다
            Face(c + new Vector3(-w / 2, 0, -d / 2), X, Y, -Z, w, h, true);
            Face(c + new Vector3(w / 2, 0, d / 2), -X, Y, Z, w, h, true);
            Face(c + new Vector3(w / 2, 0, -d / 2), Z, Y, X, d, h, true);
            Face(c + new Vector3(-w / 2, 0, d / 2), -Z, Y, -X, d, h, true);
            Face(c + new Vector3(-w / 2, h, -d / 2), X, Z, Y, w, d, false);
        }
    var m = new Mesh { name = "HiZGainCity", indexFormat = IndexFormat.UInt32, hideFlags = HideFlags.DontSave };
    m.SetVertices(pos); m.SetUVs(0, uv); m.SetTriangles(idx, 0); m.RecalculateNormals(); m.RecalculateTangents(); m.RecalculateBounds();
    return m;
}

try
{
    HmsHiZGainNative.SetPerfDiag(0);
    if (!MeshShaderNative.supportsHiZMeshlets) throw new Exception("meshlet HiZ not supported");
    rendererData.depthPrimingMode = DepthPrimingMode.Disabled;
    foreach (var (f, a) in origFeatures) if (a) f.SetActive(false);
    log.AppendLine($"dll={MeshShaderNative.dllName} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} unity={Application.unityVersion} {W}x{H} reps={reps} warmup={warmup} frames={measureFrames} yaw={yaw}");
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_HiZGainCam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }

    Vector3 O = new Vector3(2000f, 0f, 2000f);
    MeshletRenderer Make(string name, MeshletAsset asset, List<Material> mats, bool lod, MeshletInstancingMode mode)
    {
        var go = new GameObject("HMS_HiZGain_" + name.Replace(' ', '_').Replace(",", "")) { hideFlags = HideFlags.DontSave };
        go.SetActive(false); temps.Add(go);
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats; r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = ShadowCastingMode.Off; r.receiveShadows = false; r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
        r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f;
        r.instancing = mode;
        r.SyncSubmeshVisibility();
        return r;
    }
    (Vector3, Vector3, float)[] Views(float S, float eye) => new[]
    {
        (O + new Vector3(0f, 0.5f * S, -0.85f * S), O + new Vector3(0f, 0f, -0.05f * S), 3f * S),
        (O + new Vector3(0f, 0.08f * S, -0.45f * S), O + new Vector3(0f, 0f, -0.1f * S), 2f * S),
        (O + new Vector3(0f, eye, 0f), O + new Vector3(0f, eye, 0f) + Quaternion.Euler(2f, 30f, 0f) * Vector3.forward * 10f, S),
    };
    // msBottleneckDiag.cs 와 같은 격자 (간격 안에서 흔들고 Y 회전)
    void Grid(string name, string assetName, int n, float spacing, float scale, float eye, bool lod, MeshletInstancingMode mode)
    {
        string path = lod ? $"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset" : $"{MeshShaderPaths.Meshlets}/{assetName}.asset";
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (a == null) throw new Exception("asset not found: " + path);
        var mats = MeshletEditorUtility.FindSourceMaterials(a, null, out string from).Take(a.sourceMesh.subMeshCount).ToList();
        if (spacing <= 0f) { float R = a.localBounds.extents.magnitude; spacing = R * 2.2f; eye = R * 0.3f; }
        var rng = new System.Random(5);
        float Rand() => (float)rng.NextDouble();
        var matrices = new Matrix4x4[n * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                var p = new Vector3((i - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing, 0f, (j - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing);
                matrices[i * n + j] = Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * scale);
            }
        var r = Make(name, a, mats, lod, mode);
        r.instanceSource = MeshletInstanceSource.Matrices;
        r.SetInstances(matrices, false);
        contents.Add((name, r, Views(n * spacing, eye)));
        log.AppendLine($"content {contentSel[contents.Count - 1]} {name}: {a.meshletCount} meshlets (all levels), {n * n} instances, spacing {spacing:0.0}, materials from {from}");
    }
    Mesh city = null;
    void City(string name, bool lod)
    {
        const int n = 20; const float pitch = 40f;
        if (city == null) { city = CityMesh(n, pitch, 1.5f); temps.Add(city); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var a = ScriptableObject.CreateInstance<MeshletAsset>(); a.hideFlags = HideFlags.DontSave; a.name = name; a.sourceMesh = city; temps.Add(a);
        a.settings.lod.enabled = lod;
        a.SetData(lod ? MeshletLodBuilder.Build(city, a.settings) : MeshletBuilder.Build(city, a.settings));
        var mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(mat);
        mat.SetColor("_BaseColor", new Color(0.6f, 0.58f, 0.52f, 1f));
        var r = Make(name, a, new List<Material> { mat }, lod, MeshletInstancingMode.Off);
        var v = Views(n * pitch, 1.7f);
        // 건물 사이 길 (x = z = 0 은 건물 사이 교차점: n 이 짝수) — ground 는 길에서 비스듬히
        contents.Add((name, r, v));
        log.AppendLine($"content {contentSel[contents.Count - 1]} {name}: {city.triangles.Length / 3:N0} tris, {a.meshletCount} meshlets (all levels), built in {sw.Elapsed.TotalSeconds:0.0} s");
    }
    foreach (int c in contentSel)
        switch (c)
        {
            case 0: Grid("Gate 2500 Indirect LOD", "Gate_400_01_LOD0_Meshlets", 50, 24f, 0.01f, 2f, true, MeshletInstancingMode.Indirect); break;
            case 1: Grid("Forest 14400 Indirect LOD", "CherryTree_01_LOD0_Meshlets", 120, 10f, 1f, 1.7f, true, MeshletInstancingMode.Indirect); break;
            case 2: Grid("Cliff 2500 Indirect LOD", "Cliff_02_LOD0_Meshlets", 50, 0f, 1f, 0f, true, MeshletInstancingMode.Indirect); break;
            case 3: Grid("Cliff 2500 Direct LOD", "Cliff_02_LOD0_Meshlets", 50, 0f, 1f, 0f, true, MeshletInstancingMode.Direct); break;
            case 4: Grid("Gate 2500 Indirect no LOD", "Gate_400_01_LOD0_Meshlets", 50, 24f, 0.01f, 2f, false, MeshletInstancingMode.Indirect); break;
            case 5: City("City single mesh LOD", true); break;
            case 6: City("City single mesh no LOD", false); break;
            default: throw new Exception("unknown content " + c);
        }
}
catch (Exception e)
{
    Restore();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed: " + e.Message;
}

// 단계: (내용, 시점) 마다 반복 × 모드 (반복마다 순서를 뒤집는다), 끝에 통계 (rep −1, 모드 0..2)
var steps = new List<(int c, int v, int rep, int m)>();
for (int c = 0; c < contents.Count; c++)
    foreach (int v in viewSel)
    {
        for (int r = 0; r < reps; r++)
            foreach (int m in r % 2 == 0 ? modes : Enumerable.Reverse(modes).ToArray()) steps.Add((c, v, r, m));
        foreach (int m in modes) if (m <= 2) steps.Add((c, v, -1, m));
    }
var recs = new Dictionary<string, UnityEngine.Profiling.Recorder>();
UnityEngine.Profiling.Recorder Rec(string name)
{
    if (!recs.TryGetValue(name, out var rec) || !rec.isValid) { rec = UnityEngine.Profiling.Recorder.Get(name); rec.enabled = true; recs[name] = rec; }
    return rec;
}
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
// Recorder.Get 이 먼저 이름을 등록하면 GPU 시간이 0 으로 나온다 → GPU 샘플러를 먼저 만든다 (2026-12-24 첫 실행에서 확인)
foreach (string n in new[] { "Meshlet HiZ Build", "Meshlet HiZ Post", camSampler }) samplers.Add(new ProfilingSampler(n));
var samples = new List<double>[4]; for (int i = 0; i < 4; i++) samples[i] = new List<double>();
var results = new Dictionary<(int c, int v, int m), List<double[]>>();
var stats = new Dictionary<(int c, int v, int m), uint[]>();
var imageNotes = new Dictionary<(int c, int v), string>();
Color32[] baseImage = null;
int step = 0, frames = 0, lastFrame = Time.frameCount;
double P10(List<double> l) { if (l.Count == 0) return 0; var s = l.OrderBy(x => x).ToList(); return s[s.Count / 10]; }
string F(double x) => x.ToString("0.000", inv);

void Apply()
{
    var (c, v, rep, m) = steps[step];
    for (int i = 0; i < contents.Count; i++)
        if (contents[i].r.gameObject.activeSelf != (i == c)) contents[i].r.gameObject.SetActive(i == c);
    contents[c].r.collectStats = rep < 0;
    MeshletHiZ.enabled = m == 1 || m == 2;
    MeshletHiZ.meshletCulling = MeshletHiZ.buildForDirect = m == 2;
    HmsHiZGainNative.SetPerfDiag(m == 4 ? 5 : 0);
    var view = contents[c].views[v];
    cam.transform.position = view.pos; cam.transform.LookAt(view.look); cam.farClipPlane = view.far;
    foreach (string n in new[] { "Meshlet " + contents[c].r.gameObject.name, "Meshlet HiZ Build", "Meshlet HiZ Post", camSampler }) Rec(n);
    foreach (var l in samples) l.Clear();
}
void Report()
{
    foreach (var g in steps.Select(s => (s.c, s.v)).Distinct())
    {
        log.AppendLine($"\n== {contents[g.c].name} — {viewNames[g.v]}");
        var total = new Dictionary<int, double>();
        foreach (int m in modes)
        {
            if (!results.TryGetValue((g.c, g.v, m), out var l)) continue;
            double color = l.Average(x => x[0]), build = l.Average(x => x[2]), post = l.Average(x => x[3]), camera = l.Average(x => x[4]);
            total[m] = color + build + post;
            log.AppendLine($"   {modeNames[m],-18} 합 {F(total[m]),8}  색 {F(color),8} ({string.Join(" / ", l.Select(x => F(x[0])))})  HiZ 빌드 {F(build)}  2차 {F(post)}  카메라 {F(camera),8}");
        }
        string Pct(double a, double b) => b > 0 ? ((a / b - 1) * 100).ToString("+0.0;-0.0", inv) + " %" : "-";
        if (total.ContainsKey(1) && total.ContainsKey(2))
            log.AppendLine($"   meshlet HiZ: 인스턴스 HiZ 대비 {Pct(total[2], total[1])} ({F(total[2] - total[1])} ms)" +
                           (total.ContainsKey(0) ? $", HiZ 끔 대비 {Pct(total[2], total[0])}" : "") + (total.ContainsKey(4) ? $", AS 만 {F(total[4])} ms" : ""));
        foreach (int m in modes)
            if (stats.TryGetValue((g.c, g.v, m), out var s))
                log.AppendLine($"   통계 모드 {m}: meshlet 판정 {s[0]:N0}, 화면 밖 {s[1]:N0}, 콘 {s[2]:N0}, 그림 {s[3]:N0}, 삼각형 {s[4]:N0} | 인스턴스 {s[6]:N0}, 컬링 {s[7]:N0}, 가려짐 {s[8]:N0}, 되살림 {s[9]:N0} | 가려진 meshlet {s[10]:N0}");
        if (imageNotes.TryGetValue((g.c, g.v), out var note)) log.AppendLine("   화면 (모드 0 대비):" + note);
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
        frames++;
        var (c, v, rep, m) = steps[step];
        if (yaw != 0f)
        {
            cam.transform.LookAt(contents[c].views[v].look);
            cam.transform.Rotate(0f, Mathf.PingPong(yaw * frames, 20f) - 10f, 0f, Space.World);
        }
        if (rep < 0)
        {
            if (frames < 12) return;
            stats[(c, v, m)] = (uint[])((uint[])statsField.GetValue(contents[c].r)).Clone();
        }
        else
        {
            if (frames <= warmup) return;
            string[] names = { "Meshlet " + contents[c].r.gameObject.name, "Meshlet HiZ Build", "Meshlet HiZ Post", camSampler };
            for (int i = 0; i < 4; i++)
            {
                long ns = Rec(names[i]).gpuElapsedNanoseconds;
                if (ns > 0) samples[i].Add(ns / 1e6);
            }
            if (frames < warmup + measureFrames) return;
            bool hizOn = MeshletHiZ.enabled; // HiZ 를 끈 모드에 늦게 도착한 앞 모드의 빌드 시간이 섞이지 않게
            double[] row = { P10(samples[0]), samples[0].Count > 0 ? samples[0].Average() : 0, hizOn ? P10(samples[1]) : 0, hizOn ? P10(samples[2]) : 0, P10(samples[3]) };
            if (!results.TryGetValue((c, v, m), out var l)) results[(c, v, m)] = l = new List<double[]>();
            l.Add(row);
            csv.AppendLine($"{contents[c].name},{viewNames[v]},{m},{rep},{F(row[0])},{F(row[1])},{F(row[2])},{F(row[3])},{F(row[4])}");
            if (rep == 0 && m <= 2 && yaw == 0f)
            {
                var prev = RenderTexture.active; RenderTexture.active = rt;
                var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
                RenderTexture.active = prev;
                var px = tex.GetPixels32();
                bool save = m == 0;
                if (m == 0) baseImage = px;
                else if (baseImage != null)
                {
                    int n = 0, max = 0;
                    for (int i = 0; i < px.Length; i++)
                    {
                        int d = Math.Max(Math.Abs(px[i].r - baseImage[i].r), Math.Max(Math.Abs(px[i].g - baseImage[i].g), Math.Abs(px[i].b - baseImage[i].b)));
                        if (d > 0) { n++; max = Math.Max(max, d); }
                    }
                    imageNotes.TryGetValue((c, v), out var note);
                    imageNotes[(c, v)] = note + $" [{m}] " + (n == 0 ? "같음" : $"{n} px 다름 (최대 {max})");
                    save = n > 0;
                }
                if (save) File.WriteAllBytes(outDir + $"img_{tag}_c{contentSel[c]}_v{v}_m{m}.png", tex.EncodeToPNG());
                Object.DestroyImmediate(tex);
            }
        }
        step++; frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        log.AppendLine($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
        Restore();
        File.WriteAllText(outDir + $"gain_{tag}.csv", csv.ToString());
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
