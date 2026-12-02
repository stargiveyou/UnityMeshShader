// 패럴랙스 (URP Lit _PARALLAXMAP) + 머티리얼 텍스처 12 칸 검증 (2026-12-02, unity script eval, EDIT mode, 임시 DontSave — 씬 / 에셋 변경 없음).
// 같은 자리 / 같은 메시에서 번갈아 그린다 (그림자 + URP Lit 바닥, PC_High 기본 렌더러, 장면의 메인 라이트):
//   A  MeshRenderer + URP Lit (패럴랙스)            B  MeshRenderer + Meshlet Lit (A 값 복사 + MeshletLitShaderGUI.SetupMaterial)
//   C  MeshletRenderer + Meshlet Lit                 D  MeshletRenderer + URP Lit (A 와 같은 머티리얼)
//   E  MeshletRenderer + URP Lit 에서 _PARALLAXMAP 만 끈 복사본 = 이번 변경 전 동작 (예전 리더는 패럴랙스를 읽지 않았다)
//   N  MeshRenderer + URP Lit 에서 _PARALLAXMAP 만 끈 복사본 (패럴랙스 효과 크기)
// 기대: A ≡ B (Unity 셰이더 = URP Lit), C ≡ D (네이티브가 두 머티리얼을 같게 읽음), A vs C ≫ A vs E (패럴랙스가 맞게 들어감)
//   A vs C 는 패럴랙스 없는 머티리얼의 MeshRenderer vs meshlet 수준 (래스터 / 보간 차이) + 뷰 방향 보간 위치 차이 (네이티브는 픽셀에서).
// 케이스: 큐브 / 구 (런타임 MeshletAsset) / Gate, 텍스처 9 칸 (베이스 / 노멀 / 메탈릭 / AO / 이미션 / 디테일 3 / 높이),
//   Clamp 높이 맵 + 타일링 2 (textureClampMask 슬롯 8), SSAO 끔 (프리패스 영향 분리).
// 결과: %TEMP%/hms-parallax/report.txt + PNG (A | C | E 한 줄, 차이 ×8)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;

