// Parallax Occlusion Mapping test (unity script eval, EDIT mode, 2026-12-26). Needs URP, no scene or project assets. Run it in an empty scene.
// Shader HuskyWork/Meshlet Lit with _PARALLAX_OCCLUSION, synthetic brick textures, a ground patch and a torus in one mesh.
//   V1 the same material on a MeshRenderer and on a MeshletRenderer, final image: Forward+, Deferred+, SSAO before opaque (DepthNormals prepass), orthographic camera
//      cases: opaque, detail + metallic + occlusion maps, alpha test, tiled with 64 steps
//      alpha test: compressed vertices move the UV a little, so single pixels at the edge of a hole switch between hole and surface (about 54 dB).
//      It has its own limit, and the same case must reach the normal limit with vertex compression off.
//      orthographic: cone culling is off for the meshlets. It uses the perspective view direction (older than this test) and drops meshlets at the silhouette
//   V2 against real geometry: the ground patch displaced by the height map (1024 x 1024 vertices, same normals and normal map), drawn without parallax.
//      Flat, one step (URP Lit) and occlusion mapping with 8 / 16 / 32 / 64 steps are compared with it.
//      "motion": the camera moves about a pixel per frame, mean change between frames. Much more than the real surface = the pattern swims or flickers
//   V3 materials without occlusion mapping: SHA256 of the images. Run this script with the package before and after a shader change: the "hash" lines must be equal
//   V4 time per frame of a screen filled with one material, 3840x2160 and 7680x4320, no lights with shadows. Wall time of many renders, valid only where the
//      GPU is the slower side (the 8K time grows with the pixel count). Run it with both packages too: "none" and "one step" must not get slower
// The body awaits editor frames (HmsEditorFrame.Next): D3D12 frees the memory of the renders only when an editor frame ends, so run it as an async method.
// V1, V2 and V4's occlusion rows are skipped when the shader has no _ParallaxOcclusion property (package before 1.2.0).
// Output: report (returned + %TEMP%/hms-parallaxocclusion/report.txt), images alongside. Environment variable HMS_POM_PERF=0 skips V4.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Object = UnityEngine.Object;

static class HmsEditorFrame
{
    public static Task Next()
    {
        var done = new TaskCompletionSource<bool>();
        int left = 2;
        void Tick()
        {
            if (--left > 0) return;
            EditorApplication.update -= Tick;
            done.SetResult(true);
        }
        EditorApplication.update += Tick;
        return done.Task;
    }
}

const int W = 960, H = 540;
const double MinPsnr = 55.0;          // dB, MeshRenderer against meshlets (compressed vertices move the UV a little, occlusion edges amplify it)
const double MinClipPsnr = 52.0;      // dB, alpha test with compressed vertices (see V1)
const float Depth = 0.05f;            // _Parallax: share of one texture tile

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
if (urpAsset == null)
    return "FAIL the active render pipeline is not URP";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData r in urpAsset.rendererDataList.ToArray()) // an async method can't loop over a span
    if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
Shader meshletLit = Shader.Find("HuskyWork/Meshlet Lit");
if (sourceRenderer == null || meshletLit == null)
    return "FAIL no Universal Renderer in the active URP asset, or no HuskyWork/Meshlet Lit shader";

string outDir = Path.Combine(Path.GetTempPath(), "hms-parallaxocclusion") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}

const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
Assembly urpAssembly = typeof(UniversalRenderPipelineAsset).Assembly;
Type ssaoVolumeType = urpAssembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusionVolumeOverride"); // URP 17.7+
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled, packingWas = MeshletVertexPacking.enabled;
Volume ssaoVolume = null;

