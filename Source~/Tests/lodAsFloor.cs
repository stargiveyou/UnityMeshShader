// M8-4 사전 측정: 많은 인스턴스에서 LOD 판정 AS 비용이 얼마나 되는가 (unity script eval, EDIT mode).
// lodScene 의 숲 (CherryTree LOD 1.4 만 그루, Indirect) + 바닥만, 항공 / 숲 속 시점, 1920×1080, Lit, 그림자 끔.
//   URP only / LOD Off / Auto τ 1 / Auto τ 1e6 (가장 거친 말단만 → MS 일이 거의 없음, AS 는 모든 레벨 그대로)
// τ 1e6 - URP only ≈ "AS 가 모든 레벨 meshlet 을 검사하는 바닥 비용" (+ 말단 meshlet 몇 개).
// Result -> %TEMP%/hms-lod/as_floor.txt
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
var temps = new List<Object>();
const int kRounds = 4, kN = 4;
try
{
    Vector3 O = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 130f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
    var rt = new RenderTexture(1920, 1080, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_AsFloorCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var mats = new List<Material>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(asset.sourceMesh));
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true)) if (mf.sharedMesh == asset.sourceMesh) { mats.AddRange(mf.GetComponent<MeshRenderer>().sharedMaterials); break; }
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
    var go = new GameObject("HMS_AsFloorForest") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = O;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
    r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.Lit;
    r.instancing = MeshletInstancingMode.Indirect; r.SetInstances(trees, false); r.SyncSubmeshVisibility();
    go.SetActive(true);

    double Measure()
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    var views = new (string name, Vector3 pos, Vector3 look)[] { ("aerial", new Vector3(-700f, 200f, -700f), Vector3.zero), ("forest", new Vector3(-350f, 1.7f, -250f), new Vector3(-250f, 0f, -215f)) };
    var configs = new (string key, bool on, MeshletLodMode lod, float tau)[]
    {
        ("URP only", false, MeshletLodMode.Off, 1f), ("LOD Off", true, MeshletLodMode.Off, 1f), ("Auto τ 1", true, MeshletLodMode.Auto, 1f), ("Auto τ 1e6 (coarsest)", true, MeshletLodMode.Auto, 1e6f),
    };
    foreach (var v in views)
    {
        camGo.transform.position = O + v.pos; camGo.transform.LookAt(O + v.look);
        var res = new Dictionary<string, List<double>>();
        for (int round = 0; round < kRounds; round++)
            for (int k = 0; k < configs.Length; k++)
            {
                var c = configs[(k + round) % configs.Length];
                go.SetActive(c.on); r.lodMode = c.lod; r.lodPixelError = c.tau;
                double ms = Measure();
                if (!res.TryGetValue(c.key, out var l)) res[c.key] = l = new List<double>();
                l.Add(ms);
            }
        sb.AppendLine($"{v.name} ({trees.Count} trees, {asset.meshletCount} meshlets/tree all levels, {asset.baseMeshletCount} L0):");
        foreach (var c in configs) { var l = res[c.key].OrderBy(x => x).ToList(); sb.AppendLine($"  {c.key}: {0.5 * (l[1] + l[2]):0.00} ms [{string.Join(" ", l.Select(x => x.ToString("0.00")))}]"); }
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount}");
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "as_floor.txt"), sb.ToString());
return sb.ToString();
