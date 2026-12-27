// URP G-buffer material shader test (unity script eval, EDIT mode, 2026-12-23). Needs URP and a DLL with PSMeshletUrpGBuffer, no scene or project assets.
// Same torus, same material, same place, in a Deferred+ camera: MeshRenderer (URP LitGBufferPass) against MeshletRenderer.shadingPath = GBuffer.
//   V1 every G-buffer target (albedo + flags, specular + occlusion, normal + smoothness, lighting, depth, rendering layers) per pixel
//   V2 final image after URP's deferred lighting (also proves the stencil value: URP lights only pixels marked as Lit)
//   V3 the shader variants of one material (default, with ids, without lean, with all outputs of 2026-12-03) write identical bytes
//   V4 the same materials in a Forward+ camera: MeshRenderer against meshlets drawn forward (Rendering Layers off except in the last case)
//   V5 a Forward+ camera has no G-buffer: shadingPath = GBuffer draws the same image as Forward, the plugin reports no failure
//   V6 the same material with only its shader changed to HuskyWork/Meshlet Lit (2026-12-24): MeshRenderer against MeshRenderer with URP Lit in both cameras
//      (every target and the final image), meshlets write the same bytes as with URP Lit
// Cases: metallic / specular setup x opaque / alpha test, highlights + reflections off, receive shadows off, parallax + detail, Accurate G-buffer Normals,
// rendering layers. V6 only: transparent.
// Lights: directional + point light with shadows, box projected reflection probe over half of the object, sky ambient. SSAO / decals: gbufferPassTest.cs.
// Uses temporary copies of the active URP asset and its renderer (QualitySettings.renderPipeline is set while it runs and restored at the end).
// Output: report (returned + %TEMP%/hms-gbufferlit/report.txt), final images and x16 differences alongside.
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
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Object = UnityEngine.Object;

// URP G 버퍼 패스가 끝난 뒤 타깃들을 복사한다
class HmsGBufferCopy : ScriptableRenderPass
{
    public readonly RenderTexture[] copies = new RenderTexture[8];
    public int count; // 이번 렌더에서 복사한 타깃 수 (0 = G 버퍼가 없는 카메라)
    public HmsGBufferCopy() { renderPassEvent = RenderPassEvent.AfterRenderingGbuffer; }
    class D { public readonly TextureHandle[] src = new TextureHandle[8]; public int count; public HmsGBufferCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        TextureHandle[] gBuffer = frameData.Get<UniversalResourceData>().gBuffer;
        if (gBuffer == null || gBuffer.Length == 0 || !gBuffer[0].IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS GBuffer Copy", out var d))
        {
            d.owner = this;
            d.count = gBuffer.Length;
            for (int i = 0; i < gBuffer.Length; i++)
            {
                d.src[i] = gBuffer[i];
                b.UseTexture(gBuffer[i], AccessFlags.Read);
            }
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                for (int i = 0; i < data.count; i++)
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
                data.owner.count = data.count;
            });
        }
    }
}

// 진단 export 는 지금 로드된 DLL 에서 찾는다 (msBottleneckDiag.cs 와 같은 이유)
static class HmsGBufferDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetFn(int v);
    public static void Set(int variant)
    {
        IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetPerfDiag");
        if (p == IntPtr.Zero) throw new Exception($"HMS_SetPerfDiag not found in {MeshShaderNative.dllName}");
        Marshal.GetDelegateForFunctionPointer<SetFn>(p)(variant);
    }
}

const int W = 640, H = 360;
const int ForceIds = 10, NoLean = 11, KeepOutputs = 14; // kPerfDiag* (UnityMeshShader.cpp)
const double MaxBadPixels = 1.0;            // % — 실루엣 / 텍스처 경계에서 래스터가 한 픽셀 어긋나는 몫
const double MinFinalPsnr = 60.0;           // dB, 물체 픽셀 (Forward 경로의 MeshRenderer 비교가 약 65)
const double MinParallaxPsnr = 55.0;        // dB, 패럴랙스: meshlet 은 뷰 방향을 픽셀에서, URP Lit 은 정점에서 구해 보간한다 (0.6.0 의 parallaxTest 도 52 ~ 59 dB)
const double MinShaderPsnr = 70.0;          // dB, 두 셰이더의 MeshRenderer 끼리 (래스터가 같다)
const uint Layers = 5;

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

