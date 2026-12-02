// M8-2: LOD 성능 — 인스턴스 100×100 격자 (Gate / CherryTree LOD 에셋), 카메라가 격자 가장자리에서 가로질러 봄 (가까운 것 ~ 먼 것 섞임).
// lodMode Off (레벨 0) vs Auto (τ = 1 px), Direct / Indirect 를 같은 세션에서 번갈아 측정 (layoutPerfAB.cs 와 같은 방식:
// 동기 cam.Render() N 회 + GPU 대기 → ms/render). 삼각형 수는 통계 켠 별도 렌더 (Off / Auto 각 1회).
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
const int kRounds = 5, kN = 6;
var temps = new List<Object>();
try
{
    var rt = new RenderTexture(1920, 1080, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("HMS_LodPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.fieldOfView = 60f;
    cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;

    foreach (string name in new[] { "Gate_400_01_LOD0_Meshlets_LOD", "CherryTree_01_LOD0_Meshlets_LOD" })
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        float R = asset.localBounds.extents.magnitude;
        Vector3 basePos = new Vector3(8000f, 300f, 8000f);
        cam.nearClipPlane = R * 0.01f;
        cam.farClipPlane = R * 400f;
        camGo.transform.position = basePos + new Vector3(-R * 110f, R * 1.5f, 0f);
        camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.02f);

        var go = new GameObject("HMS_LodPerf") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = basePos;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset;
        r.renderInSceneView = false;
        r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off;
        r.shadowProxyCaster = false;
        r.debugMode = MeshletDebugMode.MeshletId;
        r.instanceSource = MeshletInstanceSource.Grid;
        r.gridCount = new Vector3Int(100, 1, 100);
        r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
        r.gridJitter = 0.2f;
        r.gridRandomYaw = 180f;
        r.gridScaleRange = new Vector2(0.8f, 1.2f);
        r.gridSeed = 3;
        r.SyncSubmeshVisibility();
        go.SetActive(true);

        double Measure()
        {
            cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < kN; ++i)
                cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
            return sw.Elapsed.TotalMilliseconds / kN;
        }

        var results = new Dictionary<string, List<double>>();
        foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
        {
            r.instancing = mode;
            r.MarkInstancesDirty();
            Measure();
            for (int round = 0; round < kRounds; ++round)
                for (int k = 0; k < 2; ++k)
                {
                    var lod = (round + k) % 2 == 0 ? MeshletLodMode.Off : MeshletLodMode.Auto;
                    r.lodMode = lod;
                    double ms = Measure();
                    string key = $"{name} {mode,-8} LOD {lod}";
                    if (!results.TryGetValue(key, out var list)) results[key] = list = new List<double>();
                    list.Add(ms);
                }
        }
        foreach (var kv in results.OrderBy(k => k.Key))
        {
            var v = kv.Value.OrderBy(x => x).ToList();
            sb.AppendLine($"{kv.Key}: median {v[v.Count / 2]:0.00} ms (min {v[0]:0.00}, max {v[v.Count - 1]:0.00})");
        }
        go.SetActive(false);
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
return sb.ToString();
