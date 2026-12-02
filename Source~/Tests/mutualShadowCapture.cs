// M3-2: meshlet <-> MeshRenderer mutual shadow capture (unity script eval, EDIT mode). Temp DontSave objects at (4000, 300, 4000):
// URP Lit ground, a CherryTree and a Gate placed so that the tree's shadow falls on the gate (light from the scene's sun).
//   tree meshlet -> gate MeshRenderer   (meshlet casts onto a URP receiver)
//   tree MeshRenderer -> gate meshlet   (URP caster onto a meshlet receiver)
//   both meshlet, receive on / off      (meshlet onto meshlet, + without receiving for comparison)
//   both MeshRenderer                   (URP reference)
// PNGs in %TEMP%/hms-receive/mutual_*.png
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;

string outDir = Path.Combine(Path.GetTempPath(), "hms-receive") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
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

Light sun = RenderSettings.sun != null ? RenderSettings.sun
    : Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional).OrderByDescending(l => l.intensity).First();
Vector3 toLight = -sun.transform.forward;
Vector3 shadowDir = new Vector3(-toLight.x, 0f, -toLight.z).normalized; // 그림자가 땅에 뻗는 방향
try
{
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 6f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    (GameObject mr, GameObject ml) Make(string assetName, Vector3 pos, float yaw)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        var mats = FindMaterials(asset.sourceMesh);
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f;
        var rot = Quaternion.Euler(0f, yaw, 0f);
        var a = new GameObject("HMS_MR_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(a);
        a.transform.SetPositionAndRotation(pos, rot);
        a.transform.localScale = Vector3.one * scale;
        a.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        a.AddComponent<MeshRenderer>().sharedMaterials = mats.ToArray();
        var b = new GameObject("HMS_ML_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(b);
        b.SetActive(false);
        b.transform.SetPositionAndRotation(pos, rot);
        b.transform.localScale = Vector3.one * scale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats; r.debugMode = MeshletDebugMode.Lit;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        return (a, b);
    }
    float gateYaw = Mathf.Atan2(shadowDir.x, shadowDir.z) * Mathf.Rad2Deg + 90f; // 게이트 정면이 그림자 방향과 나란하게
    var tree = Make("CherryTree_01_LOD0_Meshlets", origin, 0f);
    var gate = Make("Gate_400_01_LOD0_Meshlets", origin + shadowDir * 4.5f, gateYaw);

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_MutualCam") { hideFlags = HideFlags.DontSave };
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.35f, 0.45f, 0.6f);
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    Vector3 side = Vector3.Cross(Vector3.up, shadowDir).normalized;
    Vector3 focus = origin + shadowDir * 2.2f + Vector3.up * 2.2f;
    camGo.transform.position = focus + side * 13f + Vector3.up * 4f - shadowDir * 2f;
    camGo.transform.LookAt(focus);
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    void Shot(string name, bool treeMeshlet, bool gateMeshlet, bool receive = true)
    {
        tree.mr.SetActive(!treeMeshlet); tree.ml.SetActive(treeMeshlet);
        gate.mr.SetActive(!gateMeshlet); gate.ml.SetActive(gateMeshlet);
        tree.ml.GetComponent<MeshletRenderer>().receiveShadows = receive;
        gate.ml.GetComponent<MeshletRenderer>().receiveShadows = receive;
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(outDir + $"mutual_{name}.png", tex.EncodeToPNG());
        sb.AppendLine($"{name}: tree {(treeMeshlet ? "meshlet" : "MR")}, gate {(gateMeshlet ? "meshlet" : "MR")}, receive {receive}");
    }
    Shot("1_both_MeshRenderer", false, false);
    Shot("2_tree_meshlet_on_gate_MR", true, false);
    Shot("3_tree_MR_on_gate_meshlet", false, true);
    Shot("4_both_meshlet", true, true);
    Shot("5_both_meshlet_receive_off", true, true, false);
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
return sb.ToString();
