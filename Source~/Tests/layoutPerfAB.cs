// Interleaved A/B of the meshlet binding layouts (HMS_SetBindingLayout, UnityMeshShader.cpp kLayoutMasks) in one editor session.
// Session-to-session GPU clock/thermal drift (~±0.5 ms here) is larger than the layout differences, so only compare
// layouts measured alternately in the same run. Set kLayouts = number of entries in kLayoutMasks.
// Gate x 100x100 grid, camera inside the grid (visible wedge, GPU-bound). Each round measures every layout
// (rotating order) for Direct and Indirect: N synchronous cam.Render() then wait for the GPU -> ms/render.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

// 진단 export 는 지금 로드된 DLL (MeshShaderNative.dllName — 에디터를 켠 채 다시 빌드하면 UnityMeshShader_N) 에서 찾는다.
// [DllImport("UnityMeshShader")] 로 고정하면 잠긴 예전 기본 이름 DLL 을 호출해 아무 효과가 없다 (2026-11-26 발견).
static class HmsDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern System.IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern System.IntPtr GetProcAddress(System.IntPtr module, string name);
    delegate int SetLayoutFn(int layout);
    public static int HMS_SetBindingLayout(int layout)
    {
        System.IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetBindingLayout");
        if (p == System.IntPtr.Zero) throw new System.Exception($"HMS_SetBindingLayout not found in {MeshShaderNative.dllName}");
        return Marshal.GetDelegateForFunctionPointer<SetLayoutFn>(p)(layout);
    }
}

var sb = new StringBuilder();
const int kLayouts = 3, kRounds = 6, kN = 6;
var dwords = new int[kLayouts];
for (int l = 0; l < kLayouts; ++l) dwords[l] = HmsDiag.HMS_SetBindingLayout(l);
sb.AppendLine($"dll={MeshShaderNative.dllName} layout DWORDs: {string.Join(", ", dwords)}");
if (dwords.Any(d => d < 0)) { HmsDiag.HMS_SetBindingLayout(0); return sb + "layout export failed"; }

var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
Vector3 basePos = new Vector3(8000f, 600000f, 8000f);
float R = asset.localBounds.extents.magnitude;
var temps = new List<Object>();
var results = new Dictionary<string, List<double>>();
try
{
    var rt = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    var camGo = new GameObject("HMS_PerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.nearClipPlane = R * 0.01f;
    cam.farClipPlane = R * 400f;
    cam.fieldOfView = 30f;
    cam.targetTexture = rt;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    camGo.transform.position = basePos + new Vector3(-R * 100f, R * 2f, 0f);
    camGo.transform.rotation = Quaternion.LookRotation(Vector3.right + Vector3.down * 0.02f);

    var go = new GameObject("HMS_Perf") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = basePos;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset;
    r.renderInSceneView = false;
    r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId;
    r.instanceSource = MeshletInstanceSource.Grid;
    r.gridCount = new Vector3Int(100, 1, 100);
    r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
    r.gridJitter = 0.2f;
    r.gridRandomYaw = 180f;
    r.gridScaleRange = new Vector2(0.8f, 1.2f);
    r.gridSeed = 3;
    go.SetActive(true);

    double Measure()
    {
        cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i)
            cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }

    foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
    {
        r.instancing = mode;
        r.MarkInstancesDirty();
        HmsDiag.HMS_SetBindingLayout(0);
        Measure(); // warm-up for this mode
        for (int round = 0; round < kRounds; ++round)
        {
            for (int k = 0; k < kLayouts; ++k)
            {
                int l = (round + k) % kLayouts;
                HmsDiag.HMS_SetBindingLayout(l);
                double ms = Measure();
                string key = $"{mode,-8} layout {l} ({dwords[l]} DW)";
                if (!results.TryGetValue(key, out var list)) results[key] = list = new List<double>();
                list.Add(ms);
            }
        }
    }
}
finally
{
    HmsDiag.HMS_SetBindingLayout(0);
    for (int i = temps.Count - 1; i >= 0; --i) // cameras before their RTs
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
foreach (var kv in results.OrderBy(k => k.Key))
{
    var v = kv.Value.OrderBy(x => x).ToList();
    double median = v.Count % 2 == 1 ? v[v.Count / 2] : 0.5 * (v[v.Count / 2 - 1] + v[v.Count / 2]);
    sb.AppendLine($"{kv.Key}: median {median:0.000}  min {v[0]:0.000}  max {v[v.Count - 1]:0.000} ms/render  [{string.Join(" ", kv.Value.Select(x => x.ToString("0.00")))}]");
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
return sb.ToString();
