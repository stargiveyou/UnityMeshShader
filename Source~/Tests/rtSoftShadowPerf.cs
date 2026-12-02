// 레이트레이싱 소프트 섀도 / 디노이즈 / URP 수신자 비용 (unity script eval, EDIT mode, 2026-11-30). 임시 오브젝트만 쓴다.
// 장면: rtShadowPerf.cs 의 숲 (CherryTree LOD 1.4 만 그루, Indirect, Lit, 지면 = URP Lit 평면) 항공 / 숲 속 / 수관, 1920×1080.
// 같은 세션에서 번갈아 (라운드마다 순서 돌림) 중앙값 ms/render:
//   0 섀도맵 (rayTracing 끔)                 1 하드 (각지름 0)
//   2 소프트 0.53° 1 레이, 디노이즈 없음       3 소프트 1 레이 + 디노이즈 (누적 16 + 필터 3)
//   4 = 3 + URP 수신자 (sceneReceivers)       5 소프트 4 레이 + 디노이즈
//   6 = 3 에서 필터 0 (시간 누적만)             7 = 3 에서 모션 벡터 다시 투영 끔 (URP 모션 벡터 패스를 요청하지 않음, 2026-11-30)
// Result -> %TEMP%/hms-rt/soft_perf.txt, 이미지 Captures/2026-11-30_rt-soft-receivers/perf/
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
string outFile = System.IO.Path.Combine(outDir, "soft_perf.txt");
string capDir = "Captures/2026-11-30_rt-soft-receivers/perf";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const int W = 1920, H = 1080, kRounds = 5, kN = 4;
float angleWas = MeshletRayTracing.lightAngularDiameter;
int editSamplesWas = MeshletRayTracing.editModeSamples;
MeshletRayTracing.editModeSamples = 1; // 플레이 모드와 같은 레이 수로 잰다 (편집 모드 최솟값 끔)
int samplesWas = MeshletRayTracing.samplesPerPixel, iterationsWas = MeshletRayTracing.filterIterations;
bool denoiseWas = MeshletRayTracing.denoise, receiversWas = MeshletRayTracing.sceneReceivers, asyncWas = ShaderUtil.allowAsyncCompilation;
try
{
    ShaderUtil.allowAsyncCompilation = false;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Add(rt);
    var camGo = new GameObject("HMS_RtSoftPerfCam") { hideFlags = HideFlags.DontSave };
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
        for (int i = 0; i < 20; i++) cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        System.IO.File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }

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
    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>("Assets/_HuskyWork/MeshShader/Meshlets/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var go = new GameObject("HMS_RtSoftPerfForest") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = O;
    var forest = go.AddComponent<MeshletRenderer>();
    forest.asset = asset;
    if (sceneTree) forest.materials = sceneTree.materials.ToList();
    else
    {
        var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(asset.sourceMesh));
        forest.materials = model.GetComponentsInChildren<MeshFilter>(true).First(mf => mf.sharedMesh == asset.sourceMesh).GetComponent<MeshRenderer>().sharedMaterials.ToList();
    }
    forest.renderInSceneView = false; forest.collectStats = false; forest.motionVectors = MeshletMotionVectorMode.Off;
    forest.debugMode = MeshletDebugMode.Lit; forest.instancing = MeshletInstancingMode.Indirect; forest.lodMode = MeshletLodMode.Auto; forest.lodPixelError = 1f;
    forest.SyncSubmeshVisibility();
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
    Log($"숲: 나무 {trees.Count}, 머티리얼 {(sceneTree ? "씬 나무 (VegetationSSS)" : "FBX 기본")}, dll={MeshShaderNative.dllName}");

    var names = new[] { "섀도맵", "하드", "소프트 1 레이 (디노이즈 없음)", "소프트 1 레이 + 디노이즈", "소프트 + 디노이즈 + URP 수신자", "소프트 4 레이 + 디노이즈", "소프트 1 레이 + 시간 누적만", "소프트 + 디노이즈, 모션 벡터 끔" };
    void Apply(int c)
    {
        forest.rayTracing = c != 0;
        MeshletRayTracing.lightAngularDiameter = c >= 2 ? 0.53f : 0f;
        MeshletRayTracing.samplesPerPixel = c == 5 ? 4 : 1;
        MeshletRayTracing.denoise = c >= 3;
        MeshletRayTracing.filterIterations = c == 6 ? 0 : 3;
        MeshletRayTracing.sceneReceivers = c == 4;
        MeshletRayTracing.motionVectorReprojection = c != 7;
    }
    var views = new (string name, Vector3 pos, Vector3 look)[]
    {
        ("aerial", O + new Vector3(-700f, 200f, -700f), O),
        ("ground", O + new Vector3(-350f, 1.7f, -250f), O + new Vector3(-250f, 0f, -215f)),
        ("canopy", O + new Vector3(-350f, 7f, -250f), O + new Vector3(-250f, 4f, -215f)),
    };
    foreach (var v in views)
    {
        camGo.transform.position = v.pos; camGo.transform.LookAt(v.look);
        int n = names.Length;
        var res = new List<double>[n];
        for (int c = 0; c < n; c++) { res[c] = new List<double>(); Apply(c); cam.Render(); cam.Render(); }
        for (int round = 0; round < kRounds; round++)
            for (int k = 0; k < n; k++)
            {
                int c = (k + round) % n;
                Apply(c);
                res[c].Add(Measure());
            }
        var line = new StringBuilder($"{v.name}:");
        for (int c = 0; c < n; c++)
            line.Append($"\n   {names[c],-28} {Median(res[c]):0.00} ms ({Median(res[c]) - Median(res[0]):+0.00;-0.00} vs 섀도맵, {Median(res[c]) - Median(res[1]):+0.00;-0.00} vs 하드)   raw: {string.Join(" ", res[c].Select(x => x.ToString("0.00")))}");
        Log(line.ToString());
        Apply(1); SavePng($"{v.name}_hard.png");
        Apply(3); SavePng($"{v.name}_soft_denoised.png");
        Apply(4); SavePng($"{v.name}_soft_denoised_receivers.png");
        Log($"   {MeshletRayTracing.modeStatus} | {MeshletRayTracing.sceneReceiverStatus}");
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    MeshletRayTracing.editModeSamples = editSamplesWas;
    MeshletRayTracing.lightAngularDiameter = angleWas; MeshletRayTracing.samplesPerPixel = samplesWas; MeshletRayTracing.denoise = denoiseWas;
    MeshletRayTracing.filterIterations = iterationsWas; MeshletRayTracing.sceneReceivers = receiversWas;
    MeshletRayTracing.motionVectorReprojection = true;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();
