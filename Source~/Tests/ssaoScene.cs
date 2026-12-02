// SSAO 프리패스 (2026-11-27): hizScene.cs 와 같은 실제 장면에서 모드 0 = 프리패스 끔 / 1 = 켬 (깊이 제한) / 2 = 켬 (깊이 제한 없음), HiZ 켬.
// 그림: 1 vs 0 은 SSAO 가 meshlet 에 적용되어 다르다 (차이 px 만), 2 vs 1 은 같아야 한다 (깊이 제한이 결과를 바꾸지 않음 → 아니면 failures).
// 그림은 SSAO 가 meshlet 에 적용되므로 다르다 (차이 px 만 기록). 원본 설명:
// HiZ 오클루전 (2026-11-27): 실제 장면 통계 / 그림 / 시간 (PLAY mode, run in background). lodScene.cs (M8-3) 와 같은 장면 + 벽 장면.
// 장면 A (O = (4000, 300, 4000), lodScene 과 같은 시드): 벚나무 Indirect ~1.4만 + 바위 Indirect 250 + Gate 렌더러 ~110 (배칭), 1.3 km 바닥.
// 장면 B (O2 = (8000, 200, 8000), hizImage.cs 와 같음): 벽 (60 × 12 m) 뒤 벚나무 900 + 바위 120 + Gate 12.
// 시점: V1 숲 속 (눈높이), V2 마을 길 (눈높이), V3 항공 (200 m), W1 벽 정면, W2 벽 옆. 1920×1080, LOD Auto τ 1, Lit + 그림자.
// 1) 통계 + 그림 (테스트 카메라만 켬, 매 프레임 렌더): 시점 × HiZ 끔 / 켬 마다 10 프레임 뒤 GPU 통계 + Lit 이미지 → 끔 vs 켬 픽셀 비교.
// 2) 시간 (카메라 끔, 동기 cam.Render + GPU 대기): 시점 × HiZ 끔 / 켬, 라운드마다 순서를 돌려 kRounds 번 → 중앙값 ms/render.
// Result -> %TEMP%/hms-hizscene/result.txt + PNG
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-ssaoscene") + "/";
Directory.CreateDirectory(outDir);
string resultPath = outDir + "result.txt";
File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
bool hizWas = MeshletHiZ.enabled;
ulong fails0 = MeshShaderNative.failCount;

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

Vector3 O = new Vector3(4000f, 300f, 4000f), O2 = new Vector3(8000f, 200f, 8000f);
const int W = 1920, H = 1080, kRounds = 4, kN = 4;
var views = new (string name, Vector3 pos, Vector3 look)[]
{
    ("V1 forest", O + new Vector3(-350f, 1.7f, -250f), O + new Vector3(-350f + 100f, 0f, -250f + 35f)),
    ("V2 village", O + new Vector3(-95f, 1.7f, 0f), O + new Vector3(100f, -1.5f, 0f)),
    ("V3 aerial", O + new Vector3(-700f, 200f, -700f), O),
    ("W1 wall", O2 + new Vector3(0f, 1.7f, 0f), O2 + new Vector3(0f, 3f, 100f)),
    ("W2 wall side", O2 + new Vector3(45f, 4f, 20f), O2 + new Vector3(0f, 2f, 130f)),
};
// lodScene 의 NearView 는 장면 A 의 시점 3 개 기준 (같은 나무 배치를 만들기 위해)
var sceneAViews = new[] { new Vector3(-350f, 1.7f, -250f), new Vector3(-95f, 1.7f, 0f), new Vector3(-700f, 200f, -700f) };

var treeAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
var rockAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Cliff_02_LOD0_Meshlets_LOD.asset");
var all = new List<MeshletRenderer>();
MeshletRenderer MakeRenderer(string name, MeshletAsset asset, Vector3 pos, Quaternion rot, Vector3 scale)
{
    var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.SetPositionAndRotation(pos, rot);
    go.transform.localScale = scale;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = true;
    r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
    r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.shadowProxyCaster = true;
    r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
    r.SyncSubmeshVisibility();
    all.Add(r);
    return r;
}

