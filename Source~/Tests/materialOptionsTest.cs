// URP Lit 머티리얼 옵션 1:1 검증 (2026-12-02, unity script eval, EDIT mode, 임시 DontSave — 씬 / 에셋 변경 없음):
// 스페큘러 하이라이트 끄기, 환경 반사 끄기, 클리어코트 (Complex Lit, 맵), 투명 (Alpha ± Preserve Specular / Premultiply / Additive / Multiply,
// Unlit 투명, 두 투명 물체 정렬).
// 같은 자리 / 같은 메시 (내장 구) 를 네 가지로 그린다 (뒤에 불투명 상자 + 바닥, PC_High 기본 렌더러, 장면의 메인 라이트):
//   A MeshRenderer + URP 머티리얼 (URP 머티리얼 에디터 ValidateMaterial 로 설정)
//   B MeshRenderer + Meshlet Lit / Unlit 머티리얼 (A 값 복사 + Meshlet 에디터 SetupMaterial)
//   C MeshletRenderer + Meshlet Lit / Unlit       D MeshletRenderer + URP 머티리얼
// 기대: C ≡ D, A ≈ B (같은 식), B ≈ C. Meshlet 셰이더 / 에디터가 없으면 (구현 전 측정) A / D 만.
// 케이스 필터: %TEMP%/hms-matopt/cases.txt (줄마다 케이스 이름). 결과 %TEMP%/hms-matopt/report.txt + PNG (A | B | C 또는 A | D)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;

string root = Path.Combine(Path.GetTempPath(), "hms-matopt") + "/";
Directory.CreateDirectory(root + "img/");
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} upscaler={UniversalRenderPipeline.asset.upscalerName}");
var urpLit = Shader.Find("Universal Render Pipeline/Lit");
var urpComplex = Shader.Find("Universal Render Pipeline/Complex Lit");
var urpUnlit = Shader.Find("Universal Render Pipeline/Unlit");
var mLit = Shader.Find("HuskyWork/Meshlet Lit");
var mUnlit = Shader.Find("HuskyWork/Meshlet Unlit");
System.Type T(string n) => System.Type.GetType(n);
var litSetup = T("HuskyLibs.Rendering.MeshShader.Editor.MeshletLitShaderGUI, UnityMeshShader.Editor")?.GetMethod("SetupMaterial");
var unlitSetup = T("HuskyLibs.Rendering.MeshShader.Editor.MeshletUnlitShaderGUI, UnityMeshShader.Editor")?.GetMethod("SetupMaterial");
bool haveB = T("HuskyLibs.Rendering.MeshShader.Editor.MeshletSurfaceGUI, UnityMeshShader.Editor") != null && litSetup != null && unlitSetup != null;
sb.AppendLine($"Meshlet shaders + transparent-aware editors: {haveB}");
// URP 머티리얼 에디터 (internal LitShader / UnlitShader) 의 ValidateMaterial = 키워드 / 블렌드 / 큐를 에디터와 같게
object litGui = System.Activator.CreateInstance(T("UnityEditor.Rendering.Universal.ShaderGUI.LitShader, Unity.RenderPipelines.Universal.Editor"));
object unlitGui = System.Activator.CreateInstance(T("UnityEditor.Rendering.Universal.ShaderGUI.UnlitShader, Unity.RenderPipelines.Universal.Editor"));
void UrpValidate(Material m) => (m.shader == urpUnlit ? unlitGui : litGui).GetType().GetMethod("ValidateMaterial").Invoke(m.shader == urpUnlit ? unlitGui : litGui, new object[] { m });

