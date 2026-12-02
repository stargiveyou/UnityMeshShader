// 레이트레이싱 그림자 비용 (unity script eval, EDIT mode, 2026-11-28). 임시 오브젝트만 쓴다.
// 장면: 숲 (CherryTree LOD 1.4 만 그루, Indirect, Lit, 그림자 켬, 지면 = URP Lit 평면) 항공 / 숲 속 / 수관, Gate 1 만 격자.
// 같은 세션에서 번갈아 (라운드마다 순서 돌림) 중앙값 ms/render:
//   섀도맵      = rayTracing 끔 (지금까지의 경로: 섀도 패스 + SSAO 프리패스 (깊이 제한) + 색 패스)
//   레이트레이싱 = rayTracing 켬 (섀도 패스는 그대로 — URP 수신자용, + 깊이 제한 없는 프리패스 + 그림자 레이 패스)
// Result -> %TEMP%/hms-rt/shadow_perf.txt, 이미지 Captures/2026-11-28_rt-shadows/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;

var sb = new StringBuilder();
string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-rt");
System.IO.Directory.CreateDirectory(outDir);
string outFile = System.IO.Path.Combine(outDir, "shadow_perf.txt");
string capDir = "Captures/2026-11-28_rt-shadows";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1920, H = 1080, kRounds = 5, kN = 4;
// 2026-11-30: 소프트 섀도가 기본이 되어 이 테스트는 하드 섀도 (lightAngularDiameter 0), URP 수신자 끔으로 고정한다 (11-28 측정과 같은 조건).
float angleWas = MeshletRayTracing.lightAngularDiameter;
bool receiversWas = MeshletRayTracing.sceneReceivers;
MeshletRayTracing.lightAngularDiameter = 0f;
MeshletRayTracing.sceneReceivers = false;
try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f; cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    double Measure()
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    void SavePng(string name)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        System.IO.File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }
    List<Material> FindMaterials(Mesh mesh)
    {
        var list = new List<Material>();
        var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
        if (model == null) return list;
        foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
            if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
        return list;
    }
    MeshletRenderer Make(string name, string assetName, Vector3 pos, List<Material> mats)
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"Assets/_HuskyWork/MeshShader/Meshlets/LOD/{assetName}_LOD.asset");
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = pos;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = mats ?? FindMaterials(a.sourceMesh); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.debugMode = MeshletDebugMode.Lit; r.instancing = MeshletInstancingMode.Indirect; r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.SyncSubmeshVisibility();
        return r;
    }
    void Run(string title, MeshletRenderer r, (string name, Vector3 pos, Vector3 look)[] views, string png)
    {
        foreach (var v in views)
        {
            camGo.transform.position = v.pos; camGo.transform.LookAt(v.look);
            var res = new[] { new List<double>(), new List<double>() };
            for (int c = 0; c < 2; c++) { r.rayTracing = c == 1; cam.Render(); cam.Render(); }
            for (int round = 0; round < kRounds; round++)
                for (int k = 0; k < 2; k++)
                {
                    int c = (k + round) % 2;
                    r.rayTracing = c == 1;
                    res[c].Add(Measure());
                }
            r.rayTracing = true; cam.Render();
            string rtStatus = MeshletRayTracing.status;
            double sync = MeshletRayTracing.lastSyncMilliseconds;
            Log($"{title} {v.name}: 섀도맵 {Median(res[0]):0.00} ms | 레이트레이싱 {Median(res[1]):0.00} ms ({Median(res[1]) - Median(res[0]):+0.00;-0.00}) | 동기화 {sync:0.00} ms\n   {rtStatus}\n   raw: {string.Join(" ", res[0].Select(x => x.ToString("0.00")))} / {string.Join(" ", res[1].Select(x => x.ToString("0.00")))}");
            if (png != null)
            {
                r.rayTracing = false; SavePng($"{png}_{v.name}_shadowmap.png");
                r.rayTracing = true; SavePng($"{png}_{v.name}_raytraced.png");
            }
        }
        r.rayTracing = false;
        r.gameObject.SetActive(false);
    }

    // ---- 숲 ----
    {
        Vector3 O = new Vector3(4000f, 300f, 4000f);
        var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
        groundMat.SetColor("_BaseColor", new Color(0.42f, 0.4f, 0.36f));
        temps.Add(groundMat);
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.position = O; ground.transform.localScale = Vector3.one * 130f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include).FirstOrDefault(x => x.asset != null && x.asset.name.Contains("CherryTree") && x.materials.Count > 3 && (x.gameObject.hideFlags & HideFlags.DontSave) == 0);
        var forest = Make("HMS_RtPerfForest", "CherryTree_01_LOD0_Meshlets", O, sceneTree ? sceneTree.materials.ToList() : null);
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
        forest.gameObject.SetActive(true);
        var sw = Stopwatch.StartNew();
        forest.rayTracing = true;
        camGo.transform.position = O + new Vector3(-700f, 200f, -700f); camGo.transform.LookAt(O);
        cam.Render();
        Log($"숲: 나무 {trees.Count}, 첫 렌더 (가속 구조에 넣기 + BLAS 빌드) {sw.Elapsed.TotalMilliseconds:0} ms, 동기화 {MeshletRayTracing.lastSyncMilliseconds:0.0} ms (다시 넣음 {MeshletRayTracing.lastRebuiltCasters})");
        Run("숲", forest, new[]
        {
            ("aerial", O + new Vector3(-700f, 200f, -700f), O),
            ("ground", O + new Vector3(-350f, 1.7f, -250f), O + new Vector3(-250f, 0f, -215f)),
            ("canopy", O + new Vector3(-350f, 7f, -250f), O + new Vector3(-250f, 4f, -215f)),
        }, "perf_forest");
        ground.SetActive(false);
    }
    // ---- Gate 1 만 격자 ----
    {
        var gate = Make("HMS_RtPerfGate", "Gate_400_01_LOD0_Meshlets", new Vector3(8000f, 300f, 8000f), null);
        float R = gate.asset.localBounds.extents.magnitude;
        float scale = 6f / R;
        gate.transform.localScale = Vector3.one * scale;
        gate.instanceSource = MeshletInstanceSource.Grid; gate.gridCount = new Vector3Int(100, 1, 100); gate.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
        gate.gridJitter = 0.2f; gate.gridRandomYaw = 180f; gate.gridScaleRange = new Vector2(0.8f, 1.2f); gate.gridSeed = 3;
        gate.gameObject.SetActive(true);
        Vector3 basePos = gate.transform.position;
        cam.farClipPlane = 3000f;
        Run("Gate 1 만", gate, new[] { ("across", basePos + new Vector3(-6f * 110f, 6f * 1.5f, 0f), basePos + new Vector3(6f * 200f, 6f * -2f, 0f)) }, "perf_gate");
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.lightAngularDiameter = angleWas;
    MeshletRayTracing.sceneReceivers = receiversWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();