Camera cam = null;
RenderTexture rt = null;
Texture2D tex = null;
int failures = 0;
try
{
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f, 1f));
    temps.Add(groundMat);
    GameObject Prim(PrimitiveType t, Vector3 pos, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(t);
        go.hideFlags = HideFlags.DontSave;
        temps.Add(go);
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.position = pos;
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        return go;
    }
    Prim(PrimitiveType.Plane, O, Vector3.one * 130f);

    // ---- 장면 A (lodScene.cs 와 같은 순서 / 시드) ----
    var rng = new System.Random(2027);
    float Rand() => (float)rng.NextDouble();
    bool NearView(Vector3 p, float d) { foreach (var v in sceneAViews) if (new Vector2(p.x - v.x, p.z - v.z).magnitude < d) return true; return false; }
    var trees = new List<Matrix4x4>();
    for (float x = -600f; x < 600f; x += 10f)
    for (float z = -600f; z < 600f; z += 10f)
    {
        var p = new Vector3(x + (Rand() - 0.5f) * 8f, 0f, z + (Rand() - 0.5f) * 8f);
        if (new Vector2(p.x, p.z).magnitude < 115f || NearView(p, 4f)) continue;
        float s = 0.8f + 0.5f * Rand();
        trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * s));
    }
    var forest = MakeRenderer("HMS_HiZScene_Forest", treeAsset, O, Quaternion.identity, Vector3.one);
    forest.instancing = MeshletInstancingMode.Indirect;
    forest.SetInstances(trees, false);
    var rocks = new List<Matrix4x4>();
    while (rocks.Count < 250)
    {
        var p = new Vector3((Rand() - 0.5f) * 1180f, -2f, (Rand() - 0.5f) * 1180f);
        if (new Vector2(p.x, p.z).magnitude < 125f || NearView(p, 25f)) continue;
        rocks.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.6f + 0.8f * Rand())));
    }
    var rockR = MakeRenderer("HMS_HiZScene_Rocks", rockAsset, O, Quaternion.identity, Vector3.one);
    rockR.instancing = MeshletInstancingMode.Indirect;
    rockR.SetInstances(rocks, false);
    int gates = 0;
    for (int i = -6; i <= 6; i++)
    for (int j = -6; j <= 6; j++)
    {
        float x = i * 15f, z = j * 15f;
        if (new Vector2(x, z).magnitude > 100f || Mathf.Abs(x) < 9f || Mathf.Abs(z) < 9f) continue;
        var rot = Quaternion.Euler(0f, 90f * rng.Next(4) + (Rand() - 0.5f) * 10f, 0f);
        float s = 0.01f * (0.9f + 0.2f * Rand());
        MakeRenderer($"HMS_HiZScene_Gate_{gates++}", gateAsset, O + new Vector3(x, 0f, z), rot, new Vector3(s, s, s));
    }

    // ---- 장면 B (hizImage.cs 와 같음) ----
    Prim(PrimitiveType.Plane, O2, Vector3.one * 40f);
    Prim(PrimitiveType.Cube, O2 + new Vector3(0f, 6f, 40f), new Vector3(60f, 12f, 1f));
    var rng2 = new System.Random(7);
    float Rand2() => (float)rng2.NextDouble();
    var trees2 = new List<Matrix4x4>();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
            trees2.Add(Matrix4x4.TRS(new Vector3(-90f + 6f * i + (Rand2() - 0.5f) * 3f, 0f, 50f + 6f * j + (Rand2() - 0.5f) * 3f),
                Quaternion.Euler(0f, Rand2() * 360f, 0f), Vector3.one * (0.7f + 0.5f * Rand2())));
    var forest2 = MakeRenderer("HMS_HiZScene_WallForest", treeAsset, O2, Quaternion.identity, Vector3.one);
    forest2.instancing = MeshletInstancingMode.Indirect;
    forest2.SetInstances(trees2, false);
    var rocks2 = new List<Matrix4x4>();
    for (int i = 0; i < 120; i++)
        rocks2.Add(Matrix4x4.TRS(new Vector3((Rand2() - 0.5f) * 200f, -1f, 45f + Rand2() * 200f), Quaternion.Euler(0f, Rand2() * 360f, 0f), Vector3.one * (0.3f + 0.4f * Rand2())));
    var rockR2 = MakeRenderer("HMS_HiZScene_WallRocks", rockAsset, O2, Quaternion.identity, Vector3.one);
    rockR2.instancing = MeshletInstancingMode.Indirect;
    rockR2.SetInstances(rocks2, false);
    for (int i = 0; i < 12; i++)
    {
        float s = 0.01f * (0.9f + 0.2f * Rand2());
        MakeRenderer("HMS_HiZScene_WallGate_" + i, gateAsset, O2 + new Vector3(-40f + 7f * i, 0f, 60f + 8f * (i % 4)), Quaternion.Euler(0f, 90f * (i % 4), 0f), new Vector3(s, s, s));
    }
    foreach (var r in all) r.gameObject.SetActive(true);
    log.AppendLine($"scene A: trees {trees.Count}, rocks {rocks.Count}, gates {gates} renderers | scene B: trees {trees2.Count}, rocks {rocks2.Count}, gates 12");

    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_HiZSceneCam") { hideFlags = HideFlags.DontSave };
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Add(camGo);
    temps.Insert(0, rt);
    tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
}
catch (Exception e)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    File.WriteAllText(resultPath, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

void SetView(int v)
{
    cam.transform.position = views[v].pos;
    cam.transform.LookAt(views[v].look);
}
string StatsText(out MeshletGpuStats t)
{
    t = new MeshletGpuStats();
    var sb = new StringBuilder();
    foreach (var r in all)
    {
        if (r.batchStatus.StartsWith("그룹 멤버")) continue; // 멤버는 리더(그룹 합) 통계를 보여 줄 뿐
        var x = r.lastStats;
        if (!x.valid || x.frame < Time.frameCount - 5) continue; // 이 시점에서 그리지 않은 렌더러 (프러스텀 밖 → 색 패스 없음, 통계는 예전 값)
        t.tested += x.tested; t.frustumCulled += x.frustumCulled; t.coneCulled += x.coneCulled; t.drawn += x.drawn;
        t.triangles += x.triangles; t.vertices += x.vertices; t.instancesTested += x.instancesTested; t.instancesCulled += x.instancesCulled;
        t.instancesOccluded += x.instancesOccluded; t.instancesRecovered += x.instancesRecovered; t.meshletsOccluded += x.meshletsOccluded;
        if ((r.instancing != MeshletInstancingMode.Off || r.batchStatus.StartsWith("그룹 리더")) && x.instancesTested - x.instancesCulled > 0)
            sb.Append($" [{r.name.Replace("HMS_HiZScene_", "")}: inst {x.instancesTested - x.instancesCulled}/{x.instancesTested} (occl {x.instancesOccluded}, rec {x.instancesRecovered}) meshlets {x.drawn} tris {x.triangles:N0}]");
    }
    return sb.ToString();
}
Color32[] Grab()
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
    return tex.GetPixels32();
}
string Diff(Color32[] a, Color32[] b)
{
    int n = 0, max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int d = Mathf.Max(Mathf.Abs(a[i].r - b[i].r), Mathf.Max(Mathf.Abs(a[i].g - b[i].g), Mathf.Abs(a[i].b - b[i].b)));
        if (d > 0) { n++; max = Mathf.Max(max, d); }
    }
    return n == 0 ? "IDENTICAL" : $"{n} px differ (max {max})";
}