object Field(object target, string name) => target.GetType().GetField(name, Any)?.GetValue(target);
void SetField(object target, string name, object value)
{
    FieldInfo f = target.GetType().GetField(name, Any);
    if (f == null) throw new Exception($"{target.GetType().Name}.{name} not found in this URP version");
    f.SetValue(target, value);
}
// SSAO before opaque, source DepthNormals (gbufferPassTest.cs 와 같은 방식: 17.7+ 는 볼륨 오버라이드로 값을 준다)
void AddSsao(UniversalRendererData renderer)
{
    var feature = (ScriptableRendererFeature)Temp((ScriptableObject)ScriptableObject.CreateInstance(urpAssembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusion", true)));
    object settings = Field(feature, "m_Settings");
    SetField(settings, "Intensity", 3f); SetField(settings, "Radius", 0.3f); SetField(settings, "Falloff", 100f); SetField(settings, "AfterOpaque", false);
    renderer.rendererFeatures.Add(feature);
    if (ssaoVolumeType == null) return;
    var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
    VolumeComponent component = Temp(profile.Add(ssaoVolumeType, false));
    void Param(string name, object value)
    {
        object p = Field(component, "m_" + char.ToUpperInvariant(name[0]) + name.Substring(1));
        PropertyInfo v = p.GetType().GetProperty("value");
        ((VolumeParameter)p).overrideState = true;
        v.SetValue(p, value is string s ? Enum.Parse(v.PropertyType, s) : value);
    }
    Param("mode", "SSAO"); Param("intensity", 3f); Param("radius", 0.3f); Param("falloffDistance", 100f); Param("afterOpaque", false);
    ssaoVolume.sharedProfile = profile;
    ssaoVolume.enabled = true;
}

// 활성 URP 에셋 / 렌더러의 임시 사본. 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode, bool ssao)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = so.FindProperty(property);
        if (p != null) set(p);
    }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.accurateGbufferNormals = false;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    ssaoVolume.enabled = false;
    if (ssao) AddSsao(renderer);
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0); // MeshRenderer 는 보통 경로로
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    so.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;
}

// ---- 텍스처: 벽돌 (높이 0 = 줄눈 바닥, 약 0.85 ~ 1 = 윗면) ----
const int S = 512;
float Fract(float x) => x - Mathf.Floor(x);
float Smooth(float x) { x = Mathf.Clamp01(x); return x * x * (3f - 2f * x); }
(float height, int brick) Brick(float x, float y)
{
    x = Fract(x); y = Fract(y);
    int row = (int)(y * 8f);
    float u = x * 4f + 0.5f * (row % 2);
    float ex = (0.5f - Mathf.Abs(Fract(u) - 0.5f)) / 4f, ey = (0.5f - Mathf.Abs(Fract(y * 8f) - 0.5f)) / 8f; // 벽돌 가장자리까지 (타일 단위)
    float top = Smooth((Mathf.Min(ex, ey) - 0.006f) / 0.008f);
    float rough = 0.5f + 0.25f * Mathf.Sin(x * 10f * Mathf.PI) * Mathf.Cos(y * 14f * Mathf.PI) + 0.25f * Mathf.Sin((x + y) * 18f * Mathf.PI);
    return (top * (0.85f + 0.15f * rough), row * 4 + (int)Mathf.Floor(u) % 4);
}
Texture2D Tex(string name, bool linear, Func<float, float, Color> f)
{
    var t = Temp(new Texture2D(S, S, TextureFormat.RGBA32, true, linear) { name = name, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 });
    var px = new Color[S * S];
    for (int y = 0; y < S; y++)
        for (int x = 0; x < S; x++) px[y * S + x] = f((x + 0.5f) / S, (y + 0.5f) / S);
    t.SetPixels(px);
    t.Apply(true);
    return t;
}

