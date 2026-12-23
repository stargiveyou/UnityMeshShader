// 색 패스 처리량 진단 (2026-12-02, PLAY mode, script eval 로 실행). 어디가 병목인지 나눠 본다:
//   MeshletRenderer (Indirect, HiZ 끔, LOD 끔) 의 색 패스 셰이더를 HMS_SetPerfDiag 로 바꿔 가며 (Shaders/MeshletPerfDiag.hlsl)
//   0 평소 / 1 PS 싸게 / 2 출력 위치만 (페치·변환 그대로) / 3 위치만 읽고 위치만 출력 / 4 빈 MS / 5 AS 만
//   + 같은 장면의 BRG (VS 경로, Burst 컬링) 를 같은 세션에서 번갈아 잰다. 해상도 2 가지 (픽셀 의존 비용 확인).
//   통계 단계: 6 삼각형 분류 (프러스텀 밖 / 래스터 컬링 / 샘플 0 / w ≤ 0) — 시간 측정 없음.
// 장면 = instancingBenchmark.cs 와 같은 내용 / 시점 / clean 설정 (depth priming 끔, 렌더러 피처 끔, 그림자 없음).
// 측정값 = Recorder GPU 시간: meshlet 색 패스 샘플러 ("Meshlet <오브젝트>", 인스턴스 컬링 CS 포함) / BRG 는 DrawOpaqueObjects, 카메라 전체.
// 옵션 %TEMP%/hms-msdiag/options.txt (key=value): contents=0,1 (0 Gate 2,500, 1 Sphere 10,000) views=0,1,2 res=1920x1080,480x270
//   reps=2 warmup=10 frames=20 variants=0,1,2,3,4,5 brg=1 stats=1 lod=0 tag=이름
//   variants 7..9 (2026-12-03): 예전 정점 출력 / 새 출력 128 선언 / 번호 없음 128 — 모두 PS 싸게 (1 과 비교), 10 = 번호 강제 (실제 PS, 0 과 비교)
//   lod=1: MS 가 LOD 에셋 + lodMode Auto (τ 1 px) — BRG 는 LOD 없음 (화질이 같지 않으니 참고용)
//   variants 11..13 (2026-12-03 2 단계, 그림 그대로 · 모든 패스): 11 HMS_LEAN 끔 / 12 그림자 · 모션 128 선언 / 13 그림자 · 모션 1 단계 그대로 — 0 과 비교
//   pass=color|shadow|motion (2026-12-03): 잴 패스. shadow = MS / BRG 가 그림자를 드리우고 'Meshlet <오브젝트> Shadows' / BRG 'Draw Main Light Shadowmap',
//     motion = MS 모션 벡터 Always + 카메라가 모션 벡터를 요청 (빈 패스의 ConfigureInput) 하고 'Meshlet <오브젝트> MotionVectors' (BRG 없음)
//   robust=1: 차이 / 비율 줄을 프레임 10 백분위 (p10) 로 (다른 프로세스와 GPU 를 나눠 쓸 때). 결과 줄에는 평균과 p10 을 함께 쓴다
//   shadowDistance=1500 (측정 동안 URP 그림자 거리, 끝나면 되돌림), upscaler=Bilinear (측정 동안 URP 업스케일러 이름 — 메모리만, 끝나면 되돌림.
//     DLSS 가 선택돼 있으면 후처리 끈 카메라에서 URP 가 모션 벡터를 만들지 않는다)
//   upper=saved,v0t0,... (2026-12-03 상위 LOD 64 정점, lod=1 일 때): 에셋 변형 목록 — 같은 반복 안에서 번갈아 잰다.
//     saved = 저장된 LOD 에셋 (구는 기본 설정 메모리 빌드), off = 같은 에셋 LOD 끔 (화질 기준), 그 밖 = 메모리 빌드 토큰
//     v<N> upperLevelMaxVertices, t<N> upperLevelMaxTriangles (0 = 레벨 0 과 같음), g<N> groupSize. 화면 8×8 PSNR 은 off 대비
//   variants 200 + n (2026-12-23 정점 압축): 정점 압축을 끄고 (MeshletVertexPacking.enabled = false, 48 B 정점 + 32 비트 번호) 변형 n. 같은 반복 안에서 번갈아 잰다.
//     예: variants=0,200 → 압축 전후 GPU 시간, 에셋 GPU 버퍼 크기, 화면 차이 (다른 픽셀 수 / 최대 채널 차 / PSNR). 압축을 끈 쪽도 meshlet 헤더는 새 배치라
//     1.1.0 DLL 과 완전히 같은 셰이더는 아니다 → 1.1.0 과 비교하려면 이 하네스를 1.1.0 에서도 variants=0 으로 돌린다
//   contents 2 = 숲 14,400 (CherryTree LOD 에셋, 10 m 간격) — BRG 는 lod=0 일 때만 의미 있음
// 출력 %TEMP%/hms-msdiag/diag_<tag>.txt (+ .json), 첫 반복 평소 / BRG 화면 img_<tag>_c<내용>_v<시점>_<res>_<변형>.png
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Benchmark;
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

