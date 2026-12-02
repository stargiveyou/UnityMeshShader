// LOD 크로스페이드 (2026-12-01) 성능 (unity script eval, EDIT mode): 같은 세션에서 번갈아 (라운드마다 순서 돌림),
// 동기 cam.Render N 회 + GPU 대기 → 중앙값 ms/render. 크로스페이드 필드가 없는 예전 C# 에서는 "fade off" 만 잰다 (리플렉션)
// → 예전 DLL 의 결과와 새 DLL 의 fade off 를 비교해 끈 상태의 비용 변화 (페이로드 / 삼각형 속성) 를 본다.
//   A. 숲 (CherryTree LOD 1.4 만 그루, Indirect, Lit, 1080p) 항공 / 숲 속: 그림자 끔, 그림자 켬
//   B. Gate 1만 격자 (Indirect, MeshletId)
// 설정 %TEMP%/hms-lodfade/perf_cfg.txt = "<태그> [폭,폭,...] [구간 위치]". 결과 %TEMP%/hms-lodfade/perf_<태그>.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;

string root = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/";
Directory.CreateDirectory(root);
string[] perfCfg = (File.Exists(root + "perf_cfg.txt") ? File.ReadAllText(root + "perf_cfg.txt").Trim() : "current").Split(' ');
string tag = perfCfg[0]; // "<태그> [폭,폭,...]" — 폭 목록이 없으면 0, 0.5, 1
var sb = new StringBuilder();
sb.AppendLine($"tag={tag} dll={MeshShaderNative.dllName}");
var fFade = typeof(MeshletRenderer).GetField("lodCrossFade");
var fWidth = typeof(MeshletRenderer).GetField("lodCrossFadeWidth");
void SetFade(MeshletRenderer r, float w)
{
    if (fFade == null) return;
    fFade.SetValue(r, w > 0f);
    if (w > 0f) fWidth.SetValue(r, w);
}
float[] widths = fFade == null ? new[] { 0f } : perfCfg.Length > 1
    ? System.Array.ConvertAll(perfCfg[1].Split(','), x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture))
    : new[] { 0f, 0.5f, 1f };
float bandWas = MeshletRenderer.lodCrossFadeBandPosition;
if (perfCfg.Length > 2) MeshletRenderer.lodCrossFadeBandPosition = float.Parse(perfCfg[2], System.Globalization.CultureInfo.InvariantCulture);
sb.AppendLine($"bandPosition={MeshletRenderer.lodCrossFadeBandPosition}");
var temps = new List<Object>();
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
    var camGo = new GameObject("HMS_FadePerfCam") { hideFlags = HideFlags.DontSave };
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
    void Run(string title, List<(string key, System.Action apply)> configs)
    {
        var res = new Dictionary<string, List<double>>();
        foreach (var c in configs) { c.apply(); cam.Render(); cam.Render(); }
        for (int round = 0; round < kRounds; round++)
            for (int k = 0; k < configs.Count; k++)
            {
                var c = configs[(k + round) % configs.Count];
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
        var go = new GameObject("HMS_FadePerfForest") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = O;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.Lit; r.batching = false;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.instancing = MeshletInstancingMode.Indirect; r.SetInstances(trees, false); r.SyncSubmeshVisibility();
        go.SetActive(true);
        foreach (var v in new (string name, Vector3 pos, Vector3 look)[] { ("aerial", new Vector3(-700f, 200f, -700f), Vector3.zero), ("forest", new Vector3(-350f, 1.7f, -250f), new Vector3(-250f, 0f, -215f)) })
        {
            camGo.transform.position = O + v.pos; camGo.transform.LookAt(O + v.look);
            foreach (bool shadows in new[] { false, true })
            {
                var configs = new List<(string, System.Action)>();
                foreach (float w in widths)
                {
                    float ww = w;
                    configs.Add((ww > 0f ? $"fade {ww}" : "fade off", () =>
                    {
                        acd.renderShadows = shadows;
                        r.shadowCasting = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
                        SetFade(r, ww);
                    }));
                }
                Run($"A. forest {v.name} shadows={(shadows ? "on" : "off")} ({trees.Count} trees):", configs);
            }
        }
        go.SetActive(false);
        ground.SetActive(false);
    }

    // B. Gate 1만 격자
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float R = asset.localBounds.extents.magnitude;
        Vector3 basePos = new Vector3(8000f, 300f, 8000f);
        cam.nearClipPlane = R * 0.01f; cam.farClipPlane = R * 400f;
        cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
        acd.renderShadows = false;
        camGo.transform.position = basePos + new Vector3(-R * 110f, R * 1.5f, 0f);
        camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.02f);
        var go = new GameObject("HMS_FadePerfGate") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = basePos;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.MeshletId; r.batching = false;
        r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
        r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.instancing = MeshletInstancingMode.Indirect; r.SyncSubmeshVisibility();
        go.SetActive(true);
        var configs = new List<(string, System.Action)>();
        foreach (float w in widths)
        {
            float ww = w;
            configs.Add((ww > 0f ? $"fade {ww}" : "fade off", () => SetFade(r, ww)));
        }
        Run("B. Gate 10k grid (Indirect, MeshletId):", configs);
        go.SetActive(false);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    MeshletRenderer.lodCrossFadeBandPosition = bandWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + $"perf_{tag}.txt", sb.ToString());
return sb.ToString();