void AddGrid(List<Vector3> v, List<Vector3> n, List<Vector4> t, List<Vector2> uv, List<int> tri, int cells, float size, Func<float, float, float> height)
{
    int first = v.Count;
    for (int j = 0; j <= cells; j++)
        for (int i = 0; i <= cells; i++)
        {
            float x = size * ((float)i / cells - 0.5f), z = size * ((float)j / cells - 0.5f);
            v.Add(new Vector3(x, height == null ? 0f : height(x, z), z));
            n.Add(Vector3.up); t.Add(new Vector4(1f, 0f, 0f, -1f)); uv.Add(new Vector2(x, z)); // 타일 하나 = 1 m, 바이탄젠트 = -cross(up, right) = +z
        }
    for (int j = 0; j < cells; j++)
        for (int i = 0; i < cells; i++)
        {
            int a = first + j * (cells + 1) + i, b = a + cells + 1;
            tri.Add(a); tri.Add(b); tri.Add(a + 1); tri.Add(a + 1); tri.Add(b); tri.Add(b + 1);
        }
}
Mesh MakeMesh(string name, List<Vector3> v, List<Vector3> n, List<Vector4> t, List<Vector2> uv, List<int> tri)
{
    var m = Temp(new Mesh { name = name, indexFormat = IndexFormat.UInt32 });
    m.SetVertices(v); m.SetNormals(n); m.SetTangents(t); m.SetUVs(0, uv); m.SetTriangles(tri, 0);
    m.RecalculateBounds();
    return m;
}

