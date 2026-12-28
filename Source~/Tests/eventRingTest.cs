// NativeEventRing (플러그인 이벤트 값을 담는 칸) 확인 (2026-12-24, EDIT / PLAY mode, script eval 로 실행)
// 카메라 하나가 2,048 칸보다 많이 쓸 때 (묶지 않은 렌더러 784 개) 따로 그린 화면이 묶어 그린 화면 (칸을 거의 안 씀) 과 같은가,
// 되풀이해서 그려도 같은가, 잡아 둔 칸이 계속 늘지 않는가. 2026-12-24 전의 코드 (2,048 칸 고정) 로 돌리면 에디터가 죽는다.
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
using System.Collections.Generic;
using Object = UnityEngine.Object;

string outDir = Path.Combine(Path.GetTempPath(), "hms-eventring") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
var temps = new List<Object>();
bool pass = true;
const int W = 960, H = 540;
T Temp<T>(T o) where T : Object { o.hideFlags = HideFlags.DontSave; temps.Add(o); return o; }
ulong fails0 = MeshShaderNative.failCount;
bool mergeWas = MeshletPasses.merge;
try
{
    MeshletPasses.merge = false; // 렌더러들의 패스를 합치면 카메라 하나가 1,574 칸만 써서 확인하려는 경우에 닿지 않는다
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
        for (int i = 0; i < renders; i++)
        {
            cam.Render();
            if (i % 2 == 1) AsyncGPUReadback.Request(rt).WaitForCompletion(); // 플러그인의 드로우 칸 (4,096) 은 GPU 가 끝낸 뒤에만 다시 쓴다
        }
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

    foreach (int count in new[] { 40, 400, 600, 784 })
    {
        for (int i = 0; i < rs.Count; i++) { rs[i].gameObject.SetActive(i < count); rs[i].batching = true; }
        var grouped = Shot(3);
        foreach (var r in rs) r.batching = false;
        Shot(2);
        ulong before = NativeEventRing.allocated;
        var separate = Shot(1);
        ulong slots = NativeEventRing.allocated - before;
        int capacity = NativeEventRing.capacity, d = Diff(grouped, separate), again = Diff(separate, Shot(30));
        log.AppendLine($"{count} renderers: {slots} slots per camera, {d} px differ from grouped, {again} px differ after 30 more renders, " +
                       $"lit {Lit(separate)} / {Lit(grouped)}, ring {capacity} -> {NativeEventRing.capacity} slots");
        pass &= d == 0 && again == 0 && Lit(separate) > 1000 && slots >= (ulong)count && (count < n * n || slots > 2048);
        // 렌더 스레드가 카메라 몇 개를 늦게 읽어도 되는 만큼만 잡아야 한다 (늦는 정도는 정해져 있지 않아 넉넉히 카메라 16 개)
        pass &= (ulong)NativeEventRing.capacity <= Math.Max(2048ul, 16ul * slots + 2048ul);
    }
}
catch (Exception e)
{
    pass = false;
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    MeshletPasses.merge = mergeWas;
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
}
ulong fails = MeshShaderNative.failCount - fails0;
pass &= fails == 0;
log.AppendLine($"fails +{fails} lastError='{MeshShaderNative.LastError}'");
string result = (pass ? "PASS" : "FAIL") + "\n" + log;
File.WriteAllText(outDir + "result.txt", result);
return result;
