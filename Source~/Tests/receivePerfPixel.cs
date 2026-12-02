// M3-3: shadow receiving PS cost in a PIXEL-bound scene (unity script eval, EDIT mode). receivePerf.cs (M3-2) used the MS-bound
// Gate x 10k scene, where the PS cost was hidden. Here: one Gate scaled up so its roof/walls fill a 2560x1440 RT from close by
// (MS work tiny, ~3.7 M Lit pixels), on a URP Lit ground (URP caster). Lit mode, receive Off vs On with the light's soft shadow
// quality overridden to Hard / Low / Medium / High (UniversalAdditionalLightData, restored). Interleaved rounds, N renders + GPU wait.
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
Light sun = RenderSettings.sun != null ? RenderSettings.sun
    : Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional).OrderByDescending(l => l.intensity).First();
var sunData = sun.GetComponent<UniversalAdditionalLightData>();
if (sunData == null) return "main light has no UniversalAdditionalLightData";
LightShadows shadowsWas = sun.shadows;
SoftShadowQuality qualityWas = sunData.softShadowQuality;
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float R0 = asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
var results = new Dictionary<string, List<double>>();
const int kRounds = 8, kN = 12;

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

int coverage = 0;
try
{
    var rt = new RenderTexture(2560, 1440, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 10f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var go = new GameObject("HMS_ReceivePixelPerf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    float scale = 12f / R0; // 반지름 12 m
    go.transform.localScale = Vector3.one * scale;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset;
    r.materials = FindMaterials(asset.sourceMesh);
    r.renderInSceneView = false;
    r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.Lit;
    go.SetActive(true);

    var camGo = new GameObject("HMS_ReceivePixelPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.nearClipPlane = 0.1f;
    cam.farClipPlane = 200f;
    cam.fieldOfView = 40f;
    cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    acd.renderShadows = true;
    Vector3 center = origin + asset.localBounds.center * scale;
    camGo.transform.position = center + new Vector3(0.3f, 0.6f, -1f).normalized * 13f;
    camGo.transform.LookAt(center + Vector3.up * 2f);

    // 화면 중 meshlet 이 덮는 비율 (MeshletId, 바닥 숨김)
    ground.SetActive(false);
    r.debugMode = MeshletDebugMode.MeshletId;
    cam.Render(); cam.Render();
    {
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply(); RenderTexture.active = prev;
        coverage = tex.GetPixels32().Count(p => p.r != 0 || p.g != 0 || p.b != 0);
        Object.DestroyImmediate(tex);
    }
    ground.SetActive(true);
    r.debugMode = MeshletDebugMode.Lit;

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

    var configs = new List<(string key, bool receive, LightShadows shadows, SoftShadowQuality q)>
    {
        ("receive Off           ", false, LightShadows.Soft, SoftShadowQuality.High),
        ("receive On  Hard      ", true, LightShadows.Hard, SoftShadowQuality.High),
        ("receive On  Soft Low  ", true, LightShadows.Soft, SoftShadowQuality.Low),
        ("receive On  Soft Med  ", true, LightShadows.Soft, SoftShadowQuality.Medium),
        ("receive On  Soft High ", true, LightShadows.Soft, SoftShadowQuality.High),
    };
    foreach (var c in configs) { r.receiveShadows = c.receive; sun.shadows = c.shadows; sunData.softShadowQuality = c.q; cam.Render(); cam.Render(); }
    sb.AppendLine($"meshlet coverage {coverage} px of {rt.width * rt.height} ({100.0 * coverage / (rt.width * rt.height):0.0}%), receive '{r.shadowReceiveStatus}'");
    for (int round = 0; round < kRounds; ++round)
    {
        for (int k = 0; k < configs.Count; ++k)
        {
            var c = configs[(round + k) % configs.Count];
            r.receiveShadows = c.receive;
            sun.shadows = c.shadows;
            sunData.softShadowQuality = c.q;
            double ms = Measure();
            if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<double>();
            list.Add(ms);
        }
    }
}
finally
{
    sun.shadows = shadowsWas;
    sunData.softShadowQuality = qualityWas;
    for (int i = temps.Count - 1; i >= 0; --i) // cameras before their RTs
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
double off = Median(results["receive Off           "]);
foreach (var kv in results)
    sb.AppendLine($"{kv.Key}: median {Median(kv.Value):0.000} ms/render (On - Off {Median(kv.Value) - off:+0.000;-0.000}) [{string.Join(" ", kv.Value.Select(x => x.ToString("0.00")))}]");
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-m33"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-m33", "receivePerfPixel.txt"), sb.ToString());
return sb.ToString();
