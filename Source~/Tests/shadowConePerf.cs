// M3-3: light-direction cone culling cost/benefit (derived from shadowPerf.cs, M3-1 V6). shadow caster pass cost (unity script eval, EDIT mode). Gate scaled to radius 6 m, 100x100 grid (13 m spacing,
// 1.3 km field) on a URP Lit ground plane (a URP caster, so URP renders a real 4-cascade shadow map), camera at the grid edge
// 4 m above the ground looking across (shadow distance 50 m covers only the nearby gates).
// Interleaved in one editor session (session-to-session GPU drift ~±0.5 ms): Direct / Indirect x shadowCasting Off / On,
// N synchronous cam.Render() then wait for the GPU -> ms/render. On - Off = meshlet shadow pass (4 cascades).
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
using System.Reflection;

var sb = new StringBuilder();
var fCone = typeof(MeshletRenderer).GetField("s_ShadowLightConeCulling", BindingFlags.Static | BindingFlags.NonPublic);
bool coneWas = (bool)fCone.GetValue(null);
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float R0 = asset.localBounds.extents.magnitude;
float scale = 6f / R0;
Vector3 origin = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
var results = new Dictionary<string, List<double>>();
const int kRounds = 6, kN = 6;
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

    var camGo = new GameObject("HMS_ShadowPerfCam") { hideFlags = HideFlags.DontSave };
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

    var go = new GameObject("HMS_ShadowPerf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    go.transform.localScale = Vector3.one * scale;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset;
    r.renderInSceneView = false;
    r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId;
    r.instanceSource = MeshletInstanceSource.Grid;
    r.gridCount = new Vector3Int(100, 1, 100);
    r.gridSpacing = new Vector3(R0 * 2.2f, R0, R0 * 2.2f);
    r.gridJitter = 0.2f;
    r.gridRandomYaw = 180f;
    r.gridScaleRange = new Vector2(0.8f, 1.2f);
    r.gridSeed = 3;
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

    // warm up every combination once (PSO creation, buffers)
    foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
        foreach (var sc in new[] { ShadowCastingMode.Off, ShadowCastingMode.On })
        {
            r.instancing = mode; r.shadowCasting = sc; r.MarkInstancesDirty(false);
            cam.Render(); cam.Render();
        }
    sb.AppendLine($"instances {r.instanceCount}, effective {r.effectiveInstancing}, shadowStatus '{r.shadowStatus}'");

    var configs = new List<(string key, MeshletInstancingMode mode, ShadowCastingMode sc, bool cone)>
    {
        ("Direct   shadows Off        ", MeshletInstancingMode.Direct, ShadowCastingMode.Off, true),
        ("Direct   shadows On cone OFF", MeshletInstancingMode.Direct, ShadowCastingMode.On, false),
        ("Direct   shadows On cone ON ", MeshletInstancingMode.Direct, ShadowCastingMode.On, true),
        ("Indirect shadows Off        ", MeshletInstancingMode.Indirect, ShadowCastingMode.Off, true),
        ("Indirect shadows On cone OFF", MeshletInstancingMode.Indirect, ShadowCastingMode.On, false),
        ("Indirect shadows On cone ON ", MeshletInstancingMode.Indirect, ShadowCastingMode.On, true),
    };
    for (int round = 0; round < kRounds; ++round)
    {
        for (int k = 0; k < configs.Count; ++k)
        {
            var c = configs[(round + k) % configs.Count];
            r.instancing = c.mode;
            r.shadowCasting = c.sc;
            fCone.SetValue(null, c.cone);
            r.MarkInstancesDirty(false);
            double ms = Measure();
            if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<double>();
            list.Add(ms);
        }
    }
    go.SetActive(true);
}
finally
{
    fCone.SetValue(null, coneWas);
    for (int i = temps.Count - 1; i >= 0; --i) // cameras before their RTs
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
foreach (var kv in results)
    sb.AppendLine($"{kv.Key}: median {Median(kv.Value):0.000} ms/render  [{string.Join(" ", kv.Value.Select(x => x.ToString("0.00")))}]");
double M(string k) => Median(results[k]);
sb.AppendLine($"shadow pass Direct: cone OFF {M("Direct   shadows On cone OFF") - M("Direct   shadows Off        "):0.000} ms, cone ON {M("Direct   shadows On cone ON ") - M("Direct   shadows Off        "):0.000} ms");
sb.AppendLine($"shadow pass Indirect: cone OFF {M("Indirect shadows On cone OFF") - M("Indirect shadows Off        "):0.000} ms, cone ON {M("Indirect shadows On cone ON ") - M("Indirect shadows Off        "):0.000} ms");
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-m33", "conePerf.txt"), sb.ToString());
return sb.ToString();
