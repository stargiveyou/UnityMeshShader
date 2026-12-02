// 인스턴싱 방식 벤치마크 (2026-11-30, PLAY mode, script eval 로 실행):
//   MeshShader 인스턴싱 (MeshletRenderer Direct / Indirect / Indirect HiZ 끔 / Indirect + LOD)
//   vs Graphics.DrawMeshInstancedIndirect (컬링 없음 / GPU 프러스텀 컬링, Benchmark/BenchIndirectRenderer)
//   vs BatchRendererGroup (Burst 프러스텀 컬링, Benchmark/BenchBrgRenderer).
// 같은 메시 + 같은 URP Lit 머티리얼 (DMII 는 Lit 패스를 그대로 include 한 procedural 셰이더, BRG 는 URP Lit DOTS 변형, MeshShader 는 URP Lit 코드를 DXC 로 컴파일한 PS).
// 내용 (원점 (10000, 0, 10000), 무작위 yaw + 지터 격자): Gate 2,500 / 10,000 (20,206 삼각형, 서브메시 4) · 구 10,000 / 100,000 (768 삼각형).
// 시점: overview = 격자 전체가 프러스텀 안 (멀어서 작다, 가림 적음), aerial = 격자 앞쪽 위 (~71%, 가까운 것 ~100 px), ground = 격자 가운데 눈높이 (~26%, 가림 많음).
// 측정: 벤치 카메라 (1920x1080 RT) 의 URP 카메라 샘플러 GPU 시간 (Recorder) + FrameTimingManager 메인 / 렌더 스레드 CPU,
//       단계마다 워밍업 15 프레임 + 측정 30 프레임, 방식 순서를 2 회 번갈아 반복.
// 렌더러 설정: config=clean (기본) 이면 측정 동안 PC_High 렌더러의 depth priming 을 끄고 렌더러 피처 (SSAO / Decal / FullscreenMask) 를 꺼서
//   Unity 방식이 깊이 프리패스를 따로 그리지 않게 한다 (끝나면 원래대로). config=project 면 프로젝트 설정 그대로.
// 옵션 파일 %TEMP%/hms-instbench/options.txt (key=value 줄): config=clean|project, shadows=0|1, contents=0,1,2,3, reps=2, warmup=15, frames=30, capture=0:1,0:2,2:1|all (내용:시점), methods=3,4,7, msLodError=1, meshLodThreshold=1, shadowDistance=50, maxQueuedFrames=1, layout=0, tag=이름
//   shadowDistance = 측정 동안 URP 에셋 그림자 거리 (기본 = 프로젝트 값, 끝나면 되돌림). 그림자 측정 때 패스별 GPU 에 그림자 캐스터 패스도 기록한다
// 출력: %TEMP%/hms-instbench/bench_<config>_sh<0|1>.txt (+ .json), 화면 img_<config>_sh<s>_c<내용>_v<시점>_m<방식>.png (첫 반복, 선택한 장면만)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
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
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-instbench") + "/";
Directory.CreateDirectory(outDir);
var opt = new Dictionary<string, string> { ["config"] = "clean", ["shadows"] = "0", ["contents"] = "0,1,2,3", ["reps"] = "2", ["warmup"] = "15", ["frames"] = "30" };
if (File.Exists(outDir + "options.txt"))
    foreach (var line in File.ReadAllLines(outDir + "options.txt"))
    {
        int eq = line.IndexOf('=');
        if (eq > 0) opt[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
    }
string config = opt["config"];
bool shadows = opt["shadows"] == "1";
int[] contentSel = opt["contents"].Split(',').Select(int.Parse).ToArray();
int reps = int.Parse(opt["reps"]), warmup = int.Parse(opt["warmup"]), measureFrames = int.Parse(opt["frames"]);
// LOD 품질 맞추기용: msLodError = MS LOD 렌더러 lodPixelError (기본 1), meshLodThreshold = 측정 동안 QualitySettings.meshLodThreshold (BRG + Mesh LOD 가 읽음)
float msLodError = opt.TryGetValue("msLodError", out var mle) ? float.Parse(mle, System.Globalization.CultureInfo.InvariantCulture) : 1f;
float origMeshLodThreshold = QualitySettings.meshLodThreshold;
float meshLodThreshold = opt.TryGetValue("meshLodThreshold", out var mlt) ? float.Parse(mlt, System.Globalization.CultureInfo.InvariantCulture) : origMeshLodThreshold;
string tag = $"{config}_sh{(shadows ? 1 : 0)}" + (opt.TryGetValue("tag", out var tagOpt) ? "_" + tagOpt : "");
string outFile = outDir + $"bench_{tag}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";

var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
var inv = CultureInfo.InvariantCulture;
ulong fails0 = MeshShaderNative.failCount;
Camera cam = null;
RenderTexture rt = null;
const int W = 1920, H = 1080;
Vector3 O = new Vector3(10000f, 0f, 10000f);

// 렌더러 설정 (clean): 원래 값을 기억했다가 되돌린다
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
int origMaxQueuedFrames = QualitySettings.maxQueuedFrames;
int maxQueuedFrames = opt.TryGetValue("maxQueuedFrames", out var mqf) ? int.Parse(mqf) : origMaxQueuedFrames; // 진단용 (Indirect frames-in-flight 버그 확인)
int bindingLayout = opt.TryGetValue("layout", out var lay) ? int.Parse(lay) : 0; // 진단: 플러그인 바인딩 레이아웃 (MeshShaderNative.SetBindingLayout)
void RestoreConfig()
{
    if (rendererData.depthPrimingMode != origPriming) rendererData.depthPrimingMode = origPriming;
    foreach (var (f, a) in origFeatures) if (f.isActive != a) f.SetActive(a);
    MeshletHiZ.enabled = origHiZ;
    if (QualitySettings.meshLodThreshold != origMeshLodThreshold) QualitySettings.meshLodThreshold = origMeshLodThreshold;
    if (urp.shadowDistance != origShadowDistance) urp.shadowDistance = origShadowDistance;
    if (QualitySettings.maxQueuedFrames != origMaxQueuedFrames) QualitySettings.maxQueuedFrames = origMaxQueuedFrames;
    MeshShaderNative.SetBindingLayout(0);
}

string[] methodNames = { "MS Direct", "MS Indirect", "MS Indirect (HiZ 끔)", "MS Indirect + LOD", "DrawMeshInstancedIndirect", "DMII + GPU 컬링", "BRG (Burst 컬링)", "BRG + Mesh LOD" };
int[] methodObject = { 0, 1, 1, 2, 3, 4, 5, 6 };
var methods = Enumerable.Range(0, methodNames.Length).Where(m => !(shadows && m == 5)).ToArray();
if (opt.TryGetValue("methods", out var methodOpt)) methods = methodOpt.Split(',').Select(int.Parse).ToArray();  // methods=0,1,4 // 그림자 측정에서 DMII 컬링은 그림자 캐스터까지 카메라로 잘라 버려 뺀다
var contents = new List<(string name, GameObject[] objs, (Vector3 pos, Vector3 look, float far)[] views, Vector4[] spheres, int tris, int count)>();
string[] viewNames = { "overview", "aerial", "ground" };
var captureSet = new HashSet<(int, int)> { (0, 1), (0, 2), (2, 1) };
if (opt.TryGetValue("capture", out var capOpt))  // capture=0:0,0:1 (내용:시점)
    captureSet = capOpt == "all"
        ? new HashSet<(int, int)>(Enumerable.Range(0, 4).SelectMany(c => Enumerable.Range(0, 3).Select(v => (c, v))))
        : new HashSet<(int, int)>(capOpt.Split(',').Where(x => x.Contains(':')).Select(x => (int.Parse(x.Split(':')[0]), int.Parse(x.Split(':')[1]))));

try
{
    if (meshLodThreshold != origMeshLodThreshold) QualitySettings.meshLodThreshold = meshLodThreshold;
    if (shadowDistance != origShadowDistance) urp.shadowDistance = shadowDistance;
    if (maxQueuedFrames != origMaxQueuedFrames) QualitySettings.maxQueuedFrames = maxQueuedFrames;
    if (bindingLayout != 0) MeshShaderNative.SetBindingLayout(bindingLayout);
    if (config == "clean")
    {
        rendererData.depthPrimingMode = DepthPrimingMode.Disabled;
        foreach (var (f, a) in origFeatures) if (a) f.SetActive(false);
    }
    log.AppendLine($"config={config} (renderer {rendererData.name}: priming {origPriming}→{rendererData.depthPrimingMode}, features [{string.Join(", ", origFeatures.Select(x => x.f.name + ":" + (x.f.isActive ? "on" : "off")))}]) shadows={shadows} reps={reps} warmup={warmup} frames={measureFrames} msLodError={msLodError} meshLodThreshold={QualitySettings.meshLodThreshold} layout={bindingLayout}");
    log.AppendLine($"dll={MeshShaderNative.dllName} urpLit={MeshletUrpLighting.available} hiz={MeshletHiZ.enabled} batcher={MeshletBatcher.enabled} lodChunk={MeshletRenderer.lodChunkCulling} " +
                   $"srpBatcher={urp.useSRPBatcher} gpuResidentDrawer={urp.gpuResidentDrawerMode} maxQueuedFrames={QualitySettings.maxQueuedFrames} vsync={QualitySettings.vSyncCount} " +
                   $"gpu={SystemInfo.graphicsDeviceName} {SystemInfo.graphicsDeviceType}");
    var sun = RenderSettings.sun != null ? RenderSettings.sun : Object.FindAnyObjectByType<Light>();
    log.AppendLine($"shadow settings: distance {urp.shadowDistance} (project {origShadowDistance}), cascades {urp.shadowCascadeCount}, main light shadowmap {urp.mainLightShadowmapResolution}, soft {urp.supportsSoftShadows}, " +
                   $"sun {(sun != null ? $"{sun.name} {sun.type} euler {sun.transform.eulerAngles} shadows {sun.shadows} strength {sun.shadowStrength}" : "none")}");

    var cullCs = AssetDatabase.LoadAssetAtPath<ComputeShader>(MeshShaderPaths.Root + "/Benchmark/Shaders/HMSBenchCull.compute");
    if (cullCs == null) throw new Exception("HMSBenchCull.compute 없음");

    // 메시 / 에셋
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateLod = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    var gateMats = MeshletEditorUtility.FindSourceMaterials(gateAsset, null, out string gateFrom);
    var gateMesh = gateAsset.sourceMesh;
    var sphereMesh = Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
    var sphereAsset = ScriptableObject.CreateInstance<MeshletAsset>(); sphereAsset.hideFlags = HideFlags.DontSave; sphereAsset.name = "BenchSphere"; temps.Add(sphereAsset);
    sphereAsset.sourceMesh = sphereMesh;
    sphereAsset.SetData(MeshletBuilder.Build(sphereMesh, sphereAsset.settings));
    var sphereLod = ScriptableObject.CreateInstance<MeshletAsset>(); sphereLod.hideFlags = HideFlags.DontSave; sphereLod.name = "BenchSphereLod"; temps.Add(sphereLod);
    sphereLod.sourceMesh = sphereMesh;
    sphereLod.settings.lod.enabled = true;
    sphereLod.SetData(MeshletLodBuilder.Build(sphereMesh, sphereLod.settings));
    var sphereMats = new[] { gateMats[1] };
    // Unity Mesh LOD (BRG + Mesh LOD 용): 메시 복사본에 MeshLodUtility.GenerateMeshLods (원본 메시는 건드리지 않는다)
    Mesh MakeLodMesh(Mesh src)
    {
        var m = Object.Instantiate(src);
        m.name = src.name + "_MeshLod"; m.hideFlags = HideFlags.DontSave; temps.Add(m);
        MeshLodUtility.GenerateMeshLods(m, 16);
        var tris = Enumerable.Range(0, m.lodCount).Select(l => Enumerable.Range(0, m.subMeshCount).Sum(sub => (int)m.GetLod(sub, l).indexCount / 3));
        log.AppendLine($"Mesh LOD {src.name}: {m.lodCount} levels [{string.Join(", ", tris)}] curve slope {m.lodSelectionCurve.lodSlope:0.###} bias {m.lodSelectionCurve.lodBias:0.###}, meshLodThreshold {QualitySettings.meshLodThreshold}");
        return m;
    }
    var gateLodMesh = MakeLodMesh(gateMesh);
    var sphereLodMesh = MakeLodMesh(sphereMesh);
    log.AppendLine($"gate mesh {gateMesh.name} v{gateMesh.vertexCount} sub{gateMesh.subMeshCount}, meshlets {gateAsset.meshletCount} (LOD L0 {gateLod.baseMeshletCount}, all {gateLod.meshletCount}), mats from {gateFrom}: {string.Join(", ", gateMats.Select(m => m.name))}");
    log.AppendLine($"sphere mesh v{sphereMesh.vertexCount} tris {sphereMesh.triangles.Length / 3}, meshlets {sphereAsset.meshletCount} (LOD L0 {sphereLod.baseMeshletCount}, all {sphereLod.meshletCount}), mat {sphereMats[0].name}");

    // 벤치 카메라
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_Bench_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1000f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = shadows;
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }

    var rng = new System.Random(5);
    float Rand() => (float)rng.NextDouble();
    var shadowMode = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;

    void AddContent(string name, MeshletAsset asset, MeshletAsset lodAsset, Mesh mesh, Mesh lodMesh, Material[] mats, int n, float spacing, float scale, float eyeHeight)
    {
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
        var spheres = matrices.Select(m => { Vector3 c = m.MultiplyPoint3x4(lc); return new Vector4(c.x, c.y, c.z, lr * scale); }).ToArray();
        var objs = new GameObject[7];
        GameObject NewRoot(string suffix)
        {
            var go = new GameObject($"HMS_Bench_{name}_{suffix}") { hideFlags = HideFlags.DontSave };
            go.SetActive(false);
            temps.Add(go);
            return go;
        }
        MeshletRenderer AddMs(GameObject go, MeshletAsset a, MeshletInstancingMode mode, bool lod)
        {
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = a; r.materials = mats4.ToList(); r.renderInSceneView = false; r.collectStats = false;
            r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
            r.shadowCasting = shadowMode; r.receiveShadows = shadows;
            r.screenSpaceAmbientOcclusion = MeshletSsaoMode.Off;
            r.lodMode = lod ? MeshletLodMode.Auto : MeshletLodMode.Off; r.lodPixelError = msLodError;
            r.instancing = mode;
            r.instanceSource = MeshletInstanceSource.Matrices;
            r.SyncSubmeshVisibility();
            r.SetInstances(matrices, false);
            return r;
        }
        objs[0] = NewRoot("MSDirect"); AddMs(objs[0], asset, MeshletInstancingMode.Direct, false);
        objs[1] = NewRoot("MSIndirect"); AddMs(objs[1], asset, MeshletInstancingMode.Indirect, false);
        objs[2] = NewRoot("MSIndirectLod"); AddMs(objs[2], lodAsset, MeshletInstancingMode.Indirect, true);
        for (int k = 0; k < 2; k++)
        {
            objs[3 + k] = NewRoot(k == 0 ? "DMII" : "DMIICull");
            var d = objs[3 + k].AddComponent<BenchIndirectRenderer>();
            d.mesh = mesh;
            d.materials = mats4.Select(m => { var bm = BenchIndirectRenderer.CreateMaterial(m); temps.Add(bm); return bm; }).ToArray();
            d.cullShader = cullCs; d.gpuCulling = k == 1; d.targetCamera = cam;
            d.shadowCasting = shadowMode; d.receiveShadows = shadows;
            d.SetInstances(matrices, lc, lr);
        }
        objs[5] = NewRoot("BRG");
        var b = objs[5].AddComponent<BenchBrgRenderer>();
        b.mesh = mesh; b.materials = mats4; b.targetCamera = cam; b.shadowCasting = shadowMode; b.receiveShadows = shadows;
        b.SetInstances(matrices, lc, lr);
        objs[6] = NewRoot("BRGMeshLod");
        var bl = objs[6].AddComponent<BenchBrgRenderer>();
        bl.mesh = lodMesh; bl.materials = mats4; bl.targetCamera = cam; bl.shadowCasting = shadowMode; bl.receiveShadows = shadows; bl.useMeshLod = true;
        bl.SetInstances(matrices, lc, lr);
        // overview = 격자 전체가 프러스텀 안 (가림 거의 없음, 멀어서 작다), aerial = 격자 앞쪽 위 (프러스텀 안 ~71%, 가까운 것 ~100 px),
        // ground = 격자 가운데 눈높이 (프러스텀 안 ~26%, 가림 많음)
        var views = new (Vector3, Vector3, float)[3];
        views[0] = (O + new Vector3(0f, 0.5f * S, -0.85f * S), O + new Vector3(0f, 0f, -0.05f * S), 3f * S);
        views[1] = (O + new Vector3(0f, 0.08f * S, -0.45f * S), O + new Vector3(0f, 0f, -0.1f * S), 2f * S);
        var dir = Quaternion.Euler(2f, 30f, 0f) * Vector3.forward;
        views[2] = (O + new Vector3(0f, eyeHeight, 0f), O + new Vector3(0f, eyeHeight, 0f) + dir * 10f, 1.0f * S);
        int tris = Enumerable.Range(0, mesh.subMeshCount).Sum(s => (int)mesh.GetIndexCount(s) / 3);
        contents.Add((name, objs, views, spheres, tris, matrices.Length));
    }

    var all = new (string, Action)[]
    {
        ("Gate 2,500", () => AddContent("Gate 2,500", gateAsset, gateLod, gateMesh, gateLodMesh, gateMats, 50, 24f, 0.01f, 2f)),
        ("Gate 10,000", () => AddContent("Gate 10,000", gateAsset, gateLod, gateMesh, gateLodMesh, gateMats, 100, 24f, 0.01f, 2f)),
        ("Sphere 10,000", () => AddContent("Sphere 10,000", sphereAsset, sphereLod, sphereMesh, sphereLodMesh, sphereMats, 100, 3f, 1f, 1.5f)),
        ("Sphere 99,856", () => AddContent("Sphere 99,856", sphereAsset, sphereLod, sphereMesh, sphereLodMesh, sphereMats, 316, 3f, 1f, 1.5f)),
    };
    foreach (int c in contentSel) all[c].Item2();
}
catch (Exception e)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
    RestoreConfig();
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

