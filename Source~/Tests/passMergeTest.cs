// 렌더러들의 패스 합치기 (2026-12-27, MeshletPasses) 의 그림 동일성: 렌더러마다 패스 하나 (끔) vs 종류와 이벤트마다 패스 하나 (켬) 를 프레임마다 비교한다.
// unity script eval, EDIT mode, 빈 장면. URP 만 있으면 된다 (프로젝트 에셋을 쓰지 않는다). 장면과 카메라는 prepareTest.cs 와 같다.
// 렌더러 여러 개가 한 패스에 섞이게 한다: 서브메시 2 개, LOD 청크, 크로스페이드, 배칭 그룹, Direct, 인스턴싱 끔, 프레임마다 움직이는 인스턴스, 서로 겹치는 투명 3 개.
// 패스: 색 / G 버퍼 (HiZ 1차, 2차, 끔), 그림자 (캐스케이드 + 점 / 스폿 라이트), SSAO 프리패스, 모션 벡터 (TAA) — Forward+ 와 Deferred+ 에서.
// 이벤트가 다른 렌더러는 합치지 않아야 하고, 컬링을 드로우마다 할 때 (MeshletPrepare 끔) 와 드로우마다 이벤트를 넣을 때 (MeshletEvents.lists 끔) 도 같아야 한다.
// 켬은 플러그인 이벤트 수가 줄어야 하고, 불투명 렌더러들이 같은 패스에 있어야 한다. 통계도 같아야 한다.
// 메모리가 모자라면 (Camera.Render 가 쓴 D3D12 메모리는 에디터 프레임이 끝나야 풀린다) 새 에디터에서 나눠 돌린다: %TEMP%/hms-passes/only.txt 의 글이 이름에 있는 경우만 한다.
// 출력: 보고 (반환 + %TEMP%/hms-passes/report.txt), 다른 프레임의 화면
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshletLodBuilder = HuskyLibs.Rendering.MeshShader.Editor.MeshletLodBuilder;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

const int W = 1280, H = 720, Frames = 16;
if (!MeshShaderNative.TryInitialize(out string reason)) return "FAIL plugin not ready: " + reason;
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
if (urpAsset == null) return "FAIL the active render pipeline is not URP";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData d in urpAsset.rendererDataList)
    if (sourceRenderer == null && d is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null) return "FAIL the active URP asset has no Universal Renderer";

string outDir = Path.Combine(Path.GetTempPath(), "hms-passes") + "/";
Directory.CreateDirectory(outDir);
string only = File.Exists(outDir + "only.txt") ? File.ReadAllText(outDir + "only.txt").Trim() : "";
int cases = 0;
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text) { if (!ok) failed++; log.AppendLine((ok ? "ok   " : "FAIL ") + text); }
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, hizWas = MeshletHiZ.enabled, prepareWas = MeshletPrepare.enabled, listsWas = MeshletEvents.lists, mergeWas = MeshletPasses.merge;
ulong fails0 = MeshShaderNative.failCount;
Volume ssaoVolume = null;