double Psnr(Color32[] a, Color32[] b, out int max)
{
    double se = 0;
    max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += (dr * dr + dg * dg + db * db) / 3.0;
        max = Math.Max(max, Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db))));
    }
    return se > 0 ? 10 * Math.Log10(255.0 * 255.0 / (se / a.Length)) : 99;
}
void Save(string name, Color32[] px)
{
    var t = new Texture2D(W, H, TextureFormat.RGBA32, false);
    t.SetPixels32(px); t.Apply();
    File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace(",", "") + ".png", t.EncodeToPNG());
    Object.DestroyImmediate(t);
}

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletUrpLighting.enabled = true;
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0) log.AppendLine($"note: the open scene has {others} renderers of its own - run this in an empty scene");
    ssaoVolume = Temp(new GameObject("HMS_Pom_Volume")).AddComponent<Volume>();
    ssaoVolume.isGlobal = true; ssaoVolume.priority = 1000f; ssaoVolume.enabled = false;

    Texture2D height = Tex("height", true, (x, y) => { float h = Brick(x, y).height; return new Color(h, h, h, 1f); });
    Texture2D albedo = Tex("albedo", false, (x, y) =>
    {
        (float h, int brick) = Brick(x, y);
        Color c = h > 0.3f ? Color.HSVToRGB(Fract(0.02f + 0.07f * (brick % 5) / 5f + (brick % 7 == 3 ? 0.5f : 0f)), 0.55f, 0.55f + 0.08f * (brick % 4)) : new Color(0.35f, 0.34f, 0.32f);
        float hole = Mathf.Sin(x * 8f * Mathf.PI) * Mathf.Sin(y * 8f * Mathf.PI);
        c.a = Mathf.Clamp01(0.75f - 0.6f * hole);
        return c;
    });
    Texture2D normal = Tex("normal", true, (x, y) =>
    {
        const float e = 1f / S;
        float dx = (Brick(x + e, y).height - Brick(x - e, y).height) / (2f * e) * Depth, dy = (Brick(x, y + e).height - Brick(x, y - e).height) / (2f * e) * Depth;
        Vector3 n = new Vector3(-dx, -dy, 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f); // UnpackNormalmapRGorAG: x = r × a, y = g
    });
    Texture2D metallicGloss = Tex("metallicGloss", true, (x, y) => new Color(0.5f * x, 0f, 0f, 0.3f + 0.5f * y));
    Texture2D occlusion = Tex("occlusion", true, (x, y) => { float o = 0.4f + 0.6f * Brick(x, y).height; return new Color(o, o, o, 1f); });
    Texture2D detail = Tex("detail", true, (x, y) => { float d = 0.5f + 0.2f * Mathf.Sin(x * 16f * Mathf.PI) * Mathf.Sin(y * 16f * Mathf.PI); return new Color(d, d, d, 1f); });

    Material Lit(string name, bool parallax, int steps, float tiling = 1f)
    {
        var m = Temp(new Material(meshletLit) { name = name });
        m.SetTexture("_BaseMap", albedo); m.SetTextureScale("_BaseMap", new Vector2(tiling, tiling));
        m.SetTexture("_BumpMap", normal); m.EnableKeyword("_NORMALMAP");
        m.SetFloat("_Smoothness", 0.4f);
        if (parallax)
        {
            m.SetTexture("_ParallaxMap", height); m.SetFloat("_Parallax", Depth); m.EnableKeyword("_PARALLAXMAP");
            if (steps > 0) { m.SetFloat("_ParallaxOcclusion", 1f); m.SetFloat("_ParallaxSteps", steps); m.EnableKeyword("_PARALLAX_OCCLUSION"); }
        }
        return m;
    }
    Material Maps(Material m)
    {
        m.SetTexture("_MetallicGlossMap", metallicGloss); m.EnableKeyword("_METALLICSPECGLOSSMAP"); m.SetFloat("_Smoothness", 0.8f);
        m.SetTexture("_OcclusionMap", occlusion); m.EnableKeyword("_OCCLUSIONMAP");
        m.SetTexture("_DetailAlbedoMap", detail); m.SetTextureScale("_DetailAlbedoMap", new Vector2(3f, 3f)); m.SetTexture("_DetailNormalMap", normal);
        m.SetFloat("_DetailNormalMapScale", 0.3f); m.EnableKeyword("_DETAIL_MULX2");
        return m;
    }
    Material Clip(Material m)
    {
        m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
        m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        return m;
    }
    bool hasOcclusion = Lit("probe", false, 0).HasProperty("_ParallaxOcclusion");

    // ---- 장면: 지면 조각 + 도넛 (곡면, 실루엣) ----
    var v = new List<Vector3>(); var n = new List<Vector3>(); var t = new List<Vector4>(); var uv = new List<Vector2>(); var tri = new List<int>();
    AddGrid(v, n, t, uv, tri, 32, 8f, null);
    const int Rings = 96, Sides = 40;
    int ring0 = v.Count;
    for (int i = 0; i <= Rings; i++)
        for (int j = 0; j <= Sides; j++)
        {
            float a = 2f * Mathf.PI * (i % Rings) / Rings, b = 2f * Mathf.PI * (j % Sides) / Sides;
            var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            Vector3 up = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
            v.Add(new Vector3(0f, 0.7f, 0.4f) + outward * 0.8f + up * 0.35f); n.Add(up);
            t.Add(new Vector4(-Mathf.Sin(a), 0f, Mathf.Cos(a), -1f)); uv.Add(new Vector2(5f * i / Rings, 2f * j / Sides));
        }
    for (int i = 0; i < Rings; i++)
        for (int j = 0; j < Sides; j++)
        {
            int a = ring0 + i * (Sides + 1) + j, b = a + Sides + 1;
            tri.Add(a); tri.Add(a + 1); tri.Add(b); tri.Add(b); tri.Add(a + 1); tri.Add(b + 1);
        }
    Mesh mesh = MakeMesh("HMS Pom Scene", v, n, t, uv, tri);
    MeshletAsset Asset(Mesh m)
    {
        var a = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
        a.name = m.name;
        a.SetData(MeshletBuilder.Build(m, new MeshletBuildSettings()));
        return a;
    }
    MeshletRenderer Meshlets(Mesh m)
    {
        var go = Temp(new GameObject(m.name + " Meshlet"));
        go.SetActive(false);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = Asset(m); r.renderInSceneView = false; r.collectStats = false; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        return r;
    }
    MeshRenderer Standard(Mesh m)
    {
        var go = Temp(new GameObject(m.name + " MeshRenderer"));
        go.SetActive(false);
        go.AddComponent<MeshFilter>().sharedMesh = m;
        return go.AddComponent<MeshRenderer>();
    }
    MeshRenderer sceneMR = Standard(mesh);
    MeshletRenderer sceneMeshlet = Meshlets(mesh);

    var sun = Temp(new GameObject("HMS_Pom_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.shadows = LightShadows.Soft; sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    var camGo = Temp(new GameObject("HMS_Pom_Camera"));
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 100f; cam.orthographicSize = 1.6f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;

    Color32[] Shot()
    {
        for (int k = 0; k < 2; k++) // 첫 렌더에서 GPU 버퍼 / PSO 를 만든다
        {
            cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
        }
        var req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
        req.WaitForCompletion();
        return req.GetData<Color32>().ToArray();
    }
    Color32[] SceneShot(Material m, bool meshlets)
    {
        sceneMR.sharedMaterial = m;
        sceneMeshlet.materials = new List<Material> { m };
        sceneMR.gameObject.SetActive(!meshlets);
        sceneMeshlet.gameObject.SetActive(meshlets);
        Color32[] px = Shot();
        sceneMR.gameObject.SetActive(false);
        sceneMeshlet.gameObject.SetActive(false);
        return px;
    }

    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, occlusion mapping {(hasOcclusion ? "available" : "not in this package")}");
    ulong fails = MeshShaderNative.failCount;

    // ---- V1 / V3 ----
    var cases = new List<(string name, Material m, bool pom)>
    {
        ("no parallax", Lit("none", false, 0), false),
        ("one step", Lit("one step", true, 0), false),
        ("one step, detail and maps", Maps(Lit("one step maps", true, 0)), false),
        ("one step, alpha test", Clip(Lit("one step clip", true, 0)), false),
    };
    if (hasOcclusion)
    {
        cases.Add(("occlusion", Lit("pom", true, 32), true));
        cases.Add(("occlusion, detail and maps", Maps(Lit("pom maps", true, 32)), true));
        cases.Add(("occlusion, alpha test", Clip(Lit("pom clip", true, 32)), true));
        cases.Add(("occlusion, tiling 3, 64 steps", Lit("pom tiled", true, 64, 3f), true));
    }
    using (SHA256 sha = SHA256.Create())
        foreach ((string label, RenderingMode mode, bool ssao, bool ortho) in new[]
        {
            ("Forward+", RenderingMode.ForwardPlus, false, false), ("Deferred+", RenderingMode.DeferredPlus, false, false),
            ("Forward+ SSAO", RenderingMode.ForwardPlus, true, false), ("Deferred+ SSAO", RenderingMode.DeferredPlus, true, false),
            ("Forward+ SSAO orthographic", RenderingMode.ForwardPlus, true, true),
        })
        {
            UsePipeline(mode, ssao);
            cam.orthographic = ortho;
            sceneMeshlet.coneCulling = !ortho;
            camGo.transform.position = new Vector3(0.9f, 1.7f, -2.6f);
            camGo.transform.LookAt(new Vector3(0f, 0.35f, 0.3f));
            Color32[] onestep = null;
            foreach ((string name, Material m, bool pom) in cases)
            {
                Color32[] a = SceneShot(m, false), b = SceneShot(m, true);
                double psnr = Psnr(a, b, out int max);
                if (name == "one step") onestep = b;
                if (pom)
                {
                    bool clip = name.EndsWith("alpha test");
                    Check(psnr >= (clip ? MinClipPsnr : MinPsnr), $"{label}, {name}: MeshRenderer against meshlets {psnr:0.0} dB (max {max}/255)");
                    if (clip)
                    {
                        MeshletVertexPacking.enabled = false;
                        psnr = Psnr(a, SceneShot(m, true), out max);
                        MeshletVertexPacking.enabled = packingWas;
                        Check(psnr >= MinPsnr, $"{label}, {name}, vertex compression off: MeshRenderer against meshlets {psnr:0.0} dB (max {max}/255)");
                    }
                    if (name == "occlusion") Check(Psnr(onestep, b, out _) < 40.0, $"{label}, {name}: differs from one step ({Psnr(onestep, b, out _):0.0} dB)");
                }
                else
                {
                    string Hash(Color32[] px) => BitConverter.ToString(sha.ComputeHash(MemoryMarshal.AsBytes(px.AsSpan()).ToArray())).Replace("-", "").Substring(0, 16);
                    log.AppendLine($"hash {label}, {name}: MeshRenderer {Hash(a)} meshlets {Hash(b)}   ({psnr:0.0} dB)");
                }
                if ((name.EndsWith("occlusion") || name == "one step" || name.EndsWith("alpha test") && pom)) { Save($"{label} {name} A MeshRenderer", a); Save($"{label} {name} B meshlet", b); }
            }
            await HmsEditorFrame.Next();
        }
    cam.orthographic = false;
    sceneMeshlet.coneCulling = true;

    // ---- V2: 실제로 파인 지오메트리와 비교. 두 타일 (2 m) 안쪽만 보이는 시점이라 조각의 가장자리는 화면에 없다 ----
    var gv = new List<Vector3>(); var gn = new List<Vector3>(); var gt = new List<Vector4>(); var guv = new List<Vector2>(); var gtri = new List<int>();
    AddGrid(gv, gn, gt, guv, gtri, 32, 16f, null);
    Mesh flat = MakeMesh("HMS Pom Flat", gv, gn, gt, guv, gtri);
    MeshletRenderer flatMeshlet = Meshlets(flat);
    if (hasOcclusion)
    {
        gv.Clear(); gn.Clear(); gt.Clear(); guv.Clear(); gtri.Clear();
        AddGrid(gv, gn, gt, guv, gtri, 2 * S, 2f, (x, z) => (Brick(x, z).height - 1f) * Depth);
        MeshRenderer real = Standard(MakeMesh("HMS Pom Geometry", gv, gn, gt, guv, gtri));
        real.sharedMaterial = cases[0].m;
        sun.shadows = LightShadows.None; // 높이 맵은 그림자를 만들지 않는다
        UsePipeline(RenderingMode.ForwardPlus, false);
        cam.fieldOfView = 25f;
        foreach ((string view, Vector3 pos, Vector3 look) in new[]
        {
            ("steep", new Vector3(0.1f, 1.2f, -0.75f), new Vector3(0f, 0f, 0f)), ("slanted", new Vector3(0.1f, 0.75f, -1.25f), new Vector3(0f, 0f, -0.1f)),
        })
        {
            camGo.transform.position = pos; camGo.transform.LookAt(look);
            real.gameObject.SetActive(true);
            Color32[] truth = Shot();
            real.gameObject.SetActive(false);
            Save($"geometry {view} truth", truth);
            var psnr = new Dictionary<string, double>();
            flatMeshlet.gameObject.SetActive(true);
            foreach ((string name, Material m) in new[] { ("flat", cases[0].m), ("one step", cases[1].m) }.Concat(new[] { 8, 16, 32, 64 }.Select(s => ("occlusion " + s, Lit("pom " + s, true, s)))))
            {
                flatMeshlet.materials = new List<Material> { m };
                Color32[] px = Shot();
                psnr[name] = Psnr(truth, px, out _);
                Save($"geometry {view} {name}", px);
            }
            flatMeshlet.gameObject.SetActive(false);
            log.AppendLine($"geometry, {view}: " + string.Join(", ", psnr.Select(p => $"{p.Key} {p.Value:0.0} dB")));
            Check(psnr["occlusion 32"] > Math.Max(psnr["flat"], psnr["one step"]) + 5.0, $"geometry, {view}: occlusion mapping is closer to the real surface than flat and one step by more than 5 dB");

            double Motion()
            {
                Color32[] before = null;
                double sum = 0;
                const int Frames = 12;
                for (int f = 0; f <= Frames; f++)
                {
                    camGo.transform.position = pos + new Vector3(0.0011f, 0f, 0.0017f) * f;
                    Color32[] px = Shot();
                    if (before != null)
                        for (int i = 0; i < px.Length; i++) sum += Math.Abs(px[i].r - before[i].r) + Math.Abs(px[i].g - before[i].g) + Math.Abs(px[i].b - before[i].b);
                    before = px;
                }
                camGo.transform.position = pos;
                return sum / (3.0 * W * H * Frames);
            }
            real.gameObject.SetActive(true);
            string motion = $"real surface {Motion():0.000}";
            real.gameObject.SetActive(false);
            await HmsEditorFrame.Next();
            flatMeshlet.gameObject.SetActive(true);
            foreach ((string name, Material m) in new[] { ("flat", cases[0].m), ("one step", cases[1].m), ("occlusion 32", cases[4].m), ("occlusion 64", Lit("pom motion 64", true, 64)) })
            {
                flatMeshlet.materials = new List<Material> { m };
                motion += $", {name} {Motion():0.000}";
                await HmsEditorFrame.Next();
            }
            flatMeshlet.gameObject.SetActive(false);
            log.AppendLine($"motion, {view}: mean change per frame (of 255): {motion}");
        }
        sun.shadows = LightShadows.Soft;
    }
    Check(MeshShaderNative.failCount == fails, $"plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");

    // ---- V4: 화면을 채운 면 하나의 시간 ----
    if (Environment.GetEnvironmentVariable("HMS_POM_PERF") != "0")
    {
        sun.shadows = LightShadows.None;
        cam.fieldOfView = 60f;
        var rows = new List<(string name, Material m)> { ("no parallax", cases[0].m), ("one step", cases[1].m) };
        if (hasOcclusion) rows.AddRange(new[] { 16, 32, 64 }.Select(s => ("occlusion " + s, Lit("perf pom " + s, true, s))));
        var sizes = new[] { (w: 3840, h: 2160, renders: 80), (w: 7680, h: 4320, renders: 30) };
        foreach ((string label, RenderingMode mode, bool ssao) in new[] { ("Forward+", RenderingMode.ForwardPlus, false), ("Deferred+", RenderingMode.DeferredPlus, false), ("Forward+ SSAO", RenderingMode.ForwardPlus, true) })
        {
            UsePipeline(mode, ssao);
            foreach ((string view, Vector3 pos, Vector3 look) in new[]
            {
                ("close, slanted (0.5 m)", new Vector3(0f, 0.5f, -0.6f), new Vector3(0f, 0f, 0.1f)), ("standing (1.7 m)", new Vector3(0f, 1.7f, -1.4f), new Vector3(0f, 0f, 0.4f)),
            })
            {
                camGo.transform.position = pos; camGo.transform.LookAt(look);
                foreach ((int w, int h, int renders) in sizes)
                {
                    var big = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
                    big.Create();
                    cam.targetTexture = big;
                    var times = rows.ToDictionary(r => r.name, r => new List<double>());
                    flatMeshlet.gameObject.SetActive(true);
                    void Wait() => AsyncGPUReadback.Request(big, 0, 0, 1, 0, 1, 0, 1).WaitForCompletion();
                    for (int rep = 0; rep < 6; rep++) // 첫 반복은 버린다 (PSO / 버퍼 만들기). 순서를 번갈아 클럭 변화의 영향을 줄인다
                        foreach ((string name, Material m) in rep % 2 == 0 ? rows : Enumerable.Reverse(rows).ToList())
                        {
                            flatMeshlet.materials = new List<Material> { m };
                            for (int k = 0; k < 3; k++) cam.Render();
                            Wait();
                            var watch = System.Diagnostics.Stopwatch.StartNew();
                            for (int k = 0; k < renders; k++) cam.Render();
                            Wait();
                            if (rep > 0) times[name].Add(watch.Elapsed.TotalMilliseconds / renders);
                            await HmsEditorFrame.Next();
                        }
                    flatMeshlet.gameObject.SetActive(false);
                    cam.targetTexture = rt;
                    big.Release(); Object.DestroyImmediate(big);
                    log.AppendLine($"time {label}, {view}, {w}x{h}: " + string.Join(", ", times.Select(p => { var s = p.Value.OrderBy(x => x).ToList(); return $"{p.Key} {s[s.Count / 2]:0.000} ms [{s[0]:0.000} .. {s[s.Count - 1]:0.000}]"; })));
                }
            }
        }
    }
}
catch (Exception e)
{
    Check(false, e.ToString());
}
finally
{
    QualitySettings.renderPipeline = pipelineWas;
    MeshletUrpLighting.enabled = urpWas;
    MeshletVertexPacking.enabled = packingWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + "\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