// 시점마다 프러스텀 안 인스턴스 수 (CPU, 바운딩 구 vs 6 평면)
int FrustumVisible(int c, int v)
{
    cam.transform.position = contents[c].views[v].pos;
    cam.transform.LookAt(contents[c].views[v].look);
    cam.farClipPlane = contents[c].views[v].far;
    var planes = GeometryUtility.CalculateFrustumPlanes(cam);
    int count = 0;
    foreach (var s in contents[c].spheres)
    {
        bool inside = true;
        foreach (var p in planes) if (Vector3.Dot(p.normal, s) + p.distance < -s.w) { inside = false; break; }
        if (inside) count++;
    }
    return count;
}
var frustumCounts = new Dictionary<(int, int), int>();
for (int c = 0; c < contents.Count; c++) for (int v = 0; v < viewNames.Length; v++) frustumCounts[(c, v)] = FrustumVisible(c, v);

var steps = new List<(int c, int v, int r, int m)>();
for (int c = 0; c < contents.Count; c++) for (int v = 0; v < viewNames.Length; v++) for (int r = 0; r < reps; r++) foreach (int m in methods) steps.Add((c, v, r, m));
// 통계 단계 (r = -1, 시간 측정 없음): MS 가 실제로 그린 meshlet / 삼각형 (collectStats 는 측정 단계에서는 끈다)
for (int c = 0; c < contents.Count; c++) for (int v = 0; v < viewNames.Length; v++) foreach (int m in new[] { 1, 3 }) steps.Add((c, v, -1, m));
var msStats = new Dictionary<(int, int, int), MeshletGpuStats>();
var results = new List<(int c, int v, int r, int m, double gpu, double gpuMed, double camCpu, double main, double render, double ftmGpu, int brgVisible, int frames, Dictionary<string, double> passes, int brgKTris, int brgShadow)>();
// 패스별 GPU (단계마다 그 방식이 쓰는 샘플러만): MeshShader 색 패스 / HiZ / 스냅샷 / 깊이 복사, Unity 불투명 패스 / DMII 컬링 컴퓨트
string[] StepPassNames(int c, int m)
{
    int obj = methodObject[m];
    if (obj <= 2)
        return new[] { "Meshlet " + contents[c].objs[obj].name, "Meshlet " + contents[c].objs[obj].name + " Shadows", "Meshlet HiZ Build", "Meshlet HiZ Post",
                       "Meshlet URP Lighting Snapshot", "Meshlet Depth Refresh", "Draw Main Light Shadowmap" };
    return new[] { "DrawOpaqueObjects", "HMSBench DMII Cull", "Draw Main Light Shadowmap" };
}
var passRecs = new Dictionary<string, UnityEngine.Profiling.Recorder>();
var passSums = new Dictionary<string, (double sum, int n)>();
string camSampler = "UniversalRenderPipeline.RenderSingleCameraInternal: " + cam.name;
UnityEngine.Profiling.Recorder camRec = null;
var gpuList = new List<double>();
double camCpuSum = 0, mainSum = 0, renderSum = 0, ftmGpuSum = 0;
int ftmCount = 0, camCpuCount = 0;
int step = 0, frames = 0, lastFrame = Time.frameCount, compileWaits = 0;
var ft = new FrameTiming[1];
var t0 = DateTime.Now;

