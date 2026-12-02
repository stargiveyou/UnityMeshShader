// meshlet URP Lit PS 회귀 캡처 (2026-12-01, 표면 / 조명 코드를 MeshletLitShared.hlsl 로 옮기기 전후 비교용, EDIT mode, 임시 DontSave).
// MeshletRenderer (LOD 없는 에셋) 만 그린다: Gate 원본 머티리얼 (metallic), Sandstone (_SPECULAR_SETUP), Concrete_02 (_DETAIL_MULX2),
// 알파 클립 잎 (MSAA 4 → 알파 투 커버리지 / MSAA 1), 씬 벚나무 머티리얼 (커스텀 셰이더 VegetationSSS), 와이어 / 하이라이트 오버레이.
// 그림자 + SSAO 프리패스 + 바닥 (PC_High 기본 렌더러). 설정 %TEMP%/hms-meshletlit/tag.txt. 결과 caps/<tag>/*.png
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

string root = Path.Combine(Path.GetTempPath(), "hms-meshletlit") + "/";
Directory.CreateDirectory(root);
string tag = File.Exists(root + "tag.txt") ? File.ReadAllText(root + "tag.txt").Trim() : "current";
string outDir = root + "caps/" + tag + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
sb.AppendLine($"tag={tag} dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
const int W = 640, H = 400;
Vector3 O = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var camGo = new GameObject("meshletlit_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 45f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 200f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.24f, 0.3f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.47f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 10f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    void Capture(string file, int msaa)
    {
        var rt = RenderTexture.GetTemporary(new RenderTextureDescriptor(W, H, RenderTextureFormat.ARGB32, 24) { msaaSamples = msaa });
        cam.targetTexture = rt;
        cam.Render(); cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        cam.targetTexture = null;
        RenderTexture.ReleaseTemporary(rt);
        File.WriteAllBytes(outDir + file + ".png", tex.EncodeToPNG());
    }
    MeshletRenderer Make(string name, MeshletAsset asset, List<Material> mats, float worldRadius, out Vector3 center)
    {
        var go = new GameObject("meshletlit_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        float s = worldRadius / asset.localBounds.extents.magnitude;
        go.transform.localScale = Vector3.one * s;
        go.transform.position = O - new Vector3(0f, asset.localBounds.min.y * s, 0f);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off; r.batching = false;
        r.shadowCasting = ShadowCastingMode.On; r.receiveShadows = true; r.lodMode = MeshletLodMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.SyncSubmeshVisibility();
        center = go.transform.TransformPoint(asset.localBounds.center);
        return r;
    }
    void Look(Vector3 center, float dist)
    {
        camGo.transform.position = center + new Vector3(0.6f, 0.35f, -1f).normalized * dist;
        camGo.transform.LookAt(center);
    }

    var gate = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var tree = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var gateMats = FindMaterials(gate.sourceMesh);
    var sandstone = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Sandstone_Mat.mat");
    var concrete = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Concrete_02_Mat.mat");
    foreach (var (label, mats) in new (string, List<Material>)[] {
                 ("gate", gateMats),
                 ("gate_spec", Enumerable.Repeat(sandstone, gate.submeshCount).ToList()),
                 ("gate_detail", Enumerable.Repeat(concrete, gate.submeshCount).ToList()) })
    {
        var r = Make(label, gate, mats, 6f, out Vector3 c);
        r.gameObject.SetActive(true);
        Look(c, 16f);
        Capture(label, 1);
        if (label == "gate")
        {
            r.wireframe = true; Capture("gate_wire", 1); r.wireframe = false;
        }
        r.gameObject.SetActive(false);
    }
    // 나무: FBX 기본 머티리얼 (URP Lit, 알파 클립 잎) / 씬 벚나무 머티리얼 (VegetationSSS 커스텀 셰이더)
    var treeFbxMats = FindMaterials(tree.sourceMesh);
    var group = Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Exclude).FirstOrDefault(g => g.name.Contains("tree"));
    var sceneMats = group != null ? (group.GetLODs()[0].renderers[0] as MeshRenderer).sharedMaterials.ToList() : treeFbxMats;
    sb.AppendLine("scene tree shaders: " + string.Join(", ", sceneMats.Select(m => m ? m.shader.name : "null")));
    sb.AppendLine("fbx tree shaders: " + string.Join(", ", treeFbxMats.Select(m => m ? m.shader.name : "null")));
    foreach (var (label, mats) in new (string, List<Material>)[] { ("tree_fbx", treeFbxMats), ("tree_scene", sceneMats) })
    {
        var r = Make(label, tree, mats, 6f, out Vector3 c);
        r.gameObject.SetActive(true);
        Look(c, 11f);
        Capture(label, 1);
        Capture(label + "_msaa4", 4);
        r.gameObject.SetActive(false);
    }
    sb.AppendLine($"ok fails={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + $"capture_{tag}.txt", sb.ToString());
return sb.ToString();
