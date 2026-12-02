// 잎 면적 보존 (2026-11-27): CherryTree 한 그루, 같은 물리 거리 (원래 반지름 R = 6.17 m 기준 4 ~ 64 R) 에서
//   레벨 0 (lodMode Off) vs Auto τ 1 px — 면적 보존 끔 (메모리 빌드) / 켬 (저장된 에셋).
//   덮인 픽셀 수 (배경과 다른 픽셀) 비율, Lit PSNR (레벨 0 기준), 삼각형 수 (CPU 컷). 1280×720, FOV 60, 편집 모드 오프스크린.
// Result -> %TEMP%/hms-lod/foliage_tree.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Collections.Generic;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
var temps = new List<Object>();
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var settings = saved.settings.Clone();
    settings.lod.areaPreservation = MeshletLodAreaPreservation.Off;
    var off = ScriptableObject.CreateInstance<MeshletAsset>();
    off.hideFlags = HideFlags.DontSave; off.name = "CherryTree_LOD_areaOff"; off.sourceMesh = saved.sourceMesh; off.settings = settings;
    off.SetData(MeshletLodBuilder.Build(saved.sourceMesh, settings));
    temps.Add(off);
    var mats = new List<Material>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(saved.sourceMesh));
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true)) if (mf.sharedMesh == saved.sourceMesh) { mats.AddRange(mf.GetComponent<MeshRenderer>().sharedMaterials); break; }

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_FoliageTreeCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    Color bg = new Color(0.42f, 0.45f, 0.36f);
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = bg;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.renderShadows = false; acd.antialiasing = AntialiasingMode.None;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    Vector3 origin = new Vector3(9000f, 300f, 9000f);
    Vector3 center = origin + off.localBounds.center;
    float R = off.localBounds.extents.magnitude;
    var go = new GameObject("HMS_FoliageTree") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.materials = mats; r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
    r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = MeshletDebugMode.Lit;
    void Use(MeshletAsset a) { go.SetActive(false); r.asset = a; r.SyncSubmeshVisibility(); go.SetActive(true); }
    Color32[] Shot()
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    Color32 bg32 = bg;
    int Cover(Color32[] p) => p.Count(c => Mathf.Abs(c.r - bg32.r) + Mathf.Abs(c.g - bg32.g) + Mathf.Abs(c.b - bg32.b) > 6);
    double Psnr(Color32[] a, Color32[] b)
    {
        double se = 0;
        for (int i = 0; i < a.Length; i++) { int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b; se += dr * dr + dg * dg + db * db; }
        double mse = se / (3.0 * a.Length);
        return mse <= 0 ? 99.0 : 10.0 * System.Math.Log10(255.0 * 255.0 / mse);
    }
    float projScale = H * 0.5f / Mathf.Tan(30f * Mathf.Deg2Rad);
    int CpuTris(MeshletAsset a, Vector3 camObj)
    {
        int t = 0;
        for (int m = 0; m < a.meshletCount; m++)
        {
            var l = a.lods[m];
            if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, cam.nearClipPlane, projScale) <= 1f &&
                1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, cam.nearClipPlane, projScale))
                t += (int)a.meshlets[m].triangleCount;
        }
        return t;
    }
    sb.AppendLine($"R (원래 바운드) {R:0.00} m, 저장된 에셋 바운드 {saved.localBounds.extents.magnitude:0.00} m, 정점 {off.vertices.Length} → {saved.vertices.Length}");
    sb.AppendLine("거리 | 레벨 0 덮인 px | 면적 보존 끔: 덮인 비율 / Lit PSNR / 삼각형 | 면적 보존 켬: 덮인 비율 / Lit PSNR / 삼각형");
    foreach (float k in new[] { 4f, 8f, 16f, 32f, 64f })
    {
        cam.nearClipPlane = R * 0.05f; cam.farClipPlane = R * 200f;
        camGo.transform.position = center + new Vector3(0.4f, 0.2f, -1f).normalized * (R * k);
        camGo.transform.LookAt(center);
        Vector3 camObj = camGo.transform.position - origin;
        Use(off); r.lodMode = MeshletLodMode.Off; var l0 = Shot();
        r.lodMode = MeshletLodMode.Auto; var a0 = Shot(); int t0 = CpuTris(off, camObj);
        Use(saved); r.lodMode = MeshletLodMode.Auto; var a1 = Shot(); int t1 = CpuTris(saved, camObj);
        int c = Cover(l0);
        sb.AppendLine($"{k,3}R ({R * k:0} m) | {c,6} | {Cover(a0) / (float)c:0.000} / {Psnr(l0, a0):0.0} dB / {t0,6} | {Cover(a1) / (float)c:0.000} / {Psnr(l0, a1):0.0} dB / {t1,6}");
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount}");
}
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "foliage_tree.txt"), sb.ToString());
return sb.ToString();
