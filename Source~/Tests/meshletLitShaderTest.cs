// "HuskyWork/Meshlet Lit" 1:1 검증 (2026-12-01, unity script eval, EDIT mode, 임시 DontSave — 씬 / 에셋 변경 없음).
// 같은 자리 / 같은 메시에서 네 가지를 번갈아 그린다 (그림자 + SSAO + URP Lit 바닥, PC_High 기본 렌더러, 장면의 메인 라이트):
//   A MeshRenderer + 원본 URP Lit 머티리얼          B MeshRenderer + Meshlet Lit 머티리얼 (원본 값 복사 + MeshletLitShaderGUI.SetupMaterial)
//   C MeshletRenderer + Meshlet Lit 머티리얼         D MeshletRenderer + 원본 URP Lit 머티리얼
// 기대: C ≡ D (네이티브가 두 셰이더를 같은 값으로 읽음 — 바이트 동일), B ≈ C (같은 셰이딩 코드, 래스터 / 보간만 다름), A ≈ B (URP Lit 대비).
// 비교 영역 = 물체 / 그림자가 있는 픽셀 (바닥만 그린 그림과 다른 곳). 결과 %TEMP%/hms-meshletlit/shadertest.txt + PNG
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

string root = Path.Combine(Path.GetTempPath(), "hms-meshletlit") + "/";
Directory.CreateDirectory(root + "shadertest/");
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");
var shader = Shader.Find("HuskyWork/Meshlet Lit");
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
Material ToMeshletLit(Material src)
{
    var m = new Material(shader) { hideFlags = HideFlags.DontSave, name = src.name + " (Meshlet Lit)" };
    m.CopyPropertiesFromMaterial(src);
    m.shader = shader;
    m.globalIlluminationFlags = src.globalIlluminationFlags;
    if (src.IsKeywordEnabled("_EMISSION")) m.EnableKeyword("_EMISSION");
    MeshletLitShaderGUI.SetupMaterial(m);
    temps.Add(m);
    return m;
}
const int W = 960, H = 600;
Vector3 O = new Vector3(4000f, 300f, 4000f);
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var camGo = new GameObject("meshletlittest_cam") { hideFlags = HideFlags.DontSave };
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
    var sandstone = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Sandstone_Mat.mat");
    var concrete = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Concrete_02_Mat.mat");
    // 알파 클립 URP Lit: 잎 서브메시 (3) 에 벚꽃 아틀라스 + _AlphaClip / _ALPHATEST_ON / AlphaToMask / 양면 (URP Lit 에디터와 같은 설정, a2cLayerTest 와 같음)
    var leafSrc = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Garden/Art/Vegetation/Materials/CherryTree_Mat.mat");
    var leafClip = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave, name = "HMS_LeafClip" };
    leafClip.SetTexture("_BaseMap", leafSrc.GetTexture("_BaseMap"));
    leafClip.SetFloat("_AlphaClip", 1f); leafClip.SetFloat("_Cutoff", 0.5f); leafClip.SetFloat("_AlphaToMask", 1f); leafClip.SetFloat("_Cull", 0f);
    leafClip.SetFloat("_Smoothness", 0.2f);
    leafClip.EnableKeyword("_ALPHATEST_ON");
    leafClip.renderQueue = (int)RenderQueue.AlphaTest;
    leafClip.SetOverrideTag("RenderType", "TransparentCutout");
    temps.Add(leafClip);
    var treeClip = FindMaterials(treeAsset.sourceMesh);
    treeClip[3] = leafClip;
    var cases = new (string label, MeshletAsset asset, List<Material> mats, float dist, int msaa)[]
    {
        ("gate", gateAsset, FindMaterials(gateAsset.sourceMesh), 16f, 1),
        ("gate_specular", gateAsset, Enumerable.Repeat(sandstone, gateAsset.submeshCount).ToList(), 16f, 1),
        ("gate_detail", gateAsset, Enumerable.Repeat(concrete, gateAsset.submeshCount).ToList(), 16f, 1),
        ("tree_opaque", treeAsset, FindMaterials(treeAsset.sourceMesh), 11f, 1),
        ("tree_opaque_msaa4", treeAsset, FindMaterials(treeAsset.sourceMesh), 11f, 4),
        ("tree_alphaclip", treeAsset, treeClip, 11f, 1),
        ("tree_alphaclip_msaa4", treeAsset, treeClip, 11f, 4),
    };
    sb.AppendLine("case | C vs D (meshlet: Meshlet Lit vs URP Lit material) | B vs C (Unity shader vs meshlet) | A vs B (URP Lit vs Meshlet Lit, MeshRenderer) | A vs C");
    foreach (var cs in cases)
    {
        var mlMats = cs.mats.Select(ToMeshletLit).ToList();
        float s = 6f / cs.asset.localBounds.extents.magnitude;
        Vector3 pos = O - new Vector3(0f, cs.asset.localBounds.min.y * s, 0f);
        // MeshRenderer
        var mrGo = new GameObject("meshletlittest_mr") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * s;
        mrGo.AddComponent<MeshFilter>().sharedMesh = cs.asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        // MeshletRenderer
        var mlGo = new GameObject("meshletlittest_ml") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = pos; mlGo.transform.localScale = Vector3.one * s;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = cs.asset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
        ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
        Vector3 center = mrGo.transform.TransformPoint(cs.asset.localBounds.center);
        camGo.transform.position = center + new Vector3(0.6f, 0.35f, -1f).normalized * cs.dist;
        camGo.transform.LookAt(center);

        mrGo.SetActive(false);
        var groundOnly = Grab(cs.msaa);
        mrGo.SetActive(true);
        mr.sharedMaterials = cs.mats.ToArray();
        var A = Grab(cs.msaa);
        mr.sharedMaterials = mlMats.ToArray();
        var B = Grab(cs.msaa);
        mrGo.SetActive(false);
        ml.materials = mlMats; ml.SyncSubmeshVisibility(); mlGo.SetActive(true);
        var C = Grab(cs.msaa);
        ml.materials = cs.mats; ml.SyncSubmeshVisibility();
        var D = Grab(cs.msaa);
        mlGo.SetActive(false);
        var mask = new bool[A.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            Color32 g = groundOnly[i];
            mask[i] = !(g.r == A[i].r && g.g == A[i].g && g.b == A[i].b) || !(g.r == C[i].r && g.g == C[i].g && g.b == C[i].b);
        }
        var cd = Compare(C, D, mask); var bc = Compare(B, C, mask); var ab = Compare(A, B, mask); var ac = Compare(A, C, mask);
        string F((double psnr, double mean, int over2, int n, int differ) r) => $"{r.psnr:0.0} dB, mean {r.mean:0.000}, >2/255 {r.over2 * 100.0 / System.Math.Max(1, r.n):0.00}%, differ {r.differ}";
        sb.AppendLine($"{cs.label,-22} | {F(cd)} | {F(bc)} | {F(ab)} | {F(ac)}  (pixels {cd.n})");
        sb.AppendLine($"    keywords: {string.Join(" ", mlMats[0].shaderKeywords)} | queue {mlMats[0].renderQueue}");
        SaveRow(cs.label + ".png", A, B, C);
        Object.DestroyImmediate(mlGo); Object.DestroyImmediate(mrGo);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount}");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + "shadertest.txt", sb.ToString());
return sb.ToString();