void Apply()
{
    var (c, v, r, m) = steps[step];
    int obj = methodObject[m];
    for (int i = 0; i < contents.Count; i++)
        for (int k = 0; k < contents[i].objs.Length; k++)
        {
            bool on = i == c && k == obj;
            if (contents[i].objs[k].activeSelf != on) contents[i].objs[k].SetActive(on);
        }
    MeshletHiZ.enabled = m != 2;
    if (r < 0) contents[c].objs[obj].GetComponent<MeshletRenderer>().collectStats = true;
    cam.transform.position = contents[c].views[v].pos;
    cam.transform.LookAt(contents[c].views[v].look);
    cam.farClipPlane = contents[c].views[v].far;
}
void Finish(string extra)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    RestoreConfig();
    File.WriteAllText(outFile, log + extra);
}
string F(double x) => x.ToString("0.000", inv);
void Report()
{
    log.AppendLine($"elapsed {(DateTime.Now - t0).TotalSeconds:0} s, compile wait frames {compileWaits}");
    log.AppendLine("GPU = 카메라 샘플러 GPU ms (반복 평균, 괄호 = 반복별 중앙값), CPU = FrameTimingManager 메인 / 렌더 스레드 ms (에디터 포함), cam = 카메라 샘플러 메인 스레드 ms");
    var json = new StringBuilder("{\n  \"config\": \"" + config + "\", \"shadows\": " + (shadows ? "true" : "false") + ",\n  \"rows\": [\n");
    bool firstRow = true;
    for (int c = 0; c < contents.Count; c++)
        for (int v = 0; v < viewNames.Length; v++)
        {
            log.AppendLine($"\n== {contents[c].name} ({contents[c].tris:N0} 삼각형 × {contents[c].count:N0} = {(double)contents[c].tris * contents[c].count / 1e6:0.0} M) — {viewNames[v]}, 프러스텀 안 {frustumCounts[(c, v)]:N0}");
            foreach (int m in methods)
            {
                var l = results.Where(x => x.c == c && x.v == v && x.m == m).ToList();
                if (l.Count == 0) continue;
                double gpu = l.Average(x => x.gpu), main = l.Average(x => x.main), render = l.Average(x => x.render), camCpu = l.Average(x => x.camCpu), fg = l.Average(x => x.ftmGpu);
                string medians = string.Join(" / ", l.Select(x => F(x.gpuMed)));
                log.AppendLine($"   {methodNames[m],-28} GPU {F(gpu),8} ({medians}) | CPU main {F(main),7} render {F(render),7} cam {F(camCpu),6} | ftmGPU {F(fg),7}" + (m >= 6 ? $" | BRG visible {l[0].brgVisible:N0}, {l[0].brgKTris / 1000.0:0.00} M tris" + (shadows ? $", shadow casters (cascade sum) {l[0].brgShadow:N0}" : "") : ""));
                var passKeys = l.SelectMany(x => x.passes.Keys).Distinct().ToList();
                string msJson = (m == 1 || m == 3) && msStats.TryGetValue((c, v, m), out var sj) ? $", \"msTris\": {sj.triangles}, \"msMeshlets\": {sj.drawn}, \"msInstancesDrawn\": {sj.instancesTested - sj.instancesCulled}" : "";
                string passJson = string.Join(", ", passKeys.Select(k => $"\"{k}\": {F(l.Average(x => x.passes.TryGetValue(k, out var pv) ? pv : 0))}"));
                if ((m == 1 || m == 3) && msStats.TryGetValue((c, v, m), out var st))
                    log.AppendLine($"      MS stats (valid {st.valid}): instances tested {st.instancesTested:N0} culled {st.instancesCulled:N0}, meshlets tested {st.tested:N0} drawn {st.drawn:N0} (frustum {st.frustumCulled:N0}, cone {st.coneCulled:N0}, HiZ {st.meshletsOccluded:N0}), {st.triangles / 1e6:0.00} M tris");
                if (passKeys.Count > 0)
                    log.AppendLine($"      passes: {string.Join(", ", passKeys.Select(k => $"{k} {F(l.Average(x => x.passes.TryGetValue(k, out var pv) ? pv : 0))}"))}");
                json.Append((firstRow ? "" : ",\n") + $"    {{\"content\": \"{contents[c].name}\", \"view\": \"{viewNames[v]}\", \"method\": \"{methodNames[m]}\", \"gpu\": {F(gpu)}, \"gpuReps\": [{string.Join(", ", l.Select(x => F(x.gpu)))}], " +
                            $"\"gpuMedians\": [{string.Join(", ", l.Select(x => F(x.gpuMed)))}], \"cpuMain\": {F(main)}, \"cpuRender\": {F(render)}, \"camCpu\": {F(camCpu)}, \"ftmGpu\": {F(fg)}, " +
                            $"\"tris\": {contents[c].tris}, \"count\": {contents[c].count}, \"frustum\": {frustumCounts[(c, v)]}, \"brgVisible\": {l[0].brgVisible}, \"brgKTris\": {l[0].brgKTris}, \"brgShadow\": {l[0].brgShadow}, \"passes\": {{{passJson}}}{msJson}}}");
                firstRow = false;
            }
        }
    json.Append("\n  ]\n}\n");
    File.WriteAllText(outDir + $"bench_{tag}.json", json.ToString());
}

