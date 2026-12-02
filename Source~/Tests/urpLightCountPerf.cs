// URP 최대 라이트 수 (universal-config MAX_VISIBLE_LIGHT_COUNT_DESKTOP 32 / 256) 에 따른 meshlet URP Lit 비용 (2026-11-30, PLAY mode).
// 패키지 릴리스 DLL 을 어느 값으로 빌드할지 정하려고 잰다. 프로젝트 설정 + DLL 을 같은 값으로 바꾼 뒤 (build.bat _N) 같은 세션에서
// 32 → 256 → 32 순서로 이 스크립트를 돌려 비교한다 (재시작 간 GPU 편차 ±0.5 ms 가 효과보다 클 수 있어 같은 세션만).
// 내용: Gate 밭 (URP Lit, Indirect 72 개) / 벚나무 숲 (VegetationSSS, Indirect ~890 그루), 점광원 0 / 8 / 31 개 (그림자 없음, 범위 12 m)
//       × 2 회 번갈아, 색 패스 + URP 스냅샷 컴퓨트 GPU 시간 (Recorder, 30 프레임 평균). 1920x1080, LOD Auto τ 1, 메인 라이트 그림자 켬.
// 임시 DontSave 오브젝트 (4000, 300, 4000) / (4000, 300, 4400). 에셋은 건드리지 않는다.
// 출력: %TEMP%/hms-lightcount/perf_<URP 라이트 수>_<dll>.txt + 점광원 31 개 화면 img_<라이트 수>_<dll>_<내용>.png
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-lightcount") + "/";
Directory.CreateDirectory(outDir);
// 인스턴싱 모드: 기본 Direct, %TEMP%/hms-lightcount/instancing.txt 에 "Indirect" 면 Indirect. 2026-11-30: Indirect 는 프레임이 겹치면
// (maxQueuedFrames 2) 추가 라이트 셰이딩이 틀리게 나오는 문제가 있어 (urpLightCountTimed.cs / packaging.md 7절) 비용 비교는 Direct 로 한다.
string instFile = outDir + "instancing.txt";
var instMode = File.Exists(instFile) && File.ReadAllText(instFile).Trim() == "Indirect" ? MeshletInstancingMode.Indirect : MeshletInstancingMode.Direct;
string outFile = outDir + $"perf_{UniversalRenderPipeline.maxVisibleAdditionalLights}_{MeshShaderNative.dllName}_{instMode}.txt";
File.Delete(outFile);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var disabledCams = new List<Camera>();
ulong fails0 = MeshShaderNative.failCount;
Camera cam = null;
RenderTexture rt = null;
const int W = 1920, H = 1080;
Vector3 O = new Vector3(4000f, 300f, 4000f), G = new Vector3(4000f, 300f, 4400f);
int[] lightCounts = { 0, 8, 31 };
var contents = new List<(string name, GameObject root, Vector3 pos, Vector3 look, List<Light> lights)>();
try
{
    log.AppendLine($"instancing={instMode} dll={MeshShaderNative.dllName} urpLights={UniversalRenderPipeline.maxVisibleAdditionalLights} urpAvailable={MeshletUrpLighting.available} '{MeshletUrpLighting.unavailableReason}'");
    // 전역 스위치 (다른 테스트가 끈 채로 남기면 결과가 달라진다 — 2026-11-30 첫 32 측정은 커스텀 셰이더 등록이 꺼진 도메인이었다)
    log.AppendLine($"switches: shaderRegistry={MeshletShaderRegistry.enabled} urpLighting={MeshletUrpLighting.enabled} ssao={MeshletSsao.enabled} hiz={MeshletHiZ.enabled} " +
                   $"batcher={MeshletBatcher.enabled} rayTracing={MeshletRayTracing.enabled} lodChunk={MeshletRenderer.lodChunkCulling}");
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(groundMat);
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f, 1f));
    var rng = new System.Random(7);
    float Rand() => (float)rng.NextDouble();

    GameObject MakeContent(string name, Vector3 at, MeshletAsset asset, Material[] mats, List<Matrix4x4> instances)
    {
        var root = new GameObject(name + "_Root") { hideFlags = HideFlags.DontSave }; temps.Add(root);
        root.transform.position = at;
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave;
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.SetParent(root.transform, false); ground.transform.localScale = Vector3.one * 40f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        go.SetActive(false);
        go.transform.SetParent(root.transform, false);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats.ToList(); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.instancing = instMode;
        r.SyncSubmeshVisibility();
        r.SetInstances(instances, false);
        go.SetActive(true);
        root.SetActive(false);
        return root;
    }

    List<Light> MakeLights(GameObject root, Vector3 min, Vector3 max)
    {
        var list = new List<Light>();
        for (int i = 0; i < 31; i++)
        {
            var lgo = new GameObject("L" + i) { hideFlags = HideFlags.DontSave };
            lgo.transform.SetParent(root.transform, false);
            lgo.transform.localPosition = new Vector3(Mathf.Lerp(min.x, max.x, Rand()), Mathf.Lerp(min.y, max.y, Rand()), Mathf.Lerp(min.z, max.z, Rand()));
            var l = lgo.AddComponent<Light>();
            l.type = LightType.Point; l.range = 12f; l.intensity = 3f; l.shadows = LightShadows.None;
            l.color = Color.HSVToRGB(Rand(), 0.5f, 1f);
            l.enabled = false;
            list.Add(l);
        }
        return list;
    }

    // Gate 밭 (URP Lit metallic)
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    var gateMats = MeshletEditorUtility.FindSourceMaterials(gateAsset, null, out string gateFrom);
    var gates = new List<Matrix4x4>();
    for (int i = 0; i < 9; i++)
        for (int j = 0; j < 8; j++)
            gates.Add(Matrix4x4.TRS(new Vector3(-40f + 10f * i, 0f, 6f + 12f * j), Quaternion.Euler(0f, (i * 7 + j * 3) % 4 * 90f, 0f), Vector3.one * 0.01f));
    var gateRoot = MakeContent("HMS_LC_Gate", G, gateAsset, gateMats, gates);
    contents.Add(("Gate 밭 (URP Lit, 72)", gateRoot, G + new Vector3(0f, 2f, -8f), G + new Vector3(0f, 3f, 60f), MakeLights(gateRoot, new Vector3(-40f, 1f, 0f), new Vector3(40f, 6f, 90f))));

    // 벚나무 숲 (VegetationSSS 커스텀 셰이더 + 정점 색 복사본)
    var cherryLod = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var cherryMats = MeshletEditorUtility.FindSourceMaterials(cherryLod, null, out string cherryFrom);
    var cherry = Object.Instantiate(cherryLod); cherry.hideFlags = HideFlags.DontSave; cherry.name = "CherryLodColors"; temps.Add(cherry);
    bool colorsOk = MeshletBuilder.AttachVertexColors(cherry, out string colorsReason);
    var trees = new List<Matrix4x4>();
    var rngT = new System.Random(11);
    float RandT() => (float)rngT.NextDouble();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
        {
            var p = new Vector3(-90f + 6f * i + (RandT() - 0.5f) * 3f, 0f, -90f + 6f * j + (RandT() - 0.5f) * 3f);
            if (new Vector2(p.x, p.z).magnitude < 5f) continue;
            trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, RandT() * 360f, 0f), Vector3.one * (0.9f + 0.5f * RandT())));
        }
    var forestRoot = MakeContent("HMS_LC_Forest", O, cherry, cherryMats, trees);
    contents.Add(("벚나무 숲 (VegetationSSS, " + trees.Count + ")", forestRoot, O + new Vector3(0f, 1.7f, -3f), O + new Vector3(60f, 3f, 60f), MakeLights(forestRoot, new Vector3(-10f, 1f, -5f), new Vector3(60f, 6f, 60f))));
    log.AppendLine($"gate materials from {gateFrom}: {string.Join(", ", gateMats.Select(m => m ? m.name : "null"))}");
    log.AppendLine($"cherry materials from {cherryFrom}: {string.Join(", ", cherryMats.Select(m => m ? m.name : "null"))} | vertex colors {colorsOk} {colorsReason}");

    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_LC_PerfCam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.depth = 100; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    foreach (var c in Camera.allCameras) if (c != cam && c.enabled) { c.enabled = false; disabledCams.Add(c); }
}
catch (Exception e)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
    File.WriteAllText(outFile, log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

string[] passNames = { "Meshlet HMS_LC_Gate", "Meshlet HMS_LC_Forest", "Meshlet URP Lighting Snapshot" };
var recorders = passNames.Select(n => { var rec = UnityEngine.Profiling.Recorder.Get(n); rec.enabled = true; return rec; }).ToArray();
var steps = new List<(int c, int n)>();
for (int c = 0; c < contents.Count; c++) for (int rep = 0; rep < 2; rep++) for (int k = 0; k < lightCounts.Length; k++) steps.Add((c, k));
var sums = new double[passNames.Length];
var counts = new int[passNames.Length];
var results = new Dictionary<(int, int), List<double[]>>();
int step = 0, frames = 0, lastFrame = Time.frameCount, compileWaits = 0;
void Apply()
{
    var (c, k) = steps[step];
    for (int i = 0; i < contents.Count; i++)
    {
        contents[i].root.SetActive(i == c);
        for (int l = 0; l < contents[i].lights.Count; l++) contents[i].lights[l].enabled = i == c && l < lightCounts[k];
    }
    cam.transform.position = contents[c].pos;
    cam.transform.LookAt(contents[c].look);
}
void Finish(string extra)
{
    foreach (var c in disabledCams) if (c) c.enabled = true;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    File.WriteAllText(outFile, log + extra);
}
Apply();
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (ShaderUtil.anythingCompiling) { frames = 0; compileWaits++; return; }  // 설정을 바꾼 직후 URP 셰이더 재컴파일 대기
        frames++;
        if (frames <= 15) { Array.Clear(sums, 0, sums.Length); Array.Clear(counts, 0, counts.Length); return; }
        for (int i = 0; i < recorders.Length; i++)
        {
            long ns = recorders[i].gpuElapsedNanoseconds;
            if (ns > 0) { sums[i] += ns / 1e6; counts[i]++; }
        }
        if (frames < 45) return;
        var key = (steps[step].c, steps[step].n);
        if (!results.TryGetValue(key, out var lst)) results[key] = lst = new List<double[]>();
        lst.Add(sums.Select((s, i) => counts[i] > 0 ? s / counts[i] : 0.0).ToArray());
        if (lst.Count == 2 && lightCounts[steps[step].n] == 31)
        {
            // 32 / 256 설정 비교용 화면 (같은 장면이면 같아야 한다)
            var prev = RenderTexture.active; RenderTexture.active = rt;
            var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"img_{UniversalRenderPipeline.maxVisibleAdditionalLights}_{MeshShaderNative.dllName}_{instMode}_{steps[step].c}.png", tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
        }
        step++;
        frames = 0;
        if (step < steps.Count) { Apply(); return; }
        EditorApplication.update -= tick;
        log.AppendLine($"compile wait frames {compileWaits}");
        for (int c = 0; c < contents.Count; c++)
        {
            log.AppendLine($"{contents[c].name}: GPU ms (2 × 30 프레임 평균) — 색 패스 | 스냅샷 컴퓨트");
            for (int k = 0; k < lightCounts.Length; k++)
            {
                var l = results[(c, k)];
                double color = l.Average(x => x[c]), snap = l.Average(x => x[2]);
                string reps = string.Join(" / ", l.Select(x => x[c].ToString("0.000")));
                log.AppendLine($"   점광원 {lightCounts[k],2}: {color,7:0.000} ({reps}) | {snap,6:0.000}");
            }
        }
        Finish($"fails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'\nDONE");
    }
    catch (Exception e)
    {
        EditorApplication.update -= tick;
        Finish("\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started " + outFile;
