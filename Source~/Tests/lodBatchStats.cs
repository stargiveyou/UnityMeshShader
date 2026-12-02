// M8-3: 배칭 + LOD 통계 (PLAY mode, run in background — 통계 readback 은 프레임 펜스가 지나야 읽힌다). batchStats.cs 와 같은 방식.
// LOD Gate 40개 (반지름 ~6 m, 무작위 yaw · 25% 거울상 · 스케일 0.8~1.2) 를 카메라 앞 30 ~ 600 m 에 로그 간격으로 → 렌더러마다 다른 컷.
// 모든 구가 프러스텀 안 (인스턴스 컬링 0 → tested = 컷 크기).
//   배칭 끔: Σ 개별 lastStats,   배칭 켬: 리더 lastStats (그룹 합),   CPU: 렌더러마다 MeshletLodValidator.ProjectedError 컷 크기 합.
//   τ = 1 px 와 2 px 두 번.
// Result -> %TEMP%/hms-lodbatch/stats_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lodbatch", "stats_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
float baseScale = 6f / asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(0f, -3000f, 0f);
var rng = new System.Random(5);
var rends = new List<MeshletRenderer>();
for (int i = 0; i < 40; i++)
{
    var go = new GameObject("HMS_LodBatchStats_" + i) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    float z = 30f * Mathf.Pow(20f, i / 39f);
    float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
    go.transform.SetPositionAndRotation(origin + new Vector3((i % 2 == 0 ? -1f : 1f) * Mathf.Min(8f, z * 0.2f), 0f, z), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f));
    go.transform.localScale = new Vector3(i % 4 == 1 ? -s : s, s, s);
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.LodLevel; r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false;
    r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
    go.SetActive(true);
    rends.Add(r);
}
var camGo = new GameObject("HMS_LodBatchStatsCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.nearClipPlane = 0.3f; cam.farClipPlane = 2000f; cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
camGo.transform.position = origin + new Vector3(0f, 6f, 0f);
camGo.transform.rotation = Quaternion.LookRotation(new Vector3(0f, -0.01f, 1f));
bool batcherWas = MeshletBatcher.enabled;

string Fmt(MeshletGpuStats t) => $"tested {t.tested} frustum {t.frustumCulled} cone {t.coneCulled} drawn {t.drawn} tris {t.triangles} verts {t.vertices} inst {t.instancesTested}/{t.instancesCulled}";
MeshletGpuStats Sum()
{
    var t = new MeshletGpuStats();
    foreach (var r in rends)
    {
        var x = r.lastStats;
        t.tested += x.tested; t.frustumCulled += x.frustumCulled; t.coneCulled += x.coneCulled; t.drawn += x.drawn;
        t.triangles += x.triangles; t.vertices += x.vertices; t.instancesTested += x.instancesTested; t.instancesCulled += x.instancesCulled;
    }
    return t;
}
(long meshlets, long tris, int[] perLevel) Cpu(float tau)
{
    long n = 0, t = 0;
    var levels = new int[16];
    float projScale = cam.pixelHeight * 0.5f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / tau;
    foreach (var r in rends)
    {
        // 렌더러 로컬 공간에서 (균등 스케일 s): 투영 = error · projScale / max(|c − cam| − r, near / s)
        float s = Mathf.Abs(r.transform.lossyScale.y);
        Vector3 camObj = r.transform.InverseTransformPoint(camGo.transform.position);
        float nearObj = cam.nearClipPlane / s;
        for (int m = 0; m < asset.meshletCount; m++)
        {
            MeshletLod l = asset.lods[m];
            if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, nearObj, projScale) <= 1f &&
                1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, nearObj, projScale))
            {
                n++; t += asset.meshlets[m].triangleCount; levels[Mathf.Min(15, asset.LodLevelOf(m))]++;
            }
        }
    }
    return (n, t, levels);
}

float[] taus = { 1f, 2f };
int tauIndex = 0, phase = 0, frames = 0, lastFrame = Time.frameCount, failures = 0;
MeshletGpuStats off = default;
void Finish(string extra)
{
    MeshletBatcher.enabled = batcherWas;
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    System.IO.File.WriteAllText(resultPath, log + extra);
}
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (phase == 0)
        {
            foreach (var r in rends) r.lodPixelError = taus[tauIndex];
            MeshletBatcher.enabled = false; phase = 1; frames = 0; return;
        }
        if (phase == 1 && frames >= 12)
        {
            off = Sum();
            log.AppendLine($"τ {taus[tauIndex]} px (camera h {cam.pixelHeight}):");
            log.AppendLine($"  batching OFF Σ{rends.Count}: {Fmt(off)} (valid {rends.Count(r => r.lastStats.valid)})");
            MeshletBatcher.enabled = true; phase = 2; frames = 0; return;
        }
        if (phase == 2 && frames >= 12)
        {
            var leader = rends.First(r => r.batchStatus.StartsWith("그룹 리더"));
            var on = leader.lastStats;
            var cpu = Cpu(taus[tauIndex]);
            log.AppendLine($"  batching ON  leader: {Fmt(on)} | '{leader.batchStatus}'");
            log.AppendLine($"  CPU cut Σ: meshlets {cpu.meshlets} tris {cpu.tris} | per level {string.Join(" ", cpu.perLevel.Select((c, i) => (c, i)).Where(p => p.c > 0).Select(p => $"L{p.i}:{p.c}"))}");
            bool same = on.tested == off.tested && on.frustumCulled == off.frustumCulled && on.coneCulled == off.coneCulled && on.drawn == off.drawn &&
                        on.triangles == off.triangles && on.vertices == off.vertices;
            bool cpuSame = off.tested == cpu.meshlets;
            if (!same || !cpuSame) failures++;
            log.AppendLine($"  ON == OFF: {same}, GPU tested == CPU cut: {cpuSame} (Δ {(long)off.tested - cpu.meshlets}), base-only meshlets {asset.baseMeshletCount * rends.Count}");
            tauIndex++;
            if (tauIndex >= taus.Length)
            {
                EditorApplication.update -= tick;
                Finish($"failures {failures}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
                return;
            }
            phase = 0; frames = 0;
        }
    }
    catch (System.Exception e)
    {
        EditorApplication.update -= tick;
        Finish("\nEXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
