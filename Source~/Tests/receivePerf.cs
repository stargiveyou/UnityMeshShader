// M3-2: shadow receiving cost (unity script eval, EDIT mode). Same scene as shadowPerf.cs (M3-1 V6): Gate scaled to radius 6 m,
// 100x100 grid (13 m spacing) on a URP Lit ground plane (URP caster -> real 4-cascade shadow map), camera at the grid edge 4 m
// above the ground looking across. Lit mode (URP materials), Indirect instancing, shadow casting On.
// Interleaved in one editor session: receiveShadows Off / On (+ URP only), N synchronous cam.Render() then wait for the GPU.
// On - Off = PS shadow sampling (cascade select + soft filter, 16 compare taps at High).
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;

var sb = new StringBuilder();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float R0 = asset.localBounds.extents.magnitude;
float scale = 6f / R0;
Vector3 origin = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
var results = new Dictionary<string, List<double>>();
const int kRounds = 6, kN = 6;

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
    {
        if (mf.sharedMesh != mesh) continue;
        var rend = mf.GetComponent<MeshRenderer>();
        if (rend != null) list.AddRange(rend.sharedMaterials);
        break;
    }
    return list;
}

try
{
    var rt = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 140f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var camGo = new GameObject("HMS_ReceivePerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.nearClipPlane = 0.1f;
    cam.farClipPlane = 2000f;
    cam.fieldOfView = 50f;
    cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    acd.renderShadows = true;
    float half = 50f * 13.2f;
    camGo.transform.position = origin + new Vector3(-half - 5f, 4f, 0f);
    camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.05f);

    var go = new GameObject("HMS_ReceivePerf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    go.transform.localScale = Vector3.one * scale;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset;
    r.materials = FindMaterials(asset.sourceMesh);
    r.renderInSceneView = false;
    r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.Lit;
    r.instancing = MeshletInstancingMode.Indirect;
    r.instanceSource = MeshletInstanceSource.Grid;
    r.gridCount = new Vector3Int(100, 1, 100);
    r.gridSpacing = new Vector3(R0 * 2.2f, R0, R0 * 2.2f);
    r.gridJitter = 0.2f;
    r.gridRandomYaw = 180f;
    r.gridScaleRange = new Vector2(0.8f, 1.2f);
    r.gridSeed = 3;
    r.shadowCasting = ShadowCastingMode.On;
    go.SetActive(true);

    double Measure()
    {
        cam.Render(); // warm
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i)
            cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / kN;
    }

    foreach (bool rcv in new[] { false, true }) { r.receiveShadows = rcv; cam.Render(); cam.Render(); }
    sb.AppendLine($"instances {r.instanceCount}, effective {r.effectiveInstancing}, shadow '{r.shadowStatus}', receive '{r.shadowReceiveStatus}'");

    var configs = new List<(string key, bool receive, bool active)>
    {
        ("URP only (meshlet renderer off)", false, false),
        ("Indirect Lit receive Off", false, true),
        ("Indirect Lit receive On ", true, true),
    };
    for (int round = 0; round < kRounds; ++round)
    {
        for (int k = 0; k < configs.Count; ++k)
        {
            var c = configs[(round + k) % configs.Count];
            go.SetActive(c.active);
            r.receiveShadows = c.receive;
            double ms = Measure();
            if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<double>();
            list.Add(ms);
        }
    }
    go.SetActive(true);
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) // cameras before their RTs
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
foreach (var kv in results)
    sb.AppendLine($"{kv.Key}: median {Median(kv.Value):0.000} ms/render  [{string.Join(" ", kv.Value.Select(x => x.ToString("0.00")))}]");
if (results.Count == 3)
    sb.AppendLine($"receive (On - Off): {Median(results["Indirect Lit receive On "]) - Median(results["Indirect Lit receive Off"]):0.000} ms");
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-receive"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-receive", "perf.txt"), sb.ToString());
return sb.ToString();
