// LOD 크로스페이드 (2026-12-01) 회귀 / 그림 캡처 (unity script eval, EDIT mode, 임시 DontSave 오브젝트 — 씬 변경 없음).
// LOD 에셋 4종을 반지름 6 m 로 맞춰 URP Lit 바닥 위에 두고 (그림자 드리우기 / 받기, SSAO 프리패스 포함 — PC_High 기본 렌더러),
// 거리 1.5 / 4 / 12 / 40 R 에서 Lit / LodLevel 뷰, Gate 8×8 인스턴스 (Direct / Indirect 청크 켬 / Indirect 청크 끔) 를 캡처한다.
// 설정 파일 %TEMP%/hms-lodfade/cfg.txt : "<tag> <폭>" (폭 0 = 크로스페이드 끔). 크로스페이드 필드가 없는 예전 C# 에서도 돈다 (리플렉션)
// → 예전 DLL 로 찍은 tag 와 새 DLL 의 폭 0 tag 가 바이트 동일해야 한다 (regressionCompare.py 와 같은 방식으로 비교).
// 결과: %TEMP%/hms-lodfade/caps/<tag>/*.png, %TEMP%/hms-lodfade/capture_<tag>.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;
using System.IO;

string root = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/";
Directory.CreateDirectory(root);
string[] cfg = (File.Exists(root + "cfg.txt") ? File.ReadAllText(root + "cfg.txt").Trim() : "current 0").Split(' ');
string tag = cfg[0];
float fadeWidth = cfg.Length > 1 ? float.Parse(cfg[1], System.Globalization.CultureInfo.InvariantCulture) : 0f;
string outDir = root + "caps/" + tag + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
sb.AppendLine($"tag={tag} fade={fadeWidth} dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");

var fFade = typeof(MeshletRenderer).GetField("lodCrossFade");
var fWidth = typeof(MeshletRenderer).GetField("lodCrossFadeWidth");
if (fadeWidth > 0f && fFade == null)
    return "이 C# 에는 lodCrossFade 가 없음";
void SetFade(MeshletRenderer r)
{
    if (fFade == null) return;
    fFade.SetValue(r, fadeWidth > 0f);
    if (fadeWidth > 0f) fWidth.SetValue(r, fadeWidth);
}

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}

const int W = 640, H = 360;
const float RW = 6f; // 월드 반지름
Vector3 O = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodfade_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 50f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.1f, 0.12f, 0.16f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.55f, 0.55f, 0.5f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 200f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    void Capture(string file)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        File.WriteAllBytes(outDir + file + ".png", tex.EncodeToPNG());
    }

    string[] names = { "Gate_400_01_LOD0_Meshlets_LOD", "CherryTree_01_LOD0_Meshlets_LOD", "Hull_Meshlets_LOD", "Cliff_02_LOD0_Meshlets_LOD" };
    float[] dists = { 1.5f, 4f, 12f, 40f };
    Vector3 dir = new Vector3(0.6f, 0.35f, -1f).normalized;
    foreach (var name in names)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        if (asset == null || !asset.hasLod) { sb.AppendLine($"{name}: no LOD asset"); continue; }
        float s = RW / asset.localBounds.extents.magnitude;
        var go = new GameObject("lodfade_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.localScale = Vector3.one * s;
        go.transform.position = O - new Vector3(0f, asset.localBounds.min.y * s, 0f); // 바닥 위
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh);
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.shadowProxyCaster = true; r.batching = false;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        SetFade(r);
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        Vector3 center = go.transform.TransformPoint(asset.localBounds.center);
        foreach (float k in dists)
        {
            float d = RW * k;
            camGo.transform.position = center + dir * d;
            camGo.transform.LookAt(center);
            cam.nearClipPlane = Mathf.Max(0.05f, d * 0.01f); cam.farClipPlane = d * 4f + 50f;
            r.debugMode = MeshletDebugMode.Lit;
            Capture($"{name}__d{k:0.#}_lit");
            r.debugMode = MeshletDebugMode.LodLevel;
            Capture($"{name}__d{k:0.#}_lod");
        }
        go.SetActive(false);
        sb.AppendLine($"{name}: ok (s {s:G4})");
    }

    // Gate 8×8 인스턴스: Direct / Indirect (청크 켬) / Indirect (청크 끔)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float R = asset.localBounds.extents.magnitude;
        float s = RW / R;
        var go = new GameObject("lodfade_grid") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.localScale = Vector3.one * s;
        go.transform.position = O - new Vector3(0f, asset.localBounds.min.y * s, 0f);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh);
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.shadowProxyCaster = true; r.batching = false;
        r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(8, 1, 8); r.gridSpacing = new Vector3(R * 2.4f, R, R * 2.4f);
        r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridMirrorRatio = 0.3f; r.gridSeed = 11;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        SetFade(r);
        r.SyncSubmeshVisibility();
        Vector3 c = go.transform.TransformPoint(new Vector3(R * 2.4f * 3.5f, asset.localBounds.center.y, R * 2.4f * 3.5f));
        camGo.transform.position = c + new Vector3(-1f, 0.35f, -1f).normalized * RW * 2.4f * 7f;
        camGo.transform.LookAt(c);
        cam.nearClipPlane = 0.5f; cam.farClipPlane = 600f;
        bool chunkWas = MeshletRenderer.lodChunkCulling;
        foreach (var (label, mode, chunks) in new (string, MeshletInstancingMode, bool)[] {
                     ("direct", MeshletInstancingMode.Direct, true), ("indirect", MeshletInstancingMode.Indirect, true), ("indirect_flat", MeshletInstancingMode.Indirect, false) })
        {
            MeshletRenderer.lodChunkCulling = chunks;
            r.instancing = mode;
            go.SetActive(true);
            r.MarkInstancesDirty(false);
            r.debugMode = MeshletDebugMode.LodLevel;
            Capture($"grid__{label}_lod");
            r.debugMode = MeshletDebugMode.Lit;
            Capture($"grid__{label}_lit");
            go.SetActive(false);
        }
        MeshletRenderer.lodChunkCulling = chunkWas;
        sb.AppendLine("grid: ok");
    }
    sb.AppendLine($"failsAfter={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + $"capture_{tag}.txt", sb.ToString());
return sb.ToString();