string outDir = Path.Combine(Path.GetTempPath(), "hms-gbufferlit") + "/";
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
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled;
var capture = new HmsGBufferCopy();
Camera cam = null;
void OnBegin(ScriptableRenderContext ctx, Camera c)
{
    if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture);
}

// 활성 URP 에셋 / 렌더러의 임시 사본 (렌더러 기능 없음). 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode, bool accurateNormals, bool renderingLayers)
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
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_SupportsLightLayers", p => p.boolValue = renderingLayers);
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

Mesh Torus(int rings, int sides, float radius, float tube)
{
    int stride = sides + 1;
    var v = new List<Vector3>(); var n = new List<Vector3>(); var t = new List<Vector4>(); var uv = new List<Vector2>(); var tri = new List<int>();
    for (int i = 0; i <= rings; i++)
        for (int j = 0; j <= sides; j++)
        {
            float a = 2f * Mathf.PI * (i % rings) / rings, b = 2f * Mathf.PI * (j % sides) / sides;
            var outward = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            Vector3 normal = outward * Mathf.Cos(b) + Vector3.up * Mathf.Sin(b);
            v.Add(outward * radius + normal * tube);
            n.Add(normal);
            var tangent = new Vector3(-Mathf.Sin(a), 0f, Mathf.Cos(a));
            t.Add(new Vector4(tangent.x, tangent.y, tangent.z, 1f));
            uv.Add(new Vector2(6f * i / rings, 2f * j / sides));
        }
    for (int i = 0; i < rings; i++)
        for (int j = 0; j < sides; j++)
        {
            int a = i * stride + j, b = a + stride;
            tri.AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
        }
    var m = Temp(new Mesh { name = "HMS GBuffer Lit Torus" });
    m.SetVertices(v); m.SetNormals(n); m.SetTangents(t); m.SetUVs(0, uv); m.SetTriangles(tri, 0);
    m.RecalculateBounds();
    return m;
}

// 포맷 → 비교할 값 (정수 포맷은 정규화). 채널 수를 돌려준다
int Values(GraphicsFormat f, byte[] d, int i, float[] v)
{
    switch (f)
    {
    case GraphicsFormat.R8G8B8A8_SNorm:
        for (int c = 0; c < 4; c++) v[c] = Mathf.Max(-1f, (sbyte)d[4 * i + c] / 127f);
        return 4;
    case GraphicsFormat.R32_SFloat: v[0] = BitConverter.ToSingle(d, 4 * i); return 1;
    case GraphicsFormat.R8_UInt: v[0] = d[i]; return 1;
    case GraphicsFormat.R16_UInt: v[0] = BitConverter.ToUInt16(d, 2 * i); return 1;
    case GraphicsFormat.R32_UInt: v[0] = BitConverter.ToUInt32(d, 4 * i); return 1;
    case GraphicsFormat.R16G16B16A16_SFloat:
        for (int c = 0; c < 3; c++) v[c] = Mathf.HalfToFloat(BitConverter.ToUInt16(d, 8 * i + 2 * c));
        return 3; // 알파는 URP 도 뜻이 없다
    case GraphicsFormat.B10G11R11_UFloatPack32:
    {
        uint p = BitConverter.ToUInt32(d, 4 * i);
        v[0] = Mathf.HalfToFloat((ushort)((p & 0x7FF) << 4));
        v[1] = Mathf.HalfToFloat((ushort)(((p >> 11) & 0x7FF) << 4));
        v[2] = Mathf.HalfToFloat((ushort)((p >> 22) << 5));
        return 3;
    }
    default:
        for (int c = 0; c < 4; c++) v[c] = d[4 * i + c] / 255f;
        return 4;
    }
}

var formats = new GraphicsFormat[8];
string[] names = { "albedo+flags", "specular+AO", "normal+smooth", "lighting", "depth" };

