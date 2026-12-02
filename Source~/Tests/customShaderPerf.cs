// 커스텀 셰이더 비용 (2026-11-27, PLAY mode): VegetationSSS 벚나무 숲 900 그루 (Indirect, LOD Auto, 그림자 + SSAO 프리패스) 에서
// 등록 끔 (표준 Lit 표면 = 이전) / 켬 (커스텀 표면 + 정점 색) 을 같은 세션에서 번갈아 패스별 GPU 시간 (Recorder, 30 프레임 평균 × 2).
// 임시 DontSave 오브젝트 (4000, 300, 4000). 에셋은 건드리지 않는다 (정점 색은 임시 복사본).
// 출력: %TEMP%/hms-customshader/perf.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-customshader") + "/";
Directory.CreateDirectory(outDir);
File.Delete(outDir + "perf.txt");
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
ulong fails0 = MeshShaderNative.failCount;
Camera cam = null;
MeshletRenderer forest = null;
MeshletAsset assetColors = null, assetPlain = null;
List<Material> matsFull = null, matsNoSss = null;
Vector3 O = new Vector3(4000f, 300f, 4000f);
const int W = 1920, H = 1080;
var views = new (string name, Vector3 pos, Vector3 look)[]
{
    ("V1 숲 속 (눈높이)", O + new Vector3(0f, 1.7f, -3f), O + new Vector3(60f, 3f, 60f)),
    ("V2 수관 가까이", O + new Vector3(3f, 5f, 3f), O + new Vector3(30f, 5f, 40f)),
    ("V3 항공 (120 m)", O + new Vector3(-140f, 120f, -140f), O + new Vector3(90f, 0f, 90f)),
};
try
{
    var lodAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    Mesh mesh = lodAsset.sourceMesh;
    var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include)
        .FirstOrDefault(r => r.asset != null && r.asset.sourceMesh == mesh && r.materials != null && r.materials.Count == mesh.subMeshCount);
    if (sceneTree == null) throw new Exception("씬에 CherryTree MeshletRenderer 가 없습니다");
    var mats = sceneTree.materials.ToList();
    var asset = Object.Instantiate(lodAsset); asset.hideFlags = HideFlags.DontSave; asset.name = "CherryLodColors"; temps.Add(asset);
    bool ok = MeshletBuilder.AttachVertexColors(asset, out string reason);
    assetColors = asset; assetPlain = lodAsset; matsFull = mats;
    matsNoSss = mats.Select(m => { var c = new Material(m) { hideFlags = HideFlags.DontSave }; c.DisableKeyword("_ENABLE_SSS"); temps.Add(c); return c; }).ToList();
    log.AppendLine($"dll={MeshShaderNative.dllName} materials {string.Join(", ", mats.Select(m => m.name))} | vertex colors {ok} {reason}");

    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(groundMat);
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f, 1f));
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 40f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var rng = new System.Random(11);
    float Rand() => (float)rng.NextDouble();
    var trees = new List<Matrix4x4>();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
        {
            var p = new Vector3(-90f + 6f * i + (Rand() - 0.5f) * 3f, 0f, -90f + 6f * j + (Rand() - 0.5f) * 3f);
            if (new Vector2(p.x, p.z).magnitude < 5f) continue;
            trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.9f + 0.5f * Rand())));
        }
    var go = new GameObject("HMS_CS_Forest") { hideFlags = HideFlags.DontSave }; temps.Add(go);
    go.SetActive(false);
    go.transform.position = O;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = mats; r.renderInSceneView = false; r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
    r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true;
    r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
    r.instancing = MeshletInstancingMode.Indirect;
    r.SyncSubmeshVisibility();
    r.SetInstances(trees, false);
    go.SetActive(true);
    forest = r;
    log.AppendLine($"trees {trees.Count}, {W}x{H}, LOD Auto τ 1, Indirect, shadows + SSAO prepass");

    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_CS_PerfCam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
}
catch (Exception e)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    File.WriteAllText(outDir + "perf.txt", log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

string[] passNames = { "Meshlet HMS_CS_Forest", "Meshlet HMS_CS_Forest Shadows", "Meshlet HMS_CS_Forest SSAO Prepass" };
var recorders = passNames.Select(n => { var rec = UnityEngine.Profiling.Recorder.Get(n); rec.enabled = true; return rec; }).ToArray();
// cfg 0 = 등록 끔, 1 = 켬 (커스텀 + 정점 색), 2 = 켬 + 정점 색 없는 에셋, 3 = 켬 + _ENABLE_SSS 끈 머티리얼 복사본 (정점 색 있음)
string[] cfgNames = { "등록 끔 (표준 Lit 표면)", "켬 (커스텀 + 정점 색)", "켬, 정점 색 버퍼 없음", "켬, _ENABLE_SSS 끔" };
var steps = new List<(int v, int on)>();
for (int v = 0; v < views.Length; v++) for (int rep = 0; rep < 2; rep++) for (int c = 0; c < 4; c++) steps.Add((v, c));
var sums = new double[passNames.Length];
var counts = new int[passNames.Length];
var results = new Dictionary<(int, int), List<double[]>>();
int step = 0, frames = 0, lastFrame = Time.frameCount;
void Apply()
{
    cam.transform.position = views[steps[step].v].pos;
    cam.transform.LookAt(views[steps[step].v].look);
    int cfg = steps[step].on;
    MeshletShaderRegistry.enabled = cfg != 0;
    forest.asset = cfg == 2 ? assetPlain : assetColors;
    forest.materials = cfg == 3 ? matsNoSss : matsFull;
}
void Finish(string extra)
{
    MeshletShaderRegistry.enabled = true;
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    File.WriteAllText(outDir + "perf.txt", log + extra);
}
Apply();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (frames <= 8) { Array.Clear(sums, 0, sums.Length); Array.Clear(counts, 0, counts.Length); return; }
        for (int i = 0; i < recorders.Length; i++)
        {
            long ns = recorders[i].gpuElapsedNanoseconds;
            if (ns > 0) { sums[i] += ns / 1e6; counts[i]++; }
        }
        if (frames < 38) return;
        var key = (steps[step].v, steps[step].on);
        if (!results.TryGetValue(key, out var lst)) results[key] = lst = new List<double[]>();
        lst.Add(sums.Select((s, i) => counts[i] > 0 ? s / counts[i] : 0.0).ToArray());
        step++;
        frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        for (int v = 0; v < views.Length; v++)
        {
            log.AppendLine($"{views[v].name}: GPU ms (Recorder, 2 × 30 프레임 평균) — 색 패스 | 그림자 | SSAO 프리패스 | 합");
            double baseColor = results[(v, 0)].Average(x => x[0]);
            for (int c = 0; c < 4; c++)
            {
                var l = results[(v, c)];
                double a0 = l.Average(x => x[0]), a1 = l.Average(x => x[1]), a2 = l.Average(x => x[2]);
                log.AppendLine($"   {cfgNames[c],-28} {a0,7:0.000} ({(a0 / baseColor - 1) * 100:+0.0;-0.0}%) | {a1,6:0.000} | {a2,6:0.000} | {a0 + a1 + a2,7:0.000}");
            }
        }
        Finish($"fails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'\nDONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Finish("\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
