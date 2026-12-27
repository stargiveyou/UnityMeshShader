// 화면에 보일 그림자만 캐스케이드에 그리기 (2026-12-27, MeshletShadowCulling) 정확성 (unity script eval, EDIT mode, 빈 장면). URP 와 예제 LOD 에셋 (Meshlets/LOD) 이 필요하다.
// 같은 프레임에 MeshletShadows.receiverCulling 을 끄고 켜며 그려 화면이 바이트까지 같은지 본다. 화면은 16 비트 float 라 8 비트에서 묻히는 차이도 잡는다.
// 카메라 자세는 무작위 (고정된 시드): 지면, 공중, 올려다보기, 좁은 화각, 직교, 렌즈 시프트. 태양도 자세마다 바꾼다 (고도 6 ~ 88 도, 카메라와 나란한 방향 포함).
// 설정: 캐스케이드 1 ~ 4 개, 소프트 섀도 품질, 해상도, 거리, 분할, 큰 바이어스, 원점에서 먼 씬, Screen Space Shadows (Deferred+), Unity 7 의 캐스케이드 블렌딩 /
// 커널 크기 / PCSS / 볼륨 안개 (이때는 컬링을 쓰지 않아야 한다). 없는 버전에서는 건너뛴다.
// 섀도맵은 몇 자세에서 함께 비교한다: 켠 것은 타일 가장자리 말고는 텍셀이 비기만 해야 하고 (더 가까운 깊이가 생기면 안 된다), 설정마다 적어도 한 번은 비어야 한다 (컬링이 정말로 돌았다).
// 메모리가 모자라면 새 에디터에서 나눠 돌린다: %TEMP%/hms-shadowcull/only.txt 의 글이 이름에 있는 경우만 한다 (예: "Deferred", "PCSS"). poses.txt = 자세 수 (기본 32)
// 본문은 에디터 프레임을 기다린다 (Camera.Render 가 쓴 메모리는 에디터 프레임이 끝나야 풀린다) → async 메서드로 실행한다.
// 결과: 반환값 + %TEMP%/hms-shadowcull/report.txt, 다른 자세의 그림.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Reflection;
using System.Collections.Generic;
using System.Threading.Tasks;
using Object = UnityEngine.Object;

static class HmsShadowCullFrame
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

// 메인 라이트 섀도맵을 R32F 로 복사 (shadowM33Test.cs 와 같음)
class HmsShadowCullAtlas : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public HmsShadowCullAtlas() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public HmsShadowCullAtlas owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Atlas Copy", out var d))
        {
            d.src = res.mainShadowsTexture; d.owner = this;
            b.UseTexture(d.src, AccessFlags.Read);
            b.AllowPassCulling(false);
            b.AllowGlobalStateModification(true);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                RTHandle h = data.src;
                if (h == null || h.rt == null) return;
                var o = data.owner;
                if (o.target == null || o.target.width != h.rt.width || o.target.height != h.rt.height)
                {
                    if (o.target != null) { o.target.Release(); Object.DestroyImmediate(o.target); }
                    o.target = new RenderTexture(h.rt.width, h.rt.height, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
                    o.target.Create();
                }
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.SetGlobalTexture("_HmsAtlas", h);
                cmd.SetRenderTarget(o.target);
                cmd.DrawProcedural(Matrix4x4.identity, o.copy, 0, MeshTopology.Triangles, 3);
            });
        }
    }
}

// 설정 하나. 이름 붙은 값 중 이 URP 에 없는 것이 있으면 그 설정은 건너뛴다
class HmsShadowCullConfig
{
    public string name;
    public int cascades = 4, resolution = 2048, quality = 2; // 품질 0 = 하드
    public float distance = 150f, depthBias = 1f, normalBias = 1f, border = -1f;
    public Vector3 splits = new Vector3(0.067f, 0.2f, 0.467f);
    public float kernelPercent;                  // Unity 7
    public bool pcss, widePcss, fog;             // Unity 7
    public bool screenSpaceShadows;
    public Vector3 origin;
}

