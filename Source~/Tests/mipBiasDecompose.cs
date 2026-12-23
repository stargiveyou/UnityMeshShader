// 나무 알파 클립 B vs C 차이를 패스별로 나눈다: 업스케일러 (DLSS / Bilinear) × 그림자 × SSAO (2026-12-02, 문서 global-mip-bias.md).
// unity script eval, EDIT mode, 임시 DontSave. 업스케일러는 메모리에서만 바꾸고 되돌린다 (에셋 dirty 없음). 결과 %TEMP%/hms-alpha/report.txt + B|C PNG.
// B = MeshRenderer + Meshlet Lit, C = MeshletRenderer + Meshlet Lit (meshletLitShaderTest 의 tree_alphaclip 과 같은 장면).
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

string root = Path.Combine(Path.GetTempPath(), "hms-alpha") + "/";
Directory.CreateDirectory(root);
var sb = new StringBuilder();
var asset = UniversalRenderPipeline.asset;
string upWas = asset.upscalerName;
// URP 17.7 부터 upscalerName 은 읽기 전용이라 프로젝트의 업스케일러로만 잰다
var upscalerProp = typeof(UniversalRenderPipelineAsset).GetProperty("upscalerName");
var shader = Shader.Find("HuskyWork/Meshlet Lit");
var temps = new List<Object>();
ScriptableRendererFeature ssaoFeature = null;
{
    var list = (ScriptableRendererData[])asset.GetType().GetField("m_RendererDataList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(asset);
    ssaoFeature = list[0].rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
}
bool ssaoWas = ssaoFeature != null && ssaoFeature.isActive;
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh));
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { list.AddRange(mf.GetComponent<MeshRenderer>().sharedMaterials); break; }
    return list;
}
Material ToMeshletLit(Material src)
{
    var m = new Material(shader) { hideFlags = HideFlags.DontSave };
    m.CopyPropertiesFromMaterial(src); m.shader = shader; m.globalIlluminationFlags = src.globalIlluminationFlags;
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
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);
    var camGo = new GameObject("alphadec_cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 45f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 200f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.24f, 0.3f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.47f)); temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 10f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
    Color32[] Grab()
    {
        var rt = RenderTexture.GetTemporary(new RenderTextureDescriptor(W, H, RenderTextureFormat.ARGB32, 24) { msaaSamples = 1 });
        cam.targetTexture = rt;
        cam.Render(); cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
        RenderTexture.active = prev; cam.targetTexture = null; RenderTexture.ReleaseTemporary(rt);
        return tex.GetPixels32();
    }
    string Cmp(Color32[] a, Color32[] b, Color32[] g)
    {
        double se = 0; int n = 0, over = 0;
        for (int i = 0; i < a.Length; i++)
        {
            bool m = !(g[i].r == a[i].r && g[i].g == a[i].g && g[i].b == a[i].b) || !(g[i].r == b[i].r && g[i].g == b[i].g && g[i].b == b[i].b);
            if (!m) continue;
            n++;
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            if (System.Math.Max(System.Math.Abs(dr), System.Math.Max(System.Math.Abs(dg), System.Math.Abs(db))) > 2) over++;
            se += dr * dr + dg * dg + db * db;
        }
        double mse = se / System.Math.Max(1, n * 3.0);
        return $"{(mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99):0.0} dB (>2/255 {over * 100.0 / System.Math.Max(1, n):0.00}%, px {n})";
    }
    var treeAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var leafSrc = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Garden/Art/Vegetation/Materials/CherryTree_Mat.mat");
    var leafClip = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave, name = "HMS_LeafClip" };
    leafClip.SetTexture("_BaseMap", leafSrc.GetTexture("_BaseMap"));
    leafClip.SetFloat("_AlphaClip", 1f); leafClip.SetFloat("_Cutoff", 0.5f); leafClip.SetFloat("_AlphaToMask", 1f); leafClip.SetFloat("_Cull", 0f);
    leafClip.SetFloat("_Smoothness", 0.2f); leafClip.EnableKeyword("_ALPHATEST_ON");
    leafClip.renderQueue = (int)RenderQueue.AlphaTest; leafClip.SetOverrideTag("RenderType", "TransparentCutout");
    temps.Add(leafClip);
    var mats = FindMaterials(treeAsset.sourceMesh); mats[3] = leafClip;
    var mlMats = mats.Select(ToMeshletLit).ToList();
    float s = 6f / treeAsset.localBounds.extents.magnitude;
    Vector3 pos = O - new Vector3(0f, treeAsset.localBounds.min.y * s, 0f);
    var mrGo = new GameObject("alphadec_mr") { hideFlags = HideFlags.DontSave }; temps.Add(mrGo);
    mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * s;
    mrGo.AddComponent<MeshFilter>().sharedMesh = treeAsset.sourceMesh;
    var mr = mrGo.AddComponent<MeshRenderer>(); mr.sharedMaterials = mlMats.ToArray();
    var mlGo = new GameObject("alphadec_ml") { hideFlags = HideFlags.DontSave }; temps.Add(mlGo);
    mlGo.SetActive(false);
    mlGo.transform.position = pos; mlGo.transform.localScale = Vector3.one * s;
    var ml = mlGo.AddComponent<MeshletRenderer>();
    ml.asset = treeAsset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
    ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
    ml.materials = mlMats; ml.SyncSubmeshVisibility();
    Vector3 center = mrGo.transform.TransformPoint(treeAsset.localBounds.center);
    camGo.transform.position = center + new Vector3(0.6f, 0.35f, -1f).normalized * 11f;
    camGo.transform.LookAt(center);
    var configs = new (bool shadows, bool ssao)[] { (true, true), (false, true), (true, false), (false, false) };
    foreach (string up in upscalerProp.CanWrite ? new[] { upWas, "Bilinear" } : new[] { upWas })
    {
        if (upscalerProp.CanWrite) upscalerProp.SetValue(asset, up);
        foreach (var cfg in configs)
        {
            acd.renderShadows = cfg.shadows;
            if (ssaoFeature != null) ssaoFeature.SetActive(cfg.ssao);
            mrGo.SetActive(false); mlGo.SetActive(false);
            var g = Grab();
            mrGo.SetActive(true);
            var B = Grab();
            mrGo.SetActive(false); mlGo.SetActive(true);
            var C = Grab();
            mlGo.SetActive(false);
            Vector4 bias = Shader.GetGlobalVector("_GlobalMipBias"), scaled = Shader.GetGlobalVector("_ScaledScreenParams");
            sb.AppendLine($"{up,-32} shadows {cfg.shadows,-5} ssao {cfg.ssao,-5} | B vs C {Cmp(B, C, g)} | mipBias {bias.x:0.00} scaled {scaled.x:0}x{scaled.y:0}");
            string tag = (up == "Bilinear" ? "bilinear" : "dlss") + (cfg.shadows ? "_sh" : "") + (cfg.ssao ? "_ao" : "");
            var t = new Texture2D(W * 2, H, TextureFormat.RGBA32, false);
            t.SetPixels32(0, 0, W, H, B); t.SetPixels32(W, 0, W, H, C); t.Apply();
            File.WriteAllBytes(root + tag + "_BC.png", t.EncodeToPNG());
            Object.DestroyImmediate(t);
        }
    }
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    if (upscalerProp.CanWrite) upscalerProp.SetValue(asset, upWas);
    if (ssaoFeature != null) ssaoFeature.SetActive(ssaoWas);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine("restored upscaler=" + asset.upscalerName);
File.WriteAllText(root + "report.txt", sb.ToString());
return sb.ToString();
