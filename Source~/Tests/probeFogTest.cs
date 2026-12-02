// 반사 프로브 + 포그 검증 (2026-11-27, PLAY 모드 — run in background). 임시 오브젝트 (4000, 300, 4000), 오프스크린 cam.Render.
// Play 가 필요한 이유: 포그는 RenderSettings 를 바꾼다 (Play 중 변경은 씬에 남지 않음), 반사 프로브는 켠 뒤 몇 프레임이 지나야
// URP 프로브 목록 / 아틀라스에 들어온다 (같은 스크립트 호출 안에서 바로 그리면 쓰이지 않는다 — 2026-11-26 에 확인 못 한 이유).
// → EditorApplication.update 단계 실행 (단계 사이에 프레임 대기). 결과 파일의 DONE 을 기다린다.
//  프로브: Gate 에 매끈한 금속 URP Lit (반사가 지배적). 면마다 색이 다른 Custom 큐브맵 프로브 (Forward+ 아틀라스, 박스 투영).
//          없음 / 프로브 1개 / 프로브 2개 (겹침 → 블렌딩) 에서 MeshRenderer vs meshlet + "프로브가 실제로 쓰였나" (없음과의 차이).
//  포그  : Gate 3개 (거리 약 20 / 55 / 120 m), Linear / Exponential / ExponentialSquared 에서 MeshRenderer vs meshlet + 포그 없음과의 차이.
// 출력: %TEMP%/hms-probefog/*.png + report.txt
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
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-probefog") + "/";
Directory.CreateDirectory(outDir);
File.Delete(outDir + "report.txt");
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
bool fogWas = RenderSettings.fog; FogMode fogModeWas = RenderSettings.fogMode; Color fogColorWas = RenderSettings.fogColor;
float fogDensityWas = RenderSettings.fogDensity, fogStartWas = RenderSettings.fogStartDistance, fogEndWas = RenderSettings.fogEndDistance;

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

string Image(Color32[] a, Color32[] b, bool[] mask)
{
    double se = 0, sum = 0; long n = 0; int over = 0, max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        if (mask != null && !mask[i]) continue;
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
        sum += m; n++;
        if (m > 8) over++;
        if (m > max) max = m;
    }
    double mse = se / (3.0 * Math.Max(1, n));
    return $"PSNR {(mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse)):0.0} dB, mean|d| {sum / Math.Max(1, n):0.00}/255, >8/255 {100.0 * over / Math.Max(1, n):0.00}%, max {max} ({n} px)";
}

void Cleanup()
{
    RenderSettings.fog = fogWas; RenderSettings.fogMode = fogModeWas; RenderSettings.fogColor = fogColorWas;
    RenderSettings.fogDensity = fogDensityWas; RenderSettings.fogStartDistance = fogStartWas; RenderSettings.fogEndDistance = fogEndWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}

