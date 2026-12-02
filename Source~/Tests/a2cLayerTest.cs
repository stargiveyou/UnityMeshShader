// 알파 투 커버리지 + 렌더링 레이어 검증 (2026-11-27, 편집 모드 오프스크린). 임시 DontSave 오브젝트 (4000, 300, 4000).
//  A2C : CherryTree (FBX 기본 URP Lit, 잎 = 알파 클립) 수관을 가까이서, MSAA 4 / 1. MeshRenderer vs meshlet.
//        "noA2C" = meshlet 쪽만 _AlphaToMask 0 머티리얼 복사본 (2026-11-27 이전 동작: PSO 에 알파 투 커버리지 없음, clip 만)
//  레이어: Gate + 스폿 (레이어 Default) + 점 (레이어 2). 오브젝트 레이어 Default / 레이어 2 만 — MeshRenderer vs meshlet.
//        레이어 2 만이면 태양 · 스폿을 받지 않고 그 그림자도 드리우지 않는다 (URP Rendering Layers).
// 출력: %TEMP%/hms-a2c/*.png + report.txt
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-a2c") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
log.AppendLine($"dll={MeshShaderNative.dllName} useRenderingLayers={urpAsset.useRenderingLayers} failsBefore={MeshShaderNative.failCount}");
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();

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