// 활성 URP 에셋 / 렌더러의 임시 사본 + SSAO 기능 (gbufferPassTest.cs 와 같음). 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode, bool ssao)
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    Assembly urp = typeof(UniversalRenderPipelineAsset).Assembly;
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set) { SerializedProperty p = so.FindProperty(property); if (p != null) set(p); }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    ssaoVolume.enabled = false;
    if (ssao)
    {
        renderer.rendererFeatures.Add((ScriptableRendererFeature)Temp((ScriptableObject)ScriptableObject.CreateInstance(
            urp.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusion", true))));
        Type volumeType = urp.GetType("UnityEngine.Rendering.Universal.ScreenSpaceAmbientOcclusionVolumeOverride"); // URP 17.7+: 볼륨이 세기를 정한다
        if (volumeType != null)
        {
            var profile = Temp(ScriptableObject.CreateInstance<VolumeProfile>());
            VolumeComponent component = Temp(profile.Add(volumeType, false));
            object intensity = volumeType.GetField("m_Intensity", Any).GetValue(component);
            ((VolumeParameter)intensity).overrideState = true;
            intensity.GetType().GetProperty("value").SetValue(intensity, 3f);
            ssaoVolume.sharedProfile = profile;
            ssaoVolume.enabled = true;
        }
    }
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
    Set("m_MainLightShadowsSupported", p => p.boolValue = true);
    Set("m_AdditionalLightShadowsSupported", p => p.boolValue = true);
    so.ApplyModifiedPropertiesWithoutUndo();
    QualitySettings.renderPipeline = pipeline;
}

// submeshes: 고리를 8 조각으로 나눠 번갈아 준다
Mesh Torus(string name, int rings, int sides, float radius, float tube, int submeshes = 1)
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
            float bump = 1f + 0.12f * Mathf.Sin(9f * a) * Mathf.Sin(5f * b);
            v.Add(outward * radius + normal * (tube * bump)); n.Add(normal);
            t.Add(new Vector4(-Mathf.Sin(a), 0f, Mathf.Cos(a), 1f)); uv.Add(new Vector2(6f * i / rings, 2f * j / sides));
        }
    for (int i = 0; i < rings; i++)
        for (int j = 0; j < sides; j++)
        {
            int a = i * stride + j, b = a + stride;
            tri[i * 8 / rings % submeshes].AddRange(new[] { a, a + 1, b, b, a + 1, b + 1 });
        }
    var m = Temp(new Mesh { name = name, indexFormat = IndexFormat.UInt32 });
    m.SetVertices(v); m.SetNormals(n); m.SetTangents(t); m.SetUVs(0, uv);
    m.subMeshCount = submeshes;
    for (int s = 0; s < submeshes; s++) m.SetTriangles(tri[s], s);
    m.RecalculateBounds();
    return m;
}
MeshletAsset Meshlets(Mesh mesh, bool lod)
{
    var a = Temp(ScriptableObject.CreateInstance<MeshletAsset>());
    a.name = mesh.name + (lod ? "_LOD" : ""); a.sourceMesh = mesh;
    a.settings.lod.enabled = lod;
    a.SetData(lod ? MeshletLodBuilder.Build(mesh, a.settings) : MeshletBuilder.Build(mesh, a.settings));
    return a;
}