Apply();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        FrameTimingManager.CaptureFrameTimings();
        if (ShaderUtil.anythingCompiling) { frames = 0; compileWaits++; return; }
        frames++;
        if (frames <= warmup)
        {
            gpuList.Clear(); camCpuSum = mainSum = renderSum = ftmGpuSum = 0; ftmCount = camCpuCount = 0; passSums.Clear();
            if (camRec == null && frames == warmup) { camRec = UnityEngine.Profiling.Recorder.Get(camSampler); camRec.enabled = true; }
            if (frames == warmup)
                foreach (var pn in StepPassNames(steps[step].c, steps[step].m))
                    if (!passRecs.TryGetValue(pn, out var pr0) || !pr0.isValid) { pr0 = UnityEngine.Profiling.Recorder.Get(pn); pr0.enabled = true; passRecs[pn] = pr0; }
            return;
        }
        if (camRec != null && camRec.isValid)
        {
            long ns = camRec.gpuElapsedNanoseconds;
            if (ns > 0) gpuList.Add(ns / 1e6);
            long cns = camRec.elapsedNanoseconds;
            if (cns > 0) { camCpuSum += cns / 1e6; camCpuCount++; }
        }
        foreach (var pn in StepPassNames(steps[step].c, steps[step].m))
            if (passRecs.TryGetValue(pn, out var pr) && pr.isValid)
            {
                long pns = pr.gpuElapsedNanoseconds;
                if (pns > 0) { passSums.TryGetValue(pn, out var ps); passSums[pn] = (ps.sum + pns / 1e6, ps.n + 1); }
            }
        if (FrameTimingManager.GetLatestTimings(1, ft) > 0)
        {
            mainSum += ft[0].cpuMainThreadFrameTime; renderSum += ft[0].cpuRenderThreadFrameTime; ftmGpuSum += ft[0].gpuFrameTime; ftmCount++;
        }
        var (c, v, r, m) = steps[step];
        if (r < 0)
        {
            if (frames < 8) return;
            var msr = contents[c].objs[methodObject[m]].GetComponent<MeshletRenderer>();
            msStats[(c, v, m)] = msr.lastStats;
            msr.collectStats = false;
            step++; frames = 0;
            if (step < steps.Count) { Apply(); return; }
            EditorApplication.update -= tick;
            Report();
            Finish($"\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'\nDONE");
            return;
        }
        if (frames < warmup + measureFrames) return;
        var sorted = gpuList.OrderBy(x => x).ToList();
        var brgR = m >= 6 ? contents[c].objs[methodObject[m]].GetComponent<BenchBrgRenderer>() : null;
        int brgVis = brgR != null ? brgR.lastCameraVisible : 0;
        int brgKTris = brgR != null ? brgR.lastCameraKiloTriangles : 0;
        results.Add((c, v, r, m, gpuList.Count > 0 ? gpuList.Average() : 0, sorted.Count > 0 ? sorted[sorted.Count / 2] : 0,
            camCpuCount > 0 ? camCpuSum / camCpuCount : 0, ftmCount > 0 ? mainSum / ftmCount : 0, ftmCount > 0 ? renderSum / ftmCount : 0, ftmCount > 0 ? ftmGpuSum / ftmCount : 0, brgVis, gpuList.Count,
            passSums.ToDictionary(kv => kv.Key.StartsWith("Meshlet HMS_Bench") ? (kv.Key.EndsWith(" Shadows") ? "Meshlet 그림자 패스" : "Meshlet 색 패스") : kv.Key, kv => kv.Value.sum / Math.Max(1, kv.Value.n)),
            brgKTris, brgR != null ? brgR.lastShadowVisible : 0));
        if (r == 0 && captureSet.Contains((contentSel[c], v)))
        {
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"img_{tag}_c{contentSel[c]}_v{v}_m{m}.png", tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
        }
        File.WriteAllText(outDir + "progress.txt", $"{step + 1}/{steps.Count} {contents[c].name} {viewNames[v]} r{r} {methodNames[m]} gpu {F(results[results.Count - 1].gpu)} ({gpuList.Count} f) {(DateTime.Now - t0).TotalSeconds:0} s");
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
