// Meshlet 단위 HiZ (2026-12-24) 의 그림 동일성: HiZ 끔 vs 켬을 움직이는 카메라 + 움직이는 가림막에서 프레임마다 비교한다.
// unity script eval, EDIT mode, 빈 장면. URP 와 현재 DLL (build.bat) 만 있으면 된다 (프로젝트 에셋을 쓰지 않는다).
// 1차는 앞 프레임의 HiZ 로 meshlet 을 보류하므로, 카메라가 튀거나 가림막이 치워진 첫 프레임에 2차가 모두 되살려야 그림이 같다.
// 경우: Indirect (LOD 끔 / 켬 / 크로스페이드), Direct, 인스턴싱 끔 (큰 단독 메시), 섞은 카메라, 목록이 넘치는 경우 (HMS_SetHiZListLimit),
//       Indirect 가 없는 카메라 (HiZ 를 쓰지 않아야 한다 / buildForDirect) — Forward+ 와 Deferred+ 에서.
// 출력: 보고 (반환 + %TEMP%/hms-hizmeshlet/report.txt), 다른 프레임의 화면
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshletLodBuilder = HuskyLibs.Rendering.MeshShader.Editor.MeshletLodBuilder;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Object = UnityEngine.Object;

static class HmsHiZMeshletNative
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetFn(int v);
    public static void SetListLimit(int items)
    {
        IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetHiZListLimit");
        if (p == IntPtr.Zero) throw new Exception("HMS_SetHiZListLimit not found in " + MeshShaderNative.dllName);
        Marshal.GetDelegateForFunctionPointer<SetFn>(p)(items);
    }
}

const int W = 1280, H = 720, Frames = 24;
if (!MeshShaderNative.TryInitialize(out string reason)) return "FAIL plugin not ready: " + reason;
if (!MeshShaderNative.supportsHiZMeshlets) return "FAIL the DLL has no meshlet HiZ (build.bat)";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
if (urpAsset == null) return "FAIL the active render pipeline is not URP";
UniversalRendererData sourceRenderer = null;
foreach (ScriptableRendererData d in urpAsset.rendererDataList)
    if (sourceRenderer == null && d is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null) return "FAIL the active URP asset has no Universal Renderer";

string outDir = Path.Combine(Path.GetTempPath(), "hms-hizmeshlet") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text) { if (!ok) failed++; log.AppendLine((ok ? "ok   " : "FAIL ") + text); }
var temps = new List<Object>();
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
RenderPipelineAsset pipelineWas = QualitySettings.renderPipeline;
bool asyncWas = ShaderUtil.allowAsyncCompilation, hizWas = MeshletHiZ.enabled, meshletWas = MeshletHiZ.meshletCulling, directWas = MeshletHiZ.buildForDirect;
ulong fails0 = MeshShaderNative.failCount;

