// "Meshlet 셰이더 만들기" 확인 2/2 (unity script eval, 편집 모드, 2026-12-29). customShaderToolCreate.cs → DLL 빌드 뒤에, 빈 씬에서.
// 예제 셰이더 MeshletExample/Snow 의 같은 머티리얼을 MeshRenderer 와 MeshletRenderer 로 그려 비교한다. 텍스처 / 메시 / 조명은 모두 만들어 쓴다.
//   Forward+  : 두 그림이 같은 방식으로 그려진다 → 한계 MinPsnr
//   Deferred+ : MeshRenderer 는 Forward (UniversalForwardOnly), meshlet 은 G 버퍼 → 한계 MinDeferredPsnr
//   등록을 끄면 (표준 Lit 으로 근사) 뚜렷이 달라야 한다 → 비교가 커스텀 표면을 실제로 보고 있다는 확인
// 출력: 반환 글 + %TEMP%/hms-customshadertool/ (report.txt, 그림)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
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
const double MinPsnr = 50.0, MinDeferredPsnr = 40.0, MaxStandardPsnr = 35.0;

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
Shader snow = Shader.Find("MeshletExample/Snow");
if (urpAsset == null || snow == null)
    return "FAIL the active render pipeline is not URP, or run customShaderToolCreate.cs first";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData r in urpAsset.rendererDataList.ToArray())
    if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL no Universal Renderer in the active URP asset";

string outDir = Path.Combine(Path.GetTempPath(), "hms-customshadertool") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled, registryWas = MeshletShaderRegistry.enabled;

// 활성 URP 에셋 / 렌더러의 임시 사본. 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    foreach (string list in new[] { "m_RendererFeatures", "m_RendererFeatureMap" })
        if (so.FindProperty(list) is { } p) p.arraySize = 0;
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.accurateGbufferNormals = false;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = so.FindProperty(property);
        if (p != null) set(p);
    }
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    so.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;
}

