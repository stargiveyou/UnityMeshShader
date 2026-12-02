// Freeze Culling 확인 (2026-12-01, PLAY mode, run in background): 고정한 Game 카메라 기준으로 프러스텀 컬링과 거리 컬링이 함께 적용되는가.
// 225 Gate 인스턴스 (15 x 15), frustumCulling 켬, instanceCullDistance D, HiZ 끔. Game 카메라 1개만 켬 (다른 카메라는 테스트 동안 끔 —
// Freeze 는 "고정을 켠 뒤 이 렌더러를 처음 그리는 Game 카메라" 를 잡으므로). 카메라: enabled, depth 100, 화면 일부 rect.
// 단계 (Indirect, Direct 각각): A 에서 고정 없이 → A 에서 고정 → B 로 이동 (고정 유지) → B 에서 고정 해제.
// 각 단계의 GPU 통계 (instancesTested / instancesCulled / instancesDistanceCulled) 를 CPU 예측 (카메라 위치 = 거리, 측면 4 평면 = 프러스텀) 과 비교.
// 고정된 동안 B 에서 그려도 A 예측과 같아야 하고 B 예측과는 달라야 한다. 고정 중 위에서 내려다본 그림을 PNG 로 남긴다.
// Result -> %TEMP%/hms-distance/freeze_result.txt, PNG -> %TEMP%/hms-distance/freeze_overhead_<mode>.png
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string dir = Path.Combine(Path.GetTempPath(), "hms-distance");
Directory.CreateDirectory(dir);
string resultPath = Path.Combine(dir, "freeze_result.txt");
File.Delete(resultPath);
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
var centers = new Vector3[N];
var radii = new double[N];
for (int i = 0; i < N; i++)
{
    int x = i % G, z = i / G;
    float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
    bool mirror = rng.NextDouble() < 0.3;
    F[i] = Matrix4x4.TRS(new Vector3((x - 7) * 14f, 0f, (z - 7) * 14f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f),
                         new Vector3(mirror ? -s : s, s, s));
    Matrix4x4 m = F[i];
    double ms = Math.Max(((Vector3)m.GetColumn(0)).magnitude, Math.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
    centers[i] = origin + m.MultiplyPoint3x4(sc);
    radii[i] = sr * ms;
}
Vector3 posA = origin + new Vector3(-104f, 14f, -104f), lookA = origin + new Vector3(10f, 0f, 10f);
Vector3 posB = origin + new Vector3(104f, 40f, -40f), lookB = origin + new Vector3(-30f, 0f, 20f);

// 거리 D: A 기준 e 값 사이 60 m 근처의 가장 큰 틈 가운데
double Edge(int i, Vector3 cam)
{
    double dx = centers[i].x - (double)cam.x, dy = centers[i].y - (double)cam.y, dz = centers[i].z - (double)cam.z;
    return Math.Sqrt(dx * dx + dy * dy + dz * dz) - radii[i];
}
var sortedA = Enumerable.Range(0, N).Select(i => Edge(i, posA)).OrderBy(v => v).ToArray();
double gap = -1, D = 60;
for (int k = 0; k + 1 < N; k++)
{
    double mid = 0.5 * (sortedA[k] + sortedA[k + 1]);
    if (mid < 40 || mid > 80) continue;
    if (sortedA[k + 1] - sortedA[k] > gap) { gap = sortedA[k + 1] - sortedA[k]; D = mid; }
}

// 고정 위치에 프러스텀 밖 인스턴스가 있어야 "프러스텀도 고정" 이 드러난다 → D 를 고른 뒤 두 자세를 맞바꾼다 (고정 = 원래 B, 이동 = 원래 A)
if (Environment.GetEnvironmentVariable("HMS_FREEZE_SWAP") != "0")
{
    (posA, posB) = (posB, posA);
    (lookA, lookB) = (lookB, lookA);
}

// GPU 와 같은 순서: 거리 밖이면 거리 컬링, 아니면 측면 4 평면 (dot(n, c) + d < -r)
(int dist, int frustum, double margin) Predict(Camera cam)
{
    var planes = GeometryUtility.CalculateFrustumPlanes(cam.projectionMatrix * cam.worldToCameraMatrix);
    Vector3 p = cam.transform.position;
    int nd = 0, nf = 0;
    double margin = double.MaxValue;
    for (int i = 0; i < N; i++)
    {
        double e = Edge(i, p);
        margin = Math.Min(margin, Math.Abs(e - D));
        if (e > D) { nd++; continue; }
        bool outside = false;
        for (int k = 0; k < 4; k++)
        {
            double s = Vector3.Dot(planes[k].normal, centers[i]) + (double)planes[k].distance + radii[i];
            margin = Math.Min(margin, Math.Abs(s));
            if (s < 0) outside = true;
        }
        if (outside) nf++;
    }
    return (nd, nf, margin);
}

// 다른 카메라 끄기 (Play 를 나가면 어차피 원래대로)
var disabled = Camera.allCameras.Where(c => c.enabled).ToList();
foreach (var c in disabled) c.enabled = false;

var go = new GameObject("HMS_FreezeTest") { hideFlags = HideFlags.DontSave };
temps.Add(go);
go.SetActive(false);
go.transform.position = origin;
var r = go.AddComponent<MeshletRenderer>();
r.asset = asset; r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
r.debugMode = MeshletDebugMode.InstanceId; r.shadowCasting = ShadowCastingMode.Off; r.occlusionCulling = false; r.batching = false;
r.frustumCulling = true; r.instanceCullDistance = (float)D;
r.instancing = MeshletInstancingMode.Indirect;
r.SetInstances(F, false);
go.SetActive(true);

var camGo = new GameObject("HMS_FreezeCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.farClipPlane = 800f; cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
void Pose(Vector3 p, Vector3 look) { camGo.transform.position = p; camGo.transform.LookAt(look); }
Pose(posA, lookA);

// 위에서 내려다보는 확인용 카메라 (수동 Render)
const int W = 768, H = 768;
var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
rt.Create();
temps.Add(rt);
var topGo = new GameObject("HMS_FreezeTop") { hideFlags = HideFlags.DontSave };
temps.Add(topGo);
var top = topGo.AddComponent<Camera>();
top.enabled = false; top.targetTexture = rt; top.clearFlags = CameraClearFlags.SolidColor; top.backgroundColor = new Color(0.08f, 0.08f, 0.1f);
top.orthographic = true; top.orthographicSize = 125f; top.nearClipPlane = 1f; top.farClipPlane = 1000f;
topGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
topGo.transform.position = origin + new Vector3(0f, 400f, 0f);
topGo.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
temps.Add(tex);
void SaveTop(string name)
{
    top.Render();
    var prev = RenderTexture.active; RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
    // 카메라 A (고정 위치) / B 표시: 작은 사각형
    void Mark(Vector3 w, Color col)
    {
        Vector3 v = top.WorldToViewportPoint(w);
        int cx = (int)(v.x * W), cy = (int)(v.y * H);
        for (int y = cy - 5; y <= cy + 5; y++) for (int x = cx - 5; x <= cx + 5; x++)
            if (x >= 0 && y >= 0 && x < W && y < H) tex.SetPixel(x, y, col);
    }
    Mark(posA, Color.yellow); Mark(posB, Color.cyan);
    tex.Apply();
    File.WriteAllBytes(Path.Combine(dir, name + ".png"), tex.EncodeToPNG());
}

log.AppendLine($"dll={MeshShaderNative.dllName} N={N} D={D:0.###} (gap {gap:0.###} m), other cameras disabled: {disabled.Count}");
string Fmt(MeshletGpuStats t) => $"inst tested {t.instancesTested} culled {t.instancesCulled} (distance {t.instancesDistanceCulled} + frustum {t.instancesCulled - t.instancesDistanceCulled}), meshlets drawn {t.drawn}";

int step = 0, frames = 0, lastFrame = Time.frameCount;
bool allOk = true;
var modes = new[] { MeshletInstancingMode.Indirect, MeshletInstancingMode.Direct };
int modeIndex = 0;
(int dist, int frustum, double margin) predA = default, predB = default;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    foreach (var c in disabled) if (c) c.enabled = true;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    log.AppendLine(extra);
    File.WriteAllText(resultPath, log.ToString());
}
bool Check(string label, (int dist, int frustum, double margin) expect, (int dist, int frustum, double margin)? other)
{
    var t = r.lastStats;
    int culled = (int)t.instancesCulled, dist = (int)t.instancesDistanceCulled;
    bool ok = t.valid && t.instancesTested == N && dist == expect.dist && culled - dist == expect.frustum;
    bool differs = other == null || other.Value.dist != expect.dist || other.Value.frustum != expect.frustum;
    log.AppendLine($"  {label}: {Fmt(t)} | expect distance {expect.dist} + frustum {expect.frustum}" +
                   (other != null ? $" (B would be {other.Value.dist} + {other.Value.frustum})" : "") + $" -> {(ok ? "OK" : "MISMATCH")}, frozen {r.hasFrozenCulling}");
    allOk &= ok && differs;
    return ok;
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (frames < 12) return;
        frames = 0;
        switch (step)
        {
            case 0: // A, 고정 없음
                Pose(posA, lookA); // 같은 카메라라 예측은 지금 계산
                predA = Predict(cam);
                Pose(posB, lookB);
                predB = Predict(cam);
                Pose(posA, lookA);
                log.AppendLine($"[{modes[modeIndex]}] predicted A: distance {predA.dist} + frustum {predA.frustum} (min margin {predA.margin:0.###} m), " +
                               $"B: distance {predB.dist} + frustum {predB.frustum} (min margin {predB.margin:0.###} m)");
                step = 1; return; // 이 프레임에 그린 통계는 다음 단계에서
            case 1:
                Check("A live       ", predA, null);
                r.freezeCulling = true; // 다음 Game 카메라 렌더 (= 이 카메라, A) 에서 고정
                step = 2; return;
            case 2:
                Check("A frozen     ", predA, null);
                Pose(posB, lookB);       // 고정 유지한 채 B 로
                step = 3; return;
            case 3:
                Check("B, frozen @A ", predA, predB);
                SaveTop($"freeze_overhead_{modes[modeIndex]}");
                r.freezeCulling = false; // B 에서 해제
                step = 4; return;
            case 4:
                Check("B live       ", predB, null);
                modeIndex++;
                if (modeIndex >= modes.Length)
                {
                    Finish($"freeze culling uses frozen camera for frustum + distance: {allOk}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
                    return;
                }
                r.instancing = modes[modeIndex];
                Pose(posA, lookA);
                step = 0; return;
        }
    }
    catch (Exception e)
    {
        Finish("EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
