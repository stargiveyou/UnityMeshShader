// URP screen-space features on meshlets (unity script eval, EDIT mode, 2026-12-25). Needs URP 17.7+ and a current DLL (build.bat), no scene or project assets.
// MeshRenderer against MeshletRenderer (same mesh, place and material) in the final image, for MeshletUrpFeatures.cs:
//   T  cameras that URP draws straight into the target (no HDR, post-processing, MSAA, scaling): meshlets make URP use an intermediate texture
//   R  Screen Space Reflection: before / after opaque, Forward+ / Deferred+ / Deferred, temporal filter, contact hardening, MSAA, accurate normals,
//      smoothness from textures, material that turns it off, alpha test. The torus mirrors a wall and is mirrored by the floor
//   S  Screen Space Shadows: Deferred(+) needs the meshlets in the prepass, Forward+ reads the shadow map as before
//   G  Surface Cache GI (Unity 7): meshlets take the indirect light and block / bounce it for others (MeshletSurfaceCacheGI.cs), compared with the noise
//      between two MeshRenderer runs. Also with a LOD asset, and with surfaceCacheGIContribution off
//   H  HiZ on = HiZ off with SSR
//   + MeshRenderer with HuskyWork/Meshlet Lit against URP Lit in every case
// Each case also checks that the feature changes the MeshRenderer image, and that turning the integration off (MeshletUrpFeatures switches) is worse.
// Moving cameras (motion vectors that SSR reads): PlayerTest/MeshletPlayerMotionTest.cs.
// Uses temporary copies of the active URP asset and its renderer (QualitySettings.renderPipeline is set while it runs and restored at the end). G changes
// two project settings that URP asks for (static batching off, mesh buffer target Raw) and puts them back.
// Output: report (returned + %TEMP%/hms-screenfeatures/report.txt), images of the cases alongside.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Text;
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

// 불투명 뒤에 URP 가 화면 (여기서는 카메라의 targetTexture) 에 바로 그리고 있었는지 본다
class HmsTargetProbe : ScriptableRenderPass
{
    public bool backBuffer;
    public HmsTargetProbe() { renderPassEvent = RenderPassEvent.AfterRenderingOpaques; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData) => backBuffer = frameData.Get<UniversalResourceData>().isActiveTargetBackBuffer;
}

const int W = 640, H = 360;
const double MinPsnr = 50.0;    // dB, 물체가 바꾼 픽셀 (그림자 / 바닥에 비친 상 포함)
const double MinSsrPsnr = 40.0; // 광선이 부딪히는지는 깊이의 작은 차이로 갈린다

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
if (!MeshShaderNative.supportsUrpGBuffer)
    return $"FAIL {MeshShaderNative.dllName} has no URP G-buffer shaders (old DLL - run build.bat)";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
if (urpAsset == null)
    return "FAIL the active render pipeline is not URP";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData r in urpAsset.rendererDataList)
    if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active URP asset has no Universal Renderer";

string outDir = Path.Combine(Path.GetTempPath(), "hms-screenfeatures") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}
void Note(string text) => log.AppendLine("     " + text);

const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
const string Urp = "UnityEngine.Rendering.Universal.";
Assembly urpAssembly = typeof(UniversalRenderPipelineAsset).Assembly;
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled, hizWas = MeshletHiZ.enabled, gbufferWas = MeshletGBuffer.enabled;
var probe = new HmsTargetProbe();
Camera cam = null;
void OnBegin(ScriptableRenderContext ctx, Camera c)
{
    if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(probe);
}
Action restoreGiSettings = null;

FieldInfo FieldOf(Type type, string name) => type.GetField(name, Any) ?? throw new Exception($"{type.Name}.{name} not found in this URP version");
ScriptableRendererFeature AddFeature(UniversalRendererData renderer, string type)
{
    var f = (ScriptableRendererFeature)Temp((ScriptableObject)ScriptableObject.CreateInstance(urpAssembly.GetType(Urp + type, true)));
    renderer.rendererFeatures.Add(f);
    return f;
}
Volume volume = null;
// 카메라의 볼륨에 형식 하나를 넣고 값을 준다 (enum 은 이름으로)
void SetVolume(string type, params (string name, object value)[] values)
{
    var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
    VolumeComponent component = Temp(profile.Add(urpAssembly.GetType(Urp + type, true), false));
    foreach ((string name, object value) in values)
    {
        object p = FieldOf(component.GetType(), name).GetValue(component);
        PropertyInfo v = p.GetType().GetProperty("value");
        ((VolumeParameter)p).overrideState = true;
        v.SetValue(p, value is string s ? Enum.Parse(v.PropertyType, s) : value);
    }
    volume.sharedProfile = profile;
    volume.enabled = true;
}

