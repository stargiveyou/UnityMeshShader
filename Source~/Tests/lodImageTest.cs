// M8-2: LOD 화면 검사 (edit mode, offscreen RT, 임시 DontSave 오브젝트 — 씬 변경 없음).
// 1) 크랙: Normal 뷰 (배경 검정, 물체는 항상 밝음) 로 같은 카메라에서 lodMode Off(레벨 0) vs Auto(τ = 1 px) → 실루엣 차이,
//    "핀홀" = Auto 에서 배경인데 레벨 0 에서는 물체이고 Auto 의 4-이웃 중 3개 이상이 물체인 픽셀 (실루엣 안 구멍 = 크랙 후보).
// 2) 화질: Lit (원본 머티리얼) Off vs Auto PSNR, 삼각형 수 (CPU 컷).
// 3) 그림: 컬링 고정(freezeCulling)으로 먼 카메라의 컷을 고정한 뒤 가까이서 LodLevel 뷰 → 거리별 컷 모습 (cuts_<asset>.png).
// 4) Direct ≡ Indirect: 8×8 인스턴스 격자를 비스듬히 (거리마다 다른 컷) LodLevel / Lit 뷰 바이트 비교.
// Output: Captures/<date>_m82-lod-runtime/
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

string outDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/" + System.DateTime.Now.ToString("yyyy-MM-dd") + "_m82-lod-runtime/";
Directory.CreateDirectory(outDir);
const int W = 1280, H = 720;
Vector3 origin = new Vector3(5000f, 300f, 5000f);
Vector3 dir = new Vector3(0.55f, 0.35f, -1f).normalized;
float[] distances = { 1f, 2f, 4f, 8f, 16f, 32f, 64f };
var sb = new StringBuilder();
var temps = new List<Object>();

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh != null ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rend = mf.GetComponent<MeshRenderer>(); if (rend) list.AddRange(rend.sharedMaterials); break; }
    return list;
}

