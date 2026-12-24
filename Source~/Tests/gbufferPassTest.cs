// Deferred pass integration test (unity script eval, EDIT mode, 2026-12-24). Needs URP and a current DLL (build.bat), no scene or project assets.
// MeshletRenderer.shadingPath in Deferred / Deferred+ cameras together with everything around the G-buffer pass:
//   P  same torus, same place, MeshRenderer against meshlets in the G-buffer, final image: SSAO (before / after opaque, accurate normals, object beyond the
//      falloff distance, GTAO on URP 17.7+), decals (DBuffer / G-buffer technique, decal layers), alpha test, Deferred without clusters
//      + the depth texture that deferred lighting reads equals the depth target of the G-buffer
//      + MeshRenderer with the same material on HuskyWork/Meshlet Lit against MeshRenderer with URP Lit (2026-12-24)
//   H  HiZ on = HiZ off, first frame after a camera jump included: everything in the G-buffer, mixed with forward renderers, all forward, with SSAO, Forward+
//   B  batching on = off, renderers with another shading path go to another group
//   S  one renderer with submeshes that fit into the G-buffer and submeshes that do not (Unlit, clear coat): MeshRenderer, HiZ on = off, batching on = off
//   F  materials that do not fit into a G-buffer (Unlit, clear coat) and debug views are drawn forward in the same Deferred+ camera
// Motion vectors: PlayerTest/MeshletPlayerMotionTest.cs (needs real frames). Material variants of the G-buffer shader itself: gbufferLitTest.cs.
// Uses temporary copies of the active URP asset and its renderer (QualitySettings.renderPipeline is set while it runs and restored at the end).
// Output: report (returned + %TEMP%/hms-gbufferpass/report.txt), images of the cases alongside.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using System;
using System.IO;
using System.Text;
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

// Deferred 조명 직전: 조명이 읽을 _CameraDepthTexture 와 G 버퍼의 깊이 타깃을 복사한다
class HmsDeferredDepthCopy : ScriptableRenderPass
{
    public readonly RenderTexture[] copies = new RenderTexture[2]; // 0 = _CameraDepthTexture, 1 = G 버퍼 깊이
    public bool valid;
    public HmsDeferredDepthCopy() { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer + 5; }
    class D { public readonly TextureHandle[] src = new TextureHandle[2]; public HmsDeferredDepthCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var resources = frameData.Get<UniversalResourceData>();
        TextureHandle[] gBuffer = resources.gBuffer;
        if (gBuffer == null || gBuffer.Length < 5 || !gBuffer[4].IsValid() || !resources.cameraDepthTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Deferred Depth Copy", out var d))
        {
            d.owner = this;
            d.src[0] = resources.cameraDepthTexture;
            d.src[1] = gBuffer[4];
            for (int i = 0; i < 2; i++) b.UseTexture(d.src[i], AccessFlags.Read);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                for (int i = 0; i < 2; i++)
                {
                    RTHandle h = data.src[i];
                    ref RenderTexture copy = ref data.owner.copies[i];
                    if (copy == null || copy.width != h.rt.width || copy.height != h.rt.height || copy.graphicsFormat != h.rt.graphicsFormat)
                    {
                        if (copy != null) copy.Release();
                        copy = new RenderTexture(new RenderTextureDescriptor(h.rt.width, h.rt.height) { graphicsFormat = h.rt.graphicsFormat, msaaSamples = 1 })
                            { hideFlags = HideFlags.DontSave };
                        copy.Create();
                    }
                    cmd.CopyTexture(h, 0, 0, copy, 0, 0);
                }
                data.owner.valid = true;
            });
        }
    }
}

const int W = 640, H = 360;
const uint Layers = 5;
const double MinPsnr = 50.0; // dB, 물체가 바꾼 픽셀 (그림자 / AO 가 닿은 바닥 포함)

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

string outDir = Path.Combine(Path.GetTempPath(), "hms-gbufferpass") + "/";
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
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled, hizWas = MeshletHiZ.enabled, gbufferWas = MeshletGBuffer.enabled;
var depthCopy = new HmsDeferredDepthCopy();
Camera cam = null;
void OnBegin(ScriptableRenderContext ctx, Camera c)
{
    if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(depthCopy);
}

object Field(object target, string name) => target.GetType().GetField(name, Any)?.GetValue(target);
void SetField(object target, string name, object value)
{
    FieldInfo f = target.GetType().GetField(name, Any);
    if (f == null) throw new Exception($"{target.GetType().Name}.{name} not found in this URP version");
    f.SetValue(target, f.FieldType.IsEnum && value is string s ? Enum.Parse(f.FieldType, s) : value);
}
ScriptableRendererFeature Feature(string type) =>
    (ScriptableRendererFeature)Temp((ScriptableObject)ScriptableObject.CreateInstance(urpAssembly.GetType("UnityEngine.Rendering.Universal." + type, true)));

