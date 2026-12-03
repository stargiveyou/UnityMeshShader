// 상위 레벨 128 정점 채택 검증 (2026-11-27): 화면 화질 — 이전 설정 (상위 레벨 64v/124t, 메모리 빌드) vs 저장된 새 에셋 (128v/128t).
// lodImageTest 와 같은 지표: 같은 카메라에서 레벨 0 (lodMode Off) 대비 Auto τ 1 px — 실루엣 (Normal 뷰, 배경 검정) 잃은 / 얻은 픽셀,
// 핀홀 (Auto 에서 배경인데 레벨 0 은 물체이고 4-이웃 중 3개 이상 물체), Lit PSNR, CPU 컷 삼각형 / meshlet. 1280×720, FOV 60, 거리 1 ~ 64 R.
// 2026-12-03 (상위 레벨 64 정점으로 되돌림): %TEMP%/hms-lod/upper_quality_before.txt 에 "128" 이 있으면 before = 상위 레벨 128v/128t (11-27 ~ 12-03 기본값),
//   after = 저장된 에셋 (그때는 64v). 파일이 없으면 위 11-27 비교 그대로.
// Result -> %TEMP%/hms-lod/upper_quality.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Collections.Generic;
using System.Linq;
using System.Text;

const int W = 1280, H = 720;
Vector3 origin = new Vector3(5000f, 300f, 5000f);
Vector3 dir = new Vector3(0.55f, 0.35f, -1f).normalized;
float[] distances = { 1f, 2f, 4f, 8f, 16f, 32f, 64f };
var sb = new StringBuilder();
string beforeFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "upper_quality_before.txt");
int beforeUpper = System.IO.File.Exists(beforeFile) ? int.Parse(System.IO.File.ReadAllText(beforeFile).Trim()) : 0;
var temps = new List<Object>();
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
    var camGo = new GameObject("HMS_UpperQualityCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.fieldOfView = 60f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    Color32[] Grab()
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    bool Fg(Color32 c) => c.r > 0 || c.g > 0 || c.b > 0;
    double Psnr(Color32[] a, Color32[] b)
    {
        double se = 0;
        for (int i = 0; i < a.Length; i++) { int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b; se += dr * dr + dg * dg + db * db; }
        double mse = se / (a.Length * 3.0);
        return mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99;
    }
    int totalPinholes0 = 0, totalPinholes1 = 0;
    foreach (string path in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p))
    {
        var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        var s = saved.settings.Clone();
        s.lod.upperLevelMaxVertices = beforeUpper; s.lod.upperLevelMaxTriangles = beforeUpper; // 이전 설정
        var before = ScriptableObject.CreateInstance<MeshletAsset>();
        before.hideFlags = HideFlags.DontSave; before.name = saved.name + "_before"; before.sourceMesh = saved.sourceMesh; before.settings = s;
        before.SetData(MeshletLodBuilder.Build(saved.sourceMesh, s));
        temps.Add(before);
        float R = before.localBounds.extents.magnitude;
        Vector3 center = origin + before.localBounds.center;
        var go = new GameObject("HMS_UpperQuality") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = origin;
        var r = go.AddComponent<MeshletRenderer>();
        r.materials = FindMaterials(saved.sourceMesh); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.batching = false; r.lodPixelError = 1f;
        sb.AppendLine($"== {saved.name} (R {R:G4}): before ({(beforeUpper == 0 ? 64 : beforeUpper)}v) | after (saved, upper {saved.maxVertices}v)");
        foreach (float k in distances)
        {
            cam.transform.position = center + dir * (R * k);
            cam.transform.LookAt(center);
            cam.nearClipPlane = R * 0.01f; cam.farClipPlane = R * (k + 4f);
            float projScale = cam.pixelHeight * 0.5f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            Vector3 camObj = cam.transform.position - origin;
            var cols = new List<string>();
            foreach (var (asset, idx) in new[] { (before, 0), (saved, 1) })
            {
                go.SetActive(false); r.asset = asset; r.SyncSubmeshVisibility(); go.SetActive(true);
                r.debugMode = MeshletDebugMode.Normal; r.lodMode = MeshletLodMode.Off; var baseN = Grab();
                r.lodMode = MeshletLodMode.Auto; var lodN = Grab();
                int fgBase = 0, lost = 0, gained = 0, pinholes = 0;
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                    {
                        int i = y * W + x; bool b = Fg(baseN[i]), l = Fg(lodN[i]);
                        if (b) fgBase++;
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
                if (idx == 0) totalPinholes0 += pinholes; else totalPinholes1 += pinholes;
                r.debugMode = MeshletDebugMode.Lit; r.lodMode = MeshletLodMode.Off; var baseLit = Grab();
                r.lodMode = MeshletLodMode.Auto; var lodLit = Grab();
                int cutTris = 0, cutM = 0;
                for (int m = 0; m < asset.meshletCount; m++)
                {
                    MeshletLod l = asset.lods[m];
                    if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, cam.nearClipPlane, projScale) <= 1f &&
                        1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, cam.nearClipPlane, projScale))
                    { cutTris += (int)asset.meshlets[m].triangleCount; cutM++; }
                }
                cols.Add($"{cutM,4} m {cutTris,6} t, silhouette {fgBase,6} −{lost,4} +{gained,4}, pinholes {pinholes,2}, Lit {Psnr(baseLit, lodLit),4:0.0} dB");
            }
            sb.AppendLine($"  {k,3}R: {cols[0]} | {cols[1]}");
        }
        go.SetActive(false);
    }
    sb.AppendLine($"total pinholes before {totalPinholes0}, after {totalPinholes1}");
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "upper_quality.txt"), sb.ToString());
return sb.ToString();