try
{
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("lodimg_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.targetTexture = rt;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.fieldOfView = 60f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);

    Color32[] Grab()
    {
        cam.Render();
        cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    bool Fg(Color32 c) => c.r > 0 || c.g > 0 || c.b > 0;
    double Psnr(Color32[] a, Color32[] b)
    {
        double se = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            se += dr * dr + dg * dg + db * db;
        }
        double mse = se / (a.Length * 3.0);
        return mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99;
    }
    void SaveStrip(string file, List<Color32[]> images, int w, int h)
    {
        var strip = new Texture2D(w * images.Count, h, TextureFormat.RGBA32, false);
        for (int i = 0; i < images.Count; i++) strip.SetPixels32(i * w, 0, w, h, images[i]);
        strip.Apply();
        File.WriteAllBytes(outDir + file, strip.EncodeToPNG());
        Object.DestroyImmediate(strip);
    }
    Color32[] Crop(Color32[] src, int cw, int ch)
    {
        var dst = new Color32[cw * ch];
        int x0 = (W - cw) / 2, y0 = (H - ch) / 2;
        for (int y = 0; y < ch; y++) System.Array.Copy(src, (y0 + y) * W + x0, dst, y * cw, cw);
        return dst;
    }

    int totalPinholes = 0;
    foreach (string guid in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" }))
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(guid));
        if (asset == null || !asset.hasLod) continue;
        float R = asset.localBounds.extents.magnitude;
        Vector3 center = origin + asset.localBounds.center;
        var go = new GameObject("lodimg_" + asset.name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = origin;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset;
        r.materials = FindMaterials(asset.sourceMesh);
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.batching = false;
        r.lodPixelError = 1f;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        sb.AppendLine($"== {asset.name} (R {R:G4}, mats {r.materials.Count})");

        // 1) + 2)
        foreach (float k in distances)
        {
            cam.transform.position = center + dir * (R * k);
            cam.transform.LookAt(center);
            cam.nearClipPlane = R * 0.01f;
            cam.farClipPlane = R * (k + 4f);
            r.debugMode = MeshletDebugMode.Normal;
            r.lodMode = MeshletLodMode.Off;
            Color32[] baseN = Grab();
            r.lodMode = MeshletLodMode.Auto;
            Color32[] lodN = Grab();
            int fgBase = 0, fgLod = 0, lost = 0, gained = 0, pinholes = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    bool b = Fg(baseN[i]), l = Fg(lodN[i]);
                    if (b) fgBase++;
                    if (l) fgLod++;
                    if (b && !l)
                    {
                        lost++;
                        if (x > 0 && y > 0 && x < W - 1 && y < H - 1)
                        {
                            int n = (Fg(lodN[i - 1]) ? 1 : 0) + (Fg(lodN[i + 1]) ? 1 : 0) + (Fg(lodN[i - W]) ? 1 : 0) + (Fg(lodN[i + W]) ? 1 : 0);
                            if (n >= 3) pinholes++;
                        }
                    }
                    if (!b && l) gained++;
                }
            totalPinholes += pinholes;
            r.debugMode = MeshletDebugMode.Lit;
            r.lodMode = MeshletLodMode.Off;
            Color32[] baseLit = Grab();
            r.lodMode = MeshletLodMode.Auto;
            Color32[] lodLit = Grab();
            float projScale = cam.pixelHeight * 0.5f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            Vector3 camObj = cam.transform.position - origin;
            int cutTris = 0;
            for (int m = 0; m < asset.meshletCount; m++)
            {
                MeshletLod l = asset.lods[m];
                if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, cam.nearClipPlane, projScale) <= 1f &&
                    1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, cam.nearClipPlane, projScale))
                    cutTris += (int)asset.meshlets[m].triangleCount;
            }
            sb.AppendLine($"  {k,4:0.#}R: tris {asset.sourceTriangleCount:N0} -> {cutTris:N0} ({cutTris / (float)asset.sourceTriangleCount:P0}) | silhouette {fgBase} px -> {fgLod} px " +
                          $"(lost {lost}, gained {gained}, pinholes {pinholes}) | Lit PSNR {Psnr(baseLit, lodLit):0.0} dB, Normal PSNR {Psnr(baseN, lodN):0.0} dB");
            if (k == 8f)
                SaveStrip($"{asset.name}_8R_base_lod_lit.png", new List<Color32[]> { baseLit, lodLit }, W, H);
        }

        // 3) 컷 고정 그림: 먼 카메라에서 고정 → 2.6R 에서 LodLevel 뷰
        var cuts = new List<Color32[]>();
        r.debugMode = MeshletDebugMode.LodLevel;
        r.lodMode = MeshletLodMode.Auto;
        foreach (float k in new[] { 1f, 4f, 8f, 16f, 32f, 64f })
        {
            r.freezeCulling = false;
            r.ClearFrozenCulling();
            cam.transform.position = center + dir * (R * k);
            cam.transform.LookAt(center);
            cam.nearClipPlane = R * 0.01f;
            cam.farClipPlane = R * (k + 4f);
            r.freezeCulling = true;
            cam.Render(); // Freeze (이 카메라의 평면·위치·FOV)
            cam.transform.position = center + dir * (R * 2.6f);
            cam.transform.LookAt(center);
            cam.farClipPlane = R * 8f;
            cuts.Add(Crop(Grab(), 640, 640));
        }
        r.freezeCulling = false;
        r.ClearFrozenCulling();
        SaveStrip($"cuts_{asset.name}.png", cuts, 640, 640);

        // 4) Direct ≡ Indirect (8×8 인스턴스, 비스듬한 카메라 → 인스턴스마다 다른 컷)
        r.instanceSource = MeshletInstanceSource.Grid;
        r.gridCount = new Vector3Int(8, 1, 8);
        r.gridSpacing = Vector3.one * (R * 2.2f);
        r.gridRandomYaw = 180f;
        r.gridScaleRange = new Vector2(0.7f, 1.3f);
        r.gridMirrorRatio = 0.3f;
        r.gridSeed = 5;
        cam.transform.position = origin + new Vector3(-R * 10f, R * 3f, -R * 10f);
        cam.transform.LookAt(origin + new Vector3(R * 4f, 0f, R * 4f));
        cam.nearClipPlane = R * 0.05f;
        cam.farClipPlane = R * 60f;
        foreach (var mode in new[] { MeshletDebugMode.LodLevel, MeshletDebugMode.Lit })
        {
            r.debugMode = mode;
            r.instancing = MeshletInstancingMode.Direct;
            r.MarkInstancesDirty();
            Color32[] direct = Grab();
            r.instancing = MeshletInstancingMode.Indirect;
            r.MarkInstancesDirty();
            Color32[] indirect = Grab();
            bool same = direct.SequenceEqual(indirect);
            sb.AppendLine($"  instanced 8x8 {mode}: Direct {(same ? "==" : "!=")} Indirect (PSNR {Psnr(direct, indirect):0.0} dB)");
            if (mode == MeshletDebugMode.LodLevel)
                SaveStrip($"{asset.name}_instanced_lodlevel.png", new List<Color32[]> { direct }, W, H);
        }
        r.instancing = MeshletInstancingMode.Off;
        go.SetActive(false);
    }
    sb.AppendLine($"total pinholes {totalPinholes}");
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "lodImageTest.txt", sb.ToString());
return sb.ToString();
