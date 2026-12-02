// URP DBuffer 데칼 검증 (2026-12-02, unity script eval, EDIT mode, 임시 DontSave — 씬 / 에셋 변경 없음, 데칼 기능 설정은 끝나면 되돌린다).
// 같은 자리 / 같은 메시에서 번갈아 그린다 (그림자 + URP Lit 바닥, PC_High 기본 렌더러 = DBuffer 데칼 + 데칼 레이어, 장면의 메인 라이트).
// 데칼 투영기 2 개 (위에서 아래로): URP 기본 Decal.mat (베이스 색 + 노멀) / Terminal DetailDecal_Mat (베이스 색 + MAOS).
//   A  MeshRenderer + URP Lit                         B  MeshRenderer + Meshlet Lit (A 값 복사 + MeshletLitShaderGUI.SetupMaterial)
//   C  MeshletRenderer + Meshlet Lit                  D  MeshletRenderer + URP Lit (A 와 같은 머티리얼)
//   E  MeshletRenderer + URP Lit, MeshletDecals.enabled = false (= 이번 변경 전: 데칼 없음)
//   N  MeshRenderer + URP Lit, 데칼 투영기 끔 (데칼 효과 크기)
// 기대: A ≡ B (Unity 셰이더 = URP Lit), C ≡ D, A vs C ≈ 데칼 없는 장면의 MeshRenderer vs meshlet 수준 (래스터 / 보간), A vs C ≫ A vs E.
// 케이스: 큐브 (SSAO 켬 / 끔), 구 (스페큘러 워크플로), Gate, DBuffer MRT1 / MRT2 (데칼 기능 설정 변경), 데칼 레이어, MSAA 4 (프라이밍 없음 경로),
//   데칼보다 먼 물체 (프리패스 깊이 제한 — 데칼 없음, C ≡ E).
// 결과: %TEMP%/hms-decal/report.txt + PNG (A | C | E 한 줄, 차이 ×8)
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
using System.Reflection;
using System.Collections.Generic;