Volume ssaoVolume = null;
// SSAO: URP 17.6 은 기능의 설정, 17.7+ 는 볼륨 오버라이드로 값을 준다 (기능은 어느 쪽이든 있어야 한다)
void AddSsao(UniversalRendererData renderer, bool gtao, bool afterOpaque, float falloff)
{
    ScriptableRendererFeature feature = Feature("ScreenSpaceAmbientOcclusion");
    object settings = Field(feature, "m_Settings");
    SetField(settings, "Intensity", 3f); SetField(settings, "Radius", 0.3f);
    SetField(settings, "Falloff", falloff); SetField(settings, "AfterOpaque", afterOpaque);
    renderer.rendererFeatures.Add(feature);
    if (ssaoVolumeType == null) return;
    var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
    VolumeComponent component = Temp(profile.Add(ssaoVolumeType, false));
    void Param(string name, object value)
    {
        object p = Field(component, "m_" + char.ToUpperInvariant(name[0]) + name.Substring(1)); // 같은 이름의 프로퍼티는 값만 돌려준다
        PropertyInfo v = p.GetType().GetProperty("value");
        ((VolumeParameter)p).overrideState = true;
        v.SetValue(p, value is string s ? Enum.Parse(v.PropertyType, s) : value);
    }
    Param("mode", gtao ? "GTAO" : "SSAO");
    Param("intensity", 3f); Param("radius", 0.3f); Param("falloffDistance", falloff); Param("afterOpaque", afterOpaque);
    ssaoVolume.sharedProfile = profile;
    ssaoVolume.enabled = true;
}
// technique: Deferred 렌더러에서는 "ScreenSpace" 옵션이 G 버퍼 기법이 된다
void AddDecals(UniversalRendererData renderer, string technique, bool decalLayers)
{
    ScriptableRendererFeature feature = Feature("DecalRendererFeature");
    object settings = Field(feature, "m_Settings");
    SetField(settings, "technique", technique);
    SetField(settings, "decalLayers", decalLayers);
    foreach (string name in new[] { "dBufferSettings", "screenSpaceSettings" }) // 저장된 적 없는 기능에는 비어 있다
        if (Field(settings, name) == null) SetField(settings, name, Activator.CreateInstance(settings.GetType().GetField(name, Any).FieldType));
    renderer.rendererFeatures.Add(feature);
}

// 활성 URP 에셋 / 렌더러의 임시 사본. 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode, bool accurateNormals = false, Action<UniversalRendererData> features = null)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set)
    {
        SerializedProperty p = so.FindProperty(property);
        if (p != null) set(p);
        else log.AppendLine($"note: {so.targetObject.GetType().Name} has no {property} in this URP version");
    }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.accurateGbufferNormals = accurateNormals;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    ssaoVolume.enabled = false;
    features?.Invoke(renderer);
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

