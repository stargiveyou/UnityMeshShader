// 인스턴스 거리 컬링 통계 (2026-12-01, PLAY mode, run in background — 통계 readback 은 프레임 펜스가 지나야 읽힌다).
// 같은 위치에 두 렌더러 (같은 225 인스턴스, 15 x 15 Gate): X = instanceCullDistance D, Y = 거리 0 + CPU 가 거리 밖으로 예측한 인스턴스를 숨김.
// 기대: X.instancesTested == N, X.instancesDistanceCulled == CPU 예측 수, X.instancesCulled − 그 수 == Y.instancesCulled,
//       meshlet 통계 (tested / frustum / cone / drawn / tris / verts) 동일. Direct / Indirect 두 단계 (HiZ 끔).
// 카메라: enabled, depth 100, 화면 일부 rect (dynStats.cs 와 같은 방식). Result -> %TEMP%/hms-distance/stats_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-distance", "stats_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
Vector3 sc = asset.localBounds.center;
float sr = 0f;
foreach (MeshletBounds b in asset.bounds) sr = Mathf.Max(sr, Vector3.Distance(b.center, sc) + b.radius);
float baseScale = 6f / asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(6000f, 300f, 6000f);
const int G = 15, N = G * G;
var rng = new System.Random(7);
var F = new Matrix4x4[N];
for (int i = 0; i < N; i++)
{
    int x = i % G, z = i / G;
    float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
    bool mirror = rng.NextDouble() < 0.3;
    F[i] = Matrix4x4.TRS(new Vector3((x - 7) * 14f, 0f, (z - 7) * 14f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f),
                         new Vector3(mirror ? -s : s, s, s));
}
Vector3 camPos = origin + new Vector3(-104f, 14f, -104f);
var edge = new double[N];
for (int i = 0; i < N; i++)
{
    Matrix4x4 m = F[i];
    double ms = Math.Max(((Vector3)m.GetColumn(0)).magnitude, Math.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
    Vector3 c = origin + m.MultiplyPoint3x4(sc);
    double dx = c.x - (double)camPos.x, dy = c.y - (double)camPos.y, dz = c.z - (double)camPos.z;
    edge[i] = Math.Sqrt(dx * dx + dy * dy + dz * dz) - sr * ms;
}
// 60 m 근처 e 값 사이의 가장 큰 틈 가운데
var sorted = edge.OrderBy(v => v).ToArray();
double gap = -1, D = 60;
for (int k = 0; k + 1 < sorted.Length; k++)
{
    double mid = 0.5 * (sorted[k] + sorted[k + 1]);
    if (mid < 40 || mid > 80) continue;
    if (sorted[k + 1] - sorted[k] > gap) { gap = sorted[k + 1] - sorted[k]; D = mid; }
}
var culled = edge.Select(v => v > D).ToArray();
int nc = culled.Count(c => c);

MeshletRenderer Make(string n, float distance)
{
    var go = new GameObject(n) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId; r.shadowCasting = ShadowCastingMode.Off; r.occlusionCulling = false; r.batching = false;
    r.instancing = MeshletInstancingMode.Direct;
    r.instanceCullDistance = distance;
    r.SetInstances(F, false);
    go.SetActive(true);
    return r;
}
var X = Make("HMS_DistStats_X", (float)D);
var Y = Make("HMS_DistStats_Y", 0f);

var camGo = new GameObject("HMS_DistStatsCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.farClipPlane = 800f; cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
camGo.transform.position = camPos;
camGo.transform.LookAt(origin + new Vector3(10f, 0f, 10f));

log.AppendLine($"dll={MeshShaderNative.dllName} N={N} D={D:0.###} gap={gap:0.###} m CPU distance-culled {nc}");
string Fmt(MeshletGpuStats t) => $"tested {t.tested} frustum {t.frustumCulled} cone {t.coneCulled} drawn {t.drawn} tris {t.triangles} verts {t.vertices} " +
                                 $"inst {t.instancesTested}/{t.instancesCulled} distance {t.instancesDistanceCulled}";
bool SameMeshlets(MeshletGpuStats a, MeshletGpuStats b) => a.tested == b.tested && a.frustumCulled == b.frustumCulled && a.coneCulled == b.coneCulled &&
    a.drawn == b.drawn && a.triangles == b.triangles && a.vertices == b.vertices;

int phase = 0, frames = 0, lastFrame = Time.frameCount;
bool allOk = true;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    log.AppendLine(extra);
    System.IO.File.WriteAllText(resultPath, log.ToString());
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (phase == 0)
        {
            for (int i = 0; i < N; i++)
                if (culled[i]) Y.SetInstanceVisible(i, false);
            phase = 1; frames = 0; return;
        }
        if ((phase == 1 || phase == 2) && frames >= 12)
        {
            string mode = phase == 1 ? "Direct  " : "Indirect";
            var a = X.lastStats; var b = Y.lastStats;
            bool ok = a.valid && b.valid && SameMeshlets(a, b) && a.instancesTested == N && a.instancesDistanceCulled == nc &&
                      a.instancesCulled - a.instancesDistanceCulled == b.instancesCulled && b.instancesTested == N - nc && b.instancesDistanceCulled == 0;
            allOk &= ok;
            log.AppendLine($"{mode} X (distance {D:0.##}): {Fmt(a)}");
            log.AppendLine($"{mode} Y (hidden {nc})     : {Fmt(b)} -> {(ok ? "OK" : "MISMATCH")} (effective {X.effectiveInstancing}/{Y.effectiveInstancing})");
            if (phase == 1)
            {
                X.instancing = MeshletInstancingMode.Indirect;
                Y.instancing = MeshletInstancingMode.Indirect;
                phase = 2; frames = 0; return;
            }
            Finish($"distance stats ok: {allOk}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
        }
    }
    catch (Exception e)
    {
        Finish("EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