// 결과: 허용치를 넘는 픽셀 (%), PSNR (0 번 타깃의 알파 = 플래그, 5 번부터 = 렌더링 레이어 등 정수는 정확히 같아야 한다)
double Compare(int target, byte[] a, byte[] b, List<int> pixels, out double psnr)
{
    GraphicsFormat f = formats[target];
    float[] va = new float[4], vb = new float[4];
    double se = 0, peak = 1e-6;
    long bad = 0, n = 0;
    bool lighting = target == 3, depth = target == 4, exact = target > 4;
    float step = f == GraphicsFormat.R8G8B8A8_SNorm ? 1.5f / 127f : 1.5f / 255f;
    foreach (int i in pixels)
    {
        int c = Values(f, a, i, va);
        Values(f, b, i, vb);
        bool over = false;
        for (int k = 0; k < c; k++)
        {
            float d = Mathf.Abs(va[k] - vb[k]);
            se += (double)d * d;
            n++;
            peak = Math.Max(peak, Mathf.Abs(va[k]));
            float tolerance = exact || (target == 0 && k == 3) ? 0f : lighting ? 0.004f + 0.03f * Mathf.Abs(va[k]) : depth ? 1e-3f * Mathf.Abs(va[k]) : step;
            over |= !(d <= tolerance); // NaN 도 넘는 것으로
        }
        if (over) bad++;
    }
    if (!lighting && !depth && !exact) peak = 1.0;
    psnr = se > 0 ? 10 * Math.Log10(peak * peak / (se / Math.Max(1, n))) : 99;
    return 100.0 * bad / Math.Max(1, pixels.Count);
}