var steps = new List<(int wait, Action act)>();
void Step(int waitFrames, Action act) => steps.Add((waitFrames, act));
try
{
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 40f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var gateMats = FindMaterials(gateAsset.sourceMesh);
    float gateScale = 6f / gateAsset.localBounds.extents.magnitude;
    var mrs = new List<GameObject>(); var mls = new List<GameObject>();
    var mrRenderers = new List<MeshRenderer>(); var mlRenderers = new List<MeshletRenderer>();
    void MakeGate(Vector3 pos, float yaw)
    {
        var rot = Quaternion.Euler(0f, yaw, 0f);
        var a = new GameObject("HMS_PF_MR") { hideFlags = HideFlags.DontSave };
        temps.Add(a); a.SetActive(false);
        a.transform.SetPositionAndRotation(pos, rot); a.transform.localScale = Vector3.one * gateScale;
        a.AddComponent<MeshFilter>().sharedMesh = gateAsset.sourceMesh;
        var mrr = a.AddComponent<MeshRenderer>(); mrr.sharedMaterials = gateMats.ToArray();
        var b = new GameObject("HMS_PF_ML") { hideFlags = HideFlags.DontSave };
        temps.Add(b); b.SetActive(false);
        b.transform.SetPositionAndRotation(pos, rot); b.transform.localScale = Vector3.one * gateScale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = gateAsset; r.materials = new List<Material>(gateMats); r.debugMode = MeshletDebugMode.Lit; r.batching = false; r.lodMode = MeshletLodMode.Off;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.SyncSubmeshVisibility();
        mrs.Add(a); mls.Add(b); mrRenderers.Add(mrr); mlRenderers.Add(r);
    }
    MakeGate(origin, 20f);
    MakeGate(origin + new Vector3(8f, 0f, 35f), -30f);
    MakeGate(origin + new Vector3(-25f, 0f, 100f), 60f);

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_PF_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.35f, 0.45f, 0.6f);
    cam.fieldOfView = 50f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 400f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);
    Color32[] Shot(string name, bool meshlet, int gates)
    {
        for (int i = 0; i < mrs.Count; i++) { mrs[i].SetActive(!meshlet && i < gates); mls[i].SetActive(meshlet && i < gates); }
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        if (name != null) File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    bool[] Mask(int gates)
    {
        // 오브젝트 마스크: 땅 없이 MeshRenderer 실루엣 (배경과 다른 픽셀)
        ground.SetActive(false);
        var with = Shot(null, false, gates);
        for (int i = 0; i < mrs.Count; i++) mrs[i].SetActive(false);
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        var bg = tex.GetPixels32();
        ground.SetActive(true);
        return with.Select((p, i) => Math.Abs(p.r - bg[i].r) + Math.Abs(p.g - bg[i].g) + Math.Abs(p.b - bg[i].b) > 0).ToArray();
    }

    // ---------------- 반사 프로브 ----------------
    var metal = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave, name = "HMS_PF_Metal" };
    metal.SetColor("_BaseColor", new Color(0.9f, 0.9f, 0.9f, 1f)); metal.SetFloat("_Metallic", 1f); metal.SetFloat("_Smoothness", 0.85f);
    temps.Add(metal);
    var metalMats = gateMats.Select(_ => metal).ToList();
    void SetMats(List<Material> mats) { foreach (var r in mrRenderers) r.sharedMaterials = mats.ToArray(); foreach (var r in mlRenderers) r.materials = new List<Material>(mats); }
    Cubemap MakeCube(Color[] faces)
    {
        var cubemap = new Cubemap(64, TextureFormat.RGBAHalf, true) { hideFlags = HideFlags.DontSave };
        temps.Add(cubemap);
        for (int f = 0; f < 6; f++)
        {
            var px = new Color[64 * 64];
            for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) px[y * 64 + x] = faces[f] * (0.5f + 0.5f * ((x / 8 + y / 8) % 2));
            cubemap.SetPixels(px, (CubemapFace)f);
        }
        cubemap.Apply(true);
        return cubemap;
    }
    ReflectionProbe MakeProbe(string name, Vector3 pos, Vector3 size, Cubemap cubemap)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.transform.position = pos;
        var p = go.AddComponent<ReflectionProbe>();
        p.mode = ReflectionProbeMode.Custom; p.customBakedTexture = cubemap; p.size = size; p.boxProjection = true; p.intensity = 1f;
        p.blendDistance = 4f;
        go.SetActive(false);
        return p;
    }
    var cubeA = MakeCube(new[] { new Color(3f, 0.3f, 0.2f), new Color(0.2f, 2.5f, 0.3f), new Color(1.5f, 1.5f, 3f), new Color(0.3f, 0.2f, 0.1f), new Color(2.5f, 2f, 0.2f), new Color(0.2f, 0.8f, 2.5f) });
    var cubeB = MakeCube(new[] { new Color(0.1f, 2f, 2f), new Color(2f, 0.1f, 2f), new Color(2f, 2f, 0.1f), new Color(1f, 1f, 1f), new Color(0.1f, 0.1f, 2.5f), new Color(2.5f, 0.6f, 0.1f) });
    var probeA = MakeProbe("HMS_PF_ProbeA", origin + new Vector3(0f, 4f, 0f), new Vector3(40f, 20f, 40f), cubeA);
    var probeB = MakeProbe("HMS_PF_ProbeB", origin + new Vector3(6f, 4f, 0f), new Vector3(12f, 20f, 40f), cubeB);
    Vector3 focus = origin + new Vector3(0f, 2.5f, 0f);
    bool[] mask1 = null, mask3 = null;
    Color32[] mrNone = null, mrNoFog = null;
    Step(2, () =>
    {
        camGo.transform.position = focus + new Vector3(-5f, 2.5f, -11f);
        camGo.transform.LookAt(focus);
        SetMats(metalMats);
        mask1 = Mask(1);
    });
    foreach (var cfg in new[] { ("probe_none", false, false), ("probe_one", true, false), ("probe_two_blend", true, true) })
    {
        var c = cfg;
        Step(0, () => { probeA.gameObject.SetActive(c.Item2); probeB.gameObject.SetActive(c.Item3); });
        Step(8, () =>
        {
            var mr = Shot(c.Item1 + "_MR", false, 1);
            var ml = Shot(c.Item1 + "_ML", true, 1);
            mrNone ??= mr;
            log.AppendLine($"[{c.Item1}] MR vs ML (object): {Image(mr, ml, mask1)}");
            log.AppendLine($"[{c.Item1}]   MR vs MR(probe_none) (object): {Image(mr, mrNone, mask1)}");
        });
    }
    Step(0, () =>
    {
        log.AppendLine($"probe textures: A {(probeA.texture ? probeA.texture.width.ToString() : "none")}, B {(probeB.texture ? probeB.texture.width.ToString() : "none")}");
        probeA.gameObject.SetActive(false); probeB.gameObject.SetActive(false);
        SetMats(gateMats);
    });

    // ---------------- 포그 ----------------
    Step(8, () =>
    {
        camGo.transform.position = origin + new Vector3(-9f, 5f, -16f);
        camGo.transform.LookAt(origin + new Vector3(-4f, 3f, 45f));
        RenderSettings.fog = false;
        mask3 = Mask(3);
        mrNoFog = Shot("fog_none_MR", false, 3);
        var mlNoFog = Shot("fog_none_ML", true, 3);
        log.AppendLine($"[fog none] MR vs ML (object): {Image(mrNoFog, mlNoFog, mask3)} | frame: {Image(mrNoFog, mlNoFog, null)}");
    });
    foreach (var mode in new[] { FogMode.Linear, FogMode.Exponential, FogMode.ExponentialSquared })
    {
        var m = mode;
        Step(0, () =>
        {
            RenderSettings.fog = true; RenderSettings.fogMode = m; RenderSettings.fogColor = new Color(0.75f, 0.6f, 0.45f);
            RenderSettings.fogStartDistance = 15f; RenderSettings.fogEndDistance = 140f; RenderSettings.fogDensity = m == FogMode.Exponential ? 0.012f : 0.01f;
        });
        Step(2, () =>
        {
            var mr = Shot($"fog_{m}_MR", false, 3);
            var ml = Shot($"fog_{m}_ML", true, 3);
            log.AppendLine($"[fog {m}] MR vs ML (object): {Image(mr, ml, mask3)} | frame: {Image(mr, ml, null)}");
            log.AppendLine($"[fog {m}]   MR vs MR(no fog) (object): {Image(mr, mrNoFog, mask3)}");
        });
    }
}
catch (Exception e)
{
    Cleanup();
    File.WriteAllText(outDir + "report.txt", log + "\nEXCEPTION " + e + "\nDONE");
    return "setup failed";
}

int index = 0, countdown = steps[0].wait, lastFrame = Time.frameCount;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    Cleanup();
    log.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
    File.WriteAllText(outDir + "report.txt", log + extra + "\nDONE");
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (countdown > 0) { countdown--; return; }
        steps[index].act();
        index++;
        if (index < steps.Count) { countdown = steps[index].wait; return; }
        Finish($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
    }
    catch (Exception e) { Finish("EXCEPTION " + e); }
};
EditorApplication.update += tick;
return $"started: {steps.Count} steps";
