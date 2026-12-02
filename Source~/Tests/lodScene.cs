// M8-3: 실제 장면 규모 — 숲 + 마을 + 바위 (PLAY mode, run in background). Docs/CG-DEV-Study/Meshlet/dev-plan-8-lod.md M8-3.
// 장면 (임시 DontSave, 원점 O = (4000, 300, 4000), 1.3 km 바닥 = URP Lit 캐스터):
//   숲   CherryTree_LOD 렌더러 1개 (Indirect 인스턴싱, Matrices) — 10 m 지터 격자, 마을 반경 115 m 제외 (~1.4 만 그루, 스케일 0.8~1.3)
//   바위 Cliff_LOD 렌더러 1개 (Indirect, 250개, 스케일 0.6~1.4, 반쯤 묻힘)
//   마을 Gate_LOD 렌더러 ~110개 (각자 GameObject → 렌더러 간 배칭 그룹 1개, 15 m 격자, 거리 2 개 비움)
//   모두 Lit (URP 조명) + 그림자 드리우기·받기, 머티리얼은 원본 FBX 것.
// 시점 3개 (1920×1080, FOV 60, near 0.1): V1 숲 속 (눈높이), V2 마을 길 (눈높이, 끝에 숲), V3 항공 (200 m, 전체).
// 1) 통계 (테스트 카메라만 켬, 다른 카메라 끔): 시점 × (LOD Off, Auto τ 1 / 0.5 / 0.25 px) 마다 10 프레임 뒤 Σ GPU 통계, Lit 이미지 (PSNR Off vs Auto),
//    Auto τ 1 LodLevel 이미지.
// 2) 시간 (카메라 끔, 동기 cam.Render): 시점 × (LOD Off / Auto τ 1) × meshlet 그림자 On/Off + Auto τ 0.5 / 0.25 (그림자 On),
//    라운드마다 순서를 돌려 kRounds 번 → 중앙값 ms/render.
// Result -> %TEMP%/hms-lodscene/result.txt + PNG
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-lodscene") + "/";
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