const int W = 640, H = 360, AtlasPoses = 4;
if (!MeshShaderNative.TryInitialize(out string reason))
    return "FAIL plugin not available: " + reason;
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
UniversalRendererData sourceRenderer = null;
if (urpAsset != null)
    foreach (ScriptableRendererData r in urpAsset.rendererDataList.ToArray())
        if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active render pipeline is not URP with a Universal Renderer";

string outDir = Path.Combine(Path.GetTempPath(), "hms-shadowcull") + "/";
Directory.CreateDirectory(outDir);
string ReadOption(string name) => File.Exists(outDir + name) ? File.ReadAllText(outDir + name).Trim() : "";
string only = ReadOption("only.txt");
int poses = int.TryParse(ReadOption("poses.txt"), out int n0) ? n0 : 32;
var log = new StringBuilder();
int failed = 0, compared = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}

const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
const string Urp = "UnityEngine.Rendering.Universal.";
Assembly urpAssembly = typeof(UniversalRenderPipelineAsset).Assembly;
bool volumeShadows = urpAssembly.GetType(Urp + "ShadowsVolumeOverride") != null; // Unity 7: 그림자 거리와 캐스케이드는 볼륨이 정한다
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, cullingWas = MeshletShadows.receiverCulling, hizWas = MeshletHiZ.enabled;
var capture = new HmsShadowCullAtlas();
bool captureAtlas = false;
Camera cam = null;
Action<ScriptableRenderContext, Camera> onBegin = (ctx, c) =>
{
    if (c == cam && captureAtlas) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture);
};

Volume volume = null;
Light sun = null;
UniversalAdditionalLightData sunData = null;

object Member(object target, string name)
{
    FieldInfo f = target.GetType().GetField(name, Any);
    return f != null ? f.GetValue(target) : throw new MissingFieldException(target.GetType().Name, name);
}
void Override(VolumeComponent component, string name, object value)
{
    var p = (VolumeParameter)Member(component, name);
    p.overrideState = true;
    p.GetType().GetProperty("value").SetValue(p, value);
}

// 활성 URP 에셋 / 렌더러의 임시 사본. 에셋 파일은 건드리지 않는다
void Use(HmsShadowCullConfig c, RenderingMode mode)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set, bool required = false)
    {
        SerializedProperty p = so.FindProperty(property);
        if (p != null) set(p);
        else if (required) throw new MissingFieldException(so.targetObject.GetType().Name, property);
    }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
    void Feature(string type)
    {
        Type t = urpAssembly.GetType(Urp + type) ?? throw new MissingFieldException(type);
        renderer.rendererFeatures.Add((ScriptableRendererFeature)Temp(ScriptableObject.CreateInstance(t)));
    }
    if (c.screenSpaceShadows) Feature("ScreenSpaceShadows");
    if (c.fog)
    {
        Feature("VolumetricFogRendererFeature");
        Override(Temp(profile.Add(urpAssembly.GetType(Urp + "FogVolumeComponent", true), false)), "volumetricFogEnabled", true);
    }
    if (volumeShadows)
    {
        VolumeComponent shadows = Temp(profile.Add(urpAssembly.GetType(Urp + "ShadowsVolumeOverride", true), false));
        Override(shadows, "maxShadowDistance", c.distance);
        Override(shadows, "cascadeCount", c.cascades);
        Override(shadows, "cascadeSplit0", c.splits.x);
        Override(shadows, "cascadeSplit1", c.splits.y);
        Override(shadows, "cascadeSplit2", c.splits.z);
        for (int i = 0; i < 3; i++) Override(shadows, "cascadeBorder" + i, Mathf.Max(0f, c.border));
    }
    else if (c.border >= 0f) throw new MissingFieldException("ShadowsVolumeOverride", "cascadeBorder");
    volume.sharedProfile = profile;

    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    Set("m_SupportsHDR", p => p.boolValue = true);
    Set("m_MainLightShadowsSupported", p => p.boolValue = true, true);
    Set("m_MainLightShadowmapResolution", p => p.intValue = c.resolution, true);
    Set("m_SoftShadowsSupported", p => p.boolValue = c.quality > 0, true);
    Set("m_SoftShadowQuality", p => p.intValue = Mathf.Max(1, c.quality), true);
    if (!volumeShadows)
    {
        Set("m_ShadowDistance", p => p.floatValue = c.distance, true);
        Set("m_ShadowCascadeCount", p => p.intValue = c.cascades, true);
        Set("m_Cascade2Split", p => p.floatValue = c.splits.x, true);
        Set("m_Cascade3Split", p => p.vector2Value = c.splits, true);
        Set("m_Cascade4Split", p => p.vector3Value = c.splits, true);
    }
    if (c.kernelPercent > 0f) Set("m_SoftShadowKernelRadiusPercent", p => p.floatValue = c.kernelPercent, true);
    if (c.pcss) Set("m_MainLightShadowsPCSS", p => p.boolValue = true, true);
    so.ApplyModifiedPropertiesWithoutUndo();

    so = new SerializedObject(sunData);
    Set("m_UsePipelineSettings", p => p.boolValue = false, true);
    if (c.pcss)
    {
        Set("m_SoftShadowMaxPenumbraSize", p => p.floatValue = c.widePcss ? 6f : 0.56f, true);
        Set("m_SoftShadowAngularDiameter", p => p.floatValue = c.widePcss ? 8f : 0.5f, true);
        Set("m_SoftShadowPCSSSampleQuality", p => p.enumValueIndex = Array.IndexOf(p.enumNames, c.widePcss ? "Custom" : "Medium"), true);
    }
    so.ApplyModifiedPropertiesWithoutUndo();
    sun.shadows = c.quality > 0 ? LightShadows.Soft : LightShadows.Hard;
    sun.shadowBias = c.depthBias;
    sun.shadowNormalBias = c.normalBias;
    QualitySettings.renderPipeline = pipeline;
}

