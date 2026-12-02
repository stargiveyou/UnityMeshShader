// M8-2: GPU LOD 선택 (AS) == CPU 컷 (MeshletLodValidator 와 같은 식). PLAY mode, run in background (통계 readback 은 프레임 펜스 필요).
// Meshlets/LOD/*_LOD.asset 마다: 프러스텀·콘 컬링 끔 (그림 = 컷) → 거리 0.5~256 R 에서 GPU 통계 tested / drawn / triangles 를
// CPU 컷 (투영(self) ≤ τ < 투영(parent), 같은 카메라 높이·FOV·near) 과 비교. 강제 레벨 0..6 과 lodMode Off 도.
// 카메라: enabled, depth 100, 화면 일부 rect (마지막 Game 카메라 → 통계가 이 카메라 것). 오브젝트 (0, -3000, 0).
// Result -> %TEMP%/hms-lod/gpu_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "gpu_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var assets = AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" })
    .Select(g => AssetDatabase.LoadAssetAtPath<MeshletAsset>(AssetDatabase.GUIDToAssetPath(g))).Where(a => a != null && a.hasLod).ToList();
Vector3 origin = new Vector3(0f, -3000f, 0f);
float[] distances = { 0.5f, 1f, 2f, 4f, 8f, 16f, 32f, 64f, 128f, 256f };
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
var steps = new List<(MeshletAsset a, float k, int force, bool off)>();
foreach (var a in assets)
{
    steps.Add((a, 4f, -1, true));
    foreach (float k in distances) steps.Add((a, k, -1, false));
    for (int lv = 0; lv < Mathf.Min(a.lodLevelCount, 7); lv++) steps.Add((a, 4f, lv, false));
}

(int meshlets, int tris) CpuCut(MeshletAsset a, Vector3 camObj, float near, float projScale, int force, bool off)
{
    int n = 0, t = 0;
    for (int m = 0; m < a.meshletCount; m++)
    {
        MeshletLod l = a.lods[m];
        bool sel;
        if (off) sel = a.IsBaseMeshlet(m);
        else if (force >= 0)
        {
            int lv = a.LodLevelOf(m);
            sel = lv == force || (lv < force && l.parentError >= 3.0e38f);
        }
        else
            sel = MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, near, projScale) <= 1f &&
                  1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, near, projScale);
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
    r.lodMode = s.off ? MeshletLodMode.Off : MeshletLodMode.Auto;
    r.lodForceLevel = s.force;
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
            var (n, t) = CpuCut(s.a, camObj, cam.nearClipPlane, projScale, s.force, s.off);
            bool ok = st.valid && st.tested == n && st.drawn == n && st.triangles == t;
            checks++;
            if (!ok) mismatches++;
            string what = s.off ? "Off      " : s.force >= 0 ? $"force L{s.force}" : $"{s.k,5:0.##}R    ";
            log.AppendLine($"{s.a.name,-34} {what} GPU tested {st.tested,5} drawn {st.drawn,5} tris {st.triangles,7} | CPU {n,5} / {t,7} {(ok ? "OK" : "MISMATCH")} (h {cam.pixelHeight})");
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
