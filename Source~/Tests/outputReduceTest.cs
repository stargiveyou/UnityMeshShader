// 남는 메시 셰이더 출력 빼기 (2026-12-26) 정확성 (unity script eval, EDIT mode). URP 와 예제 LOD 에셋 (Meshlets/LOD) 이 필요하고, 빈 씬에서 실행한다.
// 같은 DLL 에서 셋을 번갈아 그려 모든 출력이 바이트까지 같은지 본다:
//   0  지금 기본값 (크로스페이드가 꺼진 알파 클립 = 페이드 출력 없음, 노멀맵 / 디테일 / 패럴랙스 없는 머티리얼 = 탄젠트 출력 없음)
//   15 페이드 출력만 뺌        14 둘 다 예전 그대로        (HMS_SetPerfDiag, kPerfDiagKeepTangent / kPerfDiagKeepOutputs)
// 비교하는 것: 최종 화면 (그림자를 받는 바닥 포함), 노멀 텍스처 (SSAO 프리패스), 모션 벡터 (물체가 움직이는 중), G 버퍼 타깃.
// 경우: Forward+ / Deferred+ × 머티리얼 13 가지 × 크로스페이드 끔 / 켬 × 정점 압축 켬 / 끔, 커스텀 셰이더 (VegetationSSS), Meshlet Lit 의 Parallax Occlusion Mapping (있을 때만), 렌더링 레이어, 원본 머티리얼 (있을 때만).
// 새 PSO 가 실제로 만들어졌는지는 플러그인 로그 ("pipeline created") 로 확인한다. PSO 는 에디터를 켜고 한 번만 만들므로 새로 켠 에디터에서 실행해야 한다.
// 본문은 에디터 프레임을 기다린다 (HmsEditorFrame.Next: 물체의 이전 위치는 프레임마다 바뀐다) → async 메서드로 실행한다.
// 결과: 반환값 + %TEMP%/hms-output/report.txt, 다른 경우의 그림.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using MeshletEditorUtility = HuskyLibs.Rendering.MeshShader.Editor.MeshletEditorUtility;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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

// 카메라가 끝날 때 노멀 / 모션 벡터 / G 버퍼 텍스처를 복사한다
class HmsOutputCopy : ScriptableRenderPass
{
    public const int Count = 10; // 0 노멀, 1 모션 벡터, 2.. G 버퍼
    public readonly RenderTexture[] copies = new RenderTexture[Count];
    public readonly bool[] valid = new bool[Count];
    public HmsOutputCopy()
    {
        renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
        ConfigureInput(ScriptableRenderPassInput.Motion);
    }
    class D { public readonly TextureHandle[] src = new TextureHandle[Count]; public readonly bool[] used = new bool[Count]; public HmsOutputCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        using (var b = rg.AddUnsafePass<D>("HMS Output Copy", out var d))
        {
            d.owner = this;
            void Use(int i, TextureHandle t)
            {
                d.used[i] = t.IsValid();
                if (!d.used[i]) return;
                d.src[i] = t;
                b.UseTexture(t, AccessFlags.Read);
            }
            Use(0, res.cameraNormalsTexture);
            Use(1, res.motionVectorColor);
            TextureHandle[] gBuffer = res.gBuffer;
            for (int i = 2; i < Count; i++)
                Use(i, gBuffer != null && i - 2 < gBuffer.Length ? gBuffer[i - 2] : TextureHandle.nullHandle);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                for (int i = 0; i < Count; i++)
                {
                    data.owner.valid[i] = data.used[i];
                    if (!data.used[i]) continue;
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
            });
        }
    }
}

// 진단 export 는 지금 로드된 DLL 에서 찾는다 (msBottleneckDiag.cs 와 같은 이유)
static class HmsOutputDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetFn(int v);
    public static int Set(int variant)
    {
        IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetPerfDiag");
        if (p == IntPtr.Zero) throw new Exception($"HMS_SetPerfDiag not found in {MeshShaderNative.dllName}");
        return Marshal.GetDelegateForFunctionPointer<SetFn>(p)(variant);
    }
}

