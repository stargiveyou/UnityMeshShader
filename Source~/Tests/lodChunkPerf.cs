// M8-4 계층 컬링 성능 (unity script eval, EDIT mode): MeshletRenderer.lodChunkCulling 끔 (평평한 AS 판정) vs 켬 (청크 컬링 CS).
// 같은 세션에서 번갈아 (라운드마다 순서 돌림), 동기 cam.Render N 회 + GPU 대기 → 중앙값 ms/render.
//   A. 숲 (CherryTree LOD 1.4 만 그루, Indirect, Lit, 그림자 끔) 항공 / 숲 속: URP only / LOD Off / τ 1 / τ 1e6 (가장 거친 컷)
//   B. Gate 1만 격자 (lodPerf 장면, MeshletId): τ 1 / 고정 L0 (모두 레벨 0 — 청크 판정이 아무것도 못 거르는 최악) / LOD Off
//   C. 그림자 패스 (shadowPerf 장면, Gate 1만, 섀도 거리 50 m): 그림자 On − Off
// Result -> %TEMP%/hms-lod/chunk_perf.txt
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
bool chunkWas = MeshletRenderer.lodChunkCulling;
const int kRounds = 4, kN = 4;
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
try
{
    var rt = new RenderTexture(1920, 1080, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_ChunkPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None;
    double Measure()
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]); }
    void Run(string title, (string key, System.Action apply)[] configs)
    {
        var res = new Dictionary<string, List<double>>();
        foreach (var c in configs) { c.apply(); cam.Render(); cam.Render(); }
        for (int round = 0; round < kRounds; round++)
            for (int k = 0; k < configs.Length; k++)
            {
                var c = configs[(k + round) % configs.Length];
                c.apply();
                double ms = Measure();
                if (!res.TryGetValue(c.key, out var l)) res[c.key] = l = new List<double>();
                l.Add(ms);
            }
        sb.AppendLine(title);
        foreach (var c in configs) sb.AppendLine($"  {c.key}: {Median(res[c.key]):0.00} ms [{string.Join(" ", res[c.key].Select(x => x.ToString("0.00")))}]");
    }

    // A. 숲
    Vector3 O = new Vector3(4000f, 300f, 4000f);
    {
        var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
        temps.Add(groundMat);
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.position = O; ground.transform.localScale = Vector3.one * 130f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        acd.renderShadows = false;
        cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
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
        var go = new GameObject("HMS_ChunkPerfForest") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.Lit;
        r.instancing = MeshletInstancingMode.Indirect; r.SetInstances(trees, false); r.SyncSubmeshVisibility();
        go.SetActive(true);
        foreach (var v in new (string name, Vector3 pos, Vector3 look)[] { ("aerial", new Vector3(-700f, 200f, -700f), Vector3.zero), ("forest", new Vector3(-350f, 1.7f, -250f), new Vector3(-250f, 0f, -215f)) })
        {
            camGo.transform.position = O + v.pos; camGo.transform.LookAt(O + v.look);
            Run($"A. forest {v.name} ({trees.Count} trees):", new (string, System.Action)[]
            {
                ("URP only", () => { go.SetActive(false); }),
                ("LOD Off", () => { go.SetActive(true); r.lodMode = MeshletLodMode.Off; }),
                ("τ 1 flat", () => { go.SetActive(true); r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; MeshletRenderer.lodChunkCulling = false; }),
                ("τ 1 chunks", () => { go.SetActive(true); r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; MeshletRenderer.lodChunkCulling = true; }),
                ("τ 1e6 flat", () => { go.SetActive(true); r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1e6f; MeshletRenderer.lodChunkCulling = false; }),
                ("τ 1e6 chunks", () => { go.SetActive(true); r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1e6f; MeshletRenderer.lodChunkCulling = true; }),
            });
        }
        go.SetActive(false);
        ground.SetActive(false);
    }

    // B. Gate 1만 격자 (lodPerf 장면)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float R = asset.localBounds.extents.magnitude;
        Vector3 basePos = new Vector3(8000f, 300f, 8000f);
        cam.nearClipPlane = R * 0.01f; cam.farClipPlane = R * 400f;
        cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
        camGo.transform.position = basePos + new Vector3(-R * 110f, R * 1.5f, 0f);
        camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.02f);
        var go = new GameObject("HMS_ChunkPerfGate") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = basePos;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.MeshletId;
        r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
        r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3;
        r.instancing = MeshletInstancingMode.Indirect; r.SyncSubmeshVisibility();
        go.SetActive(true);
        Run("B. Gate 10k grid (Indirect, MeshletId):", new (string, System.Action)[]
        {
            ("LOD Off", () => { r.lodMode = MeshletLodMode.Off; r.lodForceLevel = -1; }),
            ("τ 1 flat", () => { r.lodMode = MeshletLodMode.Auto; r.lodForceLevel = -1; MeshletRenderer.lodChunkCulling = false; }),
            ("τ 1 chunks", () => { r.lodMode = MeshletLodMode.Auto; r.lodForceLevel = -1; MeshletRenderer.lodChunkCulling = true; }),
            ("force L0 flat", () => { r.lodMode = MeshletLodMode.Auto; r.lodForceLevel = 0; MeshletRenderer.lodChunkCulling = false; }),
            ("force L0 chunks", () => { r.lodMode = MeshletLodMode.Auto; r.lodForceLevel = 0; MeshletRenderer.lodChunkCulling = true; }),
        });
        go.SetActive(false);
    }

    // C. 그림자 패스 (shadowPerf 장면)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float R0 = asset.localBounds.extents.magnitude;
        Vector3 origin = new Vector3(4000f, 300f, 4000f);
        var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
        temps.Add(groundMat);
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.position = origin; ground.transform.localScale = Vector3.one * 140f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        acd.renderShadows = true;
        cam.nearClipPlane = 0.1f; cam.farClipPlane = 2000f; cam.fieldOfView = 50f;
        float half = 50f * 13.2f;
        camGo.transform.position = origin + new Vector3(-half - 5f, 4f, 0f);
        camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.05f);
        var go = new GameObject("HMS_ChunkPerfShadow") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = origin; go.transform.localScale = Vector3.one * (6f / R0);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.MeshletId;
        r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R0 * 2.2f, R0, R0 * 2.2f);
        r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3;
        r.instancing = MeshletInstancingMode.Indirect; r.lodMode = MeshletLodMode.Auto; r.SyncSubmeshVisibility();
        go.SetActive(true);
        Run("C. shadow pass scene (Gate 10k, τ 1):", new (string, System.Action)[]
        {
            ("Indirect shadows Off flat", () => { r.instancing = MeshletInstancingMode.Indirect; r.shadowCasting = ShadowCastingMode.Off; MeshletRenderer.lodChunkCulling = false; }),
            ("Indirect shadows On flat", () => { r.instancing = MeshletInstancingMode.Indirect; r.shadowCasting = ShadowCastingMode.On; MeshletRenderer.lodChunkCulling = false; }),
            ("Indirect shadows Off chunks", () => { r.instancing = MeshletInstancingMode.Indirect; r.shadowCasting = ShadowCastingMode.Off; MeshletRenderer.lodChunkCulling = true; }),
            ("Indirect shadows On chunks", () => { r.instancing = MeshletInstancingMode.Indirect; r.shadowCasting = ShadowCastingMode.On; MeshletRenderer.lodChunkCulling = true; }),
            ("Direct shadows Off", () => { r.instancing = MeshletInstancingMode.Direct; r.shadowCasting = ShadowCastingMode.Off; }),
            ("Direct shadows On", () => { r.instancing = MeshletInstancingMode.Direct; r.shadowCasting = ShadowCastingMode.On; }),
        });
    }
}
finally
{
    MeshletRenderer.lodChunkCulling = chunkWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "chunk_perf.txt"), sb.ToString());
return sb.ToString();