// submeshes: 고리를 8 조각으로 나눠 번갈아 준다
Mesh Torus(int rings, int sides, float radius, float tube, int submeshes = 1)
{
    int stride = sides + 1;
    var v = new List<Vector3>(); var n = new List<Vector3>(); var t = new List<Vector4>(); var uv = new List<Vector2>();
    var tri = new List<int>[submeshes];
    for (int s = 0; s < submeshes; s++) tri[s] = new List<int>();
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
            tri[i * 8 / rings % submeshes].AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
        }
    var m = Temp(new Mesh { name = "HMS GBuffer Pass Torus" });
    m.SetVertices(v); m.SetNormals(n); m.SetTangents(t); m.SetUVs(0, uv);
    m.subMeshCount = submeshes;
    for (int s = 0; s < submeshes; s++) m.SetTriangles(tri[s], s);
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

    // ---- 장면 (원점 근처 — 멀면 float 오차로 MeshRenderer 와 픽셀 몇 개가 달라진다, gbufferLitTest.cs) ----
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0)
        log.AppendLine($"note: the open scene has {others} renderers of its own - run this in an empty scene");
    ssaoVolume = Temp(new GameObject("HMS_GBufferPass_Volume")).AddComponent<Volume>();
    ssaoVolume.isGlobal = true; ssaoVolume.priority = 1000f; ssaoVolume.enabled = false;
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_GBufferPass_Camera"));
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 100f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;

    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    var plain = Temp(new Material(lit));
    plain.SetColor("_BaseColor", new Color(0.5f, 0.55f, 0.5f));
    GameObject Primitive(PrimitiveType type, Transform parent, Vector3 position, Vector3 scale)
    {
        var go = Temp(GameObject.CreatePrimitive(type));
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = plain;
        go.GetComponent<MeshRenderer>().renderingLayerMask = 7;
        return go;
    }
    Primitive(PrimitiveType.Plane, null, Vector3.zero, Vector3.one * 5f);
    var sun = Temp(new GameObject("HMS_GBufferPass_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.color = new Color(1f, 0.95f, 0.85f); sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var point = Temp(new GameObject("HMS_GBufferPass_Point")).AddComponent<Light>();
    point.type = LightType.Point; point.intensity = 8f; point.range = 8f; point.color = new Color(0.4f, 0.6f, 1f); point.shadows = LightShadows.Soft;
    point.transform.position = new Vector3(-2.5f, 3f, -2f);

    Texture2D albedo = Tex("albedo", false, (x, y) =>
    {
        bool c = ((int)(x * 8f) + (int)(y * 8f)) % 2 == 0;
        float hole = Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI);
        return new Color(c ? 0.8f : 0.3f, 0.4f + 0.4f * x, c ? 0.25f : 0.6f, Mathf.Clamp01(0.75f - 0.6f * hole));
    });
    Texture2D normal = Tex("normal", true, (x, y) =>
    {
        Vector3 n = new Vector3(0.45f * Mathf.Sin(x * 12f * Mathf.PI), 0.45f * Mathf.Cos(y * 8f * Mathf.PI), 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
    });
    Texture2D stripes = Tex("stripes", false, (x, y) => y % 0.25f < 0.12f ? new Color(0.9f, 0.05f, 0.05f, 1f) : new Color(0.05f, 0.05f, 0.9f, 1f));
    Material Lit(string name, bool clip)
    {
        var m = Temp(new Material(lit) { name = name });
        m.SetTexture("_BaseMap", albedo); m.SetColor("_BaseColor", new Color(0.9f, 0.95f, 1f, 1f));
        m.SetTexture("_BumpMap", normal); m.SetFloat("_BumpScale", 0.8f); m.EnableKeyword("_NORMALMAP");
        m.SetFloat("_Smoothness", 0.6f); m.SetFloat("_Metallic", 0.2f);
        if (clip)
        {
            m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
            m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        }
        return m;
    }
    Material opaque = Lit("opaque", false), cutout = Lit("cutout", true);
    // 셰이더만 바꾼 사본 (같은 이름의 프로퍼티 / 키워드)
    Material Own(Material source, string shader)
    {
        var m = Temp(new Material(source) { shader = Shader.Find(shader) });
        m.shaderKeywords = source.shaderKeywords;
        m.renderQueue = source.renderQueue;
        return m;
    }
    Material opaqueOwn = Own(opaque, "HuskyWork/Meshlet Lit"), cutoutOwn = Own(cutout, "HuskyWork/Meshlet Lit");

    MeshletRenderer Meshlet(string name, MeshletAsset asset, Material material, Transform parent, Vector3 position, Quaternion rotation, float scale)
    {
        var go = Temp(new GameObject(name));
        go.SetActive(false);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position; go.transform.localRotation = rotation; go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material> { material }; r.renderInSceneView = false; r.collectStats = false; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.renderingLayerMask = Layers;
        return r;
    }

    Color32[] Render(int count)
    {
        depthCopy.valid = false;
        for (int k = 0; k < count; k++) cam.Render();
        var request = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
        request.WaitForCompletion();
        return request.GetData<Color32>().ToArray();
    }

    // ---- P: MeshRenderer 와 비교 ----
    Mesh torus = Torus(96, 40, 1.8f, 0.7f);
    MeshletAsset torusMeshlets = Meshlets(torus);
    var center = new Vector3(0f, 1.9f, 0f);
    var pose = Quaternion.Euler(-55f, 25f, 10f);
    var goA = Temp(new GameObject("HMS_GBufferPass_MeshRenderer"));
    goA.transform.SetPositionAndRotation(center, pose);
    goA.AddComponent<MeshFilter>().sharedMesh = torus;
    var mrA = goA.AddComponent<MeshRenderer>();
    mrA.renderingLayerMask = Layers;
    MeshletRenderer mrB = Meshlet("HMS_GBufferPass_Meshlet", torusMeshlets, opaque, null, center, pose, 1f);
    GameObject goB = mrB.gameObject;
    // 배처가 beginCameraRendering 을 먼저 구독한 뒤에 이 테스트의 복사 패스를 구독한다 (이벤트가 달라 순서는 상관없지만 실제 사용과 같게)
    goB.SetActive(true);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    var decalMaterial = Temp(new Material(AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.render-pipelines.universal/Runtime/Materials/Decal.mat")));
    decalMaterial.SetTexture("Base_Map", stripes);
    DecalProjector Decal(Vector3 position, uint layers)
    {
        var go = Temp(new GameObject("HMS_GBufferPass_Decal"));
        go.SetActive(false);
        go.transform.SetPositionAndRotation(position, Quaternion.Euler(90f, 20f, 0f));
        var d = go.AddComponent<DecalProjector>();
        d.material = decalMaterial; d.size = new Vector3(2f, 2f, 5f); d.pivot = new Vector3(0f, 0f, 2.5f);
        d.renderingLayerMask = layers;
        return d;
    }
    // 두 번째 투영기의 레이어 (2) 는 물체 (5) 와 겹치지 않는다 → 데칼 레이어를 켜면 바닥에만 남는다
    DecalProjector[] decals = { Decal(new Vector3(-1.2f, 4.5f, -0.6f), 1u), Decal(new Vector3(1.4f, 4.5f, 0.3f), 2u) };
    void Decals(bool on) { foreach (DecalProjector d in decals) d.gameObject.SetActive(on); }

    void Aim(Vector3 from, Vector3 at) { camGo.transform.position = from; camGo.transform.LookAt(at); }

    Color32[] Shot(bool meshRenderer, bool meshlet)
    {
        goA.SetActive(meshRenderer);
        goB.SetActive(meshlet);
        return Render(2); // 첫 렌더에서 GPU 버퍼 / PSO / RT 를 만든다
    }

    Color32[] reference = null; // 기능이 없을 때의 MeshRenderer (기능이 실제로 화면을 바꾸는지)
    void Pair(string label, RenderingMode mode, bool accurate, bool clip, bool decalsOn, bool changesImage, Action<UniversalRendererData> features, double min = MinPsnr)
    {
        UsePipeline(mode, accurate, features);
        // 데칼 투영기는 URP 데칼 시스템이 생긴 뒤 (이 파이프라인의 첫 렌더) 켠다 — 먼저 켜 둔 DontSave 투영기는 URP 가 찾지 못한다
        Decals(false);
        if (decalsOn) { Shot(false, false); Decals(true); }
        mrA.sharedMaterial = clip ? cutout : opaque;
        mrB.materials = new List<Material> { clip ? cutout : opaque };
        ulong fails = MeshShaderNative.failCount;
        Color32[] none = Shot(false, false), a = Shot(true, false), b = Shot(false, true);
        Check(mrB.shadingPathStatus.StartsWith("G 버퍼"), $"{label}: '{mrB.shadingPathStatus}' / SSAO '{mrB.ssaoStatus}' / decals '{mrB.decalStatus}'");
        var pixels = new List<int>();
        for (int i = 0; i < none.Length; i++)
            if (a[i].r != none[i].r || a[i].g != none[i].g || a[i].b != none[i].b || b[i].r != none[i].r || b[i].g != none[i].g || b[i].b != none[i].b) pixels.Add(i);
        double psnr = Psnr(a, b, pixels, out int max);
        Check(!mrB.ssaoStatus.Contains("읽을 수 없음"), $"{label}: SSAO settings can be read");
        Check(pixels.Count > W * H / 20 && psnr >= min, $"{label}: final image PSNR {psnr:0.0} dB (max {max}/255) over {pixels.Count} px");
        if (reference == null) reference = a;
        if (changesImage)
        {
            double effect = Psnr(a, reference, pixels, out _);
            Check(effect + 10.0 < psnr, $"{label}: MeshRenderer with and without the feature {effect:0.0} dB");
        }
        // Deferred 조명이 위치를 되살리는 깊이 = G 버퍼에 쓴 깊이
        if (depthCopy.valid)
        {
            var depth = new float[2][];
            for (int i = 0; i < 2; i++)
            {
                var request = AsyncGPUReadback.Request(depthCopy.copies[i]);
                request.WaitForCompletion();
                depth[i] = request.GetData<float>().ToArray();
            }
            int wrong = 0;
            foreach (int i in pixels) if (!(Mathf.Abs(depth[0][i] - depth[1][i]) <= 1e-4f * depth[1][i])) wrong++;
            Check(wrong == 0, $"{label}: depth texture before deferred lighting differs from the G-buffer depth in {wrong} px");
        }
        else Check(false, $"{label}: no depth texture / G-buffer to compare");
        mrA.sharedMaterial = clip ? cutoutOwn : opaqueOwn;
        Color32[] own = Shot(true, false);
        double shaders = Psnr(a, own, pixels, out int maxShaders);
        Check(shaders >= min, $"{label}: MeshRenderer with Meshlet Lit against URP Lit {shaders:0.0} dB (max {maxShaders}/255)");
        Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
        Save(label + "_A_MeshRenderer", a); Save(label + "_B_meshlet", b); Save(label + "_C_MeshletLit", own);
    }

    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, SSAO settings from {(ssaoVolumeType != null ? "a volume" : "the feature")}");
    // 17.6 의 옥타헤드럴 프리패스는 노멀맵 없이 정점 노멀을 쓴다 (meshlet 은 늘 노멀맵) → AO 가 조금 다르다
    double accurateMin = ssaoVolumeType != null ? MinPsnr : 35.0;
    Aim(new Vector3(3f, 5f, -7f), new Vector3(0f, 1f, 0f));
    Pair("no features", RenderingMode.DeferredPlus, false, false, false, false, null);
    Pair("Deferred without clusters", RenderingMode.Deferred, false, false, false, false, null);
    Pair("SSAO before opaque", RenderingMode.DeferredPlus, false, false, false, true, r => AddSsao(r, false, false, 100f));
    Pair("SSAO before opaque, accurate normals", RenderingMode.DeferredPlus, true, false, false, true, r => AddSsao(r, false, false, 100f), accurateMin);
    Pair("SSAO before opaque, alpha test", RenderingMode.DeferredPlus, false, true, false, false, r => AddSsao(r, false, false, 100f));
    Pair("SSAO before opaque, object beyond the falloff", RenderingMode.DeferredPlus, false, false, false, false, r => AddSsao(r, false, false, 4f));
    Pair("SSAO after opaque", RenderingMode.DeferredPlus, false, false, false, true, r => AddSsao(r, false, true, 100f));
    Check(mrB.ssaoStatus.Contains("After Opaque"), $"SSAO after opaque: no prepass, '{mrB.ssaoStatus}'");
    if (ssaoVolumeType != null)
        Pair("GTAO", RenderingMode.DeferredPlus, false, false, false, true, r => AddSsao(r, true, false, 100f));
    Pair("DBuffer decals", RenderingMode.DeferredPlus, false, false, true, true, r => AddDecals(r, "DBuffer", false));
    Pair("DBuffer decals, decal layers, SSAO", RenderingMode.DeferredPlus, false, false, true, true, r => { AddSsao(r, false, false, 100f); AddDecals(r, "DBuffer", true); });
    Pair("G-buffer decals", RenderingMode.DeferredPlus, false, false, true, true, r => AddDecals(r, "ScreenSpace", false));
    Pair("G-buffer decals, decal layers", RenderingMode.DeferredPlus, false, false, true, true, r => AddDecals(r, "ScreenSpace", true));
    Decals(false);

    // ---- F: G 버퍼에 넣을 수 없는 것은 같은 카메라에서 Forward ----
    UsePipeline(RenderingMode.DeferredPlus);
    string cameraMode = "Deferred+";
    void Forward(string label, Material material, MeshletShadingPath path, MeshletDebugMode debug, bool compare)
    {
        mrA.sharedMaterial = material;
        mrB.materials = new List<Material> { material };
        mrB.shadingPath = path; mrB.debugMode = debug;
        Color32[] none = Shot(false, false), a = Shot(true, false), b = Shot(false, true);
        var pixels = new List<int>();
        for (int i = 0; i < none.Length; i++) if (b[i].r != none[i].r || b[i].g != none[i].g || b[i].b != none[i].b) pixels.Add(i);
        double psnr = Psnr(a, b, pixels, out int max);
        Check(mrB.shadingPathStatus.StartsWith("Forward") && pixels.Count > W * H / 20 && (!compare || psnr >= MinPsnr),
            $"forward in a {cameraMode} camera, {label}: '{mrB.shadingPathStatus}', {pixels.Count} px drawn" + (compare ? $", MeshRenderer {psnr:0.0} dB (max {max}/255)" : ""));
        mrB.shadingPath = MeshletShadingPath.Auto; mrB.debugMode = MeshletDebugMode.Lit;
    }
    var unlit = Temp(new Material(Shader.Find("Universal Render Pipeline/Unlit")));
    unlit.SetTexture("_BaseMap", albedo);
    mrB.shadowCasting = ShadowCastingMode.Off; // URP Unlit 의 MeshRenderer 는 그림자를 드리우지 않는다 (meshlet 은 렌더러 설정을 따른다)
    Forward("Unlit material", unlit, MeshletShadingPath.Auto, MeshletDebugMode.Lit, true);
    mrB.shadowCasting = ShadowCastingMode.On;
    Shader complexLit = Shader.Find("Universal Render Pipeline/Complex Lit");
    Material coat = null;
    if (complexLit != null)
    {
        coat = Temp(new Material(complexLit));
        coat.SetTexture("_BaseMap", albedo); coat.SetFloat("_ClearCoat", 1f); coat.SetFloat("_ClearCoatMask", 0.8f); coat.SetFloat("_ClearCoatSmoothness", 0.9f);
        coat.EnableKeyword("_CLEARCOAT");
        Forward("clear coat material", coat, MeshletShadingPath.Auto, MeshletDebugMode.Lit, true);
        // Complex Lit 의 MeshRenderer 는 G 버퍼 패스로 깊이를 먼저 쓰고 그 위에 Forward 로 그린다. 두 패스의 깊이가 어긋난 픽셀을 가려내는 기준
        coat.SetShaderPassEnabled("UniversalGBuffer", false);
        Forward("clear coat material, MeshRenderer without its G-buffer pass", coat, MeshletShadingPath.Auto, MeshletDebugMode.Lit, true);
        coat.SetShaderPassEnabled("UniversalGBuffer", true);
        UsePipeline(RenderingMode.ForwardPlus); // 기준: 같은 머티리얼이 원래 Forward 인 카메라에서 얼마나 다른가
        cameraMode = "Forward+";
        Forward("clear coat material", coat, MeshletShadingPath.Auto, MeshletDebugMode.Lit, true);
        UsePipeline(RenderingMode.DeferredPlus);
        cameraMode = "Deferred+";
    }
    // Meshlet Lit / Unlit 셰이더의 MeshRenderer. Lit 은 클리어코트를 G 버퍼에 담지 못해 코팅 없이 그려진다 (알려진 문제) → 보이는지만 확인하고 값은 기록만
    void OwnShader(string label, Material source, string shader, double min)
    {
        ShadowCastingMode castWas = mrA.shadowCastingMode;
        mrA.shadowCastingMode = ShadowCastingMode.Off; // URP Unlit 은 그림자를 드리우지 않는다
        mrA.sharedMaterial = source;
        Color32[] none = Shot(false, false), a = Shot(true, false);
        mrA.sharedMaterial = Own(source, shader);
        Color32[] b = Shot(true, false);
        mrA.shadowCastingMode = castWas;
        var pixels = new List<int>();
        int drawn = 0;
        for (int i = 0; i < none.Length; i++)
        {
            if (a[i].r != none[i].r || a[i].g != none[i].g || a[i].b != none[i].b) pixels.Add(i);
            if (b[i].r != none[i].r || b[i].g != none[i].g || b[i].b != none[i].b) drawn++;
        }
        double psnr = Psnr(a, b, pixels, out int max);
        Check(drawn * 20 > pixels.Count * 19 && psnr >= min, $"MeshRenderer in a Deferred+ camera, {label}: {drawn} of {pixels.Count} px drawn, {psnr:0.0} dB (max {max}/255)");
    }
    OwnShader("Meshlet Unlit against URP Unlit", unlit, "HuskyWork/Meshlet Unlit", MinPsnr);
    if (coat != null) OwnShader("Meshlet Lit against Complex Lit, clear coat (drawn without the coat)", coat, "HuskyWork/Meshlet Lit", 0.0);
    Forward("shadingPath = Forward", opaque, MeshletShadingPath.Forward, MeshletDebugMode.Lit, false);
    // 빈 텍스처 칸은 URP 의 빈 칸과 같은 Unity 기본 텍스처를 쓴다 (디버그 레이어로 리소스 상태를 볼 때 필요한 경우)
    Forward("material without textures", Temp(new Material(Shader.Find("Universal Render Pipeline/Lit"))), MeshletShadingPath.Forward, MeshletDebugMode.Lit, false);
    Forward("debug view", opaque, MeshletShadingPath.Auto, MeshletDebugMode.MeshletId, false);
    MeshletGBuffer.enabled = false;
    Forward("global switch off", opaque, MeshletShadingPath.Auto, MeshletDebugMode.Lit, false);
    MeshletGBuffer.enabled = true;
    goA.SetActive(false);
    goB.SetActive(false);

    // ---- S: 한 렌더러 안에서 G 버퍼에 넣을 수 있는 서브메시와 없는 서브메시를 나눠 그린다 ----
    Mesh mixed = Torus(96, 40, 1.8f, 0.7f, 4);
    var goC = Temp(new GameObject("HMS_GBufferPass_MixedMeshRenderer"));
    goC.SetActive(false);
    goC.transform.SetPositionAndRotation(center, pose);
    goC.AddComponent<MeshFilter>().sharedMesh = mixed;
    var mrC = goC.AddComponent<MeshRenderer>();
    MeshletRenderer mrD = Meshlet("HMS_GBufferPass_MixedMeshlet", Meshlets(mixed), opaque, null, center, pose, 1f);
    // URP Unlit / Complex Lit 의 MeshRenderer 는 G 버퍼 패스와 Forward 패스로 두 번 그려 Unity 7 에서 가장자리 픽셀 몇십 개가 달라진다 → Forward 만 남긴다
    unlit.SetShaderPassEnabled("UniversalGBuffer", false);
    if (coat != null) coat.SetShaderPassEnabled("UniversalGBuffer", false);
    var parts = new List<Material> { opaque, unlit, cutout, unlit };
    mrC.renderingLayerMask = Layers;
    mrD.materials = parts;
    mrC.shadowCastingMode = mrD.shadowCasting = ShadowCastingMode.Off; // Unlit 서브메시의 그림자는 두 렌더러가 다르다 (F)
    GameObject caster = Primitive(PrimitiveType.Cube, null, center - sun.transform.forward * 3f, Vector3.one * 0.9f); // 두 경로 모두 그림자를 받게
    caster.GetComponent<MeshRenderer>().shadowCastingMode = ShadowCastingMode.ShadowsOnly;
    void Split(string label, RenderingMode mode, bool accurate, bool decalsOn, Action<UniversalRendererData> features, double min = MinPsnr)
    {
        UsePipeline(mode, accurate, features);
        // Forward 로 그리는 meshlet 은 점 / 스폿 라이트를 클러스터에서 읽는다 → 클러스터가 없는 Deferred 에서는 클리어코트 대신 조명을 받지 않는 Unlit 만
        parts[3] = coat != null && mode == RenderingMode.DeferredPlus ? coat : unlit;
        mrC.sharedMaterials = parts.ToArray();
        Decals(false);
        if (decalsOn) { Render(2); Decals(true); }
        ulong fails = MeshShaderNative.failCount;
        Color32[] none = Render(2);
        goC.SetActive(true); Color32[] a = Render(2); goC.SetActive(false);
        mrD.gameObject.SetActive(true); Color32[] b = Render(2); mrD.gameObject.SetActive(false);
        var pixels = new List<int>();
        for (int i = 0; i < none.Length; i++)
            if (a[i].r != none[i].r || a[i].g != none[i].g || a[i].b != none[i].b || b[i].r != none[i].r || b[i].g != none[i].g || b[i].b != none[i].b) pixels.Add(i);
        double psnr = Psnr(a, b, pixels, out int max);
        Check(mrD.shadingPathStatus.StartsWith("G 버퍼") && mrD.shadingPathStatus.Contains("Forward"),
            $"split {label}: '{mrD.shadingPathStatus}' / shadows '{mrD.shadowReceiveStatus}' / decals '{mrD.decalStatus}'");
        Check(pixels.Count > W * H / 20 && psnr >= min, $"split {label}: final image PSNR {psnr:0.0} dB (max {max}/255) over {pixels.Count} px");
        Check(MeshShaderNative.failCount == fails, $"split {label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
        Save("split " + label + "_A_MeshRenderer", a); Save("split " + label + "_B_meshlet", b);
    }
    Aim(new Vector3(3f, 5f, -7f), new Vector3(0f, 1f, 0f));
    Split("Deferred+", RenderingMode.DeferredPlus, false, false, null);
    Split("Deferred without clusters", RenderingMode.Deferred, false, false, null);
    Split("SSAO", RenderingMode.DeferredPlus, false, false, r => AddSsao(r, false, false, 100f));
    Split("SSAO, accurate normals", RenderingMode.DeferredPlus, true, false, r => AddSsao(r, false, false, 100f), accurateMin);
    Split("DBuffer decals", RenderingMode.DeferredPlus, false, true, r => AddDecals(r, "DBuffer", false));
    Decals(false);
    // 이벤트를 앞당겨도 Forward 서브메시는 Deferred 조명 뒤에 그린다
    mrD.passEvent = RenderPassEvent.BeforeRenderingOpaques;
    Split("Deferred+, passEvent = BeforeRenderingOpaques", RenderingMode.DeferredPlus, false, false, null);
    mrD.passEvent = RenderPassEvent.BeforeRenderingGbuffer;
    Split("Deferred+, passEvent = BeforeRenderingGbuffer", RenderingMode.DeferredPlus, false, false, null);
    caster.SetActive(false);

    // ---- H / B: 벽 (MeshRenderer) 뒤의 인스턴스 격자 두 개 + 따로 놓인 렌더러 12 개 ----
    MeshletAsset small = Meshlets(Torus(32, 16, 1.8f, 0.7f));
    var root = Temp(new GameObject("HMS_GBufferPass_HiZ")).transform;
    Primitive(PrimitiveType.Cube, root, new Vector3(0f, 2f, 3f), new Vector3(9f, 4f, 0.3f));
    MeshletRenderer Grid(string name, float x0, MeshletAsset asset, params Material[] materials)
    {
        MeshletRenderer r = Meshlet(name, asset, materials[0], root, Vector3.zero, Quaternion.identity, 1f);
        r.materials = new List<Material>(materials);
        var matrices = new List<Matrix4x4>();
        for (int i = 0; i < 8; i++)
            for (int j = 0; j < 14; j++)
                matrices.Add(Matrix4x4.TRS(new Vector3(x0 + 0.9f * i, 0.5f + 0.35f * ((i + j) % 4), 4.5f + 1.1f * j), Quaternion.Euler(31f * i, 17f * j, 0f), Vector3.one * 0.18f));
        r.instancing = MeshletInstancingMode.Indirect;
        r.SetInstances(matrices, false);
        r.collectStats = true;
        r.gameObject.SetActive(true);
        return r;
    }
    MeshletRenderer left = Grid("HMS_GBufferPass_GridL", -7f, small, opaque), right = Grid("HMS_GBufferPass_GridR", 0.5f, small, opaque);
    var singles = new List<MeshletRenderer>();
    for (int i = 0; i < 12; i++) Single(i, small, opaque);
    void Single(int i, MeshletAsset asset, params Material[] materials)
    {
        MeshletRenderer r = Meshlet("HMS_GBufferPass_Single" + i, asset, materials[0], root, new Vector3(-6f + 1.1f * i, 2.4f, i % 2 == 0 ? 1.5f : 6f), Quaternion.Euler(40f * i, 25f, 0f), 0.22f);
        r.materials = new List<Material>(materials);
        r.batching = true;
        r.gameObject.SetActive(true);
        singles.Add(r);
    }
    void View(int v)
    {
        if (v == 0) Aim(new Vector3(0f, 1.8f, -6f), new Vector3(0f, 1.8f, 5f)); // 벽 정면
        else Aim(new Vector3(8f, 4f, 1f), new Vector3(0f, 0.8f, 9f));           // 벽 옆 (가려졌던 것이 보인다)
    }

    uint testedInstances = 0; // 지난 HiZ 장면의 왼쪽 격자
    void HiZ(string label, RenderingMode mode, MeshletShadingPath leftPath, MeshletShadingPath rightPath, string leftStatus, string rightStatus, Action<UniversalRendererData> features)
    {
        UsePipeline(mode, false, features);
        left.shadingPath = leftPath; right.shadingPath = rightPath;
        foreach (MeshletRenderer r in singles) r.shadingPath = leftPath;
        ulong fails = MeshShaderNative.failCount;
        MeshletHiZ.enabled = false;
        View(0); Color32[] off0 = Render(2);
        View(1); Color32[] off1 = Render(2);
        MeshletHiZ.enabled = true;
        View(0); Color32[] on0 = Render(3);
        Check(left.shadingPathStatus.StartsWith(leftStatus) && right.shadingPathStatus.StartsWith(rightStatus), $"HiZ {label}: '{left.shadingPathStatus}' / '{right.shadingPathStatus}'");
        View(1); Color32[] on1 = Render(1); // 1차는 앞 시점의 HiZ 로 판정 → 2차가 되살린다
        Color32[] on1Steady = Render(1);
        int d0 = Different(off0, on0, out int m0), d1 = Different(off1, on1, out int m1), d2 = Different(off1, on1Steady, out int m2);
        Check(d0 == 0 && d1 == 0 && d2 == 0, $"HiZ {label}: on against off, different pixels: front {d0} (max {m0}), first frame after the jump {d1} (max {m1}), next frame {d2} (max {m2})");
        View(0);
        for (int i = 0; i < 6; i++) Render(1); // 통계는 몇 프레임 뒤에 읽힌다
        MeshletGpuStats sl = left.lastStats, sr = right.lastStats;
        Check(sl.instancesOccluded + sl.meshletsOccluded > 0 && sr.instancesOccluded + sr.meshletsOccluded > 0,
            $"HiZ {label}: occluded instances {sl.instancesOccluded} + {sr.instancesOccluded} of {sl.instancesTested} + {sr.instancesTested}, meshlets {sl.meshletsOccluded} + {sr.meshletsOccluded}");
        testedInstances = sl.instancesTested;
        Check(MeshShaderNative.failCount == fails, $"HiZ {label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
        Save("HiZ " + label + "_front", on0); Save("HiZ " + label + "_side", on1); Save("HiZ " + label + "_side_off", off1);
    }
    const MeshletShadingPath Auto = MeshletShadingPath.Auto, Fwd = MeshletShadingPath.Forward;
    HiZ("G-buffer", RenderingMode.DeferredPlus, Auto, Auto, "G 버퍼", "G 버퍼", null);
    HiZ("G-buffer and forward", RenderingMode.DeferredPlus, Auto, Fwd, "G 버퍼", "Forward", null);
    HiZ("forward in Deferred+", RenderingMode.DeferredPlus, Fwd, Fwd, "Forward", "Forward", null);
    HiZ("G-buffer with SSAO", RenderingMode.DeferredPlus, Auto, Auto, "G 버퍼", "G 버퍼", r => AddSsao(r, false, false, 100f));
    HiZ("Forward+", RenderingMode.ForwardPlus, Auto, Auto, "Forward", "Forward", null);

    UsePipeline(RenderingMode.DeferredPlus);
    left.shadingPath = right.shadingPath = Auto;
    void Batch(string label, int groups, Action<int, MeshletRenderer> setup)
    {
        for (int i = 0; i < singles.Count; i++) setup(i, singles[i]);
        View(0);
        foreach (MeshletRenderer r in singles) r.batching = false;
        Color32[] apart = Render(2);
        foreach (MeshletRenderer r in singles) r.batching = true;
        Color32[] together = Render(3);
        int n = Different(apart, together, out int max);
        Check(n == 0 && MeshletBatcher.activeGroupCount == groups && MeshletBatcher.batchedRendererCount == singles.Count,
            $"batching {label}: on against off, different pixels {n} (max {max}); {MeshletBatcher.batchedRendererCount} renderers in {MeshletBatcher.activeGroupCount} groups, want {groups}");
        Save("batching " + label, together);
    }
    Batch("G-buffer", 1, (i, r) => r.shadingPath = Auto);
    Batch("G-buffer and forward", 2, (i, r) => r.shadingPath = i % 2 == 0 ? Auto : Fwd);

    // ---- S: 나눠 그리는 렌더러의 HiZ / 배칭 ----
    foreach (MeshletRenderer r in singles) r.gameObject.SetActive(false);
    singles.Clear();
    left.gameObject.SetActive(false); right.gameObject.SetActive(false);
    MeshletAsset smallMixed = Meshlets(Torus(32, 16, 1.8f, 0.7f, 2));
    left = Grid("HMS_GBufferPass_SplitGridL", -7f, smallMixed, opaque, unlit); right = Grid("HMS_GBufferPass_SplitGridR", 0.5f, smallMixed, unlit, opaque);
    for (int i = 0; i < 12; i++) Single(i, smallMixed, opaque, unlit);
    uint whole = testedInstances;
    HiZ("split", RenderingMode.DeferredPlus, Auto, Auto, "G 버퍼", "G 버퍼", null);
    Check(left.shadingPathStatus.Contains("Forward") && testedInstances == whole, $"HiZ split: '{left.shadingPathStatus}', instances tested {testedInstances}, without splitting {whole}");
    HiZ("split with SSAO", RenderingMode.DeferredPlus, Auto, Auto, "G 버퍼", "G 버퍼", r => AddSsao(r, false, false, 100f));
    HiZ("split and forward", RenderingMode.DeferredPlus, Auto, Fwd, "G 버퍼", "Forward", null);
    UsePipeline(RenderingMode.DeferredPlus);
    left.shadingPath = right.shadingPath = Auto;
    Batch("split", 1, (i, r) => r.shadingPath = Auto);
}
catch (Exception e)
{
    Check(false, e.ToString());
}
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    QualitySettings.renderPipeline = pipelineWas;
    MeshletUrpLighting.enabled = urpWas; MeshletHiZ.enabled = hizWas; MeshletGBuffer.enabled = gbufferWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    foreach (RenderTexture copy in depthCopy.copies)
        if (copy != null) { copy.Release(); Object.DestroyImmediate(copy); }
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + "\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
