// NativeEventRing (플러그인 이벤트 값을 담는 2,048 칸) 확인 (2026-12-24, EDIT / PLAY mode, script eval 로 실행)
// 1 카운터가 2^31 과 2^32 를 넘는 동안 그려도 화면이 같다 (예전 int 카운터는 2^31 에서 나머지가 음수가 되어 버퍼 앞에 썼다 — 예전 코드로는 돌리지 말 것:
//   카운터 형이 int 면 그리지 않고 FAIL)
// 2 [정보] 카메라 하나가 2,048 칸보다 많이 쓸 때: 따로 그린 화면과 묶어 그린 화면 (칸을 거의 안 씀) 을 견준다. PASS / FAIL 에 넣지 않는다
// 출력 %TEMP%/hms-eventring/result.txt (첫 줄 PASS / FAIL)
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
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-eventring") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
var temps = new List<Object>();
bool pass = true;
const int W = 960, H = 540;
var index = typeof(NativeEventRing).GetField("s_Index", BindingFlags.Static | BindingFlags.NonPublic);
if (index == null || index.FieldType != typeof(uint))
{
    File.WriteAllText(outDir + "result.txt", $"FAIL s_Index is {index?.FieldType} (uint expected) — not rendering");
    return "FAIL s_Index is not uint";
}
uint Index() => (uint)index.GetValue(null);
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
ulong fails0 = MeshShaderNative.failCount;
try
{
    var origin = new Vector3(0f, 5000f, 0f);
    var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Cliff_02_LOD0_Meshlets_LOD.asset");
    var rt = Temp(new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32));
    rt.Create();
    var camGo = Temp(new GameObject("HMS_EventRingCam"));
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.fieldOfView = 60f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var mat = Temp(new Material(Shader.Find("Universal Render Pipeline/Lit")));
    const int n = 28; // 784 개 × (드로우 + 카메라 / 물체 블록) > 2,048
    float spacing = a.localBounds.extents.magnitude * 2.2f, S = n * spacing;
    var rs = new List<MeshletRenderer>();
    for (int i = 0; i < n * n; i++)
    {
        var go = Temp(new GameObject("HMS_EventRing_" + i));
        go.SetActive(false);
        go.transform.position = origin + new Vector3((i % n - n * 0.5f) * spacing, 0f, (i / n - n * 0.5f) * spacing);
        go.transform.rotation = Quaternion.Euler(0f, i * 37f, 0f);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = Enumerable.Repeat(mat, a.submeshCount).ToList(); r.renderInSceneView = false; r.batching = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.shadowCasting = ShadowCastingMode.Off; r.occlusionCulling = false;
        r.SyncSubmeshVisibility();
        rs.Add(r);
    }
    cam.transform.position = origin + new Vector3(0f, 0.5f * S, -0.85f * S); cam.transform.LookAt(origin); cam.farClipPlane = 3f * S;
    Color32[] Shot(int renders)
    {
        for (int i = 0; i < renders; i++) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        var tex = new Texture2D(W, H, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply();
        RenderTexture.active = prev;
        var px = tex.GetPixels32();
        Object.DestroyImmediate(tex);
        return px;
    }
    int Diff(Color32[] x, Color32[] y) => Enumerable.Range(0, x.Length).Count(i => x[i].r != y[i].r || x[i].g != y[i].g || x[i].b != y[i].b);
    int Lit(Color32[] x) => x.Count(p => p.r + p.g + p.b > 0);

    // ---- 1 카운터가 넘칠 때 (렌더러 40 개) ----
    for (int i = 0; i < rs.Count; i++) rs[i].gameObject.SetActive(i % (n + 1) == 0 || i < 12);
    Shot(3);
    uint before = Index();
    var reference = Shot(1);
    uint perCamera = Index() - before;
    log.AppendLine($"slots per camera {perCamera}, lit pixels {Lit(reference)}");
    pass &= perCamera > 0 && Lit(reference) > 1000;
    foreach (uint start in new[] { (uint)int.MaxValue - perCamera / 2, uint.MaxValue - perCamera / 2 })
    {
        index.SetValue(null, start);
        var image = Shot(1);
        int d = Diff(reference, image), d2 = Diff(reference, Shot(3));
        log.AppendLine($"counter {start} -> {Index()}: {d} / {d2} px differ");
        pass &= d == 0 && d2 == 0;
    }

    // ---- 2 카메라 하나가 2,048 칸을 넘을 때 ----
    foreach (var r in rs) { r.gameObject.SetActive(true); r.batching = true; }
    Shot(3);
    before = Index();
    var grouped = Shot(1);
    uint groupedSlots = Index() - before;
    foreach (int count in new[] { 400, 600, 784 })
    {
        for (int i = 0; i < rs.Count; i++) { rs[i].gameObject.SetActive(i < count); rs[i].batching = true; }
        grouped = Shot(3);
        foreach (var r in rs) r.batching = false;
        Shot(2);
        before = Index();
        var separate = Shot(1);
        log.AppendLine($"INFO {count} renderers: separate {Index() - before} slots (grouped {groupedSlots}), {Diff(grouped, separate)} px differ from grouped, lit {Lit(separate)} / {Lit(grouped)}");
    }
}
catch (Exception e)
{
    pass = false;
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}
ulong fails = MeshShaderNative.failCount - fails0;
pass &= fails == 0;
log.AppendLine($"fails +{fails} lastError='{MeshShaderNative.LastError}'");
string result = (pass ? "PASS" : "FAIL") + "\n" + log;
File.WriteAllText(outDir + "result.txt", result);
return result;
