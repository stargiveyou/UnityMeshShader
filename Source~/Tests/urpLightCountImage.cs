// URP 최대 라이트 수 32 / 256 설정에서 meshlet 이 URP (MeshRenderer) 와 같게 그리는지 (2026-11-30, EDIT / PLAY mode, unity script eval).
// urpLightCountPerf 에서 벚나무 숲 (VegetationSSS, 점광원 31 개) 화면이 32 / 256 사이에 달랐다 → 어느 쪽이 URP 와 같은지 확인.
// 같은 자리에 벚나무 숲 (15 x 15) 을 MeshletRenderer (lodMode Off) / MeshRenderer 로 번갈아 그린다. 점광원 0 / 31 개 (그림자 없음, 범위 12 m).
// 임시 DontSave 오브젝트 (4000, 300, 4000), 카메라 → RT (1920x1080), cam.Render 두 번 후 ReadPixels. 에셋은 건드리지 않는다.
// 출력: %TEMP%/hms-lightcount/cmp_<URP 라이트 수>_<dll>_<ml|mr>_<점광원 수>.png (비교는 python)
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
// perfLayout = true: urpLightCountPerf 의 숲과 같은 배치 (30 x 30 그루, 같은 시드의 점광원, 같은 카메라)
const bool perfLayout = true;
string tag = $"{UniversalRenderPipeline.maxVisibleAdditionalLights}_{MeshShaderNative.dllName}" + (perfLayout ? "_perf" : "") + (EditorApplication.isPlaying ? "_play" : "");
var log = new StringBuilder($"tag {tag} urpAvailable={MeshletUrpLighting.available} '{MeshletUrpLighting.unavailableReason}'\n");
var temps = new List<Object>();
var disabledCams = new List<Camera>();
const int W = 1920, H = 1080;
Vector3 O = new Vector3(4000f, 300f, 4000f);
try
{
    var lodAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var mats = MeshletEditorUtility.FindSourceMaterials(lodAsset, null, out string from);
    Mesh mesh = lodAsset.sourceMesh;
    var asset = Object.Instantiate(lodAsset); asset.hideFlags = HideFlags.DontSave; temps.Add(asset);
    MeshletBuilder.AttachVertexColors(asset, out string colorsReason);

    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave }; temps.Add(groundMat);
    groundMat.SetColor("_BaseColor", new Color(0.42f, 0.45f, 0.36f, 1f));
    var root = new GameObject("HMS_LCI_Root") { hideFlags = HideFlags.DontSave }; temps.Add(root);
    root.transform.position = O;
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave;
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.SetParent(root.transform, false); ground.transform.localScale = Vector3.one * (perfLayout ? 40f : 20f);
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var rng = new System.Random(11);
    float Rand() => (float)rng.NextDouble();
    var trees = new List<Matrix4x4>();
    int gridN = perfLayout ? 30 : 15;
    for (int i = 0; i < gridN; i++)
        for (int j = 0; j < gridN; j++)
        {
            var p = perfLayout
                ? new Vector3(-90f + 6f * i + (Rand() - 0.5f) * 3f, 0f, -90f + 6f * j + (Rand() - 0.5f) * 3f)
                : new Vector3(-30f + 6f * i + (Rand() - 0.5f) * 3f, 0f, -10f + 6f * j + (Rand() - 0.5f) * 3f);
            if (new Vector2(p.x, p.z).magnitude < 5f) continue;
            trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.9f + 0.5f * Rand())));
        }

    // meshlet 숲 (LOD 끔 → MeshRenderer 와 같은 형상)
    var mlGo = new GameObject("HMS_LCI_Meshlet") { hideFlags = HideFlags.DontSave };
    mlGo.SetActive(false);
    mlGo.transform.SetParent(root.transform, false);
    var ml = mlGo.AddComponent<MeshletRenderer>();
    ml.asset = asset; ml.materials = mats.ToList(); ml.renderInSceneView = false; ml.collectStats = false;
    ml.motionVectors = MeshletMotionVectorMode.Off; ml.debugMode = MeshletDebugMode.Lit;
    ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true;
    ml.lodMode = MeshletLodMode.Off;
    ml.instancing = MeshletInstancingMode.Indirect;
    ml.SyncSubmeshVisibility();
    ml.SetInstances(trees, false);

    // MeshRenderer 숲
    var mrRoot = new GameObject("HMS_LCI_MeshRenderers") { hideFlags = HideFlags.DontSave };
    mrRoot.SetActive(false);
    mrRoot.transform.SetParent(root.transform, false);
    foreach (var m in trees)
    {
        var t = new GameObject("T") { hideFlags = HideFlags.DontSave };
        t.transform.SetParent(mrRoot.transform, false);
        t.transform.localPosition = m.GetColumn(3);
        t.transform.localRotation = m.rotation;
        t.transform.localScale = m.lossyScale;
        t.AddComponent<MeshFilter>().sharedMesh = mesh;
        t.AddComponent<MeshRenderer>().sharedMaterials = mats;
    }

    // 점광원 31 개 (숲 안, 시드 고정)
    var lights = new List<Light>();
    var rngL = new System.Random(perfLayout ? 7 : 5);
    float RandL() => (float)rngL.NextDouble();
    if (perfLayout) for (int i = 0; i < 31 * 4; i++) RandL();   // urpLightCountPerf: Gate 밭 점광원 31 개가 먼저 같은 시드를 쓴다
    Vector3 lmin = perfLayout ? new Vector3(-10f, 1f, -5f) : new Vector3(-25f, 1f, -5f), lmax = perfLayout ? new Vector3(60f, 6f, 60f) : new Vector3(50f, 6f, 75f);
    for (int i = 0; i < 31; i++)
    {
        var lgo = new GameObject("L" + i) { hideFlags = HideFlags.DontSave };
        lgo.transform.SetParent(root.transform, false);
        lgo.transform.localPosition = new Vector3(Mathf.Lerp(lmin.x, lmax.x, RandL()), Mathf.Lerp(lmin.y, lmax.y, RandL()), Mathf.Lerp(lmin.z, lmax.z, RandL()));
        var l = lgo.AddComponent<Light>();
        l.type = LightType.Point; l.range = 12f; l.intensity = 3f; l.shadows = LightShadows.None;
        l.color = Color.HSVToRGB(RandL(), 0.5f, 1f);
        lights.Add(l);
    }

    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_LCI_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
    cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    camGo.transform.position = O + (perfLayout ? new Vector3(0f, 1.7f, -3f) : new Vector3(0f, 1.7f, -14f));
    camGo.transform.LookAt(O + (perfLayout ? new Vector3(60f, 3f, 60f) : new Vector3(10f, 4f, 40f)));

    var tex = new Texture2D(W, H, TextureFormat.RGB24, false) { hideFlags = HideFlags.DontSave }; temps.Add(tex);
    foreach (int n in new[] { 0, 31 })
    {
        for (int i = 0; i < lights.Count; i++) lights[i].enabled = i < n;
        foreach (var kind in new[] { "ml", "mr" })
        {
            mlGo.SetActive(kind == "ml");
            mrRoot.SetActive(kind == "mr");
            cam.Render(); cam.Render(); cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"cmp_{tag}_{kind}_{n}.png", tex.EncodeToPNG());
        }
    }
    log.AppendLine($"trees {trees.Count}, materials from {from}, colors '{colorsReason}', fails {MeshShaderNative.failCount} lastError '{MeshShaderNative.LastError}'");
}
catch (Exception e)
{
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(outDir + $"cmp_{tag}.txt", log + "DONE\n");
return log.ToString();