ScriptableRendererFeature giFeature = null;
// 활성 URP 에셋 / 렌더러의 임시 사본. 에셋 파일은 건드리지 않는다. direct = URP 가 타깃에 바로 그릴 수 있는 설정
void UsePipeline(RenderingMode mode, Action<UniversalRendererData> features = null, bool accurateNormals = false, bool direct = false, float shadowDistance = 0f)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = so.FindProperty(property);
        if (p != null) set(p);
        else Note($"{so.targetObject.GetType().Name} has no {property} in this URP version");
    }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.accurateGbufferNormals = accurateNormals;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    renderer.intermediateTextureMode = IntermediateTextureMode.Auto;
    volume.enabled = false;
    giFeature = null;
    features?.Invoke(renderer);
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0); // MeshRenderer 는 보통 경로로
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    if (shadowDistance > 0f) Set("m_ShadowDistance", p => p.floatValue = shadowDistance);
    if (direct)
    {
        Set("m_SupportsHDR", p => p.boolValue = false);
        Set("m_RequireDepthTexture", p => p.boolValue = false);
        Set("m_RequireOpaqueTexture", p => p.boolValue = false);
    }
    so.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;
}

Texture2D Tex(string name, bool linear, Func<float, float, Color> f)
{
    const int S = 256;
    var t = Temp(new Texture2D(S, S, TextureFormat.RGBA32, true, linear) { name = name, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 });
    var px = new Color[S * S];
    for (int y = 0; y < S; y++)
        for (int x = 0; x < S; x++) px[y * S + x] = f((x + 0.5f) / S, (y + 0.5f) / S);
    t.SetPixels(px);
    t.Apply(true);
    return t;
}

Mesh Torus(int rings, int sides, float radius, float tube)
{
    int stride = sides + 1;
    var v = new List<Vector3>(); var n = new List<Vector3>(); var t = new List<Vector4>(); var uv = new List<Vector2>();
    var tri = new List<int>();
    for (int i = 0; i <= rings; i++)
        for (int j = 0; j <= sides; j++)
        {
            float a = 2f * Mathf.PI * (i % rings) / rings, b = 2f * Mathf.PI * (j % sides) / sides;
            var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            Vector3 normal = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
            v.Add(outward * radius + normal * tube);
            n.Add(normal);
            t.Add(new Vector4(-Mathf.Sin(a), 0f, Mathf.Cos(a), 1f));
            uv.Add(new Vector2(6f * i / rings, 2f * j / sides));
        }
    for (int i = 0; i < rings; i++)
        for (int j = 0; j < sides; j++)
        {
            int a = i * stride + j, b = a + stride;
            tri.AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
        }
    var m = Temp(new Mesh { name = "HMS Screen Features Torus" });
    m.SetVertices(v); m.SetNormals(n); m.SetTangents(t); m.SetUVs(0, uv);
    m.SetTriangles(tri, 0);
    m.RecalculateBounds();
    return m;
}

MeshletAsset Meshlets(Mesh mesh)
{
    var asset = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
    asset.name = mesh.name;
    asset.SetData(MeshletBuilder.Build(mesh, new MeshletBuildSettings()));
    return asset;
}

