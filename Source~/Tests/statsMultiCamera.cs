// Stats readback with many draws per frame (P0 fix: one readback record per frame fence instead of per draw).
// Play mode. One MeshletRenderer (collectStats) far above the scene, 6 enabled Game cameras (depth 100..105) render it every
// frame -> 6 stats copies per frame (old plugin kept only the last 4 copies, all from the newest unfinished frame -> no update).
// An EditorApplication.update hook samples lastStats for kFrames frames, then cleans up and writes the result file.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;
using System.IO;

string resultPath = "C:/Users/Husky/AppData/Local/Temp/hms-regression/statsMulti_result.txt";
Directory.CreateDirectory("C:/Users/Husky/AppData/Local/Temp/hms-regression/");
File.Delete(resultPath);
if (!EditorApplication.isPlaying)
    return "needs Play mode";

const int kCams = 6, kFrames = 120;
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
float R = asset.localBounds.extents.magnitude;
Vector3 pos = new Vector3(0f, 600000f, 0f);
var temps = new List<Object>();
var go = new GameObject("HMS_StatsMulti") { hideFlags = HideFlags.DontSave };
temps.Add(go);
go.SetActive(false);
go.transform.position = pos;
var r = go.AddComponent<MeshletRenderer>();
r.asset = asset;
r.collectStats = true;
r.renderInSceneView = false;
r.motionVectors = MeshletMotionVectorMode.Off;
r.debugMode = MeshletDebugMode.MeshletId;
go.SetActive(true);
for (int i = 0; i < kCams; ++i)
{
    var rt = new RenderTexture(256, 256, 24) { hideFlags = HideFlags.DontSave };
    temps.Add(rt);
    var cg = new GameObject("HMS_StatsCam" + i) { hideFlags = HideFlags.DontSave };
    temps.Add(cg);
    var cam = cg.AddComponent<Camera>();
    cam.depth = 100 + i;
    cam.targetTexture = rt;
    cam.nearClipPlane = R * 0.01f;
    cam.farClipPlane = R * 100f;
    cam.fieldOfView = 40f;
    var acd = cg.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    // every camera sees the whole tree (same stats per camera)
    cg.transform.position = pos + asset.localBounds.center + new Vector3(Mathf.Sin(i) * R * 3f, R * 0.5f, -Mathf.Cos(i) * R * 3f);
    cg.transform.LookAt(pos + asset.localBounds.center);
}

int startFrame = Time.frameCount, updates = 0, lastSeen = -1, samples = 0, maxGap = 0, lastUpdateFrame = -1;
uint drawnMin = uint.MaxValue, drawnMax = 0, tested = 0;
var zeroFrames = new List<int>(); var firstUpdates = new List<string>();
EditorApplication.CallbackFunction hook = null;
hook = () =>
{
    if (r == null) { EditorApplication.update -= hook; return; }
    var s = r.lastStats;
    ++samples;
    if (s.valid && s.frame != lastSeen)
    {
        if (lastUpdateFrame >= 0) maxGap = Mathf.Max(maxGap, s.frame - lastUpdateFrame);
        lastUpdateFrame = s.frame;
        lastSeen = s.frame;
        ++updates;
        drawnMin = System.Math.Min(drawnMin, s.drawn);
        drawnMax = System.Math.Max(drawnMax, s.drawn);
        tested = s.tested;
        if (s.drawn == 0) zeroFrames.Add(s.frame - startFrame);
        if (firstUpdates.Count < 6) firstUpdates.Add($"f{s.frame - startFrame}:t{s.tested}/d{s.drawn}");
    }
    if (Time.frameCount - startFrame < kFrames || !EditorApplication.isPlaying)
    {
        if (EditorApplication.isPlaying) return;
    }
    EditorApplication.update -= hook;
    var sb = new StringBuilder();
    int frames = Time.frameCount - startFrame;
    sb.AppendLine($"cameras={kCams} (+Main) frames={frames} samples={samples} statsUpdates={updates} maxGapFrames={maxGap}");
    sb.AppendLine($"asset meshlets={asset.meshletCount} lastTested={tested} drawn min={drawnMin} max={drawnMax}");
    sb.AppendLine($"zeroDrawnUpdates={zeroFrames.Count} at relFrames [{string.Join(",", zeroFrames)}] first: {string.Join(" ", firstUpdates)}");
    sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]); // cameras before their RTs
    File.WriteAllText(resultPath, sb.ToString());
};
EditorApplication.update += hook;
return $"started at frame {startFrame}; poll {resultPath}";
