// 5번 배칭: 그룹 통계 = 개별 렌더러 통계의 합인가 (PLAY mode, run in background — 통계 readback 은 프레임 펜스가 지나야 읽힌다).
// 40 Gate MeshletRenderers (collectStats on) 모두 카메라 안 (인스턴스 컬링 0 → 개별/그룹의 meshlet 테스트 수가 같아야 함), y = 600000.
// 카메라: enabled, depth 100 (Main Camera 보다 늦게 → 프레임의 마지막 통계 기록), 화면 일부 rect.
// 배칭 끔 N 프레임 → Σ 개별 lastStats, 배칭 켬 N 프레임 → 리더 lastStats. Result -> %TEMP%/hms-batch/stats_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-batch", "stats_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float s = 6f / asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(0f, 600000f, 0f);
var rends = new List<MeshletRenderer>();
for (int i = 0; i < 40; i++)
{
    var go = new GameObject("HMS_BatchStats_" + i) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.SetPositionAndRotation(origin + new Vector3((i % 8 - 3.5f) * 14f, 0f, (i / 8) * 14f), Quaternion.Euler(0f, i * 37f, 0f));
    go.transform.localScale = new Vector3(i % 4 == 0 ? -s : s, s, s);
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId; r.shadowCasting = ShadowCastingMode.Off;
    go.SetActive(true);
    rends.Add(r);
}
var camGo = new GameObject("HMS_BatchStatsCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.farClipPlane = 2000f; cam.fieldOfView = 70f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
camGo.transform.position = origin + new Vector3(0f, 90f, -40f);
camGo.transform.LookAt(origin + new Vector3(0f, 0f, 35f));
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

int phase = 0, frames = 0, lastFrame = Time.frameCount;
MeshletGpuStats off = default;
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        frames++;
        if (phase == 0) { MeshletBatcher.enabled = false; phase = 1; frames = 0; return; }
        if (phase == 1 && frames >= 12)
        {
            off = Sum();
            log.AppendLine($"batching OFF  Σ{rends.Count} renderers: {Fmt(off)}  (valid {rends.Count(r => r.lastStats.valid)})");
            MeshletBatcher.enabled = true; phase = 2; frames = 0; return;
        }
        if (phase == 2 && frames >= 12)
        {
            var leader = rends.First(r => r.batchStatus.StartsWith("그룹 리더"));
            var on = leader.lastStats;
            log.AppendLine($"batching ON   leader '{leader.name}': {Fmt(on)}  status '{leader.batchStatus}'");
            log.AppendLine($"   member[5] shows: {Fmt(rends[5].lastStats)}");
            bool same = on.tested == off.tested && on.frustumCulled == off.frustumCulled && on.coneCulled == off.coneCulled && on.drawn == off.drawn &&
                        on.triangles == off.triangles && on.vertices == off.vertices;
            log.AppendLine($"meshlet stats equal: {same}");
            log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
            log.AppendLine("DONE");
            EditorApplication.update -= tick;
            MeshletBatcher.enabled = batcherWas;
            foreach (var o in temps) if (o) Object.DestroyImmediate(o);
            System.IO.File.WriteAllText(resultPath, log.ToString());
        }
    }
    catch (System.Exception e)
    {
        EditorApplication.update -= tick;
        MeshletBatcher.enabled = batcherWas;
        foreach (var o in temps) if (o) Object.DestroyImmediate(o);
        System.IO.File.WriteAllText(resultPath, log + "\nEXCEPTION " + e);
    }
};
EditorApplication.update += tick;
return "started";