double Psnr(Color32[] a, Color32[] b, List<int> pixels, out int max)
{
    double se = 0;
    max = 0;
    foreach (int i in pixels)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += (dr * dr + dg * dg + db * db) / 3.0;
        max = Math.Max(max, Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db))));
    }
    return se > 0 ? 10 * Math.Log10(255.0 * 255.0 / (se / Math.Max(1, pixels.Count))) : 99;
}
int Different(Color32[] a, Color32[] b, out int max)
{
    int n = 0;
    max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int d = Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b)));
        if (d > 0) n++;
        max = Math.Max(max, d);
    }
    return n;
}
void Save(string name, Color32[] px)
{
    var t = new Texture2D(W, H, TextureFormat.RGBA32, false);
    t.SetPixels32(px); t.Apply();
    File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace(',', '_').Replace('+', 'p') + ".png", t.EncodeToPNG());
    Object.DestroyImmediate(t);
}

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletUrpLighting.enabled = MeshletHiZ.enabled = MeshletGBuffer.enabled = true;
    MeshletUrpFeatures.screenSpaceReflection = MeshletUrpFeatures.screenSpaceShadows = MeshletUrpFeatures.surfaceCacheGI = true;

    // ---- 장면 (원점 근처): 매끄러운 바닥, 물체에 비칠 벽, 물체에 그림자를 드리울 막대 ----
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0)
        Note($"the open scene has {others} renderers of its own - run this in an empty scene");
    volume = Temp(new GameObject("HMS_ScreenFeatures_Volume")).AddComponent<Volume>();
    volume.isGlobal = true; volume.priority = 1000f; volume.enabled = false;
    RenderTexture Target(int samples)
    {
        var t = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = samples });
        t.Create();
        return t;
    }
    RenderTexture rt = Target(1), rtMsaa = Target(4);
    var camGo = Temp(new GameObject("HMS_ScreenFeatures_Camera"));
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.05f, 0.07f, 0.1f);
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 100f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;

    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    Material Plain(Color color, float smoothness, float metallic, float emission = 0f)
    {
        var m = Temp(new Material(lit));
        m.SetColor("_BaseColor", color); m.SetFloat("_Smoothness", smoothness); m.SetFloat("_Metallic", metallic);
        if (emission > 0f)
        {
            m.EnableKeyword("_EMISSION"); m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
            m.SetColor("_EmissionColor", color * emission);
        }
        return m;
    }
    // Surface Cache GI 의 레이트레이싱은 원시 (Raw) 버퍼인 메시만 읽는다 → 기본 도형도 사본으로
    var rawMeshes = new Dictionary<PrimitiveType, Mesh>();
    Mesh Raw(Mesh m) { m.vertexBufferTarget |= GraphicsBuffer.Target.Raw; m.indexBufferTarget |= GraphicsBuffer.Target.Raw; m.UploadMeshData(false); return m; }
    GameObject Primitive(PrimitiveType type, Transform parent, Vector3 position, Vector3 scale, Material material)
    {
        var go = Temp(GameObject.CreatePrimitive(type));
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localScale = scale;
        if (!rawMeshes.TryGetValue(type, out Mesh mesh))
            rawMeshes[type] = mesh = Raw(Temp(Object.Instantiate(go.GetComponent<MeshFilter>().sharedMesh)));
        go.GetComponent<MeshFilter>().sharedMesh = mesh;
        go.GetComponent<MeshRenderer>().sharedMaterial = material;
        return go;
    }
    Primitive(PrimitiveType.Plane, null, Vector3.zero, Vector3.one * 5f, Plain(new Color(0.45f, 0.5f, 0.5f), 0.92f, 0.3f));
    Primitive(PrimitiveType.Cube, null, new Vector3(4f, 2f, 1.5f), new Vector3(0.3f, 4f, 6f), Plain(new Color(0.9f, 0.15f, 0.1f), 0.2f, 0f, 0.6f));
    Primitive(PrimitiveType.Cube, null, new Vector3(-0.8f, 6f, -2.2f), new Vector3(0.5f, 0.5f, 6f), Plain(new Color(0.3f, 0.6f, 0.9f), 0.2f, 0f));
    var sun = Temp(new GameObject("HMS_ScreenFeatures_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.color = new Color(1f, 0.95f, 0.85f); sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(60f, 30f, 0f);

    Texture2D albedo = Tex("albedo", false, (x, y) =>
    {
        bool c = ((int)(x * 8f) + (int)(y * 8f)) % 2 == 0;
        float hole = Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI);
        return new Color(c ? 0.8f : 0.3f, 0.4f + 0.4f * x, c ? 0.25f : 0.6f, Mathf.Clamp01(0.75f - 0.6f * hole));
    });
    Texture2D normal = Tex("normal", true, (x, y) =>
    {
        Vector3 n = new Vector3(0.12f * Mathf.Sin(x * 12f * Mathf.PI), 0.12f * Mathf.Cos(y * 8f * Mathf.PI), 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
    });
    Texture2D gloss = Tex("metallic gloss", true, (x, y) => new Color(0.7f, 0f, 0f, 0.35f + 0.6f * (0.5f + 0.5f * Mathf.Sin(x * 4f * Mathf.PI))));
    Material Lit(string name, Action<Material> change = null)
    {
        var m = Temp(new Material(lit) { name = name });
        m.SetTexture("_BaseMap", albedo); m.SetColor("_BaseColor", new Color(0.9f, 0.95f, 1f, 1f));
        m.SetTexture("_BumpMap", normal); m.SetFloat("_BumpScale", 0.8f); m.EnableKeyword("_NORMALMAP");
        m.SetFloat("_Smoothness", 0.9f); m.SetFloat("_Metallic", 0.7f);
        change?.Invoke(m);
        return m;
    }
    Material opaque = Lit("opaque");
    Material cutout = Lit("cutout", m =>
    {
        m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
        m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
    });
    Material glossMap = Lit("gloss map", m => { m.SetTexture("_MetallicGlossMap", gloss); m.EnableKeyword("_METALLICSPECGLOSSMAP"); m.SetFloat("_Smoothness", 1f); });
    Material glossAlbedo = Lit("gloss albedo", m => { m.SetFloat("_SmoothnessTextureChannel", 1f); m.EnableKeyword("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A"); });
    Material ssrOff = Lit("ssr off", m => { m.SetFloat("_ScreenSpaceReflections", 0f); m.EnableKeyword("_SCREENSPACEREFLECTIONS_OFF"); });
    Material transparent = Lit("transparent", m =>
    {
        m.SetFloat("_Surface", 1f); m.SetFloat("_Blend", 0f); m.SetFloat("_SrcBlend", 5f); m.SetFloat("_DstBlend", 10f); m.SetFloat("_SrcBlendAlpha", 1f); m.SetFloat("_DstBlendAlpha", 10f);
        m.SetFloat("_ZWrite", 0f); m.SetFloat("_BlendModePreserveSpecular", 0f); m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.SetColor("_BaseColor", new Color(0.9f, 0.95f, 1f, 0.7f)); m.SetOverrideTag("RenderType", "Transparent"); m.renderQueue = (int)RenderQueue.Transparent;
        m.SetShaderPassEnabled("ShadowCaster", false); // URP Lit 인스펙터 (BaseShaderGUI) 가 투명 머티리얼에 하는 것. 투명 meshlet 은 그림자를 드리우지 않는다
    });
    // 셰이더만 바꾼 사본 (같은 이름의 프로퍼티 / 키워드 / 렌더 상태). 셰이더를 바꾸면 에디터가 _Surface / _Blend 에서 블렌드 값과 키워드를 다시 정한다
    var owns = new Dictionary<Material, Material>();
    Material Own(Material source)
    {
        if (owns.TryGetValue(source, out Material m))
            return m;
        m = Temp(new Material(source) { shader = Shader.Find("HuskyWork/Meshlet Lit") });
        foreach (string name in new[] { "_SrcBlend", "_DstBlend", "_SrcBlendAlpha", "_DstBlendAlpha", "_ZWrite", "_Cull" })
            m.SetFloat(name, source.GetFloat(name));
        m.shaderKeywords = source.shaderKeywords;
        m.renderQueue = source.renderQueue;
        return owns[source] = m;
    }

    MeshletRenderer Meshlet(string name, MeshletAsset asset, Material material, Transform parent, Vector3 position, Quaternion rotation, float scale)
    {
        var go = Temp(new GameObject(name));
        go.SetActive(false);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position; go.transform.localRotation = rotation; go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material> { material }; r.renderInSceneView = false; r.collectStats = false; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        return r;
    }

    // URP 가 이전 프레임 (색 / 깊이) 을 쓰는 기능이 있으므로 여러 번 그린다
    Color32[] Render(int count)
    {
        FieldInfo lastFrame = giFeature?.GetType().GetField("_lastFrameCount", Any); // 에디트 모드에서는 프레임이 넘어가지 않는다 → 매번 월드를 갱신하게
        for (int k = 0; k < count; k++)
        {
            lastFrame?.SetValue(giFeature, -1);
            cam.Render();
        }
        var request = AsyncGPUReadback.Request(cam.targetTexture, 0, TextureFormat.RGBA32);
        request.WaitForCompletion();
        return request.GetData<Color32>().ToArray();
    }

    Mesh torus = Raw(Torus(96, 40, 1.5f, 0.6f));
    MeshletAsset torusMeshlets = Meshlets(torus);
    var center = new Vector3(0f, 1.75f, 0f);
    var pose = Quaternion.Euler(-55f, 25f, 10f);
    var goA = Temp(new GameObject("HMS_ScreenFeatures_MeshRenderer"));
    goA.transform.SetPositionAndRotation(center, pose);
    goA.AddComponent<MeshFilter>().sharedMesh = torus;
    var mrA = goA.AddComponent<MeshRenderer>();
    MeshletRenderer mrB = Meshlet("HMS_ScreenFeatures_Meshlet", torusMeshlets, opaque, null, center, pose, 1f);
    mrB.motionVectors = MeshletMotionVectorMode.Auto;
    GameObject goB = mrB.gameObject;
    goB.SetActive(true); // 배처가 beginCameraRendering 을 먼저 구독한다
    RenderPipelineManager.beginCameraRendering += OnBegin;

    void Aim(Vector3 from, Vector3 at) { camGo.transform.position = from; camGo.transform.LookAt(at); }
    Color32[] Shot(bool meshRenderer, bool meshlet, int renders)
    {
        goA.SetActive(meshRenderer);
        goB.SetActive(meshlet);
        return Render(renders);
    }
    bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b;
    List<int> Changed(Color32[] none, params Color32[][] images)
    {
        var pixels = new List<int>();
        for (int i = 0; i < none.Length; i++)
            foreach (Color32[] image in images)
                if (!Same(none[i], image[i])) { pixels.Add(i); break; }
        return pixels;
    }

    // off = 연동을 끈 meshlet 도 재고, 켠 쪽이 MeshRenderer 에 10 dB 이상 가까워야 한다 (null = 재지 않음)
    double Pair(string label, Material material, int renders, double min, Color32[] without, Action<bool> integration, string status)
    {
        mrA.sharedMaterial = material;
        mrB.materials = new List<Material> { material };
        ulong fails = MeshShaderNative.failCount;
        Color32[] none = Shot(false, false, renders), a = Shot(true, false, renders), b = Shot(false, true, renders);
        List<int> pixels = Changed(none, a, b);
        double psnr = Psnr(a, b, pixels, out int max);
        Check(pixels.Count > W * H / 20 && psnr >= min, $"{label}: final image PSNR {psnr:0.0} dB (max {max}/255) over {pixels.Count} px");
        Note($"{label}: shading '{mrB.shadingPathStatus}', prepass '{mrB.ssaoStatus}', motion '{mrB.motionVectorStatus}'");
        Check(mrB.ssaoStatus.Contains(status), $"{label}: the prepass status names '{status}'");
        if (without != null)
        {
            double effect = Psnr(a, without, pixels, out _);
            Check(effect + 10.0 < psnr, $"{label}: MeshRenderer with and without the feature {effect:0.0} dB");
        }
        if (integration != null)
        {
            integration(false);
            Color32[] old = Shot(false, true, renders);
            integration(true);
            double was = Psnr(a, old, pixels, out int maxWas);
            Check(was + 5.0 < psnr, $"{label}: meshlets with the integration off {was:0.0} dB (max {maxWas}/255)");
            Save(label + "_D_meshlet_integration_off", old);
        }
        mrA.sharedMaterial = Own(material);
        Color32[] own = Shot(true, false, renders);
        double shaders = Psnr(a, own, pixels, out int maxShaders);
        Check(shaders >= min, $"{label}: MeshRenderer with Meshlet Lit against URP Lit {shaders:0.0} dB (max {maxShaders}/255)");
        Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
        Save(label + "_A_MeshRenderer", a); Save(label + "_B_meshlet", b); Save(label + "_C_MeshletLit", own);
        return psnr;
    }
    // 같은 렌더러에서 기능만 뺀 MeshRenderer
    Color32[] Without(RenderingMode mode, Material material)
    {
        UsePipeline(mode);
        mrA.sharedMaterial = material;
        return Shot(true, false, 2);
    }

    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}");
    Aim(new Vector3(-3.5f, 3.2f, -6f), new Vector3(0.4f, 1.1f, 0f));

    // ---- T: URP 가 타깃에 바로 그리는 카메라 ----
    void Direct(string label, RenderingMode mode, Material material, bool mustBeDirect)
    {
        UsePipeline(mode, null, false, true);
        cam.allowHDR = cam.allowMSAA = false;
        Shot(true, false, 1);
        bool without = probe.backBuffer;
        Shot(false, true, 1);
        bool with = probe.backBuffer;
        Check(!with && (without || !mustBeDirect), $"direct {label}: drawn straight into the target without meshlets {without}, with meshlets {with}");
        Pair("direct " + label, material, 2, MinPsnr, null, null, "");
        cam.allowHDR = cam.allowMSAA = true;
    }
    Direct("Forward+", RenderingMode.ForwardPlus, opaque, true);
    Direct("Forward", RenderingMode.Forward, opaque, true);
    Direct("Forward+, transparent", RenderingMode.ForwardPlus, transparent, true);
    Direct("Deferred+", RenderingMode.DeferredPlus, opaque, false);

    // ---- R: SSR ----
    void Ssr(string label, RenderingMode mode, bool afterOpaque, Material material, int renders = 6, bool accurateNormals = false, bool prepass = true,
        bool changes = true, params (string name, object value)[] values)
    {
        Color32[] without = changes ? Without(mode, material) : null;
        UsePipeline(mode, r =>
        {
            FieldOf(urpAssembly.GetType(Urp + "ScreenSpaceReflectionRendererFeature", true), "afterOpaque").SetValue(AddFeature(r, "ScreenSpaceReflectionRendererFeature"), afterOpaque);
            var all = new List<(string, object)> { ("mode", "OpaquesOnly") };
            all.AddRange(values);
            SetVolume("ScreenSpaceReflectionVolumeSettings", all.ToArray());
        }, accurateNormals);
        Pair("SSR " + label, material, renders, MinSsrPsnr, without, prepass ? on => MeshletUrpFeatures.screenSpaceReflection = on : (Action<bool>)null, prepass ? "SSR" : "");
    }
    if (urpAssembly.GetType(Urp + "ScreenSpaceReflectionRendererFeature") == null)
        Note("no Screen Space Reflection in this URP version");
    else
    {
        Ssr("Forward+", RenderingMode.ForwardPlus, false, opaque);
        Ssr("Deferred+", RenderingMode.DeferredPlus, false, opaque);
        Ssr("Deferred without clusters", RenderingMode.Deferred, false, opaque);
        Ssr("Deferred+, accurate normals", RenderingMode.DeferredPlus, false, opaque, accurateNormals: true);
        Ssr("Forward+, after opaque", RenderingMode.ForwardPlus, true, opaque);
        // After Opaque 의 Deferred 는 G 버퍼의 노멀 / 스무스니스를 읽는다 → 프리패스 없이도 맞아야 한다
        Ssr("Deferred+, after opaque", RenderingMode.DeferredPlus, true, opaque, prepass: false);
        Ssr("Forward+, smoothness map", RenderingMode.ForwardPlus, false, glossMap);
        Ssr("Forward+, smoothness in albedo alpha", RenderingMode.ForwardPlus, false, glossAlbedo);
        Ssr("Forward+, alpha test", RenderingMode.ForwardPlus, false, cutout);
        Ssr("Forward+, material without SSR", RenderingMode.ForwardPlus, false, ssrOff);
        Ssr("Deferred+, material without SSR", RenderingMode.DeferredPlus, false, ssrOff);
        Ssr("Forward+, contact hardening", RenderingMode.ForwardPlus, false, opaque, values: new (string, object)[] { ("contactHardeningScale", 2f) });
        Ssr("Forward+, linear marching, quarter resolution", RenderingMode.ForwardPlus, false, opaque,
            values: new (string, object)[] { ("marchingMethod", "Linear"), ("resolution", "Quarter"), ("objectThickness", 0.325f) });
        Ssr("Forward+, temporal filter", RenderingMode.ForwardPlus, false, opaque, renders: 100, values: new (string, object)[] { ("temporalFiltering", true) });
        Ssr("Forward+, after opaque, temporal filter", RenderingMode.ForwardPlus, true, opaque, renders: 100, values: new (string, object)[] { ("temporalFiltering", true) });
        cam.targetTexture = rtMsaa;
        Ssr("Forward+, MSAA 4x", RenderingMode.ForwardPlus, false, opaque);
        Ssr("Forward+, MSAA 4x, after opaque", RenderingMode.ForwardPlus, true, opaque);
        cam.targetTexture = rt;
    }

    // ---- S: Screen Space Shadows ----
    bool assetDistance = new SerializedObject(urpAsset).FindProperty("m_ShadowDistance") != null; // Unity 7 은 볼륨이 정한다
    void Sss(string label, RenderingMode mode, bool deferred, float shadowDistance = 0f)
    {
        UsePipeline(mode, r =>
        {
            AddFeature(r, "ScreenSpaceShadows");
            if (shadowDistance > 0f && !assetDistance) SetVolume("ShadowsVolumeOverride", ("maxShadowDistance", shadowDistance));
        }, false, false, assetDistance ? shadowDistance : 0f);
        Pair("Screen Space Shadows " + label, opaque, 2, MinPsnr, null, deferred && shadowDistance == 0f ? on => MeshletUrpFeatures.screenSpaceShadows = on : (Action<bool>)null, deferred ? "Screen Space Shadows" : "");
    }
    Sss("Deferred+", RenderingMode.DeferredPlus, true);
    Sss("Deferred without clusters", RenderingMode.Deferred, true);
    Sss("Forward+", RenderingMode.ForwardPlus, false);
    // 그림자 거리가 물체보다 가깝다 → 두 쪽 모두 그림자가 없어야 한다
    Sss("Deferred+, shadow distance 4 m", RenderingMode.DeferredPlus, true, 4f);
    Check(mrB.ssaoStatus.Contains("≤ 4 m"), $"Screen Space Shadows, shadow distance 4 m: prepass '{mrB.ssaoStatus}'");

    // ---- H: HiZ 와 SSR — 벽 뒤의 인스턴스 격자 ----
    if (urpAssembly.GetType(Urp + "ScreenSpaceReflectionRendererFeature") != null)
    {
        goA.SetActive(false); goB.SetActive(false);
        var root = Temp(new GameObject("HMS_ScreenFeatures_HiZ")).transform;
        Primitive(PrimitiveType.Cube, root, new Vector3(0f, 1.5f, 3f), new Vector3(7f, 3f, 0.3f), opaque);
        MeshletRenderer grid = Meshlet("HMS_ScreenFeatures_Grid", Meshlets(Torus(32, 16, 1.8f, 0.7f)), opaque, root, Vector3.zero, Quaternion.identity, 1f);
        var matrices = new List<Matrix4x4>();
        for (int i = 0; i < 14; i++)
            for (int j = 0; j < 12; j++)
                matrices.Add(Matrix4x4.TRS(new Vector3(-6f + 0.9f * i, 0.5f + 0.35f * ((i + j) % 4), 4.5f + 1.1f * j), Quaternion.Euler(31f * i, 17f * j, 0f), Vector3.one * 0.18f));
        grid.instancing = MeshletInstancingMode.Indirect;
        grid.SetInstances(matrices, false);
        grid.collectStats = true;
        grid.gameObject.SetActive(true);
        foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
        {
            UsePipeline(mode, r => { AddFeature(r, "ScreenSpaceReflectionRendererFeature"); SetVolume("ScreenSpaceReflectionVolumeSettings", ("mode", "OpaquesOnly")); });
            var images = new Color32[3][][];
            for (int k = -1; k < 2; k++) // 0 = HiZ 끔, 1 = 켬. SSR 은 이전 프레임을 읽으므로 같은 순서로 그리고, 먼저 한 번 (-1, 끔) 돌려 두 번 모두 같은 이력에서 시작한다
            {
                MeshletHiZ.enabled = k == 1;
                Aim(new Vector3(0f, 1.8f, -6f), new Vector3(0f, 1.4f, 5f));
                Color32[] front = Render(6);
                Aim(new Vector3(8f, 4f, 1f), new Vector3(0f, 0.8f, 9f));
                images[k + 1] = new[] { front, Render(1), Render(3) };
            }
            MeshletGpuStats s = grid.lastStats;
            for (int v = 0; v < 3; v++)
            {
                int n = Different(images[1][v], images[2][v], out int max);
                Check(n == 0, $"HiZ with SSR, {mode}, {new[] { "front", "first frame after the jump", "side" }[v]}: on against off, different pixels {n} (max {max})");
            }
            Note($"HiZ with SSR, {mode}: occluded instances {s.instancesOccluded} of {s.instancesTested}, meshlets {s.meshletsOccluded}, prepass '{grid.ssaoStatus}'");
            Save($"HiZ {mode} front", images[2][0]); Save($"HiZ {mode} side", images[2][2]);
        }
        root.gameObject.SetActive(false);
        Aim(new Vector3(-3.5f, 3.2f, -6f), new Vector3(0.4f, 1.1f, 0f));
    }

    // ---- G: Surface Cache GI (Unity 7) ----
#if UNITY_7000_0_OR_NEWER
    if (urpAssembly.GetType(Urp + "SurfaceCacheGIRendererFeature") == null)
        Note("no Surface Cache GI in this URP version");
    else
    {
        const int GiRenders = 160;
        BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
        MethodInfo setBatching = typeof(PlayerSettings).GetMethod("SetStaticBatchingForPlatform", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        PropertyInfo bufferTarget = typeof(UnityEditor.Rendering.EditorGraphicsSettings).GetProperty("defaultMeshBufferTarget", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        bool batchingWas = PlayerSettings.GetStaticBatchingForPlatform(target);
        object bufferTargetWas = bufferTarget.GetValue(null);
        restoreGiSettings = () => { setBatching.Invoke(null, new object[] { target, batchingWas }); bufferTarget.SetValue(null, bufferTargetWas); };
        setBatching.Invoke(null, new object[] { target, false });
        bufferTarget.SetValue(null, Enum.Parse(bufferTarget.PropertyType, "Raw"));
        Material matte = Lit("matte", m => { m.SetFloat("_Smoothness", 0.3f); m.SetFloat("_Metallic", 0f); });

        // LOD 에셋: 짝의 메시가 거친 컷이다. 래스터는 레벨 0 으로 고정해 간접광의 차이만 본다
        var lodSettings = new MeshletBuildSettings();
        lodSettings.lod.enabled = true;
        var torusLod = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
        torusLod.name = "torus LOD";
        torusLod.SetData(HuskyLibs.Rendering.MeshShader.Editor.MeshletLodBuilder.Build(torus, lodSettings, null));

        List<MeshRenderer> Hidden()
        {
            var found = new List<MeshRenderer>();
            foreach (MeshRenderer m in Resources.FindObjectsOfTypeAll<MeshRenderer>())
                if (m.name == "Meshlet Surface Cache GI" && m.gameObject.activeInHierarchy) found.Add(m);
            return found;
        }
        // 캐시는 렌더러마다 쌓이므로 장면이 바뀔 때마다 새 파이프라인에서 시작한다
        Color32[] Gi(RenderingMode mode, bool meshRenderer, bool meshlet, Material material)
        {
            UsePipeline(mode, r => { giFeature = AddFeature(r, "SurfaceCacheGIRendererFeature"); SetVolume("SurfaceCacheGIVolumeOverride", ("enabled", true)); });
            mrA.sharedMaterial = material;
            mrB.materials = new List<Material> { material };
            return Shot(meshRenderer, meshlet, GiRenders);
        }
        foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
        {
            string label = $"Surface Cache GI {mode}";
            ulong fails = MeshShaderNative.failCount;
            Color32[] without = Without(mode, matte);
            Color32[] none = Gi(mode, false, false, matte), a = Gi(mode, true, false, matte), again = Gi(mode, true, false, matte), own = Gi(mode, true, false, Own(matte));
            Check(Hidden().Count == 0, $"{label}: no hidden MeshRenderer while the meshlets are off ({Hidden().Count})");
            Color32[] b = Gi(mode, false, true, matte);
            string prepass = mrB.ssaoStatus, motion = mrB.motionVectorStatus;
            List<MeshRenderer> hidden = Hidden();
            Check(hidden.Count == 1, $"{label}: hidden MeshRenderers for the meshlets {hidden.Count}, triangles {(hidden.Count == 1 ? hidden[0].GetComponent<MeshFilter>().sharedMesh.triangles.Length / 3 : 0)} of {torus.triangles.Length / 3}");
            Color32[] ownMeshlet = Gi(mode, false, true, Own(matte));
            mrB.asset = torusLod; mrB.lodMode = MeshletLodMode.Off;
            Color32[] lod = Gi(mode, false, true, matte);
            hidden = Hidden();
            Check(hidden.Count == 1, $"{label}, LOD asset: hidden MeshRenderers {hidden.Count}, triangles {(hidden.Count == 1 ? hidden[0].GetComponent<MeshFilter>().sharedMesh.triangles.Length / 3 : 0)}");
            mrB.asset = torusMeshlets; mrB.lodMode = MeshletLodMode.Auto;
            mrB.surfaceCacheGIContribution = false;
            Color32[] receiveOnly = Gi(mode, false, true, matte);
            Check(Hidden().Count == 0, $"{label}: no hidden MeshRenderer with surfaceCacheGIContribution off ({Hidden().Count})");
            mrB.surfaceCacheGIContribution = true;
            MeshletUrpFeatures.surfaceCacheGI = false;
            Color32[] old = Gi(mode, false, true, matte);
            MeshletUrpFeatures.surfaceCacheGI = true;
            List<int> pixels = Changed(none, a, b);
            double noise = Psnr(a, again, pixels, out int maxNoise), psnr = Psnr(a, b, pixels, out int max), was = Psnr(a, old, pixels, out _);
            double effect = Psnr(a, without, pixels, out _), shaders = Psnr(a, own, pixels, out _), shadersMeshlet = Psnr(a, ownMeshlet, pixels, out _);
            double coarse = Psnr(a, lod, pixels, out int maxLod), receive = Psnr(a, receiveOnly, pixels, out int maxReceive);
            double min = Math.Min(MinPsnr, noise) - 6.0;
            Check(pixels.Count > W * H / 20 && psnr >= min, $"{label}: final image PSNR {psnr:0.0} dB (max {max}/255) over {pixels.Count} px, two MeshRenderer runs {noise:0.0} dB (max {maxNoise}/255)");
            Check(effect + 6.0 < psnr, $"{label}: MeshRenderer with and without the feature {effect:0.0} dB");
            Check(was + 3.0 < psnr, $"{label}: meshlets with the integration off {was:0.0} dB");
            Check(receive + 3.0 < psnr, $"{label}: meshlets that only take the light (surfaceCacheGIContribution off) {receive:0.0} dB (max {maxReceive}/255)");
            Check(coarse >= min, $"{label}, LOD asset: {coarse:0.0} dB (max {maxLod}/255)");
            Check(shaders >= min, $"{label}: MeshRenderer with Meshlet Lit against URP Lit {shaders:0.0} dB");
            Check(shadersMeshlet >= min, $"{label}: meshlets with Meshlet Lit against URP Lit on a MeshRenderer {shadersMeshlet:0.0} dB");
            Check(prepass.Contains("Surface Cache GI"), $"{label}: prepass '{prepass}', motion '{motion}'");
            Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
            Save(label + "_A_MeshRenderer", a); Save(label + "_B_meshlet", b); Save(label + "_C_MeshletLit", own); Save(label + "_D_integration_off", old);
            Save(label + "_E_without_GI", without); Save(label + "_F_receive_only", receiveOnly); Save(label + "_G_none", none); Save(label + "_H_LOD_asset", lod);
        }
        goB.SetActive(false);
        Check(Hidden().Count == 0 && GameObject.Find("Meshlet Surface Cache GI (auto)") == null, $"Surface Cache GI: hidden MeshRenderers left after the renderer was turned off {Hidden().Count}");
    }
#else
    Note("meshlets take Surface Cache GI in Unity 7 only");
#endif
}
catch (Exception e)
{
    Check(false, e.ToString());
}
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    restoreGiSettings?.Invoke();
    QualitySettings.renderPipeline = pipelineWas;
    MeshletUrpLighting.enabled = urpWas; MeshletHiZ.enabled = hizWas; MeshletGBuffer.enabled = gbufferWas;
    MeshletUrpFeatures.screenSpaceReflection = MeshletUrpFeatures.screenSpaceShadows = MeshletUrpFeatures.surfaceCacheGI = true;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + "\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