string root = Path.Combine(Path.GetTempPath(), "hms-parallax") + "/";
Directory.CreateDirectory(root);
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} urp={MeshletUrpLighting.available}");
var meshletLit = Shader.Find("HuskyWork/Meshlet Lit");
var urpLit = Shader.Find("Universal Render Pipeline/Lit");
var temps = new List<Object>();
ScriptableRendererFeature ssaoFeature = null;
bool ssaoWas = false;
{
    var urp = GraphicsSettings.currentRenderPipeline;
    var list = urp != null ? (ScriptableRendererData[])urp.GetType().GetField("m_RendererDataList",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(urp) : null;
    ssaoFeature = list?[0]?.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    ssaoWas = ssaoFeature != null && ssaoFeature.isActive;
}
sb.AppendLine($"ssao feature={(ssaoFeature != null)} active={ssaoWas}");

Material Copy(Material src, string suffix)
{
    var m = new Material(src) { hideFlags = HideFlags.DontSave, name = src.name + suffix };
    temps.Add(m);
    return m;
}
Material ToMeshletLit(Material src)
{
    var m = new Material(meshletLit) { hideFlags = HideFlags.DontSave, name = src.name + " (Meshlet Lit)" };
    m.CopyPropertiesFromMaterial(src);
    m.shader = meshletLit;
    m.globalIlluminationFlags = src.globalIlluminationFlags;
    if (src.IsKeywordEnabled("_EMISSION")) m.EnableKeyword("_EMISSION");
    MeshletLitShaderGUI.SetupMaterial(m);
    temps.Add(m);
    return m;
}
Material NoParallax(Material src)
{
    var m = Copy(src, " (no parallax)");
    m.DisableKeyword("_PARALLAXMAP");
    return m;
}
Texture2D ClampCopy(Texture2D src)
{
    var t = new Texture2D(src.width, src.height, src.format, src.mipmapCount, !src.isDataSRGB) { hideFlags = HideFlags.DontSave, name = src.name + "_Clamp" };
    Graphics.CopyTexture(src, t);
    t.wrapMode = TextureWrapMode.Clamp;
    t.filterMode = src.filterMode;
    t.anisoLevel = src.anisoLevel;
    temps.Add(t);
    return t;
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
Vector3 O = new Vector3(4000f, 300f, 4000f);
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var camGo = new GameObject("parallaxtest_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 45f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 200f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.24f, 0.3f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var groundMat = new Material(urpLit) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.47f));
    temps.Add(groundMat);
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
    Color32[] Diff(Color32[] a, Color32[] b)
    {
        var d = new Color32[a.Length];
        for (int i = 0; i < a.Length; i++)
            d[i] = new Color32((byte)System.Math.Min(255, System.Math.Abs(a[i].r - b[i].r) * 8), (byte)System.Math.Min(255, System.Math.Abs(a[i].g - b[i].g) * 8),
                               (byte)System.Math.Min(255, System.Math.Abs(a[i].b - b[i].b) * 8), 255);
        return d;
    }
    void SaveRow(string file, params Color32[][] imgs)
    {
        var t = new Texture2D(W * imgs.Length, H, TextureFormat.RGBA32, false);
        for (int i = 0; i < imgs.Length; i++) t.SetPixels32(i * W, 0, W, H, imgs[i]);
        t.Apply();
        File.WriteAllBytes(root + file, t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }

    // 머티리얼: URP 샘플 HeightMapOn (베이스 / 메탈릭 / 노멀 / 높이 = 동전, _Parallax 0.04)
    string samples = "Assets/Samples/Universal Render Pipeline/17.6.0/URP Package Samples/Shaders/Lit/Materials/";
    var heightMapOn = AssetDatabase.LoadAssetAtPath<Material>(samples + "HeightMapOn.mat");
    if (heightMapOn == null) throw new System.Exception("HeightMapOn.mat 없음");
    var coins = Copy(heightMapOn, " (copy)");
    // 텍스처 9 칸: + AO (높이 맵 재사용) + 이미션 + 디테일 (Concrete_02_Mat 의 디테일 텍스처)
    var concrete = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/Concrete_02_Mat.mat");
    var all9 = Copy(heightMapOn, " (9 textures)");
    all9.SetTexture("_OcclusionMap", heightMapOn.GetTexture("_ParallaxMap")); all9.EnableKeyword("_OCCLUSIONMAP");
    all9.SetTexture("_EmissionMap", heightMapOn.GetTexture("_BaseMap")); all9.SetColor("_EmissionColor", new Color(0.15f, 0.08f, 0.02f));
    all9.globalIlluminationFlags = MaterialGlobalIlluminationFlags.RealtimeEmissive; all9.EnableKeyword("_EMISSION");
    all9.SetTexture("_DetailMask", concrete.GetTexture("_DetailMask") ?? Texture2D.whiteTexture);
    all9.SetTexture("_DetailAlbedoMap", concrete.GetTexture("_DetailAlbedoMap"));
    all9.SetTexture("_DetailNormalMap", concrete.GetTexture("_DetailNormalMap"));
    all9.SetTextureScale("_DetailAlbedoMap", new Vector2(4f, 4f));
    all9.SetFloat("_DetailAlbedoMapScale", 1f); all9.SetFloat("_DetailNormalMapScale", 1f);
    all9.EnableKeyword("_DETAIL_MULX2");
    // Clamp 높이 맵 + 베이스 타일링 2 (가장자리 바깥 = Clamp, textureClampMask 슬롯 8)
    var clamp = Copy(heightMapOn, " (clamp height, tiling 2)");
    clamp.SetTexture("_ParallaxMap", ClampCopy((Texture2D)heightMapOn.GetTexture("_ParallaxMap")));
    clamp.SetTextureScale("_BaseMap", new Vector2(2f, 2f)); clamp.SetTextureOffset("_BaseMap", new Vector2(-0.5f, -0.5f));

    var cubeMesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
    var sphereMesh = Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx");
    var cubeAsset = BuildAsset(cubeMesh);
    var sphereAsset = BuildAsset(sphereMesh);
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var cases = new (string label, MeshletAsset asset, Material mat, float size, Vector3 dir, float dist, bool ssao)[]
    {
        ("cube", cubeAsset, coins, 3f, new Vector3(0.7f, 0.55f, -1f), 6.5f, true),
        ("cube_grazing", cubeAsset, coins, 3f, new Vector3(1.4f, 0.25f, -1f), 6f, true),
        ("cube_no_ssao", cubeAsset, coins, 3f, new Vector3(0.7f, 0.55f, -1f), 6.5f, false),
        ("sphere", sphereAsset, coins, 3f, new Vector3(0.6f, 0.35f, -1f), 6f, true),
        ("gate", gateAsset, coins, 12f, new Vector3(0.6f, 0.35f, -1f), 16f, true),
        ("cube_9_textures", cubeAsset, all9, 3f, new Vector3(0.7f, 0.55f, -1f), 6.5f, true),
        ("cube_clamp_tiling2", cubeAsset, clamp, 3f, new Vector3(0.7f, 0.55f, -1f), 6.5f, true),
    };
    sb.AppendLine("case | A vs B (URP Lit vs Meshlet Lit, MeshRenderer) | C vs D (meshlet: Meshlet Lit vs URP Lit) | A vs C (URP Lit MR vs meshlet, 지금) | A vs E (변경 전: 패럴랙스 무시) | A vs N (패럴랙스 효과)");
    foreach (var cs in cases)
    {
        if (ssaoFeature != null) ssaoFeature.SetActive(cs.ssao);
        int subs = cs.asset.submeshCount;
        var mats = Enumerable.Repeat(cs.mat, subs).ToArray();
        var mlMats = Enumerable.Repeat(ToMeshletLit(cs.mat), subs).ToList();
        var npMats = Enumerable.Repeat(NoParallax(cs.mat), subs).ToList();
        float s = cs.size / (2f * cs.asset.localBounds.extents.magnitude);
        Vector3 pos = O - new Vector3(0f, cs.asset.localBounds.min.y * s, 0f);
        var mrGo = new GameObject("parallaxtest_mr") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * s;
        mrGo.AddComponent<MeshFilter>().sharedMesh = cs.asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        var mlGo = new GameObject("parallaxtest_ml") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = pos; mlGo.transform.localScale = Vector3.one * s;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = cs.asset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
        ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
        Vector3 center = mrGo.transform.TransformPoint(cs.asset.localBounds.center);
        camGo.transform.position = center + cs.dir.normalized * cs.dist;
        camGo.transform.LookAt(center);

        mrGo.SetActive(false);
        var groundOnly = Grab();
        mrGo.SetActive(true);
        mr.sharedMaterials = mats;
        var A = Grab();
        mr.sharedMaterials = mlMats.ToArray();
        var B = Grab();
        mr.sharedMaterials = npMats.ToArray();
        var N = Grab();
        mrGo.SetActive(false);
        ml.materials = mlMats; ml.SyncSubmeshVisibility(); mlGo.SetActive(true);
        var C = Grab();
        ml.materials = mats.ToList(); ml.SyncSubmeshVisibility();
        var D = Grab();
        ml.materials = npMats; ml.SyncSubmeshVisibility();
        var E = Grab();
        mlGo.SetActive(false);
        var mask = new bool[A.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            Color32 g = groundOnly[i];
            mask[i] = !(g.r == A[i].r && g.g == A[i].g && g.b == A[i].b) || !(g.r == C[i].r && g.g == C[i].g && g.b == C[i].b);
        }
        string F((double psnr, double mean, int over2, int n, int differ) r) => $"{r.psnr:0.0} dB, mean {r.mean:0.000}, >2/255 {r.over2 * 100.0 / System.Math.Max(1, r.n):0.00}%, differ {r.differ}";
        var ab = Compare(A, B, mask);
        sb.AppendLine($"{cs.label,-20} | {F(ab)} | {F(Compare(C, D, mask))} | {F(Compare(A, C, mask))} | {F(Compare(A, E, mask))} | {F(Compare(A, N, mask))}  (pixels {ab.n}, ssao {cs.ssao})");
        sb.AppendLine($"    meshlet reader: {MeshletMaterialReader.Read(cs.mat).Summary()} | Meshlet Lit keywords: {string.Join(" ", mlMats[0].shaderKeywords)}");
        SaveRow(cs.label + ".png", A, C, E);
        SaveRow(cs.label + "_diff.png", Diff(A, C), Diff(A, E));
        Object.DestroyImmediate(mlGo); Object.DestroyImmediate(mrGo);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    if (ssaoFeature != null) ssaoFeature.SetActive(ssaoWas);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + "report.txt", sb.ToString());
return sb.ToString();