Vector3 O = new Vector3(4000f, 300f, 4000f);
const int W = 1920, H = 1080, kRounds = 4, kN = 4;
var views = new (string name, Vector3 pos, Vector3 look)[]
{
    ("V1 forest", new Vector3(-350f, 1.7f, -250f), new Vector3(-350f + 100f, 0f, -250f + 35f)),
    ("V2 village", new Vector3(-95f, 1.7f, 0f), new Vector3(100f, -1.5f, 0f)),
    ("V3 aerial", new Vector3(-700f, 200f, -700f), new Vector3(0f, 0f, 0f)),
};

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
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O;
    ground.transform.localScale = Vector3.one * 130f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var rng = new System.Random(2027);
    float Rand() => (float)rng.NextDouble();
    bool NearView(Vector3 p, float d) { foreach (var v in views) if (new Vector2(p.x - v.pos.x, p.z - v.pos.z).magnitude < d) return true; return false; }

    // 숲
    var trees = new List<Matrix4x4>();
    for (float x = -600f; x < 600f; x += 10f)
    for (float z = -600f; z < 600f; z += 10f)
    {
        var p = new Vector3(x + (Rand() - 0.5f) * 8f, 0f, z + (Rand() - 0.5f) * 8f);
        if (new Vector2(p.x, p.z).magnitude < 115f || NearView(p, 4f)) continue;
        float s = 0.8f + 0.5f * Rand();
        trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * s));
    }
    var forest = MakeRenderer("HMS_LodScene_Forest", treeAsset, O, Quaternion.identity, Vector3.one);
    forest.instancing = MeshletInstancingMode.Indirect;
    forest.SetInstances(trees, false);

    // 바위
    var rocks = new List<Matrix4x4>();
    while (rocks.Count < 250)
    {
        var p = new Vector3((Rand() - 0.5f) * 1180f, -2f, (Rand() - 0.5f) * 1180f);
        if (new Vector2(p.x, p.z).magnitude < 125f || NearView(p, 25f)) continue;
        rocks.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.6f + 0.8f * Rand())));
    }
    var rockR = MakeRenderer("HMS_LodScene_Rocks", rockAsset, O, Quaternion.identity, Vector3.one);
    rockR.instancing = MeshletInstancingMode.Indirect;
    rockR.SetInstances(rocks, false);

    // 마을 (렌더러 각자 → 배칭)
    int gates = 0;
    for (int i = -6; i <= 6; i++)
    for (int j = -6; j <= 6; j++)
    {
        float x = i * 15f, z = j * 15f;
        if (new Vector2(x, z).magnitude > 100f || Mathf.Abs(x) < 9f || Mathf.Abs(z) < 9f) continue;
        var rot = Quaternion.Euler(0f, 90f * rng.Next(4) + (Rand() - 0.5f) * 10f, 0f);
        float s = 0.01f * (0.9f + 0.2f * Rand());
        MakeRenderer($"HMS_LodScene_Gate_{gates++}", gateAsset, O + new Vector3(x, 0f, z), rot, new Vector3(s, s, s));
    }
    foreach (var r in all) r.gameObject.SetActive(true);
    log.AppendLine($"scene: trees {trees.Count} ({treeAsset.name} L0 {treeAsset.baseMeshletCount} meshlets), rocks {rocks.Count}, gates {gates} renderers, " +
                   $"L0 triangles total {(long)trees.Count * 61706 + (long)rocks.Count * 17157 + (long)gates * 20206:N0}");

    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_LodSceneCam") { hideFlags = HideFlags.DontSave };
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
    cam.transform.position = O + views[v].pos;
    cam.transform.LookAt(O + views[v].look);
}
void SetLod(MeshletLodMode m, float tau = 1f) { foreach (var r in all) { r.lodMode = m; r.lodPixelError = tau; } }
void SetDebug(MeshletDebugMode m) { foreach (var r in all) r.debugMode = m; }
void SetShadows(bool on) { foreach (var r in all) { r.shadowCasting = on ? ShadowCastingMode.On : ShadowCastingMode.Off; } }
MeshletGpuStats SumStats(out string detail)
{
    var t = new MeshletGpuStats();
    var sb = new StringBuilder();
    foreach (var r in all)
    {
        if (r.batchStatus.StartsWith("그룹 멤버")) continue; // 멤버는 리더(그룹 합) 통계를 보여 줄 뿐
        var x = r.lastStats;
        t.tested += x.tested; t.frustumCulled += x.frustumCulled; t.coneCulled += x.coneCulled; t.drawn += x.drawn;
        t.triangles += x.triangles; t.vertices += x.vertices; t.instancesTested += x.instancesTested; t.instancesCulled += x.instancesCulled;
        if (r.instancing != MeshletInstancingMode.Off || r.batchStatus.StartsWith("그룹 리더"))
            sb.Append($" [{r.name.Replace("HMS_LodScene_", "")}: drawn {x.drawn} tris {x.triangles:N0} inst {x.instancesTested - x.instancesCulled}/{x.instancesTested}]");
    }
    detail = sb.ToString();
    return t;
}
Color32[] Grab()
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
    return tex.GetPixels32();
}
double Psnr(Color32[] a, Color32[] b, out int bigDiff)
{
    double se = 0; bigDiff = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        if (Mathf.Max(Mathf.Abs(dr), Mathf.Max(Mathf.Abs(dg), Mathf.Abs(db))) > 16) bigDiff++;
    }
    double mse = se / (3.0 * a.Length);
    return mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
}

// 통계 단계 목록: (시점, LOD, τ, 디버그 뷰)
float[] taus = { 1f, 0.5f, 0.25f };
var statSteps = new List<(int v, MeshletLodMode lod, float tau, MeshletDebugMode dbg)>();
for (int v = 0; v < views.Length; v++)
{
    statSteps.Add((v, MeshletLodMode.Off, 1f, MeshletDebugMode.Lit));
    foreach (float t in taus) statSteps.Add((v, MeshletLodMode.Auto, t, MeshletDebugMode.Lit));
    statSteps.Add((v, MeshletLodMode.Auto, 1f, MeshletDebugMode.LodLevel));
}
// 시간 측정 목록
var timeConfigs = new List<(int v, MeshletLodMode lod, float tau, bool shadows)>();
for (int v = 0; v < views.Length; v++)
{
    foreach (var lod in new[] { MeshletLodMode.Off, MeshletLodMode.Auto })
        foreach (bool sh in new[] { true, false })
            timeConfigs.Add((v, lod, 1f, sh));
    timeConfigs.Add((v, MeshletLodMode.Auto, 0.5f, true));
    timeConfigs.Add((v, MeshletLodMode.Auto, 0.25f, true));
}
var times = new Dictionary<int, List<double>>();
var lit = new Dictionary<int, Color32[]>();

