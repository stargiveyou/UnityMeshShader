// 7번 동적 인스턴스 M7-2: 숨긴 인스턴스가 통계에서 빠지는가 (PLAY mode, run in background — 통계 readback 은 프레임 펜스가 지나야 읽힌다).
// 같은 위치에 두 렌더러: X = 인스턴스 64개 중 16개 숨김 (SetInstancesVisible), Y = 숨기지 않은 48개만 (같은 순서). 통계가 같아야 한다.
// Direct / Indirect 두 단계. 카메라: enabled, depth 100, 화면 일부 rect (batchStats.cs 와 같은 방식). y = 600000.
// Result -> %TEMP%/hms-dynamic/stats_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-dynamic", "stats_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float s = 6f / asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(0f, 600000f, 0f);
var all = new List<Matrix4x4>();
var hiddenSet = new HashSet<int>();
for (int i = 0; i < 64; i++)
{
    all.Add(Matrix4x4.TRS(new Vector3((i % 8 - 3.5f) * 14f, 0f, (i / 8) * 14f), Quaternion.Euler(0f, i * 37f, 0f),
        new Vector3(i % 5 == 0 ? -s : s, s, s)));
    if (i % 4 == 1) hiddenSet.Add(i);
}
var kept = Enumerable.Range(0, 64).Where(i => !hiddenSet.Contains(i)).Select(i => all[i]).ToArray();

MeshletRenderer Make(string n, Matrix4x4[] m)
{
    var go = new GameObject(n) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.renderInSceneView = false; r.collectStats = true; r.motionVectors = MeshletMotionVectorMode.Off;
    r.debugMode = MeshletDebugMode.MeshletId; r.shadowCasting = ShadowCastingMode.Off;
    r.instancing = MeshletInstancingMode.Direct;
    r.SetInstances(m, false);
    go.SetActive(true);
    return r;
}
var X = Make("HMS_DynStats_X", all.ToArray());
var Y = Make("HMS_DynStats_Y", kept);

var camGo = new GameObject("HMS_DynStatsCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.25f, 0.25f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.farClipPlane = 2000f; cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
camGo.transform.position = origin + new Vector3(0f, 70f, -50f);
camGo.transform.LookAt(origin + new Vector3(0f, 0f, 40f)); // 일부 인스턴스는 프러스텀 밖 (인스턴스 컬링도 비교)

string Fmt(MeshletGpuStats t) => $"tested {t.tested} frustum {t.frustumCulled} cone {t.coneCulled} drawn {t.drawn} tris {t.triangles} verts {t.vertices} inst {t.instancesTested}/{t.instancesCulled}";
bool Same(MeshletGpuStats a, MeshletGpuStats b) => a.tested == b.tested && a.frustumCulled == b.frustumCulled && a.coneCulled == b.coneCulled &&
    a.drawn == b.drawn && a.triangles == b.triangles && a.vertices == b.vertices && a.instancesTested == b.instancesTested && a.instancesCulled == b.instancesCulled;

int phase = 0, frames = 0, lastFrame = Time.frameCount;
bool allSame = true;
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
            // 숨김: 범위 API 와 개별 API 를 섞어 쓴다
            for (int i = 0; i < 64; i++)
                if (hiddenSet.Contains(i) && !X.SetInstanceVisible(i, false))
                    throw new System.Exception("SetInstanceVisible failed");
            phase = 1; frames = 0; return;
        }
        if ((phase == 1 || phase == 2) && frames >= 12)
        {
            string mode = phase == 1 ? "Direct  " : "Indirect";
            var a = X.lastStats; var b = Y.lastStats;
            bool same = Same(a, b);
            allSame &= same;
            log.AppendLine($"{mode} X (64, 16 hidden): {Fmt(a)} visibleInstances {X.visibleInstanceCount}/{X.instanceCount} (mirrored {X.mirroredInstanceCount})");
            log.AppendLine($"{mode} Y (48 kept)      : {Fmt(b)} | equal {same} | valid {a.valid}/{b.valid}");
            if (phase == 1)
            {
                X.instancing = MeshletInstancingMode.Indirect;
                Y.instancing = MeshletInstancingMode.Indirect;
                phase = 2; frames = 0; return;
            }
            Finish($"stats equal (hidden == removed): {allSame}\nfails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'\nDONE");
        }
    }
    catch (System.Exception e)
    {
        Finish("EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