var statSteps = new List<(int v, int hiz)>();
for (int v = 0; v < views.Length; v++) { statSteps.Add((v, 0)); statSteps.Add((v, 1)); statSteps.Add((v, 2)); }
var timeConfigs = new List<(int v, int hiz)>(statSteps);
string[] modeNames = { "off", "on", "on_nolimit" };
var onImage = new Dictionary<int, Color32[]>();
var times = new Dictionary<int, List<double>>();
var offImage = new Dictionary<int, Color32[]>();
var offStats = new Dictionary<int, MeshletGpuStats>();

int step = -1, frames = 0, lastFrame = Time.frameCount, timeIndex = -1;
void Finish(string extra)
{
    MeshletHiZ.enabled = hizWas;
    MeshletSsao.enabled = true;
    MeshletSsao.limitDepth = true;
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    File.WriteAllText(resultPath, log + extra);
}
double Median(List<double> l) { var s = l.OrderBy(x => x).ToList(); return s.Count % 2 == 1 ? s[s.Count / 2] : 0.5 * (s[s.Count / 2 - 1] + s[s.Count / 2]); }
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (timeIndex < 0)
        {
            if (step >= 0 && frames < 10) return;
            if (step >= 0)
            {
                var s = statSteps[step];
                string detail = StatsText(out var st);
                AsyncGPUReadback.Request(rt).WaitForCompletion();
                var px = Grab();
                File.WriteAllBytes(outDir + $"{views[s.v].name.Split(' ')[0]}_ssao_{modeNames[s.hiz]}.png", tex.EncodeToPNG());
                uint hizCulled = st.instancesOccluded - Math.Min(st.instancesOccluded, st.instancesRecovered);
                log.AppendLine($"{views[s.v].name} SSAO prepass {modeNames[s.hiz]}: instances drawn {st.instancesTested - st.instancesCulled:N0}/{st.instancesTested:N0} " +
                               $"(HiZ culled {hizCulled:N0}: 1st-pass deferred {st.instancesOccluded:N0}, recovered {st.instancesRecovered:N0}), meshlets drawn {st.drawn:N0} " +
                               $"(tested {st.tested:N0}, HiZ meshlet culled {st.meshletsOccluded:N0}), triangles {st.triangles:N0} |{detail}");
                if (s.hiz == 0)
                {
                    offImage[s.v] = px;
                    offStats[s.v] = st;
                }
                else if (s.hiz == 2)
                {
                    string d2 = Diff(onImage[s.v], px);
                    if (d2 != "IDENTICAL") failures++;
                    log.AppendLine($"   image ON (depth limit) vs ON (no limit): {d2}");
                }
                else
                {
                    onImage[s.v] = px;
                    string d = Diff(offImage[s.v], px);
                    var o = offStats[s.v];
                    log.AppendLine($"   image OFF vs ON: {d} | triangles {o.triangles:N0} → {st.triangles:N0} ({100.0 * st.triangles / Math.Max(1u, o.triangles):0.0}%), " +
                                   $"meshlets {o.drawn:N0} → {st.drawn:N0}, instances {o.instancesTested - o.instancesCulled:N0} → {st.instancesTested - st.instancesCulled:N0}");
                }
            }
            step++;
            frames = 0;
            if (step < statSteps.Count)
            {
                var s = statSteps[step];
                SetView(s.v);
                MeshletSsao.enabled = s.hiz != 0;
                MeshletSsao.limitDepth = s.hiz != 2;
                return;
            }
            cam.enabled = false;
            timeIndex = 0;
            log.AppendLine($"fails after stats +{MeshShaderNative.failCount - fails0}");
            return;
        }
        int total = kRounds * timeConfigs.Count;
        if (timeIndex >= total)
        {
            EditorApplication.update -= tick;
            log.AppendLine($"\ntiming (median of {kRounds} rounds, {kN} renders each, ms/render, synchronous cam.Render + GPU wait, LOD Auto τ 1, shadows on):");
            for (int v = 0; v < views.Length; v++)
            {
                double off = Median(times[timeConfigs.FindIndex(c => c.v == v && c.hiz == 0)]), on = Median(times[timeConfigs.FindIndex(c => c.v == v && c.hiz == 1)]);
                double onAll = Median(times[timeConfigs.FindIndex(c => c.v == v && c.hiz == 2)]);
                log.AppendLine($"  {views[v].name}: SSAO prepass off {off:0.00} ms | on {on:0.00} ms ({100.0 * (on - off) / off:+0.0;-0.0}%) | on, no depth limit {onAll:0.00} ms ({100.0 * (onAll - off) / off:+0.0;-0.0}%)");
                for (int ci2 = 0; ci2 < timeConfigs.Count; ci2++)
                    if (timeConfigs[ci2].v == v)
                        log.AppendLine($"     raw {modeNames[timeConfigs[ci2].hiz]}: {string.Join(" ", times[ci2].Select(x => x.ToString("0.00")))}");
            }
            Finish($"failures {failures}\nfails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'\nDONE");
            return;
        }
        int round = timeIndex / timeConfigs.Count, k = timeIndex % timeConfigs.Count;
        int ci = (k + round * 3) % timeConfigs.Count;
        var cfg = timeConfigs[ci];
        SetView(cfg.v);
        MeshletSsao.enabled = cfg.hiz != 0;
        MeshletSsao.limitDepth = cfg.hiz != 2;
        cam.Render(); cam.Render(); // 설정 반영 + 워밍 (HiZ: 이전 프레임 HiZ 확보)
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; i++) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        double ms = sw.Elapsed.TotalMilliseconds / kN;
        if (!times.TryGetValue(ci, out var list)) times[ci] = list = new List<double>();
        list.Add(ms);
        timeIndex++;
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Finish("\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return $"started: {all.Count} renderers";