// 활성 URP 에셋 / 렌더러의 임시 사본 (gbufferPassTest.cs 와 같음). 에셋 파일은 건드리지 않는다
void UsePipeline(RenderingMode mode)
{
    var renderer = Temp(Object.Instantiate(sourceRenderer));
    var so = new SerializedObject(renderer);
    void Set(string property, Action<SerializedProperty> set) { SerializedProperty p = so.FindProperty(property); if (p != null) set(p); }
    Set("m_RendererFeatures", p => p.arraySize = 0);
    Set("m_RendererFeatureMap", p => p.arraySize = 0);
    so.ApplyModifiedPropertiesWithoutUndo();
    renderer.renderingMode = mode;
    renderer.depthPrimingMode = DepthPrimingMode.Disabled;
    var pipeline = Temp(Object.Instantiate(urpAsset));
    so = new SerializedObject(pipeline);
    Set("m_RendererDataList", p => { p.arraySize = 1; p.GetArrayElementAtIndex(0).objectReferenceValue = renderer; });
    Set("m_DefaultRendererIndex", p => p.intValue = 0);
    Set("m_GPUResidentDrawerMode", p => p.intValue = 0);
    Set("m_RenderScale", p => p.floatValue = 1f);
    Set("m_MSAA", p => p.intValue = 1);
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
    var mat = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit"))); mat.SetColor("_BaseColor", new Color(0.8f, 0.6f, 0.4f)); mat.SetFloat("_Smoothness", 0.6f);
    var gray = Temp(new Material(mat)); gray.SetColor("_BaseColor", new Color(0.45f, 0.5f, 0.5f));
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
    var sun = Temp(new GameObject("HMS_HiZMeshlet_Sun")).AddComponent<Light>();
    sun.type = LightType.Directional; sun.intensity = 2f; sun.shadows = LightShadows.Soft; sun.transform.rotation = Quaternion.Euler(50f, 40f, 0f);
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 });
    rt.Create();
    var camGo = Temp(new GameObject("HMS_HiZMeshlet_Camera"));
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    cam.fieldOfView = 55f; cam.nearClipPlane = 0.2f; cam.farClipPlane = 150f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = Temp(new Texture2D(W, H, TextureFormat.RGBA32, false));

    Mesh small = Torus("HMS HiZ Torus", 96, 32, 1f, 0.42f), big = Torus("HMS HiZ Ring", 640, 48, 11f, 2.2f);
    MeshletAsset flat = Meshlets(small, false), lods = Meshlets(small, true), ring = Meshlets(big, false), ringLod = Meshlets(big, true);
    MeshletAsset flatSplit = Meshlets(Torus("HMS HiZ Split Torus", 96, 32, 1f, 0.42f, 2), false), ringSplit = Meshlets(Torus("HMS HiZ Split Ring", 640, 48, 11f, 2.2f, 2), false);
    MeshletRenderer Make(string name, MeshletAsset asset, Vector3 position, MeshletInstancingMode mode, float x0, bool fade)
    {
        var go = Temp(new GameObject("HMS_HiZMeshlet_" + name));
        go.SetActive(false);
        go.transform.position = position;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material> { mat }; r.renderInSceneView = false; r.collectStats = true;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.batching = false;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; r.lodCrossFade = fade;
        r.instancing = mode;
        r.SyncSubmeshVisibility();
        if (mode != MeshletInstancingMode.Off)
        {
            var m = new List<Matrix4x4>();
            for (int i = 0; i < 12; i++)
                for (int j = 0; j < 16; j++)
                    m.Add(Matrix4x4.TRS(new Vector3(x0 + 1.5f * i, 0.8f + 0.5f * ((i + 2 * j) % 4), 4.5f + 1.6f * j), Quaternion.Euler(31f * i + 7f * j, 17f * j, 0f), Vector3.one * 0.5f)); // 서로 닿지 않는 크기: 겹친 표면의 깊이가 같은 픽셀은 인스턴스 순서에 따라 색이 바뀐다 (HiZ 와 무관)
            r.SetInstances(m, false);
        }
        return r;
    }
    const MeshletInstancingMode Off = MeshletInstancingMode.Off, Direct = MeshletInstancingMode.Direct, Indirect = MeshletInstancingMode.Indirect;
    var r0 = Make("Indirect", flat, Vector3.zero, Indirect, -9f, false);
    var r1 = Make("IndirectLod", lods, Vector3.zero, Indirect, -9f, false);
    var r2 = Make("IndirectFade", lods, Vector3.zero, Indirect, -9f, true);
    var r3 = Make("Direct", flat, Vector3.zero, Direct, -9f, false);
    var r4 = Make("DirectLod", lods, Vector3.zero, Direct, -9f, false);
    var r5 = Make("Single", ring, new Vector3(0f, 1.5f, 18.5f), Off, 0f, false);
    var r6 = Make("SingleLod", ringLod, new Vector3(0f, 1.5f, 18.5f), Off, 0f, false);
    var r7 = Make("IndirectRight", flat, Vector3.zero, Indirect, 1f, false);
    var r8 = Make("DirectLeft", lods, new Vector3(0f, 0f, 1f), Direct, -17f, false);
    // 서브메시 하나는 Lit (G 버퍼), 하나는 Unlit (Deferred 카메라에서 색 패스가 따로 그린다)
    var unlit = Temp(new Material(Shader.Find("Universal Render Pipeline/Unlit"))); unlit.SetColor("_BaseColor", new Color(0.3f, 0.7f, 0.5f));
    var s0 = Make("SplitIndirect", flatSplit, Vector3.zero, Indirect, -9f, false);
    var s1 = Make("SplitDirect", flatSplit, new Vector3(0f, 0f, 1f), Direct, -17f, false);
    var s2 = Make("SplitSingle", ringSplit, new Vector3(0f, 1.5f, 18.5f), Off, 0f, false);
    foreach (MeshletRenderer r in new[] { s0, s1, s2 }) { r.materials = new List<Material> { mat, unlit }; r.SyncSubmeshVisibility(); }
    var all = new[] { r0, r1, r2, r3, r4, r5, r6, r7, r8, s0, s1, s2 };
    var untested = new List<MeshletRenderer>(); // HiZ 로 판정하지 않아야 하는 렌더러 (가려진 meshlet = 0)

    // 벽 앞을 옆으로 훑고 (0..9), 벽 옆 / 위로 튀고 (10, 11), 격자 안을 지나며 돌고 (12..17), 벽 앞으로 돌아와 가림막이 움직인다 (18..23)
    void Pose(int f)
    {
        wall.position = new Vector3(f < 18 ? 0f : f == 21 ? 30f : (f - 18) * 1.7f, 2f, 3f);
        Vector3 p, look;
        if (f < 10) { p = new Vector3(-5f + f, 1.8f, -5f + 0.3f * f); look = new Vector3(-1f + 0.2f * f, 1.6f, 8f); }
        else if (f == 10) { p = new Vector3(9f, 4f, 1f); look = new Vector3(0f, 0.8f, 12f); }
        else if (f == 11) { p = new Vector3(-8f, 9f, 4f); look = new Vector3(2f, 0f, 16f); }
        else if (f < 18) { p = new Vector3(0.6f, 1.6f, 5f + 1.3f * (f - 12)); look = p + Quaternion.Euler(4f, 35f * (f - 12), 0f) * Vector3.forward; }
        else { p = new Vector3(0f, 1.8f, -4f); look = new Vector3(0f, 1.6f, 8f); }
        camGo.transform.position = p; camGo.transform.LookAt(look);
    }
    Color32[][] Run()
    {
        var shots = new Color32[Frames][];
        Pose(0);
        for (int i = 0; i < 4; i++) cam.Render(); // 켬: HiZ 가 생기고 보류 목록이 필요한 크기로 커진다
        for (int f = 0; f < Frames; f++)
        {
            Pose(f);
            cam.Render();
            var prev = RenderTexture.active; RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
            RenderTexture.active = prev;
            shots[f] = tex.GetPixels32();
        }
        return shots;
    }
    void Save(string name, Color32[] px) { tex.SetPixels32(px); tex.Apply(); File.WriteAllBytes(outDir + name.Replace(' ', '_').Replace('+', 'p').Replace(',', '_') + ".png", tex.EncodeToPNG()); }

    // wantOccluded: 가려진 meshlet 통계가 0 보다 커야 하는가 (아니면 0 이어야 한다)
    void Case(string label, bool meshlets, bool forDirect, int listLimit, bool wantOccluded, params MeshletRenderer[] active)
    {
        foreach (MeshletRenderer r in all) r.gameObject.SetActive(Array.IndexOf(active, r) >= 0);
        ulong fails = MeshShaderNative.failCount;
        MeshletHiZ.meshletCulling = meshlets; MeshletHiZ.buildForDirect = forDirect;
        HmsHiZMeshletNative.SetListLimit(listLimit);
        MeshletHiZ.enabled = false;
        Color32[][] off = Run();
        MeshletHiZ.enabled = true;
        Color32[][] on = Run();
        var bad = new StringBuilder();
        int badFrames = 0;
        for (int f = 0; f < Frames; f++)
        {
            int n = 0, max = 0;
            for (int i = 0; i < off[f].Length; i++)
            {
                Color32 a = off[f][i], b = on[f][i];
                int d = Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
                if (d > 0) { n++; max = Math.Max(max, d); }
            }
            if (n == 0) continue;
            badFrames++;
            bad.Append($" f{f}: {n} px (max {max})");
            if (badFrames <= 2) { Save($"{label}_f{f}_off", off[f]); Save($"{label}_f{f}_on", on[f]); }
        }
        Check(badFrames == 0, $"{label}: {(badFrames == 0 ? $"{Frames} frames identical" : $"{badFrames} of {Frames} frames differ:" + bad)}");
        Pose(0);
        for (int i = 0; i < 8; i++) cam.Render(); // 통계는 몇 프레임 뒤에 읽힌다
        bool occludedOk = true;
        var text = new StringBuilder();
        foreach (MeshletRenderer r in active)
        {
            MeshletGpuStats s = r.lastStats;
            bool sane = s.valid && s.meshletsOccluded <= s.tested && s.drawn <= s.tested;
            occludedOk &= sane && (s.meshletsOccluded > 0) == (wantOccluded && !untested.Contains(r));
            text.Append($" | {r.name.Substring(15)}: tested {s.tested}, frustum {s.frustumCulled}, cone {s.coneCulled}, drawn {s.drawn}, occluded {s.meshletsOccluded}, instances {s.instancesTested} - {s.instancesOccluded} + {s.instancesRecovered}");
        }
        Check(occludedOk, $"{label}: occluded meshlets {(wantOccluded ? "> 0" : "= 0")}{(untested.Count > 0 ? " (= 0 for the split renderer)" : "")}{text}");
        Check(MeshShaderNative.failCount == fails, $"{label}: plugin failures {MeshShaderNative.failCount - fails}{(MeshShaderNative.failCount != fails ? " '" + MeshShaderNative.LastError + "'" : "")}");
    }
    foreach (RenderingMode mode in new[] { RenderingMode.ForwardPlus, RenderingMode.DeferredPlus })
    {
        UsePipeline(mode);
        string m = mode == RenderingMode.ForwardPlus ? "Forward+ " : "Deferred+ ";
        Case(m + "Indirect", true, false, 0, true, r0);
        Case(m + "Indirect LOD", true, false, 0, true, r1);
        Case(m + "Indirect cross-fade", true, false, 0, true, r2);
        Case(m + "Indirect LOD, full list", true, false, 4, true, r1);
        Case(m + "Direct with Indirect", true, false, 0, true, r7, r8);
        Case(m + "single with Indirect", true, false, 0, true, r7, r6);
        Case(m + "Direct, no Indirect", true, false, 0, false, r3);
        Case(m + "Direct, buildForDirect", true, true, 0, true, r3);
        Case(m + "Direct LOD, buildForDirect", true, true, 0, true, r4);
        Case(m + "single, buildForDirect", true, true, 0, true, r5);
        Case(m + "single LOD, buildForDirect", true, true, 0, true, r6);
    }
    // 섞은 카메라: G 버퍼에 그리는 Indirect + Forward 로 그리는 것 (이번 HiZ 로 판정만). 같은 격자의 Indirect 와 Direct 를 견준다
    foreach (MeshletRenderer r in new[] { r1, r3, r4, r5 }) r.shadingPath = MeshletShadingPath.Forward;
    Case("Deferred+ G-buffer Indirect, forward Indirect LOD", true, false, 0, true, r7, r1);
    Case("Deferred+ G-buffer Indirect, forward Direct LOD", true, false, 0, true, r7, r4);
    Case("Deferred+ G-buffer Indirect, forward Direct", true, false, 0, true, r7, r3);
    Case("Deferred+ G-buffer Indirect, forward single", true, false, 0, true, r7, r5);
    // 나눠 그리는 렌더러: G 버퍼 패스는 2 단계, 색 패스 (Unlit 서브메시) 는 이번 HiZ 로 판정만
    void Split(string label, bool forDirect, params MeshletRenderer[] active)
    {
        Case("Deferred+ split " + label, true, forDirect, 0, true, active);
        foreach (MeshletRenderer r in new[] { s0, s1, s2 })
            if (r.gameObject.activeSelf)
                Check(r.shadingPathStatus.StartsWith("G 버퍼") && r.shadingPathStatus.Contains("Forward"), $"Deferred+ split {label}: {r.name.Substring(15)} '{r.shadingPathStatus}'");
    }
    Split("Indirect", false, s0);
    Split("Direct with Indirect", false, r7, s1);
    Split("single with Indirect", false, r7, s2);
    Split("Direct, buildForDirect", true, s1);
    Split("single, buildForDirect", true, s2);
    // HiZ 를 Forward 의 Indirect 가 불투명 뒤에 만든다: 나눠 그리는 Direct / 단독은 판정하지 않고 다 그려야 한다. 색 패스가 HiZ 빌드 뒤여도
    r7.shadingPath = MeshletShadingPath.Forward;
    foreach (RenderPassEvent e in new[] { s1.passEvent, RenderPassEvent.AfterRenderingSkybox })
    {
        s1.passEvent = s2.passEvent = e;
        untested.Clear(); untested.Add(s1); untested.Add(s2);
        Split($"Direct with forward Indirect, {e}", false, r7, s1);
        Split($"single with forward Indirect, {e}", false, r7, s2);
    }
}
catch (Exception e) { Check(false, e.ToString()); }
finally
{
    try { HmsHiZMeshletNative.SetListLimit(0); } catch { }
    MeshletHiZ.enabled = hizWas; MeshletHiZ.meshletCulling = meshletWas; MeshletHiZ.buildForDirect = directWas;
    QualitySettings.renderPipeline = pipelineWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; i--) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
string report = (failed == 0 ? "PASS" : $"FAIL ({failed})") + $" {MeshShaderNative.dllName} unity {Application.unityVersion} {SystemInfo.graphicsDeviceName}, fails +{MeshShaderNative.failCount - fails0}\n" + log;
File.WriteAllText(outDir + "report.txt", report);
return report;