var temps = new List<Object>();
Material Make(Shader shader, string name, System.Action<Material> set)
{
    var m = new Material(shader) { hideFlags = HideFlags.DontSave, name = name };
    set(m);
    UrpValidate(m);
    temps.Add(m);
    return m;
}
Material ToMeshlet(Material src)
{
    bool unlit = src.shader == urpUnlit;
    var sh = unlit ? mUnlit : mLit;
    var m = new Material(sh) { hideFlags = HideFlags.DontSave, name = src.name + " (Meshlet)" };
    m.CopyPropertiesFromMaterial(src);
    m.shader = sh;
    m.globalIlluminationFlags = src.globalIlluminationFlags;
    if (src.IsKeywordEnabled("_EMISSION")) m.EnableKeyword("_EMISSION");
    (unlit ? unlitSetup : litSetup).Invoke(null, new object[] { m });
    temps.Add(m);
    return m;
}
MeshletAsset BuildAsset(Mesh mesh)
{
    var asset = ScriptableObject.CreateInstance<MeshletAsset>();
    asset.hideFlags = HideFlags.DontSave;
    asset.name = mesh.name + "_Meshlets_Temp";
    asset.sourceMesh = mesh;
    asset.SetData(MeshletBuilder.Build(mesh, asset.settings));
    temps.Add(asset);
    return asset;
}