// 진단 export 는 지금 로드된 DLL (MeshShaderNative.dllName) 에서 찾는다 (layoutPerfAB.cs 와 같은 이유)
static class HmsPerfDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern System.IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern System.IntPtr GetProcAddress(System.IntPtr module, string name);
    delegate int SetFn(int v);
    static SetFn s_Fn;
    public static int Set(int variant)
    {
        if (s_Fn == null)
        {
            if (!MeshShaderNative.TryInitialize(out string reason)) throw new System.Exception("plugin not ready: " + reason); // DLL 을 먼저 로드
            System.IntPtr p =GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetPerfDiag");
            if (p == System.IntPtr.Zero) throw new System.Exception($"HMS_SetPerfDiag not found in {MeshShaderNative.dllName}");
            s_Fn = Marshal.GetDelegateForFunctionPointer<SetFn>(p);
        }
        return s_Fn(variant);
    }
}

// pass=motion: 카메라가 모션 벡터 텍스처를 만들게 하는 빈 패스 (URP 는 큐에 든 패스의 입력 요청을 모은다)
class HmsDiagMotionRequest : ScriptableRenderPass
{
    public HmsDiagMotionRequest() { renderPassEvent = RenderPassEvent.AfterRenderingOpaques; ConfigureInput(ScriptableRenderPassInput.Motion); }
    public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData) { }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-msdiag") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["contents"] = "0,1", ["views"] = "0,1,2", ["res"] = "1920x1080,480x270", ["reps"] = "2", ["warmup"] = "10",
                                           ["frames"] = "20", ["variants"] = "0,1,2,3,4,5", ["brg"] = "1", ["stats"] = "1", ["lod"] = "0" };
