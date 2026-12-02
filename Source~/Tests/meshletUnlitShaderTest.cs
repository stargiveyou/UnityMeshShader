// "HuskyWork/Meshlet Unlit" 1:1 검증 (2026-12-02, unity script eval, EDIT mode, 임시 DontSave — 씬 / 에셋 변경 없음).
// meshletLitShaderTest 와 같은 방식. 같은 자리 / 같은 메시에서 네 가지를 번갈아 그린다 (SSAO + URP Lit 바닥, PC_High 기본 렌더러):
//   A MeshRenderer + URP Unlit 머티리얼             B MeshRenderer + Meshlet Unlit 머티리얼 (A 값 복사 + MeshletUnlitShaderGUI.SetupMaterial)
//   C MeshletRenderer + Meshlet Unlit 머티리얼       D MeshletRenderer + URP Unlit 머티리얼
// 기대: C ≡ D (네이티브가 두 셰이더를 같은 값으로 읽음), B ≈ C (같은 셰이딩 코드), A ≈ B (URP Unlit 대비).
// 그림자 드리우기는 끈다 (URP Unlit 은 ShadowCaster 패스가 없다) — 마지막 케이스 tree_shadows 만 켬 (B / C / D 만 그림자, A 는 없음).
// Meshlet Unlit 셰이더가 없으면 (구현 전 측정) A / D 만. 결과 %TEMP%/hms-meshletunlit/shadertest.txt + PNG (A | B | C)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;