string Image(Color32[] a, Color32[] b)
{
    double se = 0; int over = 0, max = 0; double sum = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
        sum += m;
        if (m > 8) over++;
        if (m > max) max = m;
    }
    double mse = se / (3.0 * a.Length);
    return $"PSNR {(mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse)):0.0} dB, mean|d| {sum / a.Length:0.000}/255, >8/255 {over} px ({100.0 * over / a.Length:0.00}%), max {max}";
}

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
    ground.transform.localScale = Vector3.one * 6f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    (GameObject mr, GameObject ml, MeshRenderer mrr, MeshletRenderer mlr, List<Material> mats) Make(string assetName, Vector3 pos, float yaw)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        var mats = FindMaterials(asset.sourceMesh);
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f;
        var rot = Quaternion.Euler(0f, yaw, 0f);
        var a = new GameObject("HMS_A2C_MR_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(a);
        a.SetActive(false);
        a.transform.SetPositionAndRotation(pos, rot);
        a.transform.localScale = Vector3.one * scale;
        a.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        var mrr = a.AddComponent<MeshRenderer>();
        mrr.sharedMaterials = mats.ToArray();
        var b = new GameObject("HMS_A2C_ML_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(b);
        b.SetActive(false);
        b.transform.SetPositionAndRotation(pos, rot);
        b.transform.localScale = Vector3.one * scale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material>(mats); r.debugMode = MeshletDebugMode.Lit; r.batching = false; r.lodMode = MeshletLodMode.Off;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.SyncSubmeshVisibility();
        return (a, b, mrr, r, mats);
    }
    var tree = Make("CherryTree_01_LOD0_Meshlets", origin, 0f);
    var gate = Make("Gate_400_01_LOD0_Meshlets", origin + new Vector3(30f, 0f, 0f), 20f);

    var camGo = new GameObject("HMS_A2C_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.35f, 0.45f, 0.6f);
    cam.fieldOfView = 40f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    const int W = 1280, H = 720;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);
    RenderTexture rt = null;
    Color32[] Shot(string name)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
        return tex.GetPixels32();
    }

    // ---------------- 알파 투 커버리지 ----------------
    // FBX 기본 잎 머티리얼은 알파 클립이 아니다 → 잎 서브메시 (3) 에 알파 클립 URP Lit (양면, 벚꽃 아틀라스) 을 만들어 양쪽에 준다
    {
        var leafSrc = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Garden/Art/Vegetation/Materials/CherryTree_Mat.mat");
        var clip = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave, name = "HMS_A2C_LeafClip" };
        clip.SetTexture("_BaseMap", leafSrc.GetTexture("_BaseMap"));
        clip.SetFloat("_AlphaClip", 1f); clip.SetFloat("_Cutoff", 0.5f); clip.SetFloat("_AlphaToMask", 1f); clip.SetFloat("_Cull", 0f);
        clip.SetFloat("_Smoothness", 0.2f);
        clip.EnableKeyword("_ALPHATEST_ON");
        clip.renderQueue = (int)RenderQueue.AlphaTest;
        clip.SetOverrideTag("RenderType", "TransparentCutout");
        temps.Add(clip);
        tree.mats[3] = clip;
        tree.mrr.sharedMaterials = tree.mats.ToArray();
        tree.mlr.materials = new List<Material>(tree.mats);
    }
    foreach (var m in tree.mats)
        log.AppendLine($"tree material {m.name}: shader {m.shader.name} _AlphaClip {(m.HasProperty("_AlphaClip") ? m.GetFloat("_AlphaClip") : -1)} " +
                       $"_AlphaToMask {(m.HasProperty("_AlphaToMask") ? m.GetFloat("_AlphaToMask") : -1)} _Cutoff {(m.HasProperty("_Cutoff") ? m.GetFloat("_Cutoff") : -1)} " +
                       $"→ reader alphaClip {MeshletMaterialReader.Read(m).alphaClip} alphaToMask {MeshletMaterialReader.Read(m).alphaToMask}");
    var noA2C = tree.mats.Select(m => { var c = new Material(m) { hideFlags = HideFlags.DontSave }; if (c.HasProperty("_AlphaToMask")) c.SetFloat("_AlphaToMask", 0f); temps.Add(c); return c; }).ToList();
    Bounds tb;
    tree.mr.SetActive(true); tb = tree.mrr.bounds; tree.mr.SetActive(false);
    Vector3 canopy = tb.center + Vector3.up * (tb.extents.y * 0.45f);
    camGo.transform.position = canopy + new Vector3(-0.5f, 0.15f, -1f).normalized * (tb.extents.magnitude * 0.75f);
    camGo.transform.LookAt(canopy);
    foreach (int msaa in new[] { 4, 1 })
    {
        rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = msaa };
        rt.Create();
        cam.targetTexture = rt;
        tree.mr.SetActive(true); tree.ml.SetActive(false);
        var mr = Shot($"a2c_msaa{msaa}_MR");
        tree.mr.SetActive(false); tree.ml.SetActive(true);
        tree.mlr.materials = new List<Material>(tree.mats);
        var ml = Shot($"a2c_msaa{msaa}_ML");
        tree.mlr.materials = noA2C;
        var mlOff = Shot($"a2c_msaa{msaa}_ML_noA2C");
        tree.mlr.materials = new List<Material>(tree.mats);
        tree.ml.SetActive(false);
        log.AppendLine($"[A2C MSAA {msaa}] MR vs ML        : {Image(mr, ml)}");
        log.AppendLine($"[A2C MSAA {msaa}] MR vs ML (noA2C): {Image(mr, mlOff)}");
        log.AppendLine($"[A2C MSAA {msaa}] ML vs ML (noA2C): {Image(ml, mlOff)}");
        cam.targetTexture = null;
        Object.DestroyImmediate(rt);
    }

    // ---------------- 렌더링 레이어 ----------------
    Light MakeLight(string name, LightType type, Vector3 pos, Vector3 lookAt, float intensity, float range, Color color, uint layers)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.transform.position = pos;
        go.transform.LookAt(lookAt);
        var l = go.AddComponent<Light>();
        l.type = type; l.intensity = intensity; l.range = range; l.color = color; l.shadows = LightShadows.Soft;
        if (type == LightType.Spot) { l.spotAngle = 70f; l.innerSpotAngle = 50f; }
        var ald = go.AddComponent<UniversalAdditionalLightData>();
        ald.renderingLayers = layers;
        return l;
    }
    Vector3 g0 = gate.mr.transform.position;
    MakeLight("HMS_A2C_Spot", LightType.Spot, g0 + new Vector3(-5f, 9f, -7f), g0 + new Vector3(0f, 1f, 0f), 400f, 30f, new Color(1f, 0.85f, 0.6f), 1u);
    MakeLight("HMS_A2C_Point", LightType.Point, g0 + new Vector3(4.5f, 3.5f, -3.5f), g0, 120f, 18f, new Color(0.6f, 0.8f, 1f), 2u);
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    cam.targetTexture = rt;
    cam.fieldOfView = 50f;
    Vector3 focus = g0 + new Vector3(0f, 1.5f, 0f);
    camGo.transform.position = focus + new Vector3(-6f, 6f, -12f);
    camGo.transform.LookAt(focus);
    Color32[] mrDefault = null;
    foreach (var cfg in new[] { ("layerDefault", 1u), ("layer2only", 2u), ("layer1and2", 3u) })
    {
        gate.mrr.renderingLayerMask = cfg.Item2;
        gate.mlr.renderingLayerMask = cfg.Item2;
        gate.mr.SetActive(true); gate.ml.SetActive(false);
        var mr = Shot($"{cfg.Item1}_MR");
        gate.mr.SetActive(false); gate.ml.SetActive(true);
        var ml = Shot($"{cfg.Item1}_ML");
        gate.ml.SetActive(false);
        mrDefault ??= mr;
        log.AppendLine($"[{cfg.Item1}] MR vs ML: {Image(mr, ml)} | MR vs MR(layerDefault): {Image(mr, mrDefault)}");
    }
    log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (Exception e) { log.AppendLine("EXCEPTION " + e); }
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