if (File.Exists(outDir + "options.txt"))
    foreach (var line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int[] viewSel = opt["views"].Split(',').Select(int.Parse).ToArray();
var resList = opt["res"].Split(',').Select(s => { var p = s.Split('x'); return (w: int.Parse(p[0]), h: int.Parse(p[1])); }).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
int[] variants = opt["variants"].Split(',').Select(int.Parse).ToArray();
bool withBrg = opt["brg"] == "1", withStats = opt["stats"] == "1", useLod = opt["lod"] == "1";
// robust=1 (2026-12-03): 차이 / 비율을 프레임 10 백분위 (p10) 로 — 다른 프로세스가 GPU 를 같이 쓰면 평균이 흔들린다 (p10 은 늘 함께 출력)
bool robust = opt.TryGetValue("robust", out var robustOpt) && robustOpt == "1";
string tag = opt.TryGetValue("tag", out var tagOpt) ? tagOpt : "run";
string passKind = opt.TryGetValue("pass", out var passOpt) ? passOpt : "color";
bool shadowRun = passKind == "shadow", motionRun = passKind == "motion";
if (passKind != "color" && !shadowRun && !motionRun)
    return $"unknown pass '{passKind}' (color | shadow | motion)";
if (motionRun) withBrg = false; // BRG 모션 벡터는 재지 않는다
string[] upperSpecs = useLod && opt.TryGetValue("upper", out var upperOpt) ? upperOpt.Split(',').Select(s => s.Trim()).ToArray() : new[] { "saved" };
int offAsset = Array.IndexOf(upperSpecs, "off");
string outFile = outDir + $"diag_{tag}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";

var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
var inv = CultureInfo.InvariantCulture;
ulong fails0 = MeshShaderNative.failCount;
Camera cam = null;
var rts = new RenderTexture[resList.Length];
Vector3 O = new Vector3(10000f, 0f, 10000f);
string[] variantNames = { "0 평소", "1 PS 싸게", "2 출력 위치만", "3 위치만 읽기", "4 빈 MS", "5 AS 만", "6 삼각형 분류",
                          "7 예전 출력 (PS 싸게)", "8 새 출력 128 (PS 싸게)", "9 번호 없음 128 (PS 싸게)", "10 번호 강제", // 7..10: 2026-12-03 정점 출력 줄이기
                          "11 LEAN 끔", "12 그림자·모션 128", "13 그림자·모션 1단계" }; // 11..13: 2026-12-03 2 단계
const int kBrg = 100;
const int kUnpacked = 200; // 변형 번호 + 200 = 정점 압축 끔 (2026-12-23)
bool origPacking = MeshletVertexPacking.enabled;

var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
var bf = BindingFlags.NonPublic | BindingFlags.Instance;
var rendererList = urp.GetType().GetField("m_RendererDataList", bf).GetValue(urp) as ScriptableRendererData[];
int defaultIndex = (int)urp.GetType().GetField("m_DefaultRendererIndex", bf).GetValue(urp);
var rendererData = rendererList[defaultIndex] as UniversalRendererData;
var origPriming = rendererData.depthPrimingMode;
var origFeatures = rendererData.rendererFeatures.Where(f => f != null).Select(f => (f, f.isActive)).ToList();
bool origHiZ = MeshletHiZ.enabled;
float origShadowDistance = urp.shadowDistance;
float shadowDistance = opt.TryGetValue("shadowDistance", out var sdo) ? float.Parse(sdo, CultureInfo.InvariantCulture) : origShadowDistance;
string origUpscaler = urp.upscalerName;
string upscaler = opt.TryGetValue("upscaler", out var upo) ? upo : origUpscaler;
var motionRequest = new HmsDiagMotionRequest();
Action<ScriptableRenderContext, Camera> motionHook = null;
var statsField = typeof(MeshletRenderer).GetField("m_StatsValues", bf);
// URP 17.7 (Unity 6000.7 / 7) 은 upscalerName 이 읽기 전용이다 → 쓸 수 있을 때만 바꾼다 (2026-12-23)
void SetUpscaler(string name)
{
    var prop = typeof(UniversalRenderPipelineAsset).GetProperty("upscalerName");
    if (prop != null && prop.GetSetMethod() != null) prop.SetValue(urp, name);
    else log.AppendLine($"주의: 이 URP 는 업스케일러를 바꿀 수 없다 (요청 '{name}', 지금 '{urp.upscalerName}')");
}
void RestoreConfig()
{
    try { HmsPerfDiag.Set(0); } catch { }
    MeshletVertexPacking.enabled = origPacking;
    if (rendererData.depthPrimingMode != origPriming) rendererData.depthPrimingMode = origPriming;
    foreach (var (f, a) in origFeatures) if (f.isActive != a) f.SetActive(a);
    MeshletHiZ.enabled = origHiZ;
    if (urp.shadowDistance != origShadowDistance) urp.shadowDistance = origShadowDistance;
    if (urp.upscalerName != origUpscaler) SetUpscaler(origUpscaler);
    if (motionHook != null) RenderPipelineManager.beginCameraRendering -= motionHook;
}

var contents = new List<(string name, MeshletRenderer[] ms, BenchBrgRenderer brg, (Vector3 pos, Vector3 look, float far)[] views, int tris, int count)>();
string[] viewNames = { "overview", "aerial", "ground" };

try
{
    int prev = HmsPerfDiag.Set(0);
    if (prev < 0) throw new Exception("HMS_SetPerfDiag(0) failed");
    rendererData.depthPrimingMode = DepthPrimingMode.Disabled;
    foreach (var (f, a) in origFeatures) if (a) f.SetActive(false);
    MeshletHiZ.enabled = false;
    if (shadowDistance != origShadowDistance) urp.shadowDistance = shadowDistance;
    if (upscaler != origUpscaler) SetUpscaler(upscaler);
    log.AppendLine($"dll={MeshShaderNative.dllName} urpLit={MeshletUrpLighting.available} gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType} " +
                   $"priming {origPriming}→off, features off, HiZ off, reps={reps} warmup={warmup} frames={measureFrames} variants=[{string.Join(",", variants)}] brg={withBrg} lod={useLod} " +
                   $"pass={passKind} upscaler '{urp.upscalerName}' (project '{origUpscaler}')");
    if (shadowRun)
    {
        var sun = RenderSettings.sun != null ? RenderSettings.sun : Object.FindAnyObjectByType<Light>();
        log.AppendLine($"shadow settings: distance {urp.shadowDistance} (project {origShadowDistance}), cascades {urp.shadowCascadeCount}, main light shadowmap {urp.mainLightShadowmapResolution}, " +
                       $"sun {(sun != null ? $"{sun.name} {sun.type} euler {sun.transform.eulerAngles} shadows {sun.shadows}" : "none")}");
    }

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateMats = MeshletEditorUtility.FindSourceMaterials(gateAsset, null, out string gateFrom);
    var gateMesh = gateAsset.sourceMesh;
    var sphereMesh = Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
    var sphereAsset = ScriptableObject.CreateInstance<MeshletAsset>(); sphereAsset.hideFlags = HideFlags.DontSave; sphereAsset.name = "DiagSphere"; temps.Add(sphereAsset);
    sphereAsset.sourceMesh = sphereMesh;
    sphereAsset.SetData(MeshletBuilder.Build(sphereMesh, sphereAsset.settings));
    var sphereMats = new[] { gateMats[1] };
    if (useLod)
    {
        gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        var sphereLod = ScriptableObject.CreateInstance<MeshletAsset>(); sphereLod.hideFlags = HideFlags.DontSave; sphereLod.name = "DiagSphereLod"; temps.Add(sphereLod);
        sphereLod.sourceMesh = sphereMesh;
        sphereLod.settings.lod.enabled = true;
        sphereLod.SetData(MeshletLodBuilder.Build(sphereMesh, sphereLod.settings));
        sphereAsset = sphereLod;
    }
    log.AppendLine($"gate meshlets {gateAsset.meshletCount} (max v {gateAsset.maxVertices} t {gateAsset.maxTriangles}), sphere meshlets {sphereAsset.meshletCount}, mats from {gateFrom}");
    var forestAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var forestMats = MeshletEditorUtility.FindSourceMaterials(forestAsset, null, out string forestFrom);

    // 에셋 변형 (upper=): 레벨 0 / 상위 레벨 meshlet 수와 크기, 레벨 수
    string AssetStats(MeshletAsset a)
    {
        int l0 = 0, up = 0, maxV0 = 0, maxVu = 0; long t0s = 0, tus = 0, v0s = 0, vus = 0;
        for (int i = 0; i < a.meshletCount; i++)
        {
            var d = a.meshlets[i];
            bool upper = a.hasLod && a.lods[i].refined >= 0;
            if (upper) { up++; tus += d.triangleCount; vus += d.vertexCount; maxVu = Math.Max(maxVu, (int)d.vertexCount); }
            else { l0++; t0s += d.triangleCount; v0s += d.vertexCount; maxV0 = Math.Max(maxV0, (int)d.vertexCount); }
        }
        return $"meshlets {a.meshletCount} (L0 {l0}: v {(double)v0s / Math.Max(1, l0):0.0} t {(double)t0s / Math.Max(1, l0):0.0} max v {maxV0} | upper {up}: v {(double)vus / Math.Max(1, up):0.0} t {(double)tus / Math.Max(1, up):0.0} max v {maxVu}), levels {a.lodLevelCount}";
    }
    MeshletAsset[] Variants(MeshletAsset saved)
    {
        var result = new MeshletAsset[upperSpecs.Length];
        for (int i = 0; i < upperSpecs.Length; i++)
        {
            string spec = upperSpecs[i];
            if (spec == "saved" || spec == "off") { result[i] = saved; continue; }
            var s = saved.settings.Clone();
            s.lod = s.lod.Clone();
            foreach (System.Text.RegularExpressions.Match mt in System.Text.RegularExpressions.Regex.Matches(spec, "([vtg])(\\d+)"))
            {
                int val = int.Parse(mt.Groups[2].Value);
                switch (mt.Groups[1].Value)
                {
                    case "v": s.lod.upperLevelMaxVertices = val; break;
                    case "t": s.lod.upperLevelMaxTriangles = val; break;
                    case "g": s.lod.groupSize = val; break;
                }
            }
            var a = ScriptableObject.CreateInstance<MeshletAsset>();
            a.hideFlags = HideFlags.DontSave; a.name = saved.name + "_" + spec; a.sourceMesh = saved.sourceMesh; a.settings = s;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            a.SetData(MeshletLodBuilder.Build(saved.sourceMesh, s));
            temps.Add(a);
            result[i] = a;
            log.AppendLine($"   built {a.name} in {sw.Elapsed.TotalSeconds:0.0} s");
        }
        for (int i = 0; i < result.Length; i++) log.AppendLine($"   {saved.name} [{upperSpecs[i]}]: {AssetStats(result[i])}");
        return result;
    }

    for (int i = 0; i < resList.Length; i++)
    {
        rts[i] = new RenderTexture(resList[i].w, resList[i].h, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
        rts[i].Create();
    }
    var camGo = new GameObject("HMS_Diag_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rts[0]; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1000f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = shadowRun;
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
    if (motionRun)
    {
        motionHook = (ctx, c) => { if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(motionRequest); };
        RenderPipelineManager.beginCameraRendering += motionHook;
    }
    var casting = shadowRun ? ShadowCastingMode.On : ShadowCastingMode.Off;

    var rng = new System.Random(5);
    float Rand() => (float)rng.NextDouble();
    void AddContent(string name, MeshletAsset savedAsset, Mesh mesh, Material[] mats, int n, float spacing, float scale, float eyeHeight)
    {
        var assets = useLod ? Variants(savedAsset) : new[] { savedAsset };
        var mats4 = mats.Take(mesh.subMeshCount).ToArray();
        float S = n * spacing;
        var matrices = new Matrix4x4[n * n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                var p = O + new Vector3((i - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing, 0f, (j - (n - 1) * 0.5f + (Rand() - 0.5f) * 0.5f) * spacing);
                matrices[i * n + j] = Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * scale);
            }
        Vector3 lc = mesh.bounds.center;
        float lr = mesh.bounds.extents.magnitude;
        var msList = new MeshletRenderer[assets.Length];
        for (int ai = 0; ai < assets.Length; ai++)
        {
            string suffix = assets.Length > 1 ? "_" + upperSpecs[ai] : "";
            var msGo = new GameObject($"HMS_Diag_{name}_MS{suffix}") { hideFlags = HideFlags.DontSave }; msGo.SetActive(false); temps.Add(msGo);
            var r = msGo.AddComponent<MeshletRenderer>();
            r.asset = assets[ai]; r.materials = mats4.ToList(); r.renderInSceneView = false; r.collectStats = false;
            r.motionVectors = motionRun ? MeshletMotionVectorMode.Always : MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
            r.shadowCasting = casting; r.receiveShadows = false;
            r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
            r.lodMode = useLod && upperSpecs[ai] != "off" ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = 1f;
            r.instancing = MeshletInstancingMode.Indirect;
            r.instanceSource = MeshletInstanceSource.Matrices;
            r.SyncSubmeshVisibility();
            r.SetInstances(matrices, false);
            msList[ai] = r;
        }
        var brgGo = new GameObject($"HMS_Diag_{name}_BRG") { hideFlags = HideFlags.DontSave }; brgGo.SetActive(false); temps.Add(brgGo);
        var b = brgGo.AddComponent<BenchBrgRenderer>();
        b.mesh = mesh; b.materials = mats4; b.targetCamera = cam; b.shadowCasting = casting; b.receiveShadows = false;
        b.SetInstances(matrices, lc, lr);
        var views = new (Vector3, Vector3, float)[3];
        views[0] = (O + new Vector3(0f, 0.5f * S, -0.85f * S), O + new Vector3(0f, 0f, -0.05f * S), 3f * S);
        views[1] = (O + new Vector3(0f, 0.08f * S, -0.45f * S), O + new Vector3(0f, 0f, -0.1f * S), 2f * S);
        var dir = Quaternion.Euler(2f, 30f, 0f) * Vector3.forward;
        views[2] = (O + new Vector3(0f, eyeHeight, 0f), O + new Vector3(0f, eyeHeight, 0f) + dir * 10f, 1.0f * S);
        int tris = Enumerable.Range(0, mesh.subMeshCount).Sum(s => (int)mesh.GetIndexCount(s) / 3);
        contents.Add((name, msList, b, views, tris, matrices.Length));
    }
    var all = new (string, Action)[]
    {
        ("Gate 2,500", () => AddContent("Gate 2,500", gateAsset, gateMesh, gateMats, 50, 24f, 0.01f, 2f)),
        ("Sphere 10,000", () => AddContent("Sphere 10,000", sphereAsset, sphereMesh, sphereMats, 100, 3f, 1f, 1.5f)),
        ("Forest 14,400", () => AddContent("Forest 14,400", forestAsset, forestAsset.sourceMesh, forestMats, 120, 10f, 1f, 1.7f)),
        ("Cliff 2,500", () => GridContent("Cliff 2,500", "Cliff_02_LOD0_Meshlets_LOD")),
        ("Hull 2,500", () => GridContent("Hull 2,500", "Hull_Meshlets_LOD")),
    };
    // 크기를 모르는 LOD 에셋: 바운드 반지름 R 기준 50×50, 간격 2.2 R (lodFillPerf.cs 격자와 같은 밀도), 눈높이 0.3 R
    void GridContent(string name, string assetName)
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{assetName}.asset");
        var mats = MeshletEditorUtility.FindSourceMaterials(a, null, out string from);
        float R = a.localBounds.extents.magnitude;
        log.AppendLine($"{name}: R {R:0.00}, mats from {from}");
        AddContent(name, a, a.sourceMesh, mats, 50, R * 2.2f, 1f, R * 0.3f);
    }
    foreach (int c in contentSel) all[c].Item2();
}
catch (Exception e)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
    foreach (var t in rts) if (t) Object.DestroyImmediate(t);
    RestoreConfig();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

// 단계: (내용, 시점, 해상도) 마다 반복 × (에셋 변형 × 변형들 + BRG) — 반복마다 순서를 뒤집어 드리프트를 상쇄. 통계 단계 (r = -1) 는 변형 6 (에셋 변형마다)
var steps = new List<(int c, int v, int res, int r, int m, int a)>();
for (int c = 0; c < contents.Count; c++)
    foreach (int v in viewSel)
        for (int ri = 0; ri < resList.Length; ri++)
        {
            var order = new List<(int m, int a)>();
            for (int a = 0; a < upperSpecs.Length; a++)
                foreach (int m in variants) order.Add((m, a));
            if (withBrg) order.Add((kBrg, 0));
            for (int r = 0; r < reps; r++)
                foreach (var (m, a) in (r % 2 == 0 ? order : Enumerable.Reverse(order).ToList())) steps.Add((c, v, ri, r, m, a));
            if (withStats)
                for (int a = 0; a < upperSpecs.Length; a++) steps.Add((c, v, ri, -1, 6, a));
        }
var results = new List<(int c, int v, int res, int r, int m, int a, double pass, double passMed, double camGpu, int n, double passP10)>();
var triStats = new Dictionary<(int c, int v, int res, int a), uint[]>();
var images = new Dictionary<(int c, int v, int res, int a), Color32[]>();
var unpackedImages = new Dictionary<(int c, int v, int res, int a), Color32[]>();
var gpuSizes = new Dictionary<(int c, int a, bool packed), long>();
bool packingRun = variants.Contains(0) && variants.Contains(kUnpacked);
var passRecs = new Dictionary<string, UnityEngine.Profiling.Recorder>();
UnityEngine.Profiling.Recorder camRec = null;
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
var passList = new List<double>();
var camList = new List<double>();
int step = 0, frames = 0, lastFrame = Time.frameCount, compileWaits = 0;
var t0 = DateTime.Now;
string PassName(int c, int m, int a) => m == kBrg ? (shadowRun ? "Draw Main Light Shadowmap" : "DrawOpaqueObjects")
                                                  : "Meshlet " + contents[c].ms[a].gameObject.name + (shadowRun ? " Shadows" : motionRun ? " MotionVectors" : "");
string Label(int m, int a) => m == kBrg ? "BRG (VS 경로)" : (upperSpecs.Length > 1 ? $"[{upperSpecs[a]}] " : "") + variantNames[m % kUnpacked] + (m >= kUnpacked ? " (압축 끔)" : "");

void Apply()
{
    var (c, v, ri, r, m, a) = steps[step];
    for (int i = 0; i < contents.Count; i++)
    {
        for (int k = 0; k < contents[i].ms.Length; k++)
        {
            bool msOn = i == c && m != kBrg && k == a;
            if (contents[i].ms[k].gameObject.activeSelf != msOn) contents[i].ms[k].gameObject.SetActive(msOn);
        }
        bool brgOn = i == c && m == kBrg;
        if (contents[i].brg.gameObject.activeSelf != brgOn) contents[i].brg.gameObject.SetActive(brgOn);
    }
    contents[c].ms[a].collectStats = r < 0;
    HmsPerfDiag.Set(m == kBrg ? 0 : m % kUnpacked);
    if (m != kBrg) MeshletVertexPacking.enabled = m < kUnpacked; // 바뀌면 다음 렌더링에서 에셋 버퍼를 다시 올린다 (warmup 프레임 안)
    cam.targetTexture = rts[ri];
    cam.transform.position = contents[c].views[v].pos;
    cam.transform.LookAt(contents[c].views[v].look);
    cam.farClipPlane = contents[c].views[v].far;
    string pn = PassName(c, m, a);
    if (!passRecs.TryGetValue(pn, out var rec) || !rec.isValid) { rec = UnityEngine.Profiling.Recorder.Get(pn); rec.enabled = true; passRecs[pn] = rec; }
    if (camRec == null) { camRec = UnityEngine.Profiling.Recorder.Get(camSampler); camRec.enabled = true; }
}
void Finish(string extra)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    foreach (var t in rts) if (t) Object.DestroyImmediate(t);
    RestoreConfig();
    File.WriteAllText(outFile, log + extra);
}
string F(double x) => x.ToString("0.000", inv);
string Pct(uint x, uint total) => total > 0 ? (100.0 * x / total).ToString("0.0", inv) + " %" : "-";
double Mean(IEnumerable<double> xs) { var l = xs.ToList(); return l.Count > 0 ? l.Average() : double.NaN; }
// 8×8 상자 평균 PSNR (lodFillPerf.cs 와 같음) — 에셋 변형 화면 vs off (LOD 끔)
double BoxPsnr(Color32[] x, Color32[] y, int W, int H)
{
    const int k = 8; double se = 0; int n = 0;
    for (int yy = 0; yy + k <= H; yy += k)
        for (int xx = 0; xx + k <= W; xx += k)
        {
            double ar = 0, ag = 0, ab = 0, br = 0, bg = 0, bb = 0;
            for (int j = 0; j < k; j++) for (int i = 0; i < k; i++) { var p = x[(yy + j) * W + xx + i]; var q = y[(yy + j) * W + xx + i]; ar += p.r; ag += p.g; ab += p.b; br += q.r; bg += q.g; bb += q.b; }
            double d1 = (ar - br) / 64, d2 = (ag - bg) / 64, d3 = (ab - bb) / 64;
            se += d1 * d1 + d2 * d2 + d3 * d3; n += 3;
        }
    double mse = se / n;
    return mse <= 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
}
// 정점 압축 켬 / 끔 화면의 픽셀 단위 차이 (RGB)
string PixelDiff(Color32[] x, Color32[] y)
{
    int changed = 0, max = 0; double se = 0;
    for (int i = 0; i < x.Length; i++)
    {
        int dr = Math.Abs(x[i].r - y[i].r), dg = Math.Abs(x[i].g - y[i].g), db = Math.Abs(x[i].b - y[i].b);
        int d = Math.Max(dr, Math.Max(dg, db));
        if (d > 0) changed++;
        max = Math.Max(max, d);
        se += dr * dr + dg * dg + db * db;
    }
    double mse = se / (3.0 * x.Length);
    return $"다른 픽셀 {changed:N0} / {x.Length:N0} ({(100.0 * changed / x.Length).ToString("0.000", inv)} %), 최대 채널 차 {max}, PSNR {(mse <= 0 ? "같음" : (10 * Math.Log10(255.0 * 255.0 / mse)).ToString("0.0", inv) + " dB")}";
}
void Report()
{
    log.AppendLine($"elapsed {(DateTime.Now - t0).TotalSeconds:0} s, compile wait frames {compileWaits}");
    log.AppendLine(shadowRun ? "pass = 그림자 패스 GPU ms (MS: 'Meshlet <오브젝트> Shadows' 샘플러 = 캐스케이드 합, BRG: Draw Main Light Shadowmap), cam = 카메라 GPU ms. 반복 평균 (괄호 = 반복별 프레임 중앙값)"
                 : motionRun ? "pass = 모션 벡터 패스 GPU ms (MS: 'Meshlet <오브젝트> MotionVectors' 샘플러), cam = 카메라 GPU ms. 반복 평균 (괄호 = 반복별 프레임 중앙값)"
                 : "pass = 색 패스 GPU ms (MS: 'Meshlet <오브젝트>' 샘플러 = 인스턴스 컬링 CS + AS/MS/PS, BRG: DrawOpaqueObjects), cam = 카메라 GPU ms. 반복 평균 (괄호 = 반복별 프레임 중앙값)");
    var json = new StringBuilder("{\n  \"rows\": [\n");
    bool first = true;
    for (int c = 0; c < contents.Count; c++)
        foreach (int v in viewSel)
            for (int ri = 0; ri < resList.Length; ri++)
            {
                log.AppendLine($"\n== {contents[c].name} ({contents[c].tris:N0} 삼각형 × {contents[c].count:N0}) — {viewNames[v]}, {resList[ri].w}x{resList[ri].h}");
                var pairs = new List<(int m, int a)>();
                for (int a = 0; a < upperSpecs.Length; a++) foreach (int m in variants) pairs.Add((m, a));
                if (withBrg) pairs.Add((kBrg, 0));
                for (int a = 0; a < upperSpecs.Length; a++)
                {
                    var mean = new Dictionary<int, double>();
                    foreach (var (m, pa) in pairs)
                    {
                        if (pa != a && m != kBrg) continue;
                        if (m == kBrg && a != upperSpecs.Length - 1) continue; // BRG 는 마지막 에셋 블록 뒤에 한 번
                        var l = results.Where(x => x.c == c && x.v == v && x.res == ri && x.m == m && x.a == pa).ToList();
                        if (l.Count == 0) continue;
                        double pass = Mean(l.Select(x => x.pass)), camGpu = Mean(l.Select(x => x.camGpu)), p10 = Mean(l.Select(x => x.passP10));
                        mean[m] = robust ? p10 : pass;
                        log.AppendLine($"   {Label(m, pa),-16} pass {F(pass),8} ({string.Join(" / ", l.Select(x => F(x.passMed)))})  p10 {F(p10),8} ({string.Join(" / ", l.Select(x => F(x.passP10)))})  cam {F(camGpu),8}");
                        json.Append((first ? "" : ",\n") + $"    {{\"content\": \"{contents[c].name}\", \"view\": \"{viewNames[v]}\", \"res\": \"{resList[ri].w}x{resList[ri].h}\", \"asset\": \"{upperSpecs[pa]}\", " +
                                    $"\"variant\": {(m == kBrg ? "\"brg\"" : m.ToString())}, \"pass\": {F(pass)}, \"p10\": {F(p10)}, \"cam\": {F(camGpu)}, \"passReps\": [{string.Join(", ", l.Select(x => F(x.pass)))}]}}");
                        first = false;
                    }
                    double D(int x0, int y0) => mean.TryGetValue(x0, out var x) && mean.TryGetValue(y0, out var y) ? x - y : double.NaN;
                    if (mean.ContainsKey(0) && (mean.ContainsKey(11) || mean.ContainsKey(12) || mean.ContainsKey(13)))
                        log.AppendLine($"   2 단계 (0 − 변형, ms): LEAN 끔 {F(D(11, 0))} | 128 선언 {F(D(12, 0))} | 1 단계 그대로 {F(D(13, 0))}" +
                                       (mean.ContainsKey(kBrg) ? $" | 평소 / BRG = {F(mean[0] / mean[kBrg])}" : ""));
                    else if (mean.ContainsKey(0) && mean.ContainsKey(1))
                        log.AppendLine($"   차이 (ms): PS {F(D(0, 1))} | 정점 출력 {F(D(1, 2))} | 페치+노멀/탄젠트 {F(D(2, 3))} | 위치만 래스터 {F(D(3, 4))} | MS 그룹 띄우기 {F(D(4, 5))} | AS+컬링 {F(mean.TryGetValue(5, out var as5) ? as5 : double.NaN)}" +
                                       (mean.ContainsKey(kBrg) ? $" | 평소 / BRG = {F(mean[0] / mean[kBrg])}" : ""));
                    if (packingRun && mean.ContainsKey(0) && mean.ContainsKey(kUnpacked))
                    {
                        log.AppendLine($"   정점 압축 ({(robust ? "p10" : "평균")}): 끔 {F(mean[kUnpacked])} → 켬 {F(mean[0])} ms (켬 / 끔 = {F(mean[0] / mean[kUnpacked])})" +
                                       (gpuSizes.TryGetValue((c, a, false), out long full) && gpuSizes.TryGetValue((c, a, true), out long packed)
                                           ? $", 에셋 GPU 버퍼 {full:N0} → {packed:N0} bytes ({(100.0 * (packed - full) / full).ToString("0.0", inv)} %)" : ""));
                        if (images.TryGetValue((c, v, ri, a), out var on) && unpackedImages.TryGetValue((c, v, ri, a), out var off))
                            log.AppendLine("   정점 압축 화면 차이: " + PixelDiff(on, off));
                    }
                    if (triStats.TryGetValue((c, v, ri, a), out var s))
                    {
                        uint total = s[4];
                        uint survive = total - s[12] - s[13] - s[14] - s[15];
                        log.AppendLine($"   삼각형 분류{(upperSpecs.Length > 1 ? $" [{upperSpecs[a]}]" : "")} (MS 출력 {total:N0}, 정점 {s[5]:N0}, meshlet {s[3]:N0}): 프러스텀 밖 {s[12]:N0} ({Pct(s[12], total)}), 래스터 컬링 (뒷면 / 넓이 0) {s[13]:N0} ({Pct(s[13], total)}), " +
                                       $"샘플 0 {s[14]:N0} ({Pct(s[14], total)}), w ≤ 0 {s[15]:N0} ({Pct(s[15], total)}), 남음 {survive:N0} ({Pct(survive, total)})");
                        json.Append((first ? "" : ",\n") + $"    {{\"content\": \"{contents[c].name}\", \"view\": \"{viewNames[v]}\", \"res\": \"{resList[ri].w}x{resList[ri].h}\", \"asset\": \"{upperSpecs[a]}\", \"variant\": \"tristats\", " +
                                    $"\"tris\": {total}, \"verts\": {s[5]}, \"meshlets\": {s[3]}, \"frustum\": {s[12]}, \"rasterCulled\": {s[13]}, \"noSample\": {s[14]}, \"wNeg\": {s[15]}}}");
                        first = false;
                    }
                }
                // 에셋 변형 비교 (변형 0, robust 면 p10): saved 대비 비율 + off 대비 화면 PSNR
                if (upperSpecs.Length > 1 && variants.Contains(0))
                {
                    double Val(int a) { var l = results.Where(x => x.c == c && x.v == v && x.res == ri && x.m == 0 && x.a == a).ToList(); return l.Count == 0 ? double.NaN : robust ? Mean(l.Select(x => x.passP10)) : Mean(l.Select(x => x.pass)); }
                    int baseA = Math.Max(0, Array.IndexOf(upperSpecs, "saved"));
                    var line = new StringBuilder($"   에셋 비교 (변형 0, {(robust ? "p10" : "평균")}, [{upperSpecs[baseA]}] 대비):");
                    for (int a = 0; a < upperSpecs.Length; a++)
                    {
                        line.Append($" [{upperSpecs[a]}] {F(Val(a))} ms ({F(Val(a) / Val(baseA))})");
                        if (offAsset >= 0 && a != offAsset && images.TryGetValue((c, v, ri, offAsset), out var refImg) && images.TryGetValue((c, v, ri, a), out var img))
                            line.Append($" PSNR {BoxPsnr(refImg, img, resList[ri].w, resList[ri].h).ToString("0.0", inv)} dB");
                        line.Append(" |");
                    }
                    log.AppendLine(line.ToString());
                }
            }
    json.Append("\n  ]\n}\n");
    File.WriteAllText(outDir + $"diag_{tag}.json", json.ToString());
}