const int S = 256;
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
// 사인파 높이의 노멀 (주기가 정수라 타일 경계가 이어진다)
Texture2D Bumps(string name, int waves, float depth) => Tex(name, true, (x, y) =>
{
    float k = 2f * Mathf.PI * waves;
    var n = new Vector3(-depth * Mathf.Cos(k * x) * Mathf.Sin(k * y), -depth * Mathf.Sin(k * x) * Mathf.Cos(k * y), 1f).normalized;
    return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
});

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
    MeshletShaderRegistry.enabled = true;
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0) log.AppendLine($"note: the open scene has {others} renderers of its own - run this in an empty scene");

    // ---- DLL ----
    MeshletShaderDefinition definition = MeshletShaderRegistry.Find(snow);
    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}");
    if (definition == null)
        return "FAIL the C# file made by customShaderToolCreate.cs is not registered\n" + log;
    bool named = MeshShaderNative.TryGetShaderName(definition.id, out string dllName);
    Check(named && dllName == definition.name, $"id {definition.id}: C# '{definition.name}', DLL '{(named ? dllName : "no name table")}'");

    // ---- 머티리얼 ----
    Texture2D rockTex = Tex("rock", false, (x, y) =>
    {
        float v = 0.5f + 0.25f * Mathf.Sin(2f * Mathf.PI * 3f * x) * Mathf.Sin(2f * Mathf.PI * 5f * y) + 0.15f * Mathf.Sin(2f * Mathf.PI * (7f * x + 4f * y));
        float hole = Mathf.Sin(2f * Mathf.PI * 4f * x) * Mathf.Sin(2f * Mathf.PI * 4f * y);
        return new Color(0.35f + 0.4f * v, 0.25f + 0.35f * v, 0.2f + 0.25f * v, Mathf.Clamp01(0.75f - 0.6f * hole));
    });
    Texture2D snowTex = Tex("snow", false, (x, y) => { float v = 0.85f + 0.15f * Mathf.Sin(2f * Mathf.PI * 6f * x) * Mathf.Sin(2f * Mathf.PI * 6f * y); return new Color(v, v, v, 1f); });
    Texture2D rockNormal = Bumps("rock normal", 6, 0.8f), snowNormal = Bumps("snow normal", 10, 0.3f);
    Material Make(string name, Action<Material> change = null)
    {
        var m = Temp(new Material(snow) { name = name });
        m.SetTexture("_BaseMap", rockTex); m.SetTexture("_BumpMap", rockNormal);
        m.SetTexture("_SnowMap", snowTex); m.SetTexture("_SnowNormal", snowNormal);
        change?.Invoke(m);
        return m;
    }
    var cases = new (string name, Material m)[]
    {
        ("default", Make("default")),
        ("sparkle", Make("sparkle", m => { m.SetFloat("_SnowSparkle", 1f); m.EnableKeyword("_SNOW_SPARKLE"); })),
        ("tiling and values", Make("tiling", m =>
        {
            m.SetTextureScale("_BaseMap", new Vector2(2f, 1.5f)); m.SetTextureOffset("_BaseMap", new Vector2(0.2f, 0.1f));
            m.SetTextureScale("_SnowMap", new Vector2(3f, 2f)); m.SetTextureOffset("_SnowMap", new Vector2(0.4f, 0.3f));
            m.SetColor("_BaseColor", new Color(0.8f, 0.5f, 0.4f, 1f)); m.SetColor("_SnowColor", new Color(0.6f, 0.8f, 1f, 1f));
            m.SetFloat("_BumpScale", 0.6f); m.SetFloat("_Smoothness", 0.7f); m.SetFloat("_SnowSmoothness", 0.2f);
            m.SetFloat("_SnowAmount", 0.8f); m.SetFloat("_SnowSharpness", 2f);
        })),
        ("alpha clip", Make("clip", m =>
        {
            m.SetFloat("_AlphaClip", 1f); m.EnableKeyword("_ALPHATEST_ON"); m.SetFloat("_Cull", 0f);
            m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        })),
        ("no textures", Temp(new Material(snow) { name = "no textures" })),
    };

    // ---- 장면: 도넛 (모든 방향의 면) + 그림자를 받는 바닥, 메시 하나 ----
    var v = new List<Vector3>(); var n = new List<Vector3>(); var t = new List<Vector4>(); var uv = new List<Vector2>(); var tri = new List<int>();
    const int Cells = 32, Rings = 96, Sides = 40;
    for (int j = 0; j <= Cells; j++)
        for (int i = 0; i <= Cells; i++)
        {
            float x = 8f * ((float)i / Cells - 0.5f), z = 8f * ((float)j / Cells - 0.5f);
            v.Add(new Vector3(x, 0f, z)); n.Add(Vector3.up); t.Add(new Vector4(1f, 0f, 0f, -1f)); uv.Add(new Vector2(x, z));
        }
    for (int j = 0; j < Cells; j++)
        for (int i = 0; i < Cells; i++)
        {
            int a = j * (Cells + 1) + i, b = a + Cells + 1;
            tri.Add(a); tri.Add(b); tri.Add(a + 1); tri.Add(a + 1); tri.Add(b); tri.Add(b + 1);
        }
    int ring0 = v.Count;
    for (int i = 0; i <= Rings; i++)
        for (int j = 0; j <= Sides; j++)
        {
            float a = 2f * Mathf.PI * (i % Rings) / Rings, b = 2f * Mathf.PI * (j % Sides) / Sides;
            var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            Vector3 up = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
            v.Add(new Vector3(0f, 0.9f, 0.4f) + outward * 0.8f + up * 0.35f); n.Add(up);
            t.Add(new Vector4(-Mathf.Sin(a), 0f, Mathf.Cos(a), -1f)); uv.Add(new Vector2(5f * i / Rings, 2f * j / Sides));
        }
    for (int i = 0; i < Rings; i++)
        for (int j = 0; j < Sides; j++)
        {
            int a = ring0 + i * (Sides + 1) + j, b = a + Sides + 1;
            tri.Add(a); tri.Add(a + 1); tri.Add(b); tri.Add(b); tri.Add(a + 1); tri.Add(b + 1);
        }
    Mesh mesh = Temp(new Mesh { name = "HMS Snow Scene", indexFormat = IndexFormat.UInt32 });
    mesh.SetVertices(v); mesh.SetNormals(n); mesh.SetTangents(t); mesh.SetUVs(0, uv); mesh.SetTriangles(tri, 0);
    mesh.RecalculateBounds();
    var asset = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
    asset.name = mesh.name;
    asset.SetData(MeshletBuilder.Build(mesh, new MeshletBuildSettings()));

    var standardGo = Temp(new GameObject("HMS_Snow_MeshRenderer"));
    standardGo.SetActive(false);
    standardGo.AddComponent<MeshFilter>().sharedMesh = mesh;
    var standard = standardGo.AddComponent<MeshRenderer>();
    var meshletGo = Temp(new GameObject("HMS_Snow_Meshlet"));
    meshletGo.SetActive(false);
    var meshlet = meshletGo.AddComponent<MeshletRenderer>();
    meshlet.asset = asset; meshlet.renderInSceneView = false; meshlet.collectStats = false; meshlet.batching = false;
    meshlet.motionVectors = MeshletMotionVectorMode.Off; meshlet.debugMode = MeshletDebugMode.Lit;

    var sun = Temp(new GameObject("HMS_Snow_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 1.5f; sun.shadows = LightShadows.Soft; sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    var camGo = Temp(new GameObject("HMS_Snow_Camera"));
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 100f;
    camGo.transform.position = new Vector3(0.9f, 1.9f, -2.8f);
    camGo.transform.LookAt(new Vector3(0f, 0.55f, 0.3f));
    var data = camGo.AddComponent<UniversalAdditionalCameraData>();
    data.renderPostProcessing = false; data.antialiasing = AntialiasingMode.None; data.renderShadows = true;

    Color32[] Shot(Material m, bool meshlets)
    {
        standard.sharedMaterial = m;
        meshlet.materials = new List<Material> { m };
        standardGo.SetActive(!meshlets);
        meshletGo.SetActive(meshlets);
        for (int k = 0; k < 2; k++) // 첫 렌더에서 GPU 버퍼 / PSO 를 만든다
        {
            cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
        }
        var request = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
        request.WaitForCompletion();
        standardGo.SetActive(false);
        meshletGo.SetActive(false);
        return request.GetData<Color32>().ToArray();
    }

    // ---- 비교 ----
    ulong fails = MeshShaderNative.failCount;
    foreach ((string label, RenderingMode mode, double limit) in new[] { ("Forward+", RenderingMode.ForwardPlus, MinPsnr), ("Deferred+", RenderingMode.DeferredPlus, MinDeferredPsnr) })
    {
        UsePipeline(mode);
        Color32[] first = null;
        foreach ((string name, Material m) in cases)
        {
            Color32[] a = Shot(m, false), b = Shot(m, true);
            double psnr = Psnr(a, b, out int max);
            Check(psnr >= limit, $"{label}, {name}: MeshRenderer against meshlets {psnr:0.0} dB (max {max}/255)");
            Save($"{label} {name} A MeshRenderer", a);
            Save($"{label} {name} B meshlet", b);
            if (first == null) first = a;
            else Check(Psnr(first, a, out _) < 45.0, $"{label}, {name}: the case changes the picture ({Psnr(first, a, out _):0.0} dB against default)");
        }
        MeshletShaderRegistry.enabled = false;
        Color32[] plain = Shot(cases[0].m, true);
        MeshletShaderRegistry.enabled = true;
        double off = Psnr(first, plain, out _);
        Check(off < MaxStandardPsnr, $"{label}, default: without the registration {off:0.0} dB");
        Save($"{label} default C not registered", plain);
        await HmsEditorFrame.Next();
    }
    Check(MeshShaderNative.failCount == fails, $"plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
}
catch (Exception e) { Check(false, e.ToString()); }
finally
{
    QualitySettings.renderPipeline = pipelineWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    MeshletUrpLighting.enabled = urpWas;
    MeshletShaderRegistry.enabled = registryWas;
    foreach (Object o in Enumerable.Reverse(temps))
        if (o != null) Object.DestroyImmediate(o);
}
log.Insert(0, $"{(failed == 0 ? "PASS" : $"FAIL ({failed})")}\n");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
