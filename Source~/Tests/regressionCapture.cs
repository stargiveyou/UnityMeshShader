// Meshlet regression capture (2026-11-26 P0): renders every example MeshletAsset in several configurations into an offscreen RT
// (temp DontSave objects far above the scene) and writes raw RGBA bytes + PNG per configuration into caps/<tag>/.
// tag = contents of <root>/tag.txt (default "current"). Compare two tags with regressionCompare.py.
// Deterministic: two runs of the same DLL are byte-identical (verified 2026-11-26), so any diff is a real change.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;
using System.IO;

string root = "C:/Users/Husky/AppData/Local/Temp/hms-regression/";
Directory.CreateDirectory(root);
string tag = File.Exists(root + "tag.txt") ? File.ReadAllText(root + "tag.txt").Trim() : "current";
// <root>/lodoff.txt 가 있으면 LOD 를 끈다 (레벨 0 만 — 2026-12-03 정점 출력 64 선언 경로 확인용)
bool lodOff = File.Exists(root + "lodoff.txt");
string outDir = root + "caps/" + tag + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
sb.AppendLine($"tag={tag} dll={MeshShaderNative.dllName} lodOff={lodOff} failsBefore={MeshShaderNative.failCount}");

string[] assetNames = { "Gate_400_01_LOD0_Meshlets", "CherryTree_01_LOD0_Meshlets", "Hull_Meshlets", "Cliff_02_LOD0_Meshlets" };
// (label, debugMode, instancing)
var configs = new (string label, MeshletDebugMode mode, MeshletInstancingMode inst)[]
{
    ("off_meshlet", MeshletDebugMode.MeshletId, MeshletInstancingMode.Off),
    ("off_triangle", MeshletDebugMode.TriangleId, MeshletInstancingMode.Off),
    ("off_lit", MeshletDebugMode.Lit, MeshletInstancingMode.Off),
    ("direct_instance", MeshletDebugMode.InstanceId, MeshletInstancingMode.Direct),
    ("direct_lit", MeshletDebugMode.Lit, MeshletInstancingMode.Direct),
    ("indirect_instance", MeshletDebugMode.InstanceId, MeshletInstancingMode.Indirect),
    ("indirect_lit", MeshletDebugMode.Lit, MeshletInstancingMode.Indirect),
};
const int W = 512, H = 384;
Vector3 origin = new Vector3(0f, 600000f, 0f);

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    if (mesh == null) return list;
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh));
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

var temps = new List<Object>();
try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { name = "p0cap", antiAliasing = 1 };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("p0cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.targetTexture = rt;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.fieldOfView = 50f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    foreach (var name in assetNames)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{name}.asset");
        if (asset == null) { sb.AppendLine($"{name}: asset missing"); continue; }
        var mats = FindMaterials(asset.sourceMesh);
        float R = Mathf.Max(0.01f, asset.localBounds.extents.magnitude);
        Vector3 center = origin + asset.localBounds.center;
        var go = new GameObject("p0_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = origin;
        var mr = go.AddComponent<MeshletRenderer>();
        mr.asset = asset;
        mr.materials = mats;
        mr.motionVectors = MeshletMotionVectorMode.Off;
        if (lodOff)
            mr.lodMode = MeshletLodMode.Off;
        // 그림자 없는 기준 장면 (P0 기준 이미지). M3-3 부터 프록시 캐스터 덕분에 meshlet 혼자서도 그림자가 생기므로 명시적으로 끈다.
        mr.shadowCasting = ShadowCastingMode.Off;
        mr.renderInSceneView = false;
        mr.gridCount = new Vector3Int(4, 1, 4);
        mr.gridSpacing = Vector3.one * (R * 2.2f);
        mr.gridRandomYaw = 180f;
        mr.gridScaleRange = new Vector2(0.7f, 1.2f);
        mr.gridMirrorRatio = 0.35f;
        mr.gridSeed = 7;
        go.SetActive(true);
        sb.Append($"{name}: R={R:F2} mats={mats.Count} lod={mr.lodActive} ");
        // warm-up (first draw after creation can be skipped while buffers/materials are set up)
        cam.transform.position = center + new Vector3(0.55f, 0.45f, -1f).normalized * R * 2.4f;
        cam.transform.LookAt(center);
        cam.Render();
        cam.Render();

        foreach (var c in configs)
        {
            mr.debugMode = c.mode;
            mr.instancing = c.inst;
            mr.MarkInstancesDirty(false);
            bool inst = c.inst != MeshletInstancingMode.Off;
            Vector3 dir = new Vector3(0.55f, 0.45f, -1f).normalized;
            float dist = inst ? R * 2.2f * 4.2f : R * 2.4f;
            Vector3 target = inst ? origin + new Vector3(0f, asset.localBounds.center.y, 0f) : center;
            cam.transform.position = target + dir * dist;
            cam.transform.LookAt(target);
            cam.nearClipPlane = Mathf.Max(0.01f, dist * 0.01f);
            cam.farClipPlane = dist * 10f;
            cam.Render();
            cam.Render();
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
            tex.Apply();
            RenderTexture.active = prev;
            var raw = tex.GetRawTextureData();
            File.WriteAllBytes(outDir + $"{name}__{c.label}.raw", raw);
            File.WriteAllBytes(outDir + $"{name}__{c.label}.png", tex.EncodeToPNG());
            int covered = 0;
            for (int i = 0; i < raw.Length; i += 4)
                if (raw[i] != 0 || raw[i + 1] != 0 || raw[i + 2] != 0) ++covered;
            sb.Append($"{c.label}={covered * 100f / (W * H):F1}%/{mr.effectiveInstancing}/{mr.instanceCount} ");
        }
        go.SetActive(false); // keep later assets' captures clean
        sb.AppendLine();
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) // cameras before their RTs
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"failsAfter={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "_log.txt", sb.ToString());
return sb.ToString();