string root = Path.Combine(Path.GetTempPath(), "hms-meshletunlit") + "/";
Directory.CreateDirectory(root + "shadertest/");
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} upscaler={UniversalRenderPipeline.asset.upscalerName}");
var urpUnlit = Shader.Find("Universal Render Pipeline/Unlit");
var meshletUnlit = Shader.Find("HuskyWork/Meshlet Unlit");
var setup = System.Type.GetType("HuskyLibs.Rendering.MeshShader.Editor.MeshletUnlitShaderGUI, UnityMeshShader.Editor")?.GetMethod("SetupMaterial");
bool haveB = meshletUnlit != null && setup != null;
sb.AppendLine($"Meshlet Unlit shader {(meshletUnlit != null)} GUI {(setup != null)}");
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
var temps = new List<Object>();
// URP Unlit 머티리얼 (URP Unlit 에디터와 같은 설정): 베이스 맵 / 색, 알파 클립이면 _ALPHATEST_ON + AlphaToMask + AlphaTest 큐
Material MakeUnlit(string name, Texture baseMap, Vector2 scale, Vector2 offset, Color color, bool clip, bool twoSided)
{
    var m = new Material(urpUnlit) { hideFlags = HideFlags.DontSave, name = name };
    m.SetTexture("_BaseMap", baseMap);
    m.SetTextureScale("_BaseMap", scale); m.SetTextureOffset("_BaseMap", offset);
    m.SetColor("_BaseColor", color);
    m.SetFloat("_Cull", twoSided ? 0f : 2f);
    m.SetFloat("_AlphaClip", clip ? 1f : 0f);
    m.SetFloat("_AlphaToMask", clip ? 1f : 0f);
    if (clip) m.EnableKeyword("_ALPHATEST_ON");
    m.renderQueue = clip ? (int)RenderQueue.AlphaTest : (int)RenderQueue.Geometry;
    m.SetOverrideTag("RenderType", clip ? "TransparentCutout" : "Opaque");
    temps.Add(m);
    return m;
}
Material FromLit(Material lit, bool clip, bool twoSided)
{
    Texture t = lit && lit.HasProperty("_BaseMap") ? lit.GetTexture("_BaseMap") : null;
    Vector2 sc = t ? lit.GetTextureScale("_BaseMap") : Vector2.one, of = t ? lit.GetTextureOffset("_BaseMap") : Vector2.zero;
    Color c = lit && lit.HasProperty("_BaseColor") ? lit.GetColor("_BaseColor") : Color.white;
    return MakeUnlit((lit ? lit.name : "none") + " (URP Unlit)", t, sc, of, c, clip, twoSided);
}
Material ToMeshletUnlit(Material src)
{
    var m = new Material(meshletUnlit) { hideFlags = HideFlags.DontSave, name = src.name + " (Meshlet Unlit)" };
    m.CopyPropertiesFromMaterial(src);
    m.shader = meshletUnlit;
    setup.Invoke(null, new object[] { m });
    temps.Add(m);
    return m;
}
const int W = 960, H = 600;
Vector3 O = new Vector3(4000f, 300f, 4000f);
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
bool fogWas = RenderSettings.fog; FogMode fogModeWas = RenderSettings.fogMode; Color fogColorWas = RenderSettings.fogColor; float fogDensityWas = RenderSettings.fogDensity;
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var camGo = new GameObject("meshletunlittest_cam") { hideFlags = HideFlags.DontSave };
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

    // 데칼 (decalTest 와 같은 URP 기본 Decal.mat, 위에서 아래로)
    var decalMat = AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Decal.mat");
    var decalGo = new GameObject("meshletunlittest_decal") { hideFlags = HideFlags.DontSave };
    decalGo.SetActive(false);
    temps.Add(decalGo);
    var decal = decalGo.AddComponent<DecalProjector>();
    decal.material = decalMat;

    Color32[] Grab(int msaa)
    {
        var rt = RenderTexture.GetTemporary(new RenderTextureDescriptor(W, H, RenderTextureFormat.ARGB32, 24) { msaaSamples = msaa });
        cam.targetTexture = rt;
        cam.Render(); cam.Render(); cam.Render();
        var prev = RenderTexture.active;
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        cam.targetTexture = null;
        RenderTexture.ReleaseTemporary(rt);
        return tex.GetPixels32();
    }
    (double psnr, double mean, int over2, int n, int differ) Compare(Color32[] a, Color32[] b, bool[] mask)
    {
        double se = 0, sum = 0; int over = 0, n = 0, differ = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (!mask[i]) continue;
            n++;
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            int m = System.Math.Max(System.Math.Abs(dr), System.Math.Max(System.Math.Abs(dg), System.Math.Abs(db)));
            if (m > 0) differ++;
            if (m > 2) over++;
            se += dr * dr + dg * dg + db * db;
            sum += System.Math.Abs(dr) + System.Math.Abs(dg) + System.Math.Abs(db);
        }
        double mse = se / System.Math.Max(1, n * 3.0);
        return (mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99, sum / System.Math.Max(1, n * 3.0), over, n, differ);
    }
    void SaveRow(string file, params Color32[][] imgs)
    {
        var t = new Texture2D(W * imgs.Length, H, TextureFormat.RGBA32, false);
        for (int i = 0; i < imgs.Length; i++) t.SetPixels32(i * W, 0, W, H, imgs[i]);
        t.Apply();
        File.WriteAllBytes(root + "shadertest/" + file, t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }

    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var treeAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var gateTex = FindMaterials(gateAsset.sourceMesh).Select(m => FromLit(m, false, false)).ToList();
    var gateColor = Enumerable.Range(0, gateAsset.submeshCount).Select(_ => MakeUnlit("HMS_UnlitColor", null, Vector2.one, Vector2.zero, new Color(0.85f, 0.45f, 0.2f), false, false)).ToList();
    var treeLit = FindMaterials(treeAsset.sourceMesh);
    var leafSrc = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Garden/Art/Vegetation/Materials/CherryTree_Mat.mat");
    var treeClip = treeLit.Select(m => FromLit(m, false, false)).ToList();
    treeClip[3] = MakeUnlit("HMS_LeafClip (URP Unlit)", leafSrc.GetTexture("_BaseMap"), Vector2.one, Vector2.zero, Color.white, true, true);
    var cases = new (string label, MeshletAsset asset, List<Material> mats, float dist, int msaa, bool fog, bool decal, bool shadows)[]
    {
        ("gate_tex", gateAsset, gateTex, 16f, 1, false, false, false),
        ("gate_color", gateAsset, gateColor, 16f, 1, false, false, false),
        ("gate_fog", gateAsset, gateTex, 16f, 1, true, false, false),
        ("gate_decal", gateAsset, gateTex, 16f, 1, false, true, false),
        ("tree_alphaclip", treeAsset, treeClip, 11f, 1, false, false, false),
        ("tree_alphaclip_msaa4", treeAsset, treeClip, 11f, 4, false, false, false),
        ("tree_shadows", treeAsset, treeClip, 11f, 1, false, false, true),
    };
    var filterPath = root + "cases.txt";
    var only = File.Exists(filterPath) ? new HashSet<string>(File.ReadAllLines(filterPath).Select(l => l.Trim()).Where(l => l.Length > 0)) : null;
    sb.AppendLine("case | C vs D (meshlet: Meshlet Unlit vs URP Unlit material) | B vs C (Unity shader vs meshlet) | A vs B (URP Unlit vs Meshlet Unlit, MeshRenderer) | A vs D (URP Unlit: MeshRenderer vs meshlet)");
    foreach (var cs in cases)
    {
        if (only != null && !only.Contains(cs.label)) continue;
        var mlMats = haveB ? cs.mats.Select(ToMeshletUnlit).ToList() : null;
        float s = 6f / cs.asset.localBounds.extents.magnitude;
        Vector3 pos = O - new Vector3(0f, cs.asset.localBounds.min.y * s, 0f);
        RenderSettings.fog = cs.fog;
        if (cs.fog) { RenderSettings.fogMode = FogMode.ExponentialSquared; RenderSettings.fogDensity = 0.045f; RenderSettings.fogColor = new Color(0.75f, 0.6f, 0.45f); }
        var mrGo = new GameObject("meshletunlittest_mr") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * s;
        mrGo.AddComponent<MeshFilter>().sharedMesh = cs.asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        mr.shadowCastingMode = cs.shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        var mlGo = new GameObject("meshletunlittest_ml") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = pos; mlGo.transform.localScale = Vector3.one * s;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = cs.asset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
        ml.shadowCasting = cs.shadows ? ShadowCastingMode.On : ShadowCastingMode.Off; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
        Vector3 center = mrGo.transform.TransformPoint(cs.asset.localBounds.center);
        camGo.transform.position = center + new Vector3(0.6f, 0.35f, -1f).normalized * cs.dist;
        camGo.transform.LookAt(center);
        if (cs.decal)
        {
            Bounds wb = mr.bounds;
            float span = Mathf.Max(wb.size.x, wb.size.z) * 0.8f, depth = wb.size.y + 1.5f;
            decalGo.SetActive(false);
            decalGo.transform.SetPositionAndRotation(new Vector3(center.x, wb.max.y + 0.5f, center.z), Quaternion.Euler(90f, 20f, 0f));
            decal.size = new Vector3(span, span, depth);
            decal.pivot = new Vector3(0f, 0f, depth * 0.5f);
            decalGo.SetActive(true);
        }

        mrGo.SetActive(false);
        var groundOnly = Grab(cs.msaa);
        mrGo.SetActive(true);
        mr.sharedMaterials = cs.mats.ToArray();
        var A = Grab(cs.msaa);
        Color32[] B = null, C = null;
        if (haveB)
        {
            mr.sharedMaterials = mlMats.ToArray();
            B = Grab(cs.msaa);
        }
        mrGo.SetActive(false);
        mlGo.SetActive(true);
        if (haveB)
        {
            ml.materials = mlMats; ml.SyncSubmeshVisibility();
            C = Grab(cs.msaa);
        }
        ml.materials = cs.mats; ml.SyncSubmeshVisibility();
        var D = Grab(cs.msaa);
        mlGo.SetActive(false);
        decalGo.SetActive(false);
        var mask = new bool[A.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            Color32 g = groundOnly[i];
            mask[i] = !(g.r == A[i].r && g.g == A[i].g && g.b == A[i].b) || !(g.r == D[i].r && g.g == D[i].g && g.b == D[i].b);
        }
        string F((double psnr, double mean, int over2, int n, int differ) r) => $"{r.psnr:0.0} dB, mean {r.mean:0.000}, >2/255 {r.over2 * 100.0 / System.Math.Max(1, r.n):0.00}%, differ {r.differ}";
        var ad = Compare(A, D, mask);
        if (haveB)
        {
            var cd = Compare(C, D, mask); var bc = Compare(B, C, mask); var ab = Compare(A, B, mask);
            sb.AppendLine($"{cs.label,-22} | {F(cd)} | {F(bc)} | {F(ab)} | {F(ad)}  (pixels {cd.n})");
            sb.AppendLine($"    keywords: {string.Join(" ", mlMats[mlMats.Count - 1].shaderKeywords)} | queue {mlMats[mlMats.Count - 1].renderQueue}");
            SaveRow(cs.label + ".png", A, B, C);
        }
        else
        {
            sb.AppendLine($"{cs.label,-22} | - | - | - | {F(ad)}  (pixels {ad.n})");
            SaveRow(cs.label + "_AD.png", A, D);
        }
        Object.DestroyImmediate(mlGo); Object.DestroyImmediate(mrGo);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    RenderSettings.fog = fogWas; RenderSettings.fogMode = fogModeWas; RenderSettings.fogColor = fogColorWas; RenderSettings.fogDensity = fogDensityWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
File.WriteAllText(root + "shadertest.txt", sb.ToString());
return sb.ToString();
