// 레이트레이싱 그림자 비용 분해 (unity script eval, EDIT mode, 2026-11-28): 숲 (CherryTree 1.4 만 그루) 항공 시점.
// MeshletRayTracing 의 진단 스위치 (리플렉션) 로 가속 구조 빌드 / 레이 디스패치를 따로 끈다.
//   A 섀도맵 (rayTracing 끔)      B 프리패스만 (빌드 · 디스패치 생략)      C + 빌드      D + 디스패치 (빌드 생략)      E 전부
// Result -> %TEMP%/hms-rt/shadow_breakdown.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Diagnostics;

var sb = new StringBuilder();
string outFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-rt", "shadow_breakdown.txt");
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1920, H = 1080, kRounds = 4, kN = 4;
var fBuild = typeof(MeshletRayTracing).GetField("s_DebugSkipBuild", BindingFlags.NonPublic | BindingFlags.Static);
var fDispatch = typeof(MeshletRayTracing).GetField("s_DebugSkipDispatch", BindingFlags.NonPublic | BindingFlags.Static);
var fOpaque = typeof(MeshletRayTracing).GetField("s_DebugForceOpaque", BindingFlags.NonPublic | BindingFlags.Static);
var fAlways = typeof(MeshletRayTracing).GetField("s_DebugAlwaysBuild", BindingFlags.NonPublic | BindingFlags.Static);
bool includeWas = MeshletRayTracing.includeSceneRenderers;
// 2026-11-30: 소프트 섀도가 기본이 되어 이 테스트는 하드 섀도 (lightAngularDiameter 0), URP 수신자 끔으로 고정한다 (11-28 측정과 같은 조건).
float angleWas = MeshletRayTracing.lightAngularDiameter;
bool receiversWas = MeshletRayTracing.sceneReceivers;
MeshletRayTracing.lightAngularDiameter = 0f;
MeshletRayTracing.sceneReceivers = false;
try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtBreakCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f; cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    double Measure()
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }

    Vector3 O = new Vector3(4000f, 300f, 4000f);
    var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include).FirstOrDefault(x => x.asset != null && x.asset.name.Contains("CherryTree") && x.materials.Count > 3 && (x.gameObject.hideFlags & HideFlags.DontSave) == 0);
    var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var go = new GameObject("HMS_RtBreakForest") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false); go.transform.position = O;
    var forest = go.AddComponent<MeshletRenderer>();
    forest.asset = a; forest.materials = sceneTree.materials.ToList(); forest.renderInSceneView = false; forest.collectStats = false; forest.motionVectors = MeshletMotionVectorMode.Off;
    forest.debugMode = MeshletDebugMode.Lit; forest.instancing = MeshletInstancingMode.Indirect; forest.lodMode = MeshletLodMode.Auto; forest.SyncSubmeshVisibility();
    var rng = new System.Random(2027);
    var trees = new List<Matrix4x4>();
    for (float x = -600f; x < 600f; x += 10f)
        for (float z = -600f; z < 600f; z += 10f)
        {
            var p = new Vector3(x + ((float)rng.NextDouble() - 0.5f) * 8f, 0f, z + ((float)rng.NextDouble() - 0.5f) * 8f);
            float s = 0.8f + 0.5f * (float)rng.NextDouble();
            if (new Vector2(p.x, p.z).magnitude < 115f) continue;
            trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f), Vector3.one * s));
        }
    forest.SetInstances(trees, false);
    go.SetActive(true);
    camGo.transform.position = O + new Vector3(-700f, 200f, -700f); camGo.transform.LookAt(O);

    foreach (bool include in new[] { true, false })
    {
        MeshletRayTracing.includeSceneRenderers = include;
        var configs = new (string name, bool rtOn, bool skipBuild, bool skipDispatch, bool opaque, bool always)[]
        {
            ("A 섀도맵", false, false, false, false, false),
            ("B 프리패스만", true, true, true, false, false),
            ("C 프리패스 + 빌드", true, false, true, false, true),
            ("D 프리패스 + 레이 (빌드 생략)", true, true, false, false, false),
            ("D2 프리패스 + 레이 (알파 테스트 생략)", true, true, false, true, false),
            ("E 전부 (기본 동작)", true, false, false, false, false),
        };
        void Apply(int c)
        {
            forest.rayTracing = configs[c].rtOn;
            fBuild.SetValue(null, configs[c].skipBuild);
            fDispatch.SetValue(null, configs[c].skipDispatch);
            fOpaque.SetValue(null, configs[c].opaque);
            fAlways.SetValue(null, configs[c].always);
        }
        // 가속 구조를 먼저 완전히 빌드해 둔다 (BLAS 압축까지)
        Apply(5);
        for (int i = 0; i < 24; i++) cam.Render();
        var res = configs.Select(_ => new List<double>()).ToArray();
        for (int round = 0; round < kRounds; round++)
            for (int k = 0; k < configs.Length; k++)
            {
                int c = (k + round) % configs.Length;
                Apply(c);
                res[c].Add(Measure());
            }
        Apply(5); cam.Render();
        MeshletRayTracing.RefreshStats(); cam.Render();
        Log($"includeSceneRenderers = {include} ({MeshletRayTracing.status}), 동기화 {MeshletRayTracing.lastSyncMilliseconds:0.00} ms (변환 갱신 {MeshletRayTracing.lastUpdatedCasters}, 다시 넣음 {MeshletRayTracing.lastRebuiltCasters})");
        for (int c = 0; c < configs.Length; c++)
            Log($"   {configs[c].name}: {Median(res[c]):0.00} ms   ({string.Join(" ", res[c].Select(x => x.ToString("0.00")))})");
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    fBuild.SetValue(null, false); fDispatch.SetValue(null, false); fOpaque.SetValue(null, false); fAlways.SetValue(null, false);
    MeshletRayTracing.includeSceneRenderers = includeWas;
    MeshletRayTracing.lightAngularDiameter = angleWas;
    MeshletRayTracing.sceneReceivers = receiversWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log("DONE");
return sb.ToString();