Apply();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (ShaderUtil.anythingCompiling) { frames = 0; compileWaits++; return; }
        frames++;
        var (c, v, ri, r, m, a) = steps[step];
        if (r < 0)
        {
            if (frames < 8) return;
            var vals = (uint[])statsField.GetValue(contents[c].ms[a]);
            triStats[(c, v, ri, a)] = (uint[])vals.Clone();
            contents[c].ms[a].collectStats = false;
        }
        else
        {
            if (frames <= warmup) { passList.Clear(); camList.Clear(); return; }
            if (passRecs.TryGetValue(PassName(c, m, a), out var pr) && pr.isValid && pr.gpuElapsedNanoseconds > 0) passList.Add(pr.gpuElapsedNanoseconds / 1e6);
            if (camRec != null && camRec.isValid && camRec.gpuElapsedNanoseconds > 0) camList.Add(camRec.gpuElapsedNanoseconds / 1e6);
            if (frames < warmup + measureFrames) return;
            var sorted = passList.OrderBy(x => x).ToList();
            results.Add((c, v, ri, r, m, a, Mean(passList), sorted.Count > 0 ? sorted[sorted.Count / 2] : double.NaN, Mean(camList), passList.Count,
                         sorted.Count > 0 ? sorted[sorted.Count / 10] : double.NaN));
            if (m != kBrg && !gpuSizes.ContainsKey((c, a, m < kUnpacked)))
            {
                object gpuAsset = typeof(MeshletRenderer).GetField("m_Gpu", bf).GetValue(contents[c].ms[a]); // MeshletGpuAsset (internal)
                if (gpuAsset != null)
                {
                    bool packed = (bool)gpuAsset.GetType().GetProperty("isPacked").GetValue(gpuAsset);
                    if (packed != m < kUnpacked) log.AppendLine($"   주의: {contents[c].name} 변형 {m} 의 isPacked = {packed} (압축할 수 없는 에셋이거나 다시 올리지 않았다)");
                    gpuSizes[(c, a, m < kUnpacked)] = (long)gpuAsset.GetType().GetProperty("gpuBytes").GetValue(gpuAsset);
                }
            }
            if (r == 0 && (m == 0 || m == kUnpacked || m == kBrg))
            {
                var prev = RenderTexture.active; RenderTexture.active = rts[ri];
                var tex = new Texture2D(resList[ri].w, resList[ri].h, TextureFormat.RGB24, false);
                tex.ReadPixels(new Rect(0, 0, resList[ri].w, resList[ri].h), 0, 0); tex.Apply();
                RenderTexture.active = prev;
                string which = m == kBrg ? "brg" : (upperSpecs.Length > 1 ? "ms_" + upperSpecs[a] : "ms") + (m == kUnpacked ? "_unpacked" : "");
                File.WriteAllBytes(outDir + $"img_{tag}_c{contentSel[c]}_v{v}_{resList[ri].w}x{resList[ri].h}_{which}.png", tex.EncodeToPNG());
                if (m == 0 && (upperSpecs.Length > 1 || packingRun)) images[(c, v, ri, a)] = tex.GetPixels32();
                if (m == kUnpacked) unpackedImages[(c, v, ri, a)] = tex.GetPixels32();
                Object.DestroyImmediate(tex);
            }
            File.WriteAllText(outDir + "progress.txt", $"{step + 1}/{steps.Count} {contents[c].name} {viewNames[v]} {resList[ri].w}x{resList[ri].h} r{r} m{m} a{a} pass {F(results[results.Count - 1].pass)} ({passList.Count} f) {(DateTime.Now - t0).TotalSeconds:0} s");
        }
        step++;
        frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        Report();
        Finish($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'\nDONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        try { Report(); } catch { }
        Finish("\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return $"started {steps.Count} steps → {outFile}";
