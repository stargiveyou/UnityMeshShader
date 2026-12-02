// LOD 크로스페이드 (2026-12-01) 그림 (unity script eval, EDIT mode, 임시 DontSave — 씬 변경 없음).
// Gate 12×12 인스턴스 격자 (Indirect) 를 비스듬히: LodLevel / Lit 뷰 × 크로스페이드 끔 / 폭 0.5 / 폭 1, 1280×720, 그림자 켬 + URP Lit 바닥.
// 결과 %TEMP%/hms-lodfade/visual/<view>_<variant>.png → lodFadeVisual.py 가 확대 크롭 합성.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Collections.Generic;
using System.IO;

string outDir = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/visual/";
Directory.CreateDirectory(outDir);
const int W = 1280, H = 720;
const float RW = 6f;
Vector3 O = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
string result = "";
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
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodfadevis_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 45f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.1f, 0.12f, 0.16f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.46f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 300f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    float R = asset.localBounds.extents.magnitude;
    float s = RW / R;
    var go = new GameObject("lodfadevis_grid") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.localScale = Vector3.one * s;
    go.transform.position = O - new Vector3(0f, asset.localBounds.min.y * s, 0f);
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = FindMaterials(asset.sourceMesh);
    r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
    r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.shadowProxyCaster = true; r.batching = false;
    r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(12, 1, 12); r.gridSpacing = new Vector3(R * 2.4f, R, R * 2.4f);
    r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.9f, 1.1f); r.gridSeed = 5;
    r.instancing = MeshletInstancingMode.Indirect;
    r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
    r.SyncSubmeshVisibility();
    go.SetActive(true);
    Vector3 corner = go.transform.TransformPoint(new Vector3(0f, asset.localBounds.center.y, 0f));
    Vector3 far = go.transform.TransformPoint(new Vector3(R * 2.4f * 11f, 0f, R * 2.4f * 11f));
    camGo.transform.position = corner + new Vector3(-1f, 0.45f, -1f).normalized * RW * 2.2f;
    camGo.transform.LookAt(Vector3.Lerp(corner, far, 0.45f));
    cam.nearClipPlane = 0.3f; cam.farClipPlane = 800f;
    foreach (var (view, mode) in new[] { ("lod", MeshletDebugMode.LodLevel), ("lit", MeshletDebugMode.Lit) })
        foreach (var (variant, w) in new[] { ("off", 0f), ("w05", 0.5f), ("w1", 1f) })
        {
            r.debugMode = mode;
            r.lodCrossFade = w > 0f;
            if (w > 0f) r.lodCrossFadeWidth = w;
            cam.Render(); cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
            tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(outDir + $"{view}_{variant}.png", tex.EncodeToPNG());
        }
    result = $"ok fails={MeshShaderNative.failCount}";
}
catch (System.Exception e) { result = "EXCEPTION " + e; }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
return result;