string root = Path.Combine(Path.GetTempPath(), "hms-decal") + "/";
Directory.CreateDirectory(root);
var sb = new StringBuilder();
sb.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} urp={MeshletUrpLighting.available} renderingLayers={RenderingLayerMask.GetRenderingLayerCount()}");
var meshletLit = Shader.Find("HuskyWork/Meshlet Lit");
var urpLit = Shader.Find("Universal Render Pipeline/Lit");
var temps = new List<Object>();
ScriptableRendererFeature ssaoFeature = null;
DecalRendererFeature decalFeature = null;
bool ssaoWas = false;
FieldInfo surfaceDataField = null;
object dbufferSettings = null, surfaceDataWas = null;
{
    var urp = GraphicsSettings.currentRenderPipeline;
    var list = urp != null ? (ScriptableRendererData[])urp.GetType().GetField("m_RendererDataList",
        BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(urp) : null;
    ssaoFeature = list?[0]?.rendererFeatures.FirstOrDefault(f => f != null && f.GetType().Name.Contains("ScreenSpaceAmbientOcclusion"));
    ssaoWas = ssaoFeature != null && ssaoFeature.isActive;
    decalFeature = list?[0]?.rendererFeatures.OfType<DecalRendererFeature>().FirstOrDefault();
    if (decalFeature != null)
    {
        object settings = typeof(DecalRendererFeature).GetField("m_Settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(decalFeature);
        dbufferSettings = settings.GetType().GetField("dBufferSettings").GetValue(settings);
        surfaceDataField = dbufferSettings.GetType().GetField("surfaceData");
        surfaceDataWas = surfaceDataField.GetValue(dbufferSettings);
        sb.AppendLine($"decal feature active={decalFeature.isActive} technique={settings.GetType().GetField("technique").GetValue(settings)} " +
                      $"surfaceData={surfaceDataWas} decalLayers={settings.GetType().GetField("decalLayers").GetValue(settings)}");
    }
}
sb.AppendLine($"ssao feature={(ssaoFeature != null)} active={ssaoWas}");
if (decalFeature == null)
    return sb.AppendLine("데칼 기능 없음").ToString();
void SetMrt(int mrt)
{
    object v = System.Enum.ToObject(surfaceDataField.FieldType, mrt - 1);
    if (!object.Equals(surfaceDataField.GetValue(dbufferSettings), v))
    {
        surfaceDataField.SetValue(dbufferSettings, v);
        decalFeature.Create(); // 다음 AddRenderPasses 에서 DBuffer 설정을 다시 읽는다
    }
}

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
Vector3 O = new Vector3(-4000f, 300f, 4000f);
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
bool decalsWas = MeshletDecals.enabled;
try
{
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    var camGo = new GameObject("decaltest_cam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.fieldOfView = 45f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 300f;
    cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.2f, 0.24f, 0.3f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var groundMat = new Material(urpLit) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.5f, 0.47f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = O; ground.transform.localScale = Vector3.one * 30f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    // 데칼 투영기 (아래를 향함: 앞 방향 = −Y). 상자 = 투영기 위치에서 앞으로 depth (pivot = (0, 0, depth/2))
    var decalBase = AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Decal.mat");
    var decalMaos = AssetDatabase.LoadAssetAtPath<Material>("Assets/Scenes/Terminal/Art/Architechture/Materials/DetailDecal_Mat.mat");
    if (decalBase == null || decalMaos == null)
        throw new System.Exception($"데칼 머티리얼 없음 (Decal.mat {decalBase != null}, DetailDecal_Mat {decalMaos != null})");
    DecalProjector MakeDecal(string name, Material mat)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        go.SetActive(false);
        temps.Add(go);
        var d = go.AddComponent<DecalProjector>();
        d.material = mat;
        return d;
    }
    var decal1 = MakeDecal("decaltest_base", decalBase);
    var decal2 = MakeDecal("decaltest_maos", decalMaos);
    // 투영기를 끄고 값을 바꾼 뒤 켠다 (DecalProjector.renderingLayerMask 세터는 URP 데칼 캐시를 갱신하지 않는다 — 켤 때 다시 읽음)
    void PlaceDecals(Vector3 center, float top, float span, float depth, uint mask1 = 1u, uint mask2 = 1u)
    {
        foreach (var (d, yaw, offset, scale, mask) in new[] { (decal1, 0f, new Vector3(-0.18f, 0f, -0.1f), 1f, mask1), (decal2, 35f, new Vector3(0.2f, 0f, 0.15f), 0.8f, mask2) })
        {
            d.gameObject.SetActive(false);
            d.transform.SetPositionAndRotation(new Vector3(center.x, top, center.z) + offset * span, Quaternion.Euler(90f, yaw, 0f));
            d.size = new Vector3(span * scale, span * scale, depth);
            d.pivot = new Vector3(0f, 0f, depth * 0.5f);
            d.renderingLayerMask = mask;
            d.gameObject.SetActive(true);
        }
    }
    void DecalsActive(bool on) { decal1.gameObject.SetActive(on); decal2.gameObject.SetActive(on); }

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

    // 머티리얼: 메탈릭 (회색, 스무스니스 0.75, 메탈릭 0.3) / 스페큘러 워크플로
    var metallic = new Material(urpLit) { hideFlags = HideFlags.DontSave, name = "decaltest_metallic" };
    temps.Add(metallic);
    metallic.SetColor("_BaseColor", new Color(0.7f, 0.72f, 0.75f)); metallic.SetFloat("_Smoothness", 0.75f); metallic.SetFloat("_Metallic", 0.3f);
    var specular = new Material(urpLit) { hideFlags = HideFlags.DontSave, name = "decaltest_specular" };
    temps.Add(specular);
    specular.SetColor("_BaseColor", new Color(0.55f, 0.6f, 0.7f)); specular.SetFloat("_Smoothness", 0.8f);
    specular.SetFloat("_WorkflowMode", 0f); specular.SetColor("_SpecColor", new Color(0.35f, 0.3f, 0.25f)); specular.EnableKeyword("_SPECULAR_SETUP");

    var cubeAsset = BuildAsset(Resources.GetBuiltinResource<Mesh>("Cube.fbx"));
    var sphereAsset = BuildAsset(Resources.GetBuiltinResource<Mesh>("New-Sphere.fbx"));
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    // (label, asset, mat, size, camDir, camDist, ssao, mrt, msaa, layers, far)
    var cases = new (string label, MeshletAsset asset, Material mat, float size, Vector3 dir, float dist, bool ssao, int mrt, int msaa, bool layers, bool far)[]
    {
        ("cube",            cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, true,  3, 1, false, false),
        ("cube_no_ssao",    cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, false, 3, 1, false, false),
        ("sphere_specular", sphereAsset, specular, 3f,  new Vector3(0.6f, 0.9f, -1f), 7f,   true,  3, 1, false, false),
        ("gate",            gateAsset,   metallic, 12f, new Vector3(0.6f, 0.7f, -1f), 18f,  true,  3, 1, false, false),
        ("cube_mrt1",       cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, true,  1, 1, false, false),
        ("cube_mrt2",       cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, true,  2, 1, false, false),
        ("cube_layers",     cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, true,  3, 1, true,  false),
        ("cube_msaa4",      cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 7.5f, true,  3, 4, false, false),
        ("cube_far",        cubeAsset,   metallic, 3f,  new Vector3(0.7f, 0.8f, -1f), 30f,  false, 3, 1, false, true),
    };
    sb.AppendLine("case | A vs B (URP Lit vs Meshlet Lit, MeshRenderer) | C vs D (meshlet: Meshlet Lit vs URP Lit) | A vs C (URP Lit MR vs meshlet, 지금) | A vs E (변경 전: 데칼 없음) | A vs N (데칼 효과)");
    string filterPath = root + "cases.txt"; // 있으면 그 이름들만 (쉼표 구분)
    var only = File.Exists(filterPath) ? new HashSet<string>(File.ReadAllText(filterPath).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0)) : null;
    foreach (var cs in cases)
    {
        if (only != null && !only.Contains(cs.label))
            continue;
        if (ssaoFeature != null) ssaoFeature.SetActive(cs.ssao);
        SetMrt(cs.mrt);
        int subs = cs.asset.submeshCount;
        var mats = Enumerable.Repeat(cs.mat, subs).ToArray();
        var mlMats = Enumerable.Repeat(ToMeshletLit(cs.mat), subs).ToList();
        float s = cs.size / (2f * cs.asset.localBounds.extents.magnitude);
        Vector3 pos = O - new Vector3(0f, cs.asset.localBounds.min.y * s, 0f);
        var mrGo = new GameObject("decaltest_mr") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * s;
        mrGo.AddComponent<MeshFilter>().sharedMesh = cs.asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        var mlGo = new GameObject("decaltest_ml") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = pos; mlGo.transform.localScale = Vector3.one * s;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = cs.asset; ml.renderInSceneView = false; ml.collectStats = false; ml.motionVectors = MeshletMotionVectorMode.Off; ml.batching = false;
        ml.shadowCasting = ShadowCastingMode.On; ml.receiveShadows = true; ml.lodMode = MeshletLodMode.Off; ml.debugMode = MeshletDebugMode.Lit;
        Vector3 center = mrGo.transform.TransformPoint(cs.asset.localBounds.center);
        Bounds wb = mr.bounds;
        camGo.transform.position = center + cs.dir.normalized * cs.dist;
        camGo.transform.LookAt(center);
        if (cs.far)
        {
            // 데칼은 카메라와 물체 사이 바닥 (화면 안, 물체보다 가까이) → 프리패스 깊이 제한으로 데칼 때문에는 그리지 않는다 (물체에 데칼 없음)
            Vector3 near = camGo.transform.position + Vector3.ProjectOnPlane(center - camGo.transform.position, Vector3.up) * 0.72f;
            PlaceDecals(new Vector3(near.x, O.y, near.z), O.y + 1f, 2f, 2f);
        }
        else if (cs.layers)
        {
            // 물체 = 렌더링 레이어 2 (Lamps) 만, 투영기 1 = 레이어 2 (물체에만), 투영기 2 = Default (바닥에만 — 물체에 나오면 안 됨)
            mr.renderingLayerMask = 4u; ml.renderingLayerMask = 4u;
            PlaceDecals(center, wb.max.y + 0.5f, cs.size * 1.1f, wb.size.y + 1.5f, 4u, 1u);
        }
        else
            PlaceDecals(center, wb.max.y + 0.5f, cs.size * 1.1f, wb.size.y + 1.5f);

        mrGo.SetActive(false);
        var groundOnly = Grab(cs.msaa);
        mrGo.SetActive(true);
        mr.sharedMaterials = mats;
        var A = Grab(cs.msaa);
        mr.sharedMaterials = mlMats.ToArray();
        var B = Grab(cs.msaa);
        mr.sharedMaterials = mats;
        DecalsActive(false);
        var N = Grab(cs.msaa);
        DecalsActive(true);
        mrGo.SetActive(false);
        ml.materials = mlMats; ml.SyncSubmeshVisibility(); mlGo.SetActive(true);
        var C = Grab(cs.msaa);
        string decalStatus = ml.decalStatus, ssaoStatus = ml.ssaoStatus;
        ml.materials = mats.ToList(); ml.SyncSubmeshVisibility();
        var D = Grab(cs.msaa);
        MeshletDecals.enabled = false;
        var E = Grab(cs.msaa);
        MeshletDecals.enabled = decalsWas;
        mlGo.SetActive(false);
        var mask = new bool[A.Length];
        for (int i = 0; i < mask.Length; i++)
        {
            Color32 g = groundOnly[i];
            mask[i] = !(g.r == A[i].r && g.g == A[i].g && g.b == A[i].b) || !(g.r == C[i].r && g.g == C[i].g && g.b == C[i].b);
        }
        string F((double psnr, double mean, int over2, int n, int differ) r) => $"{r.psnr:0.0} dB, mean {r.mean:0.000}, >2/255 {r.over2 * 100.0 / System.Math.Max(1, r.n):0.00}%, differ {r.differ}";
        var ab = Compare(A, B, mask);
        var all = Enumerable.Repeat(true, A.Length).ToArray();
        sb.AppendLine($"{cs.label,-16} | {F(ab)} | {F(Compare(C, D, mask))} | {F(Compare(A, C, mask))} | {F(Compare(A, E, mask))} | {F(Compare(A, N, mask))}  (pixels {ab.n}, ssao {cs.ssao}, mrt {cs.mrt}, msaa {cs.msaa})");
        sb.AppendLine($"    whole image A vs C: {F(Compare(A, C, all))} | C vs E (meshlet 데칼 켬 / 끔): {F(Compare(C, E, mask))}");
        sb.AppendLine($"    decal: {decalStatus}");
        sb.AppendLine($"    ssao prepass: {ssaoStatus}");
        SaveRow(cs.label + ".png", A, C, E);
        SaveRow(cs.label + "_diff.png", Diff(A, C), Diff(A, E));
        Object.DestroyImmediate(mlGo); Object.DestroyImmediate(mrGo);
    }
    sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
finally
{
    MeshletDecals.enabled = decalsWas;
    if (ssaoFeature != null) ssaoFeature.SetActive(ssaoWas);
    if (surfaceDataField != null && !object.Equals(surfaceDataField.GetValue(dbufferSettings), surfaceDataWas))
    {
        surfaceDataField.SetValue(dbufferSettings, surfaceDataWas);
        decalFeature.Create();
    }
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i]) Object.DestroyImmediate(temps[i]);
}
File.WriteAllText(root + "report.txt", sb.ToString());
return sb.ToString();