try
{
    ShaderUtil.allowAsyncCompilation = false;
    MeshletHiZ.enabled = false; // 앞 프레임의 깊이를 읽는 컬링은 빼고 그림자만 비교한다
    RenderPipelineManager.beginCameraRendering += onBegin;
    log.AppendLine($"Unity {Application.unityVersion}, {MeshShaderNative.dllName}, {SystemInfo.graphicsDeviceName}, {poses} poses{(only != "" ? $", only '{only}'" : "")}");
    MeshletAsset Load(string name) => AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}_LOD.asset") ?? throw new Exception("sample asset not found: " + name);
    MeshletAsset gate = Load("Gate_400_01_LOD0_Meshlets"), tree = Load("CherryTree_01_LOD0_Meshlets");

    volume = Temp(new GameObject("HMS_Cull_Volume")).AddComponent<Volume>();
    volume.isGlobal = true; volume.priority = 1000f;
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGBHalf) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_Cull_Camera"));
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.allowHDR = true; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    var camData = camGo.AddComponent<UniversalAdditionalCameraData>();
    camData.renderPostProcessing = false; camData.antialiasing = AntialiasingMode.None; camData.renderShadows = true;
    var sunGo = Temp(new GameObject("HMS_Cull_Sun"));
    sun = sunGo.AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f;
    sunData = sunGo.AddComponent<UniversalAdditionalLightData>();
    foreach (Light l in Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude))
        if (l != sun) throw new Exception("run in an empty scene (found light " + l.name + ")");

    Shader copyShader = Temp(ShaderUtil.CreateShaderAsset("Shader \"Hidden/HmsShadowCullCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\nHLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
        "Texture2D<float> _HmsAtlas;\nfloat4 vert(uint id : SV_VertexID) : SV_Position { return float4(id == 1 ? 3.0 : -1.0, id == 2 ? 3.0 : -1.0, 0.5, 1.0); }\n" +
        "float frag(float4 p : SV_Position) : SV_Target { return _HmsAtlas.Load(int3(p.xy, 0)); }\nENDHLSL } } }", true));
    capture.copy = Temp(new Material(copyShader));

    // ---- 장면: 넓은 땅, 언덕과 벽 (그림자를 받는 높이와 기울기가 여러 가지), 투명한 판, 나무 격자, 문 격자, 허공까지 흩어진 렌더러들 ----
    var root = Temp(new GameObject("HMS_Cull_Scene"));
    Shader lit = Shader.Find("Universal Render Pipeline/Lit");
    var gray = Temp(new Material(lit)); gray.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f));
    void Primitive(PrimitiveType type, Vector3 position, Vector3 angles, Vector3 scale, Material m)
    {
        var go = Temp(GameObject.CreatePrimitive(type));
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.SetParent(root.transform, false);
        go.transform.localPosition = position; go.transform.localEulerAngles = angles; go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = m;
    }
    Primitive(PrimitiveType.Plane, Vector3.zero, Vector3.zero, Vector3.one * 100f, gray);
    Primitive(PrimitiveType.Sphere, new Vector3(60f, -30f, 40f), Vector3.zero, new Vector3(120f, 90f, 120f), gray);
    Primitive(PrimitiveType.Cube, new Vector3(-40f, 6f, 10f), new Vector3(0f, 25f, 0f), new Vector3(2f, 12f, 50f), gray);
    Primitive(PrimitiveType.Cube, new Vector3(10f, 5f, -50f), new Vector3(25f, -10f, 0f), new Vector3(40f, 1f, 30f), gray);
    var glass = Temp(new Material(lit));
    glass.SetColor("_BaseColor", new Color(0.4f, 0.6f, 1f, 0.5f)); glass.SetFloat("_Surface", 1f); glass.SetFloat("_ZWrite", 0f);
    glass.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha); glass.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
    glass.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); glass.SetOverrideTag("RenderType", "Transparent"); glass.renderQueue = (int)RenderQueue.Transparent;
    Primitive(PrimitiveType.Cube, new Vector3(0f, 3f, 0f), Vector3.zero, new Vector3(30f, 0.1f, 30f), glass);

    const int S = 128;
    var albedo = Temp(new Texture2D(S, S, TextureFormat.RGBA32, true, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear });
    albedo.SetPixels(Enumerable.Range(0, S * S).Select(i => new Color(0.4f, 0.6f, 0.4f,
        Mathf.Clamp01(0.7f - 0.6f * Mathf.Sin((i % S + 0.5f) / S * 6f * Mathf.PI) * Mathf.Sin((i / S + 0.5f) / S * 6f * Mathf.PI)))).ToArray());
    albedo.Apply(true);
    var leaf = Temp(new Material(lit));
    leaf.SetTexture("_BaseMap", albedo); leaf.SetFloat("_AlphaClip", 1f); leaf.SetFloat("_Cutoff", 0.5f); leaf.SetFloat("_Cull", 0f);
    leaf.EnableKeyword("_ALPHATEST_ON"); leaf.SetOverrideTag("RenderType", "TransparentCutout"); leaf.renderQueue = (int)RenderQueue.AlphaTest;

    var rng = new System.Random(20261227);
    float Range(float a, float b) => a + (b - a) * (float)rng.NextDouble();
    var meshlets = new List<MeshletRenderer>();
    MeshletRenderer Meshlet(string name, MeshletAsset a, Material m)
    {
        var go = Temp(new GameObject(name));
        go.SetActive(false);
        go.transform.SetParent(root.transform, false);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = Enumerable.Repeat(m, a.submeshCount).ToList(); r.renderInSceneView = false; r.collectStats = false;
        r.debugMode = MeshletDebugMode.Lit; r.motionVectors = MeshletMotionVectorMode.Off; r.shadowCasting = ShadowCastingMode.On;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 2f; r.lodCrossFade = false;
        r.SyncSubmeshVisibility();
        meshlets.Add(r);
        return r;
    }
    void Grid(string name, MeshletAsset a, Material m, int side, float spacing, float radius, MeshletInstancingMode mode)
    {
        MeshletRenderer r = Meshlet(name, a, m);
        float scale = radius / a.localBounds.extents.magnitude;
        r.batching = false; r.instancing = mode; r.instanceSource = MeshletInstanceSource.Matrices;
        r.SetInstances(Enumerable.Range(0, side * side).Select(i => Matrix4x4.TRS(
            new Vector3((i % side - (side - 1) * 0.5f + Range(-0.3f, 0.3f)) * spacing, 0f, (i / side - (side - 1) * 0.5f + Range(-0.3f, 0.3f)) * spacing),
            Quaternion.Euler(0f, Range(0f, 360f), 0f), Vector3.one * scale * Range(0.7f, 1.3f))).ToArray(), false);
    }
    Grid("HMS_Cull_Trees", tree, leaf, 20, 15f, 4f, MeshletInstancingMode.Indirect);
    Grid("HMS_Cull_Gates", gate, gray, 8, 34f, 5f, MeshletInstancingMode.Direct);
    for (int i = 0; i < 24; i++)
    {
        MeshletRenderer r = Meshlet("HMS_Cull_Single_" + i, i % 2 == 0 ? gate : tree, i % 2 == 0 ? gray : leaf);
        r.batching = i < 12;
        r.transform.localPosition = new Vector3(Range(-90f, 90f), Range(0f, 45f), Range(-90f, 90f));
        r.transform.localRotation = Quaternion.Euler(Range(-30f, 30f), Range(0f, 360f), 0f);
        r.transform.localScale = Vector3.one * (Range(1f, 9f) / r.asset.localBounds.extents.magnitude);
    }

    string Pose(int i, Vector3 origin)
    {
        cam.ResetProjectionMatrix();
        cam.orthographic = false; cam.fieldOfView = Range(40f, 75f); cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f;
        float yaw = Range(0f, 360f), pitch = Range(-6f, 12f), height = Range(1f, 6f);
        string kind = "ground";
        switch (i % 8)
        {
            case 3: kind = "aerial"; height = Range(25f, 120f); pitch = Range(15f, 89f); break;
            case 4: kind = "look up"; pitch = Range(-75f, -15f); break;
            case 5: kind = "ortho"; cam.orthographic = true; cam.orthographicSize = Range(4f, 60f); cam.nearClipPlane = 0.3f; height = Range(30f, 90f); pitch = Range(20f, 90f); break;
            case 6: kind = "lens shift"; break;
            case 7: kind = "narrow"; cam.fieldOfView = Range(5f, 15f); height = Range(2f, 40f); pitch = Range(0f, 15f); break;
        }
        cam.transform.SetPositionAndRotation(origin + new Vector3(Range(-80f, 80f), height, Range(-80f, 80f)), Quaternion.Euler(pitch, yaw, i % 5 == 0 ? Range(-20f, 20f) : 0f));
        if (kind == "lens shift")
        {
            Matrix4x4 p = cam.projectionMatrix;
            p.m02 = Range(-0.6f, 0.6f); p.m12 = Range(-0.6f, 0.6f);
            cam.projectionMatrix = p;
        }
        float elevation = new[] { 6f, 15f, 30f, 50f, 88f }[i % 5], azimuth = i % 7 == 0 ? yaw : i % 7 == 1 ? yaw + 180f : Range(0f, 360f);
        sun.transform.rotation = Quaternion.Euler(elevation, azimuth, 0f);
        return $"{kind} {i}";
    }
    byte[] Read(RenderTexture t)
    {
        var request = AsyncGPUReadback.Request(t);
        request.WaitForCompletion();
        if (request.hasError) throw new Exception("readback failed");
        return request.GetData<byte>().ToArray();
    }
    byte[] Shot(bool culling)
    {
        MeshletShadows.receiverCulling = culling;
        cam.Render();
        return Read(rt);
    }
    void Save(string name, byte[] half)
    {
        var t = new Texture2D(W, H, TextureFormat.RGBAHalf, false, true);
        t.LoadRawTextureData(half);
        var png = new Texture2D(W, H, TextureFormat.RGBA32, false);
        png.SetPixels(t.GetPixels().Select(c => { c = c.gamma; c.a = 1f; return c; }).ToArray());
        File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace(',', '_') + ".png", png.EncodeToPNG());
        Object.DestroyImmediate(t); Object.DestroyImmediate(png);
    }
    bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b); // async 메서드 안에서는 Span 을 쓸 수 없다
    int Pixels(byte[] a, byte[] b)
    {
        int count = 0;
        for (int i = 0; i < a.Length; i += 8)
            for (int k = 0; k < 8; k++)
                if (a[i + k] != b[i + k]) { count++; break; }
        return count;
    }
    // 켠 섀도맵에서 빈 텍셀과, 있어서는 안 되는 변화 (빛에 더 가까운 깊이). 반전 Z 면 빛에 가까울수록 크다.
    // 타일 가장자리는 예외다: 타일의 측면 평면은 캐스터의 노멀 바이어스를 모르므로, 끈 쪽은 타일 밖에서 안으로 밀려 들어오는 meshlet 을 빼지만 켠 쪽은 그 평면을 쓰지 않을 수 있다
    (long emptied, long wrong, long edge, long drawn) CompareAtlas(float[] off, float[] on, HmsShadowCullConfig c)
    {
        long emptied = 0, wrong = 0, edge = 0, drawn = 0;
        float far = SystemInfo.usesReversedZBuffer ? 0f : 1f, sign = SystemInfo.usesReversedZBuffer ? 1f : -1f;
        int width = capture.target.width, tile = c.cascades > 1 ? c.resolution / 2 : c.resolution, reach = Mathf.CeilToInt(3.5f * c.normalBias) + 2;
        for (int i = 0; i < off.Length; i++)
        {
            if (off[i] != far) drawn++;
            if (off[i] == on[i]) continue;
            if ((on[i] - off[i]) * sign <= 0f) { emptied++; continue; }
            int x = i % width % tile, y = i / width % tile;
            if (Mathf.Min(Mathf.Min(x, tile - 1 - x), Mathf.Min(y, tile - 1 - y)) < reach) edge++;
            else wrong++;
        }
        return (emptied, wrong, edge, drawn);
    }

    var configs = new List<HmsShadowCullConfig>
    {
        new HmsShadowCullConfig { name = "default" },
        new HmsShadowCullConfig { name = "hard shadows", quality = 0 },
        new HmsShadowCullConfig { name = "low, 512, 300 m", quality = 1, resolution = 512, distance = 300f },
        new HmsShadowCullConfig { name = "high, 4096", quality = 3, resolution = 4096 },
        new HmsShadowCullConfig { name = "3 cascades", cascades = 3, splits = new Vector3(0.15f, 0.45f, 0.5f) },
        new HmsShadowCullConfig { name = "2 cascades", cascades = 2, splits = new Vector3(0.25f, 0.5f, 0.6f) },
        new HmsShadowCullConfig { name = "1 cascade, 60 m", cascades = 1, distance = 60f },
        new HmsShadowCullConfig { name = "even splits", splits = new Vector3(0.3f, 0.55f, 0.8f), distance = 80f },
        new HmsShadowCullConfig { name = "large bias", depthBias = 4f, normalBias = 6f, quality = 3, resolution = 1024 },
        new HmsShadowCullConfig { name = "1000 m", distance = 1000f, resolution = 4096 },
        new HmsShadowCullConfig { name = "far from the origin", origin = new Vector3(8000f, 120f, -9000f) },
        new HmsShadowCullConfig { name = "Screen Space Shadows", screenSpaceShadows = true },
        new HmsShadowCullConfig { name = "cascade borders", border = 0.6f },
        new HmsShadowCullConfig { name = "wide kernel", kernelPercent = 1.5f, border = 0.2f },
        new HmsShadowCullConfig { name = "PCSS", pcss = true, quality = 3, border = 0.3f },
        new HmsShadowCullConfig { name = "wide PCSS", pcss = true, widePcss = true, quality = 3 },
        new HmsShadowCullConfig { name = "volumetric fog", fog = true },
    };

    async Task Run(HmsShadowCullConfig c, RenderingMode mode)
    {
        string label = $"{mode} {c.name}";
        if (only != "" && label.IndexOf(only, StringComparison.OrdinalIgnoreCase) < 0) return;
        try { Use(c, mode); }
        catch (MissingFieldException e) { log.AppendLine($"note: {label} skipped, this URP version has no {e.Message}"); return; }
        root.transform.position = c.origin;
        foreach (MeshletRenderer r in meshlets) r.gameObject.SetActive(true);
        rng = new System.Random(c.name.Length * 1000 + 7);
        ulong fails = MeshShaderNative.failCount;
        Pose(0, c.origin);
        for (int k = 0; k < 2; k++) { Shot(k == 1); await HmsShadowCullFrame.Next(); } // 새 파이프라인의 첫 프레임은 버린다
        int different = 0, withShadow = 0;
        long emptied = 0, wrong = 0, edge = 0, drawn = 0;
        string bad = "", once = "", skipped = null;
        int skippedPoses = 0, skippedOther = 0;
        for (int i = 0; i < poses; i++)
        {
            string pose = Pose(i, c.origin);
            captureAtlas = i < AtlasPoses;
            byte[] off = Shot(false);
            float[] atlasOff = captureAtlas && capture.target != null ? ToFloats(Read(capture.target)) : null;
            byte[] on = Shot(true);
            string reason = MeshletShadows.receiverCullingSkipped;
            if (reason != null)
            {
                skipped ??= reason;
                skippedPoses++;
                if (!pose.StartsWith("lens shift", StringComparison.Ordinal)) skippedOther++;
            }
            if (atlasOff != null)
            {
                var d = CompareAtlas(atlasOff, ToFloats(Read(capture.target)), c);
                emptied += d.emptied; wrong += d.wrong; edge += d.edge; drawn += d.drawn;
            }
            captureAtlas = false;
            compared++;
            if (!Same(off, on))
            {
                // 빠진 그림자는 다시 그려도 빠진다. 새 에디터의 첫 프레임처럼 한 번만 다른 것은 컬링 탓이 아니므로 적기만 한다
                byte[] off2 = Shot(false), on2 = Shot(true);
                if (Same(off2, on2)) once += $" [{pose}: {Pixels(off, on)} px, off {(Same(off, off2) ? "same" : "differs")} / on {(Same(on, on2) ? "same" : "differs")} when drawn again]";
                else
                {
                    different++;
                    bad += $" [{pose}: {Pixels(off, on)} px, again {Pixels(off2, on2)} px, off against off {Pixels(off, off2)} px]";
                    if (different <= 3) { Save($"{label} {pose} off", off); Save($"{label} {pose} on", on); }
                }
            }
            if (i < AtlasPoses) // meshlet 그림자가 정말 화면에 있는가
            {
                foreach (MeshletRenderer r in meshlets) r.shadowCasting = ShadowCastingMode.Off;
                if (!Same(off, Shot(true))) withShadow++;
                foreach (MeshletRenderer r in meshlets) r.shadowCasting = ShadowCastingMode.On;
            }
            if (i % 4 == 3) await HmsShadowCullFrame.Next();
        }
        foreach (MeshletRenderer r in meshlets) r.gameObject.SetActive(false);
        ulong newFails = MeshShaderNative.failCount - fails;
        // 안개에서는 언제나, 그 밖에는 렌즈 시프트 (캐스케이드 구가 포개지지 않을 수 있다) 에서만 컬링을 쓰지 않는다
        bool active = c.fog ? skippedPoses == poses && emptied == 0 : skippedOther == 0 && emptied > 0;
        Check(different == 0 && wrong == 0 && active && withShadow > 0 && newFails == 0,
              $"{label}: {poses - different} of {poses} images same{bad}{(once != "" ? ", differed only once" + once : "")}, shadow map texels emptied {emptied} of {drawn}, nearer {wrong} (+ {edge} at tile edges), " +
              $"poses with meshlet shadows {withShadow} of {AtlasPoses}{(skipped != null ? $", culling skipped in {skippedPoses} poses ({skippedOther} without lens shift): {skipped}" : "")}" +
              (newFails != 0 ? $", plugin failures {newFails} '{MeshShaderNative.LastError}'" : ""));
    }
    float[] ToFloats(byte[] bytes)
    {
        var f = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, f, 0, bytes.Length);
        return f;
    }

    foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
        foreach (HmsShadowCullConfig c in configs)
            await Run(c, mode);
    if (compared == 0) Check(false, "nothing compared");
}
catch (Exception e)
{
    failed++;
    log.AppendLine("FAIL exception " + e);
}
finally
{
    MeshletShadows.receiverCulling = cullingWas;
    MeshletHiZ.enabled = hizWas;
    RenderPipelineManager.beginCameraRendering -= onBegin;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    QualitySettings.renderPipeline = pipelineWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}
string result = $"{(failed == 0 ? "PASS" : $"FAIL ({failed})")}: {compared} image pairs\n" + log;
File.WriteAllText(outDir + "report.txt", result + "DONE");
return result;
