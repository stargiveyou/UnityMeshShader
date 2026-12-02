// M8-3: 그림자 패스 GPU 시간 LOD Off vs Auto (unity script eval, EDIT mode). shadowPerf.cs (M3-1 V6) 와 같은 장면에 LOD Gate 에셋:
// 반지름 6 m Gate 100×100 격자 (13 m 간격, 1.3 km), URP Lit 바닥 (URP 캐스터), 카메라는 격자 가장자리 4 m 높이에서 가로질러 봄.
// Direct / Indirect × LOD Off / Auto (τ 1 px) × meshlet 그림자 Off / On, + URP 만 (meshlet 렌더러 끔). 라운드마다 순서를 돌려 같은 세션에서
// 번갈아 측정 (동기 cam.Render N 회 + GPU 대기 → ms/render). On − Off = meshlet 그림자 패스 (캐스케이드 4개).
// 섀도 거리: 파이프라인 값 (50 m) 과 150 m (URP 에셋 shadowDistance 를 잠시 바꾸고 finally 에서 되돌림).
// Result -> %TEMP%/hms-shadows/lodperf.txt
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
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
float R0 = asset.localBounds.extents.magnitude;
float scale = 6f / R0;
Vector3 origin = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
const int kRounds = 5, kN = 6;
var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
float shadowDistanceWas = urp.shadowDistance;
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

    var camGo = new GameObject("HMS_LodShadowPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.nearClipPlane = 0.1f; cam.farClipPlane = 2000f; cam.fieldOfView = 50f; cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    float half = 50f * 13.2f;
    camGo.transform.position = origin + new Vector3(-half - 5f, 4f, 0f);
    camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.05f);

    var go = new GameObject("HMS_LodShadowPerf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    go.transform.localScale = Vector3.one * scale;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId; r.instanceSource = MeshletInstanceSource.Grid;
    r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R0 * 2.2f, R0, R0 * 2.2f);
    r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3;
    go.SetActive(true);

    double Measure()
    {
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }

    foreach (float dist in new[] { shadowDistanceWas, 150f })
    {
        urp.shadowDistance = dist;
        var configs = new List<(string key, MeshletInstancingMode mode, MeshletLodMode lod, ShadowCastingMode sc, bool active)>
        {
            ("URP only", MeshletInstancingMode.Direct, MeshletLodMode.Off, ShadowCastingMode.Off, false),
        };
        foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
            foreach (var lod in new[] { MeshletLodMode.Off, MeshletLodMode.Auto })
                foreach (var sc in new[] { ShadowCastingMode.Off, ShadowCastingMode.On })
                    configs.Add(($"{mode,-8} LOD {lod,-4} shadows {sc,-3}", mode, lod, sc, true));
        foreach (var c in configs) { go.SetActive(c.active); r.instancing = c.mode; r.lodMode = c.lod; r.shadowCasting = c.sc; r.MarkInstancesDirty(false); cam.Render(); cam.Render(); }
        var results = new Dictionary<string, List<double>>();
        for (int round = 0; round < kRounds; ++round)
            for (int k = 0; k < configs.Count; ++k)
            {
                var c = configs[(round * 3 + k) % configs.Count];
                go.SetActive(c.active); r.instancing = c.mode; r.lodMode = c.lod; r.shadowCasting = c.sc; r.MarkInstancesDirty(false);
                double ms = Measure();
                if (!results.TryGetValue(c.key, out var list)) results[c.key] = list = new List<double>();
                list.Add(ms);
            }
        go.SetActive(true);
        sb.AppendLine($"shadow distance {dist} m (cascades {urp.shadowCascadeCount}, {urp.mainLightShadowmapResolution}), instances {r.instanceCount}, shadowStatus '{r.shadowStatus}'");
        foreach (var c in configs)
            sb.AppendLine($"  {c.key}: median {Median(results[c.key]):0.00} ms  [{string.Join(" ", results[c.key].Select(x => x.ToString("0.00")))}]");
        foreach (var mode in new[] { "Direct  ", "Indirect" })
            foreach (var lod in new[] { "Off ", "Auto" })
                sb.AppendLine($"  shadow pass {mode} LOD {lod}: {Median(results[$"{mode} LOD {lod} shadows On "]) - Median(results[$"{mode} LOD {lod} shadows Off"]):0.00} ms");
    }
}
finally
{
    urp.shadowDistance = shadowDistanceWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"shadowDistance restored {urp.shadowDistance}; fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-shadows"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-shadows", "lodperf.txt"), sb.ToString());
return sb.ToString();