const int W = 960, H = 600;
Vector3 O = new Vector3(-4000f, 300f, -4000f);
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);
    var camGo = new GameObject("matopt_cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 40f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 200f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.24f, 0.3f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    camGo.transform.position = O + new Vector3(0f, 3.2f, -9f);
    camGo.transform.LookAt(O + new Vector3(0f, 2f, 0f));

    var groundMat = Make(urpLit, "matopt_ground", m => m.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.47f)));
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane); ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 3f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
    // 투명이 비쳐 보일 뒤쪽 불투명 상자 (줄무늬 색)
    var backMat = Make(urpLit, "matopt_back", m => { m.SetColor("_BaseColor", new Color(0.15f, 0.45f, 0.8f)); m.SetFloat("_Smoothness", 0.3f); });
    var back = GameObject.CreatePrimitive(PrimitiveType.Cube); back.hideFlags = HideFlags.DontSave; temps.Add(back);
    Object.DestroyImmediate(back.GetComponent<Collider>());
    back.transform.position = O + new Vector3(1.2f, 1.5f, 3f); back.transform.localScale = new Vector3(3f, 3f, 0.5f);
    back.GetComponent<MeshRenderer>().sharedMaterial = backMat;

    var sphereMesh = Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
    var sphereAsset = BuildAsset(sphereMesh);
    var ccMap = new Texture2D(64, 64, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, name = "matopt_ccmap" };
    temps.Add(ccMap);
    var px = new Color32[64 * 64];
    for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
        px[y * 64 + x] = ((x / 8 + y / 8) & 1) == 0 ? new Color32(255, 255, 0, 255) : new Color32(80, 128, 0, 255);
    ccMap.SetPixels32(px); ccMap.Apply();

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
    (double psnr, double mean, int over2, int n, int differ) Compare(Color32[] a, Color32[] b, bool[] mask)
    {
        double se = 0, sum = 0; int over = 0, n = 0, differ = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (!mask[i]) continue;
            n++;
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            int mx = System.Math.Max(System.Math.Abs(dr), System.Math.Max(System.Math.Abs(dg), System.Math.Abs(db)));
            if (mx > 0) differ++;
            if (mx > 2) over++;
            se += dr * dr + dg * dg + db * db;
            sum += System.Math.Abs(dr) + System.Math.Abs(dg) + System.Math.Abs(db);
        }
        double mse = se / System.Math.Max(1, n * 3.0);
        return (mse > 0 ? 10 * System.Math.Log10(255.0 * 255.0 / mse) : 99, sum / System.Math.Max(1, n * 3.0), over, n, differ);
    }
    string F((double psnr, double mean, int over2, int n, int differ) r) => $"{r.psnr:0.0} dB, mean {r.mean:0.000}, >2/255 {r.over2 * 100.0 / System.Math.Max(1, r.n):0.00}%, differ {r.differ}";
    void SaveRow(string file, params Color32[][] imgs)
    {
        var t = new Texture2D(W * imgs.Length, H, TextureFormat.RGBA32, false);
        for (int i = 0; i < imgs.Length; i++) t.SetPixels32(i * W, 0, W, H, imgs[i]);
        t.Apply();
        File.WriteAllBytes(root + "img/" + file, t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }

    Material Glossy(Shader s, string name, System.Action<Material> extra = null) => Make(s, name, m =>
    {
        m.SetColor("_BaseColor", new Color(0.8f, 0.35f, 0.25f, 1f));
        m.SetFloat("_Metallic", 0.6f); m.SetFloat("_Smoothness", 0.85f);
        extra?.Invoke(m);
    });
    Material Clear(Shader s, string name, int blend, float preserve, float alpha) => Make(s, name, m =>
    {
        m.SetColor("_BaseColor", new Color(0.9f, 0.55f, 0.2f, alpha));
        if (m.HasProperty("_Metallic")) { m.SetFloat("_Metallic", 0.1f); m.SetFloat("_Smoothness", 0.8f); }
        m.SetFloat("_Surface", 1f); m.SetFloat("_Blend", blend);
        if (m.HasProperty("_BlendModePreserveSpecular")) m.SetFloat("_BlendModePreserveSpecular", preserve);
    });
    var cases = new (string label, Material mat, bool pair)[]
    {
        ("glossy", Glossy(urpLit, "glossy"), false),
        ("spec_off", Glossy(urpLit, "spec_off", m => m.SetFloat("_SpecularHighlights", 0f)), false),
        ("env_off", Glossy(urpLit, "env_off", m => m.SetFloat("_EnvironmentReflections", 0f)), false),
        ("clearcoat", Make(urpComplex, "clearcoat", m => { m.SetColor("_BaseColor", new Color(0.7f, 0.1f, 0.1f)); m.SetFloat("_Smoothness", 0.25f);
            m.SetFloat("_ClearCoat", 1f); m.SetFloat("_ClearCoatMask", 1f); m.SetFloat("_ClearCoatSmoothness", 0.95f); }), false),
        ("clearcoat_map", Make(urpComplex, "clearcoat_map", m => { m.SetColor("_BaseColor", new Color(0.1f, 0.3f, 0.7f)); m.SetFloat("_Smoothness", 0.3f);
            m.SetFloat("_ClearCoat", 1f); m.SetFloat("_ClearCoatMask", 0.9f); m.SetFloat("_ClearCoatSmoothness", 0.9f); m.SetTexture("_ClearCoatMap", ccMap); }), false),
        ("transparent_alpha", Clear(urpLit, "transparent_alpha", 0, 1f, 0.4f), false),
        ("transparent_alpha_nopreserve", Clear(urpLit, "transparent_alpha_nopreserve", 0, 0f, 0.4f), false),
        ("transparent_premultiply", Clear(urpLit, "transparent_premultiply", 1, 1f, 0.5f), false),
        ("transparent_additive", Clear(urpLit, "transparent_additive", 2, 1f, 0.5f), false),
        ("transparent_multiply", Clear(urpLit, "transparent_multiply", 3, 1f, 0.6f), false),
        ("unlit_transparent", Clear(urpUnlit, "unlit_transparent", 0, 0f, 0.5f), false),
        ("transparent_sort", Clear(urpLit, "transparent_sort", 0, 1f, 0.5f), true),
    };
    var filterPath = root + "cases.txt";
    var only = File.Exists(filterPath) ? new HashSet<string>(File.ReadAllLines(filterPath).Select(l => l.Trim()).Where(l => l.Length > 0)) : null;
    sb.AppendLine("case | C vs D (meshlet: Meshlet vs URP material) | B vs C (Unity shader vs meshlet) | A vs B (URP vs Meshlet shader, MeshRenderer) | A vs D (URP material: MeshRenderer vs meshlet)");
    // 정렬 케이스의 두 번째 물체 (앞쪽, 다른 색)
    var frontMat = Clear(urpLit, "transparent_sort_front", 0, 1f, 0.5f);
    frontMat.SetColor("_BaseColor", new Color(0.2f, 0.9f, 0.4f, 0.5f)); UrpValidate(frontMat);
    foreach (var cs in cases)
    {
        if (only != null && !only.Contains(cs.label)) continue;
        Material bMat = haveB ? ToMeshlet(cs.mat) : null;
        Material bFront = haveB && cs.pair ? ToMeshlet(frontMat) : null;
        float s = 4f;
        var objs = new List<(Vector3 pos, Material urp, Material meshlet)> { (O + new Vector3(0f, 2f, 0f), cs.mat, bMat) };
        if (cs.pair) objs.Add((O + new Vector3(-0.9f, 1.7f, -2.2f), frontMat, bFront));
        var mrs = new List<MeshRenderer>(); var mls = new List<MeshletRenderer>();
        foreach (var o in objs)
        {
            var mrGo = new GameObject("matopt_mr") { hideFlags = HideFlags.DontSave }; temps.Add(mrGo);
            mrGo.transform.position = o.pos; mrGo.transform.localScale = Vector3.one * s;
            mrGo.AddComponent<MeshFilter>().sharedMesh = sphereMesh;
            var mr = mrGo.AddComponent<MeshRenderer>(); mrs.Add(mr);
            mrGo.SetActive(false);
            var mlGo = new GameObject("matopt_ml") { hideFlags = HideFlags.DontSave }; temps.Add(mlGo);
            mlGo.SetActive(false);
            mlGo.transform.position = o.pos; mlGo.transform.localScale = Vector3.one * s;
            var ml = mlGo.AddComponent<MeshletRenderer>(); mls.Add(ml);
            ml.asset = sphereAsset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
            ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
        }
        void SetMR(bool on, bool meshlet) { for (int i = 0; i < mrs.Count; i++) { mrs[i].sharedMaterial = meshlet ? objs[i].meshlet : objs[i].urp; mrs[i].gameObject.SetActive(on); } }
        void SetML(bool on, bool meshlet) { for (int i = 0; i < mls.Count; i++) { mls[i].materials = new List<Material> { meshlet ? objs[i].meshlet : objs[i].urp }; mls[i].SyncSubmeshVisibility(); mls[i].gameObject.SetActive(on); } }

        SetMR(false, false); SetML(false, false);
        var groundOnly = Grab();
        SetMR(true, false); var A = Grab();
        Color32[] B = null, C = null;
        if (haveB) { SetMR(true, true); B = Grab(); }
        SetMR(false, false);
        if (haveB) { SetML(true, true); C = Grab(); }
        SetML(true, false); var D = Grab();
        SetML(false, false);
        var mask = new bool[A.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            Color32 g = groundOnly[i];
            mask[i] = !(g.r == A[i].r && g.g == A[i].g && g.b == A[i].b) || !(g.r == D[i].r && g.g == D[i].g && g.b == D[i].b);
        }
        var ad = Compare(A, D, mask);
        if (haveB)
        {
            var cd = Compare(C, D, mask); var bc = Compare(B, C, mask); var ab = Compare(A, B, mask);
            sb.AppendLine($"{cs.label,-30} | {F(cd)} | {F(bc)} | {F(ab)} | {F(ad)}  (pixels {cd.n})");
            sb.AppendLine($"    URP keywords: {string.Join(" ", cs.mat.shaderKeywords)} | queue {cs.mat.renderQueue} || Meshlet: {string.Join(" ", bMat.shaderKeywords)} | queue {bMat.renderQueue}");
            SaveRow(cs.label + ".png", A, B, C);
        }
        else
        {
            sb.AppendLine($"{cs.label,-30} | - | - | - | {F(ad)}  (pixels {ad.n})");
            SaveRow(cs.label + "_AD.png", A, D);
        }
        foreach (var mr in mrs) Object.DestroyImmediate(mr.gameObject);
        foreach (var ml in mls) Object.DestroyImmediate(ml.gameObject);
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
sb.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
File.WriteAllText(root + "report.txt", sb.ToString());
return sb.ToString();
