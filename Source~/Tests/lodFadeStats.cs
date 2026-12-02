// LOD 크로스페이드 (2026-12-01) 통계: GPU 통계 (tested = AS 가 내보낸 컷 크기, drawn, 삼각형) == CPU 예측 (K(parent) < K(self) 인 meshlet,
// K(E) = clamp(floor(-log2(E/τ)·N/w - 0.5), -1, N-1)) 인지, 크로스페이드 끔 대비 몇 배를 그리는지. lodGpuTest 와 같은 방식 (PLAY mode).
// 프러스텀·콘 컬링 끔. 에셋 4종 × 거리 1..64 R × 폭 끔 / 0.5 / 1. Result -> %TEMP%/hms-lodfade/stats_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lodfade", "stats_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var assets = AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" })
    .Select(g => AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(g))).Where(a => a != null && a.hasLod).ToList();
Vector3 origin = new Vector3(0f, -3000f, 0f);
float[] distances = { 1f, 2f, 4f, 8f, 16f, 32f, 64f };
float[] widths = { 0f, 0.5f, 1f };
const int N = MeshletDrawData.k_LodFadeLevels;
var baseCount = new Dictionary<(MeshletAsset, float), (int, int)>();
int exactAll = 0;
Vector3 dir = new Vector3(0f, 0.2f, -1f).normalized;

var camGo = new GameObject("HMS_LodGpuCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;

var go = new GameObject("HMS_LodGpu") { hideFlags = HideFlags.DontSave };
temps.Add(go);
go.SetActive(false);
go.transform.position = origin;
var r = go.AddComponent<MeshletRenderer>();
r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
r.debugMode = MeshletDebugMode.LodLevel; r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false;
r.frustumCulling = false; r.coneCulling = false; r.batching = false;
r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;

// 단계 목록: (에셋, 거리 배수 또는 -1, 강제 레벨 또는 -1, LOD Off)
var steps = new List<(MeshletAsset a, float k, float w)>();
foreach (var a in assets)
    foreach (float k in distances)
        foreach (float w in widths) steps.Add((a, k, w));
int K(float e, float w)
{
    if (e <= 0f) return N - 1;
    if (e >= 3.0e38f) return -1;
    double k = System.Math.Floor(-System.Math.Log(e, 2.0) * (N / w) - 0.5);
    return (int)System.Math.Max(-1, System.Math.Min(N - 1, k));
}

(int meshlets, int tris) CpuCut(MeshletAsset a, Vector3 camObj, float near, float projScale, float w)
{
    int n = 0, t = 0;
    for (int m = 0; m < a.meshletCount; m++)
    {
        MeshletLod l = a.lods[m];
        float es = MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, near, projScale);
        float ep = MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, near, projScale);
        float band = Mathf.Pow(2f, MeshletRenderer.lodCrossFadeBandPosition * w); // τ_e = τ·2^(p·w)
        bool sel = w > 0f ? K(ep / band, w) < K(es / band, w) : es <= 1f && 1f < ep;
        if (sel) { n++; t += (int)a.meshlets[m].triangleCount; }
    }
    return (n, t);
}

int step = -1, frames = 0, lastFrame = Time.frameCount, mismatches = 0, checks = 0;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    log.AppendLine(extra);
    System.IO.File.WriteAllText(resultPath, log.ToString());
}
void Apply(int i)
{
    var s = steps[i];
    if (r.asset != s.a)
    {
        go.SetActive(false);
        r.asset = s.a;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
    }
    r.lodMode = MeshletLodMode.Auto;
    r.lodForceLevel = -1;
    r.lodCrossFade = s.w > 0f;
    r.lodCrossFadeWidth = s.w > 0f ? s.w : 0.5f;
    float R = s.a.localBounds.extents.magnitude;
    Vector3 center = origin + s.a.localBounds.center;
    cam.nearClipPlane = R * 0.01f;
    cam.farClipPlane = R * Mathf.Max(8f, s.k * 4f);
    camGo.transform.position = center + dir * (R * s.k);
    camGo.transform.LookAt(center);
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (step >= 0 && frames < 10) return;
        if (step >= 0)
        {
            var s = steps[step];
            var st = r.lastStats;
            float R = s.a.localBounds.extents.magnitude;
            Vector3 camObj = camGo.transform.position - origin; // 렌더러 변환 = 이동만
            float projScale = cam.pixelHeight * 0.5f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            var (n, t) = CpuCut(s.a, camObj, cam.nearClipPlane, projScale, s.w);
            bool ok = st.valid && st.tested == n && st.drawn == n && st.triangles == t;
            checks++;
            if (!ok) mismatches++;
            if (s.w == 0f) baseCount[(s.a, s.k)] = ((int)st.tested, (int)st.triangles);
            var b = baseCount.TryGetValue((s.a, s.k), out var bb) ? bb : (1, 1);
            string what = s.w > 0f ? $"fade {s.w:0.0}" : "off     ";
            log.AppendLine($"{s.a.name,-34} {s.k,4:0.##}R {what} GPU tested {st.tested,5} drawn {st.drawn,5} tris {st.triangles,7} (x{(double)st.triangles / System.Math.Max(1, b.Item2):0.00}) | CPU {n,5} / {t,7} {(ok ? "OK" : "MISMATCH")}");
        }
        step++;
        frames = 0;
        if (step >= steps.Count)
        {
            Finish($"checks {checks}, mismatches {mismatches}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
            return;
        }
        Apply(step);
    }
    catch (System.Exception e)
    {
        Finish("EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return $"started ({steps.Count} steps)";