try
{
    ShaderUtil.allowAsyncCompilation = false;
    int others = Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude).Length;
    if (others > 0) log.AppendLine($"note: the open scene has {others} renderers of its own - run this in an empty scene");
    ssaoVolume = Temp(new GameObject("HMS_Passes_Volume")).AddComponent<Volume>();
    ssaoVolume.isGlobal = true; ssaoVolume.priority = 1000f; ssaoVolume.enabled = false;
    var mat = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit"))); mat.SetColor("_BaseColor", new Color(0.8f, 0.6f, 0.4f)); mat.SetFloat("_Smoothness", 0.6f);
    var mat2 = Temp(new Material(mat)); mat2.SetColor("_BaseColor", new Color(0.3f, 0.7f, 0.5f));
    var gray = Temp(new Material(mat)); gray.SetColor("_BaseColor", new Color(0.45f, 0.5f, 0.5f));
    var glass = Temp(new Material(mat)); glass.SetColor("_BaseColor", new Color(0.4f, 0.6f, 0.9f, 0.4f));
    glass.SetFloat("_Surface", 1f); glass.SetFloat("_ZWrite", 0f); glass.SetFloat("_SrcBlend", 5f); glass.SetFloat("_DstBlend", 10f);
    glass.EnableKeyword("_SURFACE_TYPE_TRANSPARENT"); glass.renderQueue = 3000;
    GameObject Primitive(PrimitiveType type, Vector3 position, Vector3 scale)
    {
        var go = Temp(GameObject.CreatePrimitive(type));
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.position = position; go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = gray;
        return go;
    }
    Primitive(PrimitiveType.Plane, Vector3.zero, Vector3.one * 8f);
    Transform wall = Primitive(PrimitiveType.Cube, new Vector3(0f, 2f, 3f), new Vector3(8f, 4f, 0.3f)).transform;
    Light MakeLight(string name, LightType type, Vector3 position, Quaternion rotation, float intensity, float range, Color color)
    {
        var l = Temp(new GameObject("HMS_Passes_" + name)).AddComponent<Light>();
        l.type = type; l.intensity = intensity; l.range = range; l.color = color; l.shadows = LightShadows.Soft;
        l.transform.SetPositionAndRotation(position, rotation);
        return l;
    }
    MakeLight("Sun", LightType.Directional, Vector3.zero, Quaternion.Euler(50f, 40f, 0f), 2f, 10f, Color.white);
    Light point = MakeLight("Point", LightType.Point, new Vector3(-3f, 4f, 9f), Quaternion.identity, 30f, 14f, new Color(0.4f, 0.6f, 1f));
    Light spot = MakeLight("Spot", LightType.Spot, new Vector3(5f, 8f, 4f), Quaternion.Euler(60f, 0f, 0f), 120f, 25f, new Color(1f, 0.7f, 0.4f));
    spot.spotAngle = 70f; spot.innerSpotAngle = 50f;
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var tex = Temp(new Texture2D(W, H, TextureFormat.RGBA32, false));

    Mesh small = Torus("HMS Passes Torus", 96, 32, 1f, 0.42f), split = Torus("HMS Passes Split Torus", 96, 32, 1f, 0.42f, 2), big = Torus("HMS Passes Ring", 640, 48, 11f, 2.2f);
    MeshletAsset flat = Meshlets(small, false), flatSplit = Meshlets(split, false), lods = Meshlets(split, true), ring = Meshlets(big, true);
    const MeshletInstancingMode Off = MeshletInstancingMode.Off, Direct = MeshletInstancingMode.Direct, Indirect = MeshletInstancingMode.Indirect;
    // 격자 자리 (i, j): 렌더러끼리 겹치지 않게 (겹친 표면의 깊이가 같으면 인스턴스 순서에 따라 색이 바뀐다)
    Matrix4x4 Cell(int i, int j, float lift) => Matrix4x4.TRS(new Vector3(-9f + 1.5f * i, 0.8f + 0.5f * ((i + 2 * j) % 4) + lift, 4.5f + 1.6f * j), Quaternion.Euler(31f * i + 7f * j, 17f * j, 0f), Vector3.one * 0.5f);
    MeshletRenderer Make(string name, MeshletAsset asset, MeshletInstancingMode mode, int column, int columns, bool fade = false, params Material[] materials)
    {
        var go = Temp(new GameObject("HMS_Passes_" + name));
        go.SetActive(false);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = materials.Length > 0 ? new List<Material>(materials) : new List<Material> { mat, mat2 };
        r.renderInSceneView = false; r.collectStats = true; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Auto; r.debugMode = MeshletDebugMode.Lit; r.shadowCasting = ShadowCastingMode.On;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; r.lodCrossFade = fade;
        r.instancing = mode;
        r.SyncSubmeshVisibility();
        if (mode != Off)
        {
            var m = new List<Matrix4x4>();
            for (int i = column; i < column + columns; i++)
                for (int j = 0; j < 14; j++) m.Add(Cell(i, j, 0f));
            r.SetInstances(m, true);
        }
        return r;
    }
    var indirect = Make("Indirect", flatSplit, Indirect, 0, 3);
    var indirectLod = Make("IndirectLod", lods, Indirect, 3, 3);
    var indirectFade = Make("IndirectFade", lods, Indirect, 6, 2, true);
    var moving = Make("Moving", flat, Indirect, 8, 2);
    var direct = Make("Direct", flat, Direct, 10, 2);
    var single = Make("Single", ring, Off, 0, 0);
    single.transform.position = new Vector3(0f, 1.5f, 40f);
    // 화면에서 서로 겹친다: 그리는 순서가 바뀌면 색이 달라진다 (인스턴스 1 개씩: 투명은 인스턴스 순서도 그림을 바꾼다)
    var clear = new MeshletRenderer[3];
    for (int i = 0; i < 3; i++)
    {
        var tint = Temp(new Material(glass)); tint.SetColor("_BaseColor", new Color(i == 0 ? 0.9f : 0.3f, i == 1 ? 0.9f : 0.4f, i == 2 ? 0.9f : 0.3f, 0.5f));
        clear[i] = Make("Transparent" + i, flat, i == 1 ? Direct : Indirect, 0, 0, false, tint);
        clear[i].SetInstances(new List<Matrix4x4> { Matrix4x4.TRS(new Vector3(-1.4f + 0.7f * i, 2.1f + 0.2f * i, 1.4f - 0.6f * i), Quaternion.Euler(70f, 20f + 25f * i, 0f), Vector3.one) }, true);
    }
    var batch = new List<MeshletRenderer>(); // 배칭 그룹 = 자동으로 Indirect
    for (int i = 0; i < 12; i++)
    {
        var b = Make("Batch" + i, lods, Off, 0, 0);
        b.batching = true;
        b.transform.SetPositionAndRotation(new Vector3(-9f + 1.6f * i, 0.8f, 28f + 1.3f * (i % 3)), Quaternion.Euler(20f * i, 0f, 0f));
        b.transform.localScale = Vector3.one * 0.5f;
        batch.Add(b);
    }
    var all = new List<MeshletRenderer>(batch) { indirect, indirectLod, indirectFade, moving, direct, single };
    all.AddRange(clear);

    // 벽 앞을 옆으로 훑고 (0..5), 벽 옆으로 튀고 (6), 격자 안을 지나며 돌고 (7..11), 벽 앞으로 돌아와 가림막이 움직인다 (12..)
    void Pose(Camera cam, int f)
    {
        wall.position = new Vector3(f < 12 ? 0f : f == 14 ? 30f : (f - 12) * 1.7f, 2f, 3f);
        Vector3 p, look;
        if (f < 6) { p = new Vector3(-4f + 1.5f * f, 1.8f, -5f + 0.3f * f); look = new Vector3(-1f + 0.2f * f, 1.6f, 8f); }
        else if (f == 6) { p = new Vector3(9f, 4f, 1f); look = new Vector3(0f, 0.8f, 12f); }
        else if (f < 12) { p = new Vector3(0.6f, 1.6f, 5f + 1.3f * (f - 7)); look = p + Quaternion.Euler(4f, 35f * (f - 7), 0f) * Vector3.forward; }
        else { p = new Vector3(0f, 1.8f, -4f); look = new Vector3(0f, 1.6f, 8f); }
        cam.transform.position = p; cam.transform.LookAt(look);
        if (moving.gameObject.activeSelf)
            for (int k = 0; k < 28; k += 3) moving.SetInstanceTransform(k, Cell(8 + k / 14, k % 14, 0.12f * (f % 5)));
    }
    // 카메라를 새로 만든다: HiZ 와 TAA 의 앞 프레임이 앞의 실행에서 넘어오지 않는다
    (Color32[][] shots, ulong events, string stats, string passes) Run(bool merge, bool taa, MeshletRenderer[] active)
    {
        MeshletPasses.merge = merge;
        MeshShaderNative.TryGetCpuTimes(out _, out ulong[] calls0);
        var camGo = new GameObject("HMS_Passes_Camera") { hideFlags = HideFlags.DontSave };
        try
        {
            var cam = camGo.AddComponent<Camera>();
            cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
            cam.fieldOfView = 55f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 150f;
            var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
            acd.renderPostProcessing = taa; acd.antialiasing = taa ? AntialiasingMode.TemporalAntiAliasing : AntialiasingMode.None; acd.renderShadows = true;
            var shots = new Color32[Frames][];
            Pose(cam, 0);
            for (int i = 0; i < 4; i++) cam.Render();
            for (int f = 0; f < Frames; f++)
            {
                Pose(cam, f);
                cam.Render();
                var prev = RenderTexture.active; RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
                RenderTexture.active = prev;
                shots[f] = tex.GetPixels32();
            }
            Pose(cam, 0);
            for (int i = 0; i < 8; i++) // 통계는 몇 프레임 뒤에 읽힌다
            {
                cam.Render();
                var wait = RenderTexture.active; RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                RenderTexture.active = wait;
            }
            var stats = new StringBuilder();
            foreach (MeshletRenderer r in active)
            {
                MeshletGpuStats s = r.lastStats;
                if (s.valid && !batch.Contains(r))
                    stats.Append($" | {r.name.Substring(11)}: tested {s.tested}, drawn {s.drawn}, occluded {s.meshletsOccluded}, instances {s.instancesTested} - {s.instancesCulled} - {s.instancesOccluded} + {s.instancesRecovered}");
            }
            MeshShaderNative.TryGetCpuTimes(out _, out ulong[] calls1);
            // 불투명 렌더러들이 마지막 프레임에 들어간 패스: 이름 × 함께 그린 렌더러 수
            string passes = string.Join(", ", active.Where(r => !clear.Contains(r) && !batch.Contains(r)).GroupBy(r => (r.samplerName, r.samplerRendererCount))
                                                    .Select(p => $"{p.Key.samplerName} x{p.Key.samplerRendererCount}"));
            return (shots, calls1[0] - calls0[0], stats.ToString(), passes);
        }
        finally { Object.DestroyImmediate(camGo); }
    }
    void Save(string name, Color32[] px) { tex.SetPixels32(px); tex.Apply(); File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace('+', 'p').Replace(',', '_') + ".png", tex.EncodeToPNG()); }

    // passes: 켰을 때 불투명 렌더러들이 들어가야 하는 패스
    void Case(string label, string passes, bool hiz, bool lights, bool taa, params MeshletRenderer[] active)
    {
        label += hiz ? ", HiZ" : ", no HiZ";
        if (label.IndexOf(only, StringComparison.Ordinal) < 0) return;
        cases++;
        foreach (MeshletRenderer r in all) r.gameObject.SetActive(Array.IndexOf(active, r) >= 0);
        point.enabled = spot.enabled = lights;
        MeshletHiZ.enabled = hiz;
        ulong fails = MeshShaderNative.failCount;
        if (cases == 1) Run(false, taa, active); // 새 에디터의 첫 실행은 Deferred+ + 점 / 스폿 그림자 + TAA 에서 뒤의 실행과 다르다 (합치기와 관계없이) → 버린다
        var off = Run(false, taa, active);
        var on = Run(true, taa, active);
        var bad = new StringBuilder();
        int badFrames = 0, lit = 0;
        for (int f = 0; f < Frames; f++)
        {
            int n = 0, max = 0;
            for (int i = 0; i < off.shots[f].Length; i++)
            {
                Color32 a = off.shots[f][i], b = on.shots[f][i];
                if (a.r + a.g + a.b > 0) lit++;
                int d = Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
                if (d > 0) { n++; max = Math.Max(max, d); }
            }
            if (n == 0) continue;
            badFrames++;
            bad.Append($" f{f}: {n} px (max {max})");
            if (badFrames <= 2) { Save($"{label}_f{f}_off", off.shots[f]); Save($"{label}_f{f}_on", on.shots[f]); }
        }
        Check(badFrames == 0 && lit > 0, $"{label}: {(badFrames == 0 ? $"{Frames} frames identical" : $"{badFrames} of {Frames} frames differ:" + bad)}");
        Check(on.passes == passes && off.passes.IndexOf("Meshlet HMS_Passes_", StringComparison.Ordinal) == 0, $"{label}: passes off '{off.passes}', on '{on.passes}'{(on.passes != passes ? $", expected '{passes}'" : "")}");
        // 혼자인 렌더러와 드로우마다 이벤트를 넣을 때는 합칠 이벤트가 없다
        Check((active.Length == 1 || !MeshletEvents.lists ? on.events == off.events : on.events < off.events) && on.events > 0, $"{label}: plugin events off {off.events}, on {on.events}");
        Check(off.stats == on.stats && on.stats.Length > 0, $"{label}: statistics {(off.stats == on.stats ? "identical" + on.stats : $"differ\n     off{off.stats}\n     on {on.stats}")}");
        Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
    }

    MeshShaderNative.SetDebugFlags(MeshShaderNative.k_DebugCpuTiming); // 이벤트 수를 센다 (그리는 방식은 그대로)
    MeshletRenderer[] opaque = { indirect, indirectLod, indirectFade, moving, direct, single };
    MeshletRenderer[] mixed = opaque.Concat(clear).ToArray(), everything = mixed.Concat(batch).ToArray(); // 배칭 그룹은 패스 하나에 렌더러 하나로 들어간다
    foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
    {
        string m = mode == RenderingMode.ForwardPlus ? "Forward+ " : "Deferred+ ", pass = mode == RenderingMode.ForwardPlus ? "Meshlet Color x" : "Meshlet GBuffer x";
        foreach (bool hiz in new[] { true, false })
        {
            UsePipeline(mode, false);
            Case(m + "mixed, punctual shadows", pass + 6, hiz, true, false, mixed);
            Case(m + "mixed, TAA", pass + 6, hiz, false, true, mixed);
            UsePipeline(mode, true);
            Case(m + "everything, SSAO, punctual shadows, TAA", pass + 7, hiz, true, true, everything);
        }
    }
    UsePipeline(RenderingMode.ForwardPlus, false);
    Case("Forward+ one renderer keeps its own pass", "Meshlet HMS_Passes_Indirect x1", true, true, true, indirect);
    MeshletPrepare.enabled = false;
    Case("Forward+ culling per draw", "Meshlet Color x6", true, true, true, mixed);
    MeshletPrepare.enabled = prepareWas;
    MeshletEvents.lists = false;
    Case("Forward+ one event per draw", "Meshlet Color x6", true, true, true, mixed);
    MeshletEvents.lists = listsWas;
    // 이벤트가 다르면 따로 (HiZ 는 정한 이벤트의 렌더러만 쓴다). 늦은 이벤트에 혼자면 자기 패스다
    direct.passEvent = single.passEvent = RenderPassEvent.AfterRenderingSkybox;
    moving.passEvent = RenderPassEvent.BeforeRenderingTransparents;
    Case("Forward+ three events", "Meshlet Color x3, Meshlet HMS_Passes_Moving x1, Meshlet Color x2", true, true, true, mixed);
    direct.passEvent = single.passEvent = moving.passEvent = indirect.passEvent;
    // Deferred+ 의 Forward 렌더러: G 버퍼와 색 패스로 나뉜다
    UsePipeline(RenderingMode.DeferredPlus, false);
    indirectLod.shadingPath = direct.shadingPath = MeshletShadingPath.Forward;
    Case("Deferred+ G-buffer and forward renderers", "Meshlet GBuffer x4, Meshlet Color x2", true, true, true, mixed);
    Check(cases > 0, $"{cases} cases{(only.Length > 0 ? $" (only '{only}')" : "")}");
}
catch (Exception e) { Check(false, e.ToString()); }
finally
{
    MeshletHiZ.enabled = hizWas; MeshletPrepare.enabled = prepareWas; MeshletEvents.lists = listsWas; MeshletPasses.merge = mergeWas;
    MeshShaderNative.SetDebugFlags(0);
    QualitySettings.renderPipeline = pipelineWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; i--) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + $" {MeshShaderNative.dllName} unity {Application.unityVersion} {SystemInfo.graphicsDeviceName}, fails +{MeshShaderNative.failCount - fails0}\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