double FinalPsnr(Color32[] a, Color32[] b, List<int> pixels, out int max)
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

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletUrpLighting.enabled = true;
    RenderPipelineManager.beginCameraRendering += OnBegin;

    // 원점 근처에서 비교한다. 원점에서 수 km 떨어지면 월드 좌표의 float 오차로 MeshRenderer 와 meshlet 의 픽셀 몇 개가 달라진다
    // (Forward 로 그려도 같다. (3000, 200, 3000) 에서 최종 화면 57.9 dB, 원점에서 84.3 dB — Unity 7000.0.0b2)
    var origin = Vector3.zero;
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0)
        log.AppendLine($"note: the open scene has {others} renderers of its own - run this in an empty scene");
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_GBufferLit_Camera"));
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 100f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    camGo.transform.position = origin + new Vector3(3f, 5f, -7f);
    camGo.transform.LookAt(origin + new Vector3(0f, 1f, 0f));

    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    var ground = Temp(GameObject.CreatePrimitive(PrimitiveType.Plane));
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 2f;
    var groundMat = Temp(new Material(lit));
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.55f, 0.5f));
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var sun = Temp(new GameObject("HMS_GBufferLit_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.color = new Color(1f, 0.95f, 0.85f); sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var point = Temp(new GameObject("HMS_GBufferLit_Point")).AddComponent<Light>();
    point.type = LightType.Point; point.intensity = 8f; point.range = 8f; point.color = new Color(0.4f, 0.6f, 1f); point.shadows = LightShadows.Soft;
    point.transform.position = origin + new Vector3(-2.5f, 3f, -2f);

    // 면마다 색이 다른 큐브맵의 반사 프로브를 물체의 절반에 (나머지는 하늘 반사) — Deferred+ 는 클러스터에서 프로브를 고른다
    var cubemap = Temp(new Cubemap(64, TextureFormat.RGBAHalf, true));
    Color[] faces = { new Color(3f, 0.3f, 0.2f), new Color(0.2f, 2.5f, 0.3f), new Color(1.5f, 1.5f, 3f), new Color(0.3f, 0.2f, 0.1f), new Color(2.5f, 2f, 0.2f), new Color(0.2f, 0.8f, 2.5f) };
    for (int f = 0; f < 6; f++)
    {
        var px = new Color[64 * 64];
        for (int i = 0; i < px.Length; i++) px[i] = faces[f] * (0.5f + 0.5f * ((i % 64 / 8 + i / 64 / 8) % 2));
        cubemap.SetPixels(px, (CubemapFace)f);
    }
    cubemap.Apply(true);
    var probe = Temp(new GameObject("HMS_GBufferLit_Probe")).AddComponent<ReflectionProbe>();
    probe.transform.position = origin + new Vector3(3f, 2f, 0f);
    probe.mode = ReflectionProbeMode.Custom; probe.customBakedTexture = cubemap;
    probe.size = new Vector3(6f, 6f, 10f); probe.boxProjection = true; probe.blendDistance = 0.5f;

    Texture2D albedo = Tex("albedo", false, (x, y) =>
    {
        bool c = ((int)(x * 8f) + (int)(y * 8f)) % 2 == 0;
        float hole = Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI); // 알파: 둥근 구멍 (컷오프 0.5 근처에서 완만하게)
        return new Color(c ? 0.8f : 0.3f, 0.4f + 0.4f * x, c ? 0.25f : 0.6f, Mathf.Clamp01(0.75f - 0.6f * hole));
    });
    Texture2D normal = Tex("normal", true, (x, y) =>
    {
        Vector3 n = new Vector3(0.45f * Mathf.Sin(x * 12f * Mathf.PI), 0.45f * Mathf.Cos(y * 8f * Mathf.PI), 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f); // UnpackNormalmapRGorAG: x = r × a, y = g
    });
    Texture2D metallicGloss = Tex("metallicGloss", true, (x, y) => new Color(x, 0f, 0f, 0.2f + 0.7f * y));
    Texture2D specularGloss = Tex("specularGloss", false, (x, y) => new Color(0.2f + 0.6f * x, 0.3f, 0.7f - 0.5f * y, 0.3f + 0.6f * x));
    Texture2D occlusion = Tex("occlusion", true, (x, y) => { float o = 0.5f + 0.5f * Mathf.Cos(x * 10f * Mathf.PI); return new Color(o, o, o, 1f); });
    Texture2D emission = Tex("emission", false, (x, y) => x % 0.25f < 0.03f ? new Color(1f, 0.5f, 0.1f) : Color.black);

    Mesh mesh = Torus(96, 40, 1.8f, 0.7f);
    var asset = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
    asset.name = mesh.name;
    asset.SetData(MeshletBuilder.Build(mesh, new MeshletBuildSettings()));

    var pose = Quaternion.Euler(-55f, 25f, 10f);
    Vector3 center = origin + new Vector3(0f, 2.2f, 0f);
    var goA = Temp(new GameObject("HMS_GBufferLit_MeshRenderer"));
    goA.transform.SetPositionAndRotation(center, pose);
    goA.AddComponent<MeshFilter>().sharedMesh = mesh;
    var mrA = goA.AddComponent<MeshRenderer>();
    mrA.renderingLayerMask = Layers;
    var goB = Temp(new GameObject("HMS_GBufferLit_Meshlet"));
    goB.SetActive(false);
    goB.transform.SetPositionAndRotation(center, pose);
    var mrB = goB.AddComponent<MeshletRenderer>();
    mrB.asset = asset; mrB.renderInSceneView = false; mrB.collectStats = false; mrB.batching = false;
    mrB.motionVectors = MeshletMotionVectorMode.Off; mrB.debugMode = MeshletDebugMode.Lit;
    mrB.renderingLayerMask = Layers;

    Material Lit(string name, bool specular, bool clip, params string[] keywords)
    {
        var m = Temp(new Material(lit) { name = name });
        m.SetTexture("_BaseMap", albedo); m.SetColor("_BaseColor", new Color(0.9f, 0.95f, 1f, 1f));
        m.SetTexture("_BumpMap", normal); m.SetFloat("_BumpScale", 0.8f); m.EnableKeyword("_NORMALMAP");
        m.SetTexture("_OcclusionMap", occlusion); m.SetFloat("_OcclusionStrength", 0.7f); m.EnableKeyword("_OCCLUSIONMAP");
        m.SetTexture("_EmissionMap", emission); m.SetColor("_EmissionColor", new Color(2f, 2f, 2f)); m.EnableKeyword("_EMISSION");
        m.SetFloat("_Smoothness", 0.8f);
        m.EnableKeyword("_METALLICSPECGLOSSMAP");
        m.SetFloat("_WorkflowMode", specular ? 0f : 1f);
        if (specular) { m.SetTexture("_SpecGlossMap", specularGloss); m.EnableKeyword("_SPECULAR_SETUP"); }
        else m.SetTexture("_MetallicGlossMap", metallicGloss);
        if (clip)
        {
            m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
            m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        }
        foreach (string k in keywords) m.EnableKeyword(k);
        return m;
    }

    (byte[][] targets, Color32[] final) Shot(bool meshRenderer, bool meshlet, bool gbuffer, int diag = 0)
    {
        mrB.shadingPath = gbuffer ? MeshletShadingPath.GBuffer : MeshletShadingPath.Forward;
        goA.SetActive(meshRenderer);
        goB.SetActive(meshlet);
        HmsGBufferDiag.Set(diag);
        for (int k = 0; k < 2; k++) // 첫 렌더에서 GPU 버퍼 / PSO / RT 를 만든다
        {
            capture.count = 0;
            cam.Render();
            AsyncGPUReadback.Request(rt).WaitForCompletion();
        }
        HmsGBufferDiag.Set(0);
        var targets = new byte[capture.count][];
        for (int i = 0; i < targets.Length; i++)
        {
            RenderTexture copy = capture.copies[i];
            if (copy.width != W || copy.height != H) throw new Exception($"G-buffer target {i} is {copy.width}x{copy.height}");
            formats[i] = copy.graphicsFormat;
            var req = AsyncGPUReadback.Request(copy);
            req.WaitForCompletion();
            if (req.hasError) throw new Exception($"readback of G-buffer target {i} ({copy.graphicsFormat}) failed");
            targets[i] = req.GetData<byte>().ToArray();
        }
        var final = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
        final.WaitForCompletion();
        return (targets, final.GetData<Color32>().ToArray());
    }

    void Save(string name, Color32[] px)
    {
        var t = new Texture2D(W, H, TextureFormat.RGBA32, false);
        t.SetPixels32(px); t.Apply();
        File.WriteAllBytes(outDir + name + ".png", t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }

    // 셰이더만 바꾼 사본: 같은 이름의 프로퍼티 / 키워드 / 렌더 큐가 그대로 남는다
    Shader meshletLit = Shader.Find("HuskyWork/Meshlet Lit");
    Material ToMeshletLit(Material source)
    {
        var m = Temp(new Material(source) { shader = meshletLit });
        m.shaderKeywords = source.shaderKeywords;
        m.renderQueue = source.renderQueue;
        return m;
    }

    var forwardCases = new List<(string label, Material material, List<int> pixels)>();
    void Case(string label, Material material, int expectedTargets)
    {
        mrA.sharedMaterial = material;
        mrB.materials = new List<Material> { material };
        ulong fails = MeshShaderNative.failCount;
        var none = Shot(false, false, false);
        var a = Shot(true, false, false);
        var b = Shot(false, true, true);
        string status = mrB.shadingPathStatus;
        Check(a.targets.Length == expectedTargets && b.targets.Length == expectedTargets, $"{label}: {a.targets.Length} G-buffer targets, want {expectedTargets} ('{status}')");
        if (a.targets.Length < 5 || b.targets.Length != a.targets.Length) return;
        // 물체 픽셀 = 물체가 없을 때와 깊이가 다른 픽셀 (둘 중 하나라도)
        var pixels = new List<int>();
        int onlyOne = 0;
        for (int i = 0; i < W * H; i++)
        {
            float n = BitConverter.ToSingle(none.targets[4], 4 * i);
            bool inA = BitConverter.ToSingle(a.targets[4], 4 * i) != n, inB = BitConverter.ToSingle(b.targets[4], 4 * i) != n;
            if (inA || inB) pixels.Add(i);
            if (inA != inB) onlyOne++;
        }
        Check(pixels.Count > W * H / 20 && onlyOne * 200 < pixels.Count, $"{label}: object {pixels.Count} px, covered by only one of the two {onlyOne} px");
        for (int i = 0; i < a.targets.Length; i++)
        {
            double bad = Compare(i, a.targets[i], b.targets[i], pixels, out double psnr);
            Check(bad <= MaxBadPixels, $"{label}: target {i} {(i < 5 ? names[i] : "layers / mask")} {formats[i]} differs in {bad:0.000} % of the pixels, PSNR {psnr:0.0} dB");
        }
        double final = FinalPsnr(a.final, b.final, pixels, out int max);
        Check(final >= (label.StartsWith("parallax") ? MinParallaxPsnr : MinFinalPsnr), $"{label}: final image PSNR {final:0.0} dB (max {max}/255)");
        forwardCases.Add((label, material, pixels));
        foreach (int diag in new[] { ForceIds, NoLean, KeepOutputs })
        {
            var v = Shot(false, true, true, diag);
            bool same = v.targets.Length == b.targets.Length;
            for (int i = 0; same && i < v.targets.Length; i++) same = v.targets[i].AsSpan().SequenceEqual(b.targets[i]);
            Check(same, $"{label}: shader variant {(diag == ForceIds ? "with ids" : diag == NoLean ? "without lean" : "with the unread outputs")} writes the same bytes");
        }
        Material own = ToMeshletLit(material);
        mrA.sharedMaterial = own;
        mrB.materials = new List<Material> { own };
        var c = Shot(true, false, false);
        for (int i = 0; i < a.targets.Length; i++)
        {
            double bad = Compare(i, a.targets[i], c.targets[i], pixels, out double psnr);
            Check(bad <= MaxBadPixels, $"{label}: Meshlet Lit MeshRenderer, target {i} {(i < 5 ? names[i] : "layers / mask")} differs in {bad:0.000} % of the pixels, PSNR {psnr:0.0} dB");
        }
        double shaders = FinalPsnr(a.final, c.final, pixels, out int maxShaders);
        Check(shaders >= MinShaderPsnr, $"{label}: Meshlet Lit MeshRenderer, final image PSNR {shaders:0.0} dB (max {maxShaders}/255)");
        var e = Shot(false, true, true);
        bool sameBytes = e.targets.Length == b.targets.Length;
        for (int i = 0; sameBytes && i < e.targets.Length; i++) sameBytes = e.targets[i].AsSpan().SequenceEqual(b.targets[i]);
        Check(sameBytes, $"{label}: Meshlet Lit meshlets write the same bytes as URP Lit meshlets");
        Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
        string tag = label.Replace(' ', '_');
        var diff = new Color32[W * H];
        for (int i = 0; i < diff.Length; i++)
        {
            int d = Math.Max(Math.Abs(a.final[i].r - b.final[i].r), Math.Max(Math.Abs(a.final[i].g - b.final[i].g), Math.Abs(a.final[i].b - b.final[i].b)));
            byte g = (byte)Math.Min(255, d * 16);
            diff[i] = new Color32(g, g, g, 255);
        }
        Save(tag + "_A_MeshRenderer", a.final); Save(tag + "_B_meshlet", b.final); Save(tag + "_C_MeshletLit", c.final); Save(tag + "_diff_x16", diff);
    }

    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, {asset.meshletCount} meshlets");
    UsePipeline(RenderingMode.DeferredPlus, false, false);
    Case("metallic", Lit("metallic", false, false), 5);
    Case("specular setup", Lit("specular", true, false), 5);
    Case("alpha test", Lit("clip", false, true), 5);
    Case("specular setup alpha test", Lit("specular clip", true, true), 5);
    Case("highlights and reflections off", Lit("off", false, false, "_SPECULARHIGHLIGHTS_OFF", "_ENVIRONMENTREFLECTIONS_OFF"), 5);
    Material noShadows = Lit("no shadows", true, false, "_RECEIVE_SHADOWS_OFF", "_SPECULARHIGHLIGHTS_OFF");
    noShadows.SetFloat("_ReceiveShadows", 0f);
    noShadows.SetFloat("_SpecularHighlights", 0f);
    Case("receive shadows off", noShadows, 5);
    Material layered = Lit("parallax detail", false, false, "_PARALLAXMAP", "_DETAIL_SCALED");
    layered.SetTexture("_ParallaxMap", occlusion); layered.SetFloat("_Parallax", 0.03f);
    layered.SetTexture("_DetailAlbedoMap", specularGloss); layered.SetFloat("_DetailAlbedoMapScale", 0.7f);
    layered.SetTexture("_DetailNormalMap", normal); layered.SetTextureScale("_DetailAlbedoMap", new Vector2(3f, 3f));
    Case("parallax and detail", layered, 5);
    UsePipeline(RenderingMode.DeferredPlus, true, false);
    Case("accurate normals", Lit("oct", false, false), 5);
    UsePipeline(RenderingMode.DeferredPlus, false, true);
    Case("rendering layers", Lit("layers", false, false), 6);

    // 같은 meshlet 을 Forward 로: MeshRenderer 도 Forward+ 로 그려 비교한다. Deferred+ 의 MeshRenderer 와는 비교하지 않는다 —
    // URP 의 두 경로가 MeshRenderer 끼리도 다르다 (_SPECULARHIGHLIGHTS_OFF 재질에서 14 ~ 22 dB, 나머지 약 38 ~ 54 dB)
    foreach ((string label, Material material, List<int> pixels) in forwardCases)
    {
        UsePipeline(RenderingMode.ForwardPlus, false, label == "rendering layers");
        mrA.sharedMaterial = material;
        mrB.materials = new List<Material> { material };
        double psnr = FinalPsnr(Shot(true, false, false).final, Shot(false, true, false).final, pixels, out int max);
        Check(psnr >= (label.StartsWith("parallax") ? MinParallaxPsnr : MinFinalPsnr), $"{label}: Forward+ camera, drawn forward: final image PSNR {psnr:0.0} dB (max {max}/255)");
        Color32[] urpLit = Shot(true, false, false).final;
        mrA.sharedMaterial = ToMeshletLit(material);
        psnr = FinalPsnr(urpLit, Shot(true, false, false).final, pixels, out max);
        Check(psnr >= MinShaderPsnr, $"{label}: Forward+ camera, Meshlet Lit MeshRenderer: final image PSNR {psnr:0.0} dB (max {max}/255)");
    }

    // 투명은 Deferred 카메라에서도 Forward 패스로 그린다 → G 버퍼 패스가 끼어들면 안 된다.
    // 셰이더를 바꾸면 Unity 가 MeshletLitShaderGUI.ValidateMaterial 을 불러 블렌드 값을 _Surface / _BlendModePreserveSpecular 에서 다시 정한다
    // → 원본 재질도 URP 에디터가 만드는 값 그대로 둔다 (Preserve Specular 끔: SrcAlpha, 켬: One + _ALPHAPREMULTIPLY_ON)
    UsePipeline(RenderingMode.DeferredPlus, false, false);
    foreach (bool preserveSpecular in new[] { false, true })
    {
        Material transparent = Lit("transparent", false, false, "_SURFACE_TYPE_TRANSPARENT");
        transparent.SetFloat("_Surface", 1f); transparent.SetFloat("_ZWrite", 0f); transparent.SetColor("_BaseColor", new Color(0.9f, 0.95f, 1f, 0.6f));
        transparent.SetFloat("_BlendModePreserveSpecular", preserveSpecular ? 1f : 0f);
        if (preserveSpecular) transparent.EnableKeyword("_ALPHAPREMULTIPLY_ON");
        transparent.SetFloat("_SrcBlend", (float)(preserveSpecular ? BlendMode.One : BlendMode.SrcAlpha)); transparent.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        transparent.SetFloat("_SrcBlendAlpha", (float)BlendMode.One); transparent.SetFloat("_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
        transparent.SetOverrideTag("RenderType", "Transparent"); transparent.renderQueue = (int)RenderQueue.Transparent;
        mrA.sharedMaterial = transparent;
        Color32[] transparentUrp = Shot(true, false, false).final, empty = Shot(false, false, false).final;
        mrA.sharedMaterial = ToMeshletLit(transparent);
        var transparentPixels = new List<int>();
        for (int i = 0; i < empty.Length; i++)
            if (empty[i].r != transparentUrp[i].r || empty[i].g != transparentUrp[i].g || empty[i].b != transparentUrp[i].b) transparentPixels.Add(i);
        double transparentPsnr = FinalPsnr(transparentUrp, Shot(true, false, false).final, transparentPixels, out int transparentMax);
        Check(transparentPixels.Count > W * H / 20 && transparentPsnr >= MinShaderPsnr,
            $"transparent, preserve specular {(preserveSpecular ? "on" : "off")}: Deferred+ camera, Meshlet Lit MeshRenderer: final image PSNR {transparentPsnr:0.0} dB (max {transparentMax}/255) over {transparentPixels.Count} px");
    }

    // Forward+ 카메라에는 G 버퍼가 없다 → GBuffer 로 정해도 Forward 로 그린다
    UsePipeline(RenderingMode.ForwardPlus, false, false);
    ulong failsBefore = MeshShaderNative.failCount;
    var forward = Shot(false, true, false);
    var fallback = Shot(false, true, true);
    Check(fallback.targets.Length == 0 && MemoryMarshal.AsBytes(fallback.final.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(forward.final.AsSpan())) && MeshShaderNative.failCount == failsBefore,
        $"Forward+ camera, shadingPath = GBuffer: {fallback.targets.Length} G-buffer targets, same image as Forward, '{mrB.shadingPathStatus}'");
}
catch (Exception e)
{
    Check(false, e.ToString());
}
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    QualitySettings.renderPipeline = pipelineWas;
    MeshletUrpLighting.enabled = urpWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    foreach (RenderTexture copy in capture.copies)
        if (copy != null) { copy.Release(); Object.DestroyImmediate(copy); }
    for (int i = temps.Count - 1; i >= 0; i--)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + "\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