int step = -1, frames = 0, lastFrame = Time.frameCount, timeIndex = -1;
void Finish(string extra)
{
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
            // 통계 단계
            if (step >= 0 && frames < 10) return;
            if (step >= 0)
            {
                var s = statSteps[step];
                var st = SumStats(out string detail);
                AsyncGPUReadback.Request(rt).WaitForCompletion();
                var px = Grab();
                string tag = $"{views[s.v].name.Split(' ')[0]}_{s.lod}{(s.lod == MeshletLodMode.Auto ? "_t" + s.tau.ToString("0.##") : "")}_{s.dbg}";
                File.WriteAllBytes(outDir + tag + ".png", tex.EncodeToPNG());
                if (s.dbg == MeshletDebugMode.Lit)
                {
                    if (s.lod == MeshletLodMode.Off) lit[s.v] = px;
                    log.AppendLine($"{views[s.v].name} LOD {s.lod}{(s.lod == MeshletLodMode.Auto ? $" τ {s.tau}" : "")}: meshlets drawn {st.drawn:N0} (tested {st.tested:N0}, frustum {st.frustumCulled:N0}, cone {st.coneCulled:N0}), triangles {st.triangles:N0}, instances {st.instancesTested - st.instancesCulled:N0}/{st.instancesTested:N0} visible |{detail}");
                    if (s.lod == MeshletLodMode.Auto)
                    {
                        double psnr = Psnr(lit[s.v], px, out int big);
                        log.AppendLine($"   Lit PSNR Off vs Auto {psnr:0.0} dB, pixels with |Δ| > 16/255: {big:N0} ({100.0 * big / px.Length:0.00}%)");
                    }
                }
            }
            step++;
            frames = 0;
            if (step < statSteps.Count)
            {
                var s = statSteps[step];
                SetView(s.v); SetLod(s.lod, s.tau); SetDebug(s.dbg);
                return;
            }
            // 시간 단계로
            SetDebug(MeshletDebugMode.Lit);
            cam.enabled = false;
            timeIndex = 0;
            log.AppendLine($"fails after stats {MeshShaderNative.failCount}");
            return;
        }
        // 시간 단계: 틱마다 측정 1개
        int total = kRounds * timeConfigs.Count;
        if (timeIndex >= total)
        {
            EditorApplication.update -= tick;
            log.AppendLine($"\ntiming (median of {kRounds} rounds, {kN} renders each, ms/render, synchronous cam.Render + GPU wait):");
            for (int v = 0; v < views.Length; v++)
            {
                double T(MeshletLodMode lod, bool sh, float tau = 1f) => Median(times[timeConfigs.FindIndex(c => c.v == v && c.lod == lod && c.shadows == sh && c.tau == tau)]);
                double offOn = T(MeshletLodMode.Off, true), offOff = T(MeshletLodMode.Off, false), autoOn = T(MeshletLodMode.Auto, true), autoOff = T(MeshletLodMode.Auto, false);
                log.AppendLine($"  {views[v].name}: LOD Off {offOn:0.00} ms (no meshlet shadows {offOff:0.00}) | LOD Auto {autoOn:0.00} ms (no meshlet shadows {autoOff:0.00}) | x{offOn / autoOn:0.0} | shadow pass Off {offOn - offOff:0.00} / Auto {autoOn - autoOff:0.00} ms" +
                               $" | Auto τ 0.5 {T(MeshletLodMode.Auto, true, 0.5f):0.00} ms, τ 0.25 {T(MeshletLodMode.Auto, true, 0.25f):0.00} ms");
                for (int ci2 = 0; ci2 < timeConfigs.Count; ci2++)
                    if (timeConfigs[ci2].v == v)
                        log.AppendLine($"     raw {timeConfigs[ci2].lod} τ {timeConfigs[ci2].tau} shadows {timeConfigs[ci2].shadows}: {string.Join(" ", times[ci2].Select(x => x.ToString("0.00")))}");
            }
            Finish($"failures {failures}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
            return;
        }
        int round = timeIndex / timeConfigs.Count, k = timeIndex % timeConfigs.Count;
        int ci = (k + round * 5) % timeConfigs.Count;
        var cfg = timeConfigs[ci];
        SetView(cfg.v); SetLod(cfg.lod, cfg.tau); SetShadows(cfg.shadows);
        cam.Render(); cam.Render(); // 설정 반영 + 워밍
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