const int W = 640, H = 360;
const int KeepAll = 14, KeepTangent = 15; // kPerfDiag* (UnityMeshShader.cpp)
const uint Layers = 5;

if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
if (HmsOutputDiag.Set(KeepTangent) < 0)
    return $"FAIL {MeshShaderNative.dllName} does not know variants 14 / 15 (old DLL - run build.bat)";
HmsOutputDiag.Set(0);
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
UniversalRendererData sourceRenderer = null;
if (urpAsset != null)
    foreach (ScriptableRendererData r in urpAsset.rendererDataList.ToArray())
        if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active render pipeline is not URP with a Universal Renderer";

string outDir = Path.Combine(Path.GetTempPath(), "hms-output") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
int failed = 0, compared = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}
var psoLines = new HashSet<string>();
Application.LogCallback onLog = (message, stack, type) =>
{
    int end = message.IndexOf(" pipeline created");
    if (end < 0) return;
    int start = message.IndexOf(']') + 2;
    string line = message.Substring(start, end - start) + (message.Contains(", 64 output vertices") ? ", 64" : ", 128") + (message.Contains(", no ids") ? ", no ids" : "") +
                  (message.Contains(", lean") ? ", lean" : "") + (message.Contains(", no tangent") ? ", no tangent" : "") + (message.Contains(", full vertices") ? ", full vertices" : "");
    lock (psoLines) psoLines.Add(line);
};

const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
Assembly urpAssembly = typeof(UniversalRenderPipelineAsset).Assembly;
Type ssaoVolumeType = urpAssembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusionVolumeOverride"); // URP 17.7+
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, urpWas = MeshletUrpLighting.enabled, packingWas = MeshletVertexPacking.enabled;
var capture = new HmsOutputCopy();
Camera cam = null;
Action<ScriptableRenderContext, Camera> onBegin = (ctx, c) =>
{
    if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture);
};
object Field(object target, string name) => target.GetType().GetField(name, Any)?.GetValue(target);
void SetField(object target, string name, object value)
{
    FieldInfo f = target.GetType().GetField(name, Any);
    if (f != null) f.SetValue(target, value);
    else log.AppendLine($"note: {target.GetType().Name}.{name} not found in this URP version");
}

