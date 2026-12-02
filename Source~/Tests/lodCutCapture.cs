// M8-1: LOD cut previews + "renderer draws only level 0" check.
// For every Meshlets/LOD/*_LOD.asset: renders view-independent cuts (τ = 0, median error of each level, coarsest) as CPU debug meshes
// (meshlet colors and level colors) into an offscreen RT, writes PNG strips, and compares MeshletRenderer (MeshletId, lodMode Off) of the LOD
// asset against the CPU debug mesh of level 0 (should match like non-LOD assets: silhouette identical, PSNR high).
// Output: Captures/<date>_m81-lod-build/cuts/
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

string outDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/" + System.DateTime.Now.ToString("yyyy-MM-dd") + "_m81-lod-build/cuts/";
Directory.CreateDirectory(outDir);
const int S = 384;
Vector3 origin = new Vector3(5000f, 300f, 5000f);
var sb = new StringBuilder();
var shader = Shader.Find("HuskyWork/Meshlet Debug Vertex Color");
Color[] palette =
{
    new Color(0.25f, 0.55f, 1f), new Color(0.3f, 0.85f, 0.4f), new Color(1f, 0.85f, 0.2f), new Color(1f, 0.5f, 0.15f),
    new Color(0.95f, 0.25f, 0.25f), new Color(0.8f, 0.3f, 0.9f), new Color(0.4f, 0.9f, 0.9f), new Color(0.9f, 0.9f, 0.9f),
};
var temps = new List<Object>();
try
{
    var mat = new Material(shader) { hideFlags = HideFlags.DontSave };
    temps.Add(mat);
    var rt = new RenderTexture(S, S, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodcap_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.targetTexture = rt;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = new Color(0.08f, 0.08f, 0.1f);
    cam.fieldOfView = 40f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(S, S, TextureFormat.RGBA32, false);
    temps.Add(tex);

    Color32[] Grab()
    {
        cam.Render();
        cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, S, S), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        return tex.GetPixels32();
    }

    foreach (string guid in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" }))
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(guid));
        if (asset == null || !asset.hasLod) continue;
        float R = Mathf.Max(0.01f, asset.localBounds.extents.magnitude);
        Vector3 center = origin + asset.localBounds.center;
        Vector3 dir = new Vector3(0.55f, 0.35f, -1f).normalized;
        cam.transform.position = center + dir * R * 2.9f;
        cam.transform.LookAt(center);
        cam.nearClipPlane = R * 0.05f;
        cam.farClipPlane = R * 10f;

        var levels = MeshletLodBuilder.ComputeLevelStats(asset);
        var taus = new List<(string, float)> { ("L0", 0f) };
        for (int d = 1; d < levels.Length; d++)
            if (levels[d - 1].groups > levels[d - 1].terminalGroups) taus.Add(($"L{d}", levels[d - 1].medianError));
        taus.Add(("coarsest", float.MaxValue * 0.5f));

        var strips = new[] { new List<Color32[]>(), new List<Color32[]>() };
        var line = new StringBuilder($"{asset.name}: ");
        foreach (var (label, tau) in taus)
        {
            bool[] sel = MeshletLodValidator.SelectCut(asset, tau);
            int tris = 0;
            for (int m = 0; m < sel.Length; m++) if (sel[m]) tris += (int)asset.meshlets[m].triangleCount;
            for (int variant = 0; variant < 2; variant++)
            {
                Mesh mesh = variant == 0
                    ? MeshletBuilder.CreateDebugMesh(asset, m => sel[m], null)
                    : MeshletBuilder.CreateDebugMesh(asset, m => sel[m], m => palette[Mathf.Max(0, asset.LodLevelOf(m)) % palette.Length]);
                mesh.hideFlags = HideFlags.DontSave;
                var go = new GameObject("lodcap_mesh") { hideFlags = HideFlags.DontSave };
                go.transform.position = origin;
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                go.AddComponent<MeshRenderer>().sharedMaterials = Enumerable.Repeat(mat, mesh.subMeshCount).ToArray();
                strips[variant].Add(Grab());
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(mesh);
            }
            line.Append($"{label} τ={(tau > 1e30f ? "∞" : tau.ToString("G3"))} {tris:N0}t | ");
        }
        for (int variant = 0; variant < 2; variant++)
        {
            var list = strips[variant];
            var strip = new Texture2D(S * list.Count, S, TextureFormat.RGBA32, false);
            for (int i = 0; i < list.Count; i++)
                strip.SetPixels32(i * S, 0, S, S, list[i]);
            strip.Apply();
            File.WriteAllBytes(outDir + $"{asset.name}_{(variant == 0 ? "meshlets" : "levels")}.png", strip.EncodeToPNG());
            Object.DestroyImmediate(strip);
        }

        // MeshletRenderer (GPU, MeshletId) vs CPU debug mesh of level 0 — LOD 에셋도 런타임은 레벨 0 만 그려야 한다
        Color32[] cpu, gpu;
        {
            Mesh mesh = MeshletBuilder.CreateDebugMesh(asset);
            mesh.hideFlags = HideFlags.DontSave;
            var go = new GameObject("lodcap_cpu") { hideFlags = HideFlags.DontSave };
            go.transform.position = origin;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>().sharedMaterials = Enumerable.Repeat(mat, mesh.subMeshCount).ToArray();
            cpu = Grab();
            Object.DestroyImmediate(go);
            Object.DestroyImmediate(mesh);
        }
        {
            var go = new GameObject("lodcap_gpu") { hideFlags = HideFlags.DontSave };
            go.SetActive(false);
            go.transform.position = origin;
            var mr = go.AddComponent<MeshletRenderer>();
            mr.asset = asset;
            mr.debugMode = MeshletDebugMode.MeshletId;
            mr.motionVectors = MeshletMotionVectorMode.Off;
            mr.shadowCasting = ShadowCastingMode.Off;
            mr.renderInSceneView = false;
            mr.coneCulling = false;
            mr.lodMode = MeshletLodMode.Off; // M8-2 부터 기본 Auto — 레벨 0 비교이므로 끈다
            go.SetActive(true);
            Grab();
            gpu = Grab();
            Object.DestroyImmediate(go);
        }
        Color32 bg = cpu[0];
        int silCpu = 0, silGpu = 0, silDiff = 0;
        double se = 0;
        for (int i = 0; i < cpu.Length; i++)
        {
            bool a = !cpu[i].Equals(bg), b = !gpu[i].Equals(bg);
            if (a) silCpu++;
            if (b) silGpu++;
            if (a != b) silDiff++;
            int dr = cpu[i].r - gpu[i].r, dg = cpu[i].g - gpu[i].g, db = cpu[i].b - gpu[i].b;
            se += dr * dr + dg * dg + db * db;
        }
        double mse = se / (cpu.Length * 3.0);
        double psnr = mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99;
        var pair = new Texture2D(S * 2, S, TextureFormat.RGBA32, false);
        pair.SetPixels32(0, 0, S, S, cpu);
        pair.SetPixels32(S, 0, S, S, gpu);
        pair.Apply();
        File.WriteAllBytes(outDir + $"{asset.name}_level0_cpu_vs_gpu.png", pair.EncodeToPNG());
        Object.DestroyImmediate(pair);
        line.Append($"level0 CPU vs GPU: silhouette {silCpu}/{silGpu} px, mismatch {silDiff} px, PSNR {psnr:0.0} dB");
        sb.AppendLine(line.ToString());
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "_log.txt", sb.ToString());
return sb.ToString();
