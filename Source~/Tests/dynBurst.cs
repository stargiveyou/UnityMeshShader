// 7번 동적 인스턴스 M7-1: Burst 잡으로 1만 인스턴스를 매 프레임 움직이는 비용 (PLAY mode, run in background).
// MeshletInstanceWaveSample (Samples/) 100 x 100 Gate 인스턴스 (Indirect, Lit, 틴트, 1/7 숨김) 를 y = 600000 에 두고
// depth 100 카메라(화면 일부)가 내려다본다. 60 프레임 동안 sample.lastJobMs / lastSetMs, 업로드 바이트/프레임, 플러그인 실패 수.
// Result -> %TEMP%/hms-dynamic/burst_result.txt
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using HuskyLibs.Rendering.MeshShader.Samples;
using System.Text;
using System.Linq;
using System.Collections.Generic;

string resultPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-dynamic", "burst_result.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultPath));
System.IO.File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";
var log = new StringBuilder();
var temps = new List<Object>();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
float s = 6f / asset.localBounds.extents.magnitude;
Vector3 origin = new Vector3(0f, 600000f, 0f);

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
    {
        if (mf.sharedMesh != mesh) continue;
        var rend = mf.GetComponent<MeshRenderer>();
        if (rend != null) list.AddRange(rend.sharedMaterials);
        break;
    }
    return list;
}

var go = new GameObject("HMS_DynBurst") { hideFlags = HideFlags.DontSave };
temps.Add(go);
go.SetActive(false);
go.transform.position = origin;
var r = go.AddComponent<MeshletRenderer>();
r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = false;
r.debugMode = MeshletDebugMode.Lit; r.shadowCasting = ShadowCastingMode.Off; r.motionVectors = MeshletMotionVectorMode.Always;
r.instancing = MeshletInstancingMode.Indirect;
var wave = go.AddComponent<MeshletInstanceWaveSample>();
wave.grid = new Vector2Int(100, 100); wave.spacing = 14f; wave.instanceScale = s; wave.hideEvery = 7;
go.SetActive(true);

var camGo = new GameObject("HMS_DynBurstCam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.depth = 100; cam.rect = new Rect(0f, 0f, 0.4f, 0.4f); cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
cam.farClipPlane = 3000f; cam.fieldOfView = 60f;
camGo.AddComponent<UniversalAdditionalCameraData>().renderPostProcessing = false;
camGo.transform.SetPositionAndRotation(origin + new Vector3(0f, 260f, -760f), Quaternion.Euler(35f, 0f, 0f));

var jobMs = new List<double>();
var setMs = new List<double>();
int frames = 0, lastFrame = Time.frameCount;
ulong bytes0 = 0, uploads0 = 0;
ulong fails0 = MeshShaderNative.failCount;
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
        if (frames == 10)
            (bytes0, uploads0) = MeshShaderNative.instanceUploadStats;
        if (frames > 10)
        {
            jobMs.Add(wave.lastJobMs);
            setMs.Add(wave.lastSetMs);
        }
        if (frames == 70)
        {
            var (bytes1, uploads1) = MeshShaderNative.instanceUploadStats;
            double Med(List<double> l) { var v = l.OrderBy(x => x).ToList(); return v[v.Count / 2]; }
            log.AppendLine($"burst enabled {Unity.Burst.BurstCompiler.IsEnabled}, instances {r.instanceCount} (visible {r.visibleInstanceCount}, mirrored {r.mirroredInstanceCount}), mode {r.effectiveInstancing}");
            log.AppendLine($"job (schedule+complete) median {Med(jobMs):0.000} ms, SetInstanceTransforms median {Med(setMs):0.000} ms (60 frames)");
            log.AppendLine($"upload {(bytes1 - bytes0) / 60.0 / 1024.0:0.0} KB/frame, {(uploads1 - uploads0) / 60.0:0.00} uploads/frame (cameras rendering it per frame)");
            log.AppendLine($"motion '{r.motionVectorStatus}' fails {MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
            Finish("DONE");
        }
    }
    catch (System.Exception e)
    {
        Finish("EXCEPTION " + e + "\nDONE");
    }
};
EditorApplication.update += tick;
return "started";