Volume ssaoVolume = null;
// 활성 URP 에셋 / 렌더러의 임시 사본 + SSAO (깊이-노멀 프리패스). 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode, bool renderingLayers)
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
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    var feature = (ScriptableRendererFeature)Temp(ScriptableObject.CreateInstance(urpAssembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusion", true)));
    object settings = Field(feature, "m_Settings");
    SetField(settings, "Intensity", 3f); SetField(settings, "Radius", 0.3f); SetField(settings, "Falloff", 200f); SetField(settings, "AfterOpaque", false);
    renderer.rendererFeatures.Add(feature);
    if (ssaoVolumeType != null)
    {
        var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
        VolumeComponent component = Temp(profile.Add(ssaoVolumeType, false));
        void Param(string name, object value)
        {
            object p = Field(component, "m_" + char.ToUpperInvariant(name[0]) + name.Substring(1));
            if (p == null) { log.AppendLine($"note: the SSAO volume has no {name}"); return; }
            ((VolumeParameter)p).overrideState = true;
            p.GetType().GetProperty("value").SetValue(p, value);
        }
        Param("intensity", 3f); Param("radius", 0.3f); Param("falloffDistance", 200f); Param("afterOpaque", false);
        ssaoVolume.sharedProfile = profile;
        ssaoVolume.enabled = true;
    }
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_SupportsLightLayers", p => p.boolValue = renderingLayers);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    Set("m_MainLightShadowsSupported", p => p.boolValue = true);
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

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletUrpLighting.enabled = true;
    Application.logMessageReceivedThreaded += onLog;
    RenderPipelineManager.beginCameraRendering += onBegin;
    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}");

    string lodPath = MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset", treePath = MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset";
    var gate = AssetDatabase.LoadAssetAtPath<MeshletAsset>(lodPath);
    var tree = AssetDatabase.LoadAssetAtPath<MeshletAsset>(treePath);
    if (gate == null || tree == null) throw new Exception($"sample assets not found: {lodPath}, {treePath}");

    ssaoVolume = Temp(new GameObject("HMS_Output_Volume")).AddComponent<Volume>();
    ssaoVolume.isGlobal = true; ssaoVolume.priority = 1000f; ssaoVolume.enabled = false;
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_Output_Camera"));
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 45f; cam.nearClipPlane = 0.3f; cam.farClipPlane = 100f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    camGo.transform.position = new Vector3(5f, 5f, -9f);
    camGo.transform.LookAt(new Vector3(0f, 1.8f, 0f));
    Shader lit = Shader.Find("Universal Render Pipeline/Lit"), unlit = Shader.Find("Universal Render Pipeline/Unlit"), complex = Shader.Find("Universal Render Pipeline/Complex Lit");
    var ground = Temp(GameObject.CreatePrimitive(PrimitiveType.Plane));
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.localScale = Vector3.one * 3f;
    var groundMat = Temp(new Material(lit));
    groundMat.SetColor("_BaseColor", new Color(0.5f, 0.55f, 0.5f));
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
    var sun = Temp(new GameObject("HMS_Output_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var point = Temp(new GameObject("HMS_Output_Point")).AddComponent<Light>();
    point.type = LightType.Point; point.intensity = 8f; point.range = 9f; point.color = new Color(0.4f, 0.6f, 1f); point.shadows = LightShadows.Soft;
    point.transform.position = new Vector3(-3f, 4f, -3f);

    Texture2D albedo = Tex("albedo", false, (x, y) =>
    {
        float hole = Mathf.Sin(x * 6f * Mathf.PI) * Mathf.Sin(y * 6f * Mathf.PI); // 알파: 둥근 구멍
        return new Color(0.3f + 0.5f * x, 0.4f + 0.4f * y, 0.4f, Mathf.Clamp01(0.7f - 0.6f * hole));
    });
    Texture2D normal = Tex("normal", true, (x, y) =>
    {
        Vector3 n = new Vector3(0.45f * Mathf.Sin(x * 12f * Mathf.PI), 0.45f * Mathf.Cos(y * 8f * Mathf.PI), 1f).normalized;
        return new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
    });
    Texture2D specular = Tex("specular", false, (x, y) => new Color(0.2f + 0.6f * x, 0.3f, 0.7f - 0.5f * y, 0.3f + 0.6f * x));
    Texture2D height = Tex("height", true, (x, y) => { float o = 0.5f + 0.5f * Mathf.Cos(x * 10f * Mathf.PI); return new Color(o, o, o, 1f); });

    Material Mat(Shader shader, bool clip, params string[] features)
    {
        var m = Temp(new Material(shader));
        m.SetTexture("_BaseMap", albedo); m.SetColor("_BaseColor", Color.white); m.SetFloat("_Smoothness", 0.7f);
        if (clip)
        {
            m.SetFloat("_AlphaClip", 1f); m.SetFloat("_Cutoff", 0.5f); m.SetFloat("_Cull", 0f);
            m.EnableKeyword("_ALPHATEST_ON"); m.SetOverrideTag("RenderType", "TransparentCutout"); m.renderQueue = (int)RenderQueue.AlphaTest;
        }
        foreach (string f in features)
            switch (f)
            {
                case "normal": m.SetTexture("_BumpMap", normal); m.SetFloat("_BumpScale", 0.8f); m.EnableKeyword("_NORMALMAP"); break;
                case "detail":
                    m.SetTexture("_DetailAlbedoMap", specular); m.SetTexture("_DetailNormalMap", normal); m.SetFloat("_DetailAlbedoMapScale", 0.7f);
                    m.SetTextureScale("_DetailAlbedoMap", new Vector2(3f, 3f)); m.EnableKeyword("_DETAIL_SCALED"); break;
                case "parallax": m.SetTexture("_ParallaxMap", height); m.SetFloat("_Parallax", 0.03f); m.EnableKeyword("_PARALLAXMAP"); break;
                case "occlusion": m.SetFloat("_ParallaxOcclusion", 1f); m.SetFloat("_ParallaxSteps", 32f); m.EnableKeyword("_PARALLAX_OCCLUSION"); break;
                case "specular":
                    m.SetFloat("_WorkflowMode", 0f); m.SetTexture("_SpecGlossMap", specular); m.EnableKeyword("_SPECULAR_SETUP"); m.EnableKeyword("_METALLICSPECGLOSSMAP"); break;
                case "coat": m.SetFloat("_ClearCoat", 1f); m.SetFloat("_ClearCoatMask", 0.8f); m.SetFloat("_ClearCoatSmoothness", 0.9f); m.EnableKeyword("_CLEARCOAT"); break;
                default: throw new Exception("unknown feature " + f);
            }
        return m;
    }
    var materials = new List<(string name, Material material)>
    {
        ("plain", Mat(lit, false)), ("normal", Mat(lit, false, "normal")), ("detail", Mat(lit, false, "detail")), ("parallax", Mat(lit, false, "parallax")),
        ("specular", Mat(lit, false, "specular")), ("clip", Mat(lit, true)), ("clip normal", Mat(lit, true, "normal")), ("clip detail", Mat(lit, true, "detail")),
        ("clip parallax", Mat(lit, true, "parallax")), ("clip specular", Mat(lit, true, "specular")), ("unlit", Mat(unlit, false)), ("clip unlit", Mat(unlit, true)),
    };
    if (complex != null) materials.Add(("clear coat", Mat(complex, false, "coat")));
    // 노멀맵 없는 Parallax Occlusion Mapping: 시선을 탄젠트 공간으로 옮기므로 탄젠트를 빼면 안 되는 경우
    Shader meshletLit = Shader.Find("HuskyWork/Meshlet Lit");
    if (meshletLit != null && meshletLit.FindPropertyIndex("_ParallaxOcclusion") >= 0)
    {
        materials.Add(("occlusion", Mat(meshletLit, false, "parallax", "occlusion")));
        materials.Add(("clip occlusion", Mat(meshletLit, true, "parallax", "occlusion")));
    }
    else log.AppendLine("note: HuskyWork/Meshlet Lit has no Parallax Occlusion Mapping in this package");

    // 커스텀 셰이더: 레지스트리는 셰이더 이름으로 찾으므로, 원본 Shader Graph 가 없는 프로젝트에서도 같은 이름과 프로퍼티의 셰이더면 네이티브 경로가 그대로 돈다
    Shader vegetationShader = Temp(ShaderUtil.CreateShaderAsset(
        "Shader \"Shader Graphs/VegetationSSS_Graph\" { Properties {\n" +
        "_BaseMap(\"Base\", 2D) = \"white\" {}\n[Normal] _NormalMap(\"Normal\", 2D) = \"bump\" {}\n_MaskMap(\"Mask\", 2D) = \"white\" {}\n_ScatteringColor(\"Scattering\", 2D) = \"white\" {}\n" +
        "_Smoothness(\"Smoothness\", Float) = 1\n_NormalStrength(\"Normal Strength\", Float) = 1\n_Vertex_Color_AO(\"Vertex Color AO\", Float) = 0\n" +
        "_ScatteringIntensity(\"Scattering Intensity\", Float) = 1\n_FresnelDamping(\"Fresnel Damping\", Float) = 0 }\n" +
        "SubShader { Pass {\nHLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n#pragma shader_feature_local _ENABLE_SSS\n" +
        "float4 vert(float4 p : POSITION) : SV_Position { return p; }\nfloat4 frag() : SV_Target { return 1; }\nENDHLSL } } }", true));
    var vegetation = Temp(new Material(vegetationShader));
    vegetation.SetTexture("_BaseMap", albedo); vegetation.SetTexture("_NormalMap", normal); vegetation.SetTexture("_MaskMap", specular); vegetation.SetTexture("_ScatteringColor", albedo);
    vegetation.SetFloat("_Smoothness", 0.6f); vegetation.SetFloat("_NormalStrength", 0.8f); vegetation.SetFloat("_Vertex_Color_AO", 0.5f); vegetation.EnableKeyword("_ENABLE_SSS");
    bool registered = MeshletShaderRegistry.Find(vegetationShader) != null;
    Check(registered, "custom shader VegetationSSS is registered");
    if (registered) materials.Add(("clip vegetation", vegetation));

    MeshletRenderer Object3D(string name, MeshletAsset a, float radius)
    {
        var go = Temp(new GameObject(name));
        go.SetActive(false);
        go.transform.localScale = Vector3.one * (radius / a.localBounds.extents.magnitude);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.renderInSceneView = false; r.collectStats = false; r.batching = false; r.renderingLayerMask = Layers;
        r.debugMode = MeshletDebugMode.Lit; r.motionVectors = MeshletMotionVectorMode.Always; r.shadowCasting = ShadowCastingMode.On;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 2f; r.lodCrossFadeWidth = 1f;
        r.SyncSubmeshVisibility();
        return r;
    }
    MeshletRenderer gateRenderer = Object3D("HMS_Output_Gate", gate, 3.2f), treeRenderer = Object3D("HMS_Output_Tree", tree, 3.2f);

    byte[][] Shot(int diag)
    {
        HmsOutputDiag.Set(diag);
        cam.Render();
        HmsOutputDiag.Set(0);
        var result = new byte[HmsOutputCopy.Count + 1][];
        for (int i = 0; i <= HmsOutputCopy.Count; i++)
        {
            RenderTexture t = i == HmsOutputCopy.Count ? rt : capture.valid[i] ? capture.copies[i] : null;
            if (t == null) continue;
            var req = AsyncGPUReadback.Request(t);
            req.WaitForCompletion();
            if (req.hasError) throw new Exception($"readback of texture {i} failed");
            result[i] = req.GetData<byte>().ToArray();
        }
        return result;
    }
    void Save(string name, byte[] rgba)
    {
        var t = new Texture2D(W, H, TextureFormat.RGBA32, false);
        t.LoadRawTextureData(rgba); t.Apply();
        File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace(',', '_') + ".png", t.EncodeToPNG());
        Object.DestroyImmediate(t);
    }
    string[] names = { "normals", "motion", "gbuffer0", "gbuffer1", "gbuffer2", "gbuffer3", "gbuffer4", "gbuffer5", "gbuffer6", "gbuffer7", "final" };

    bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b); // async 메서드 안에서는 Span 을 쓸 수 없다

    async Task Case(string label, MeshletRenderer r, List<Material> mats, bool fade, bool packed)
    {
        MeshletVertexPacking.enabled = packed;
        r.materials = mats; r.lodCrossFade = fade;
        Vector3 place = new Vector3(0f, 0.2f, 0f);
        r.gameObject.SetActive(true);
        r.transform.position = place;
        ulong fails = MeshShaderNative.failCount;
        for (int k = 0; k < 2; k++) { cam.Render(); await HmsEditorFrame.Next(); }
        r.transform.position = place + new Vector3(0.11f, 0.05f, 0.07f); // 이 프레임 안의 렌더는 모두 같은 이전 위치를 쓴다
        byte[][] now = Shot(0), tangent = Shot(KeepTangent), all = Shot(KeepAll);
        bool moving = now[1] != null && now[1].Any(b => b != 0);
        string bad = "";
        for (int i = 0; i < now.Length; i++)
            foreach ((byte[][] other, int diag) in new[] { (tangent, KeepTangent), (all, KeepAll) })
            {
                if ((now[i] == null) != (other[i] == null)) bad += $" {names[i]}/{diag} missing";
                else if (now[i] != null && !Same(now[i], other[i]))
                {
                    int n = 0;
                    for (int k = 0; k < now[i].Length; k++) if (now[i][k] != other[i][k]) n++;
                    bad += $" {names[i]}/{diag} {n} bytes";
                    if (i == HmsOutputCopy.Count) { Save(label + " now", now[i]); Save(label + " " + diag, other[i]); }
                }
            }
        r.gameObject.SetActive(false);
        compared++;
        string seen = string.Join(" ", Enumerable.Range(0, now.Length).Where(i => now[i] != null).Select(i => names[i]));
        ulong newFails = MeshShaderNative.failCount - fails;
        Check(bad == "" && newFails == 0 && moving && now[0] != null, $"{label}: {(bad == "" ? "same" : "differs:" + bad)} [{seen}]{(moving ? "" : " no motion")}" +
              (newFails != 0 ? $" plugin failures {newFails} '{MeshShaderNative.LastError}'" : ""));
        if (fade) return;
        if (packed) Save(label + " now", now[HmsOutputCopy.Count]);
    }

    foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
    {
        UsePipeline(mode, false);
        foreach (bool packed in new[] { true, false })
            foreach (bool fade in new[] { false, true })
                foreach ((string name, Material material) in materials)
                    await Case($"{mode} {name}{(fade ? ", cross-fade" : "")}{(packed ? "" : ", 48 B vertices")}", name.StartsWith("clip") ? treeRenderer : gateRenderer,
                               Enumerable.Repeat(material, 16).ToList(), fade, packed);
        UsePipeline(mode, true);
        foreach ((string name, Material material) in materials.Where(m => m.name == "plain" || m.name == "clip" || m.name == "clip normal"))
            await Case($"{mode} {name}, rendering layers", gateRenderer, Enumerable.Repeat(material, 16).ToList(), false, true);
        UsePipeline(mode, false);
        foreach (MeshletRenderer r in new[] { gateRenderer, treeRenderer })
        {
            Material[] source = MeshletEditorUtility.FindSourceMaterials(r.asset, null, out string from);
            if (source != null) await Case($"{mode} {r.asset.name} with its own materials ({from})", r, source.ToList(), false, true);
            else log.AppendLine($"note: no source materials of {r.asset.name} in this project");
        }
    }

    // 새 PSO 가 쓰였는가
    string[] pso;
    lock (psoLines) pso = psoLines.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    foreach ((string kind, string suffix) in new[]
    {
        ("Meshlet Shadow AlphaTest", ", lean"), ("Meshlet Motion AlphaTest", ", lean"), ("Meshlet URP Lit AlphaTest", ", lean"), ("Meshlet URP Lit AlphaTest", ", no tangent"),
        ("Meshlet URP Lit", ", no tangent"), ("Meshlet URP Lit Specular", ", no tangent"), ("Meshlet URP Lit Specular AlphaTest", ", no tangent"),
        ("Meshlet URP GBuffer", ", no tangent"), ("Meshlet URP GBuffer AlphaTest", ", no tangent"), ("Meshlet URP GBuffer AlphaTest", ", lean"),
        ("Meshlet URP GBuffer Specular", ", no tangent"), ("Meshlet URP GBuffer Specular AlphaTest", ", no tangent"),
        ("Meshlet DepthNormals", ", no tangent"), ("Meshlet DepthNormals AlphaTest", ", no tangent"), ("Meshlet DepthNormals AlphaTest", ", lean"),
    })
        foreach (bool full in new[] { false, true })
            Check(pso.Any(l => l.Split(',')[0] == kind && l.Contains(suffix) && l.Contains(", full vertices") == full && (suffix == ", no tangent" || !l.Contains(", no tangent"))),
                  $"pipeline created: {kind}{suffix}{(full ? ", 48 B vertices" : "")}");
    log.AppendLine("pipelines:\n  " + string.Join("\n  ", pso));
}
catch (Exception e)
{
    failed++;
    log.AppendLine("FAIL exception " + e);
}
finally
{
    HmsOutputDiag.Set(0);
    Application.logMessageReceivedThreaded -= onLog;
    RenderPipelineManager.beginCameraRendering -= onBegin;
    MeshletVertexPacking.enabled = packingWas; MeshletUrpLighting.enabled = urpWas; ShaderUtil.allowAsyncCompilation = asyncWas;
    QualitySettings.renderPipeline = pipelineWas;
    foreach (RenderTexture t in capture.copies) if (t != null) { t.Release(); Object.DestroyImmediate(t); }
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}
string result = $"{(failed == 0 ? "PASS" : $"FAIL ({failed})")}: {compared} cases\n" + log;
File.WriteAllText(outDir + "report.txt", result + "DONE");
return result;
