// LOD 크로스페이드 (2026-12-01) 모션 벡터 패스 검사 (unity script eval, EDIT mode, EditorApplication.update 상태 기계 — mvTest 와 같은 방식).
// 물체만 움직이고 카메라는 그대로 → 모션 벡터가 0 이 아닌 픽셀 = meshlet 모션 벡터 패스가 쓴 픽셀. 색 그림 (MeshletId, 검정 배경) 의 물체 픽셀과
//   missing = 물체인데 모션 벡터 0, leak = 배경인데 모션 벡터가 있음 (색 패스에서 디더로 버린 레벨의 면이 모션 벡터 패스에서 그려지면 생긴다)
// 을 센다. LOD Gate (반지름 6 m), 크로스페이드 끔 / 폭 1, 거리 2 / 4 / 8 R. 결과 %TEMP%/hms-lodfade/mvtest.txt (끝에 DONE)
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.IO;
using System.Collections.Generic;

class FadeMvCapture : ScriptableRenderPass
{
    public RTHandle target;
    public FadeMvCapture()
    {
        renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing;
        ConfigureInput(ScriptableRenderPassInput.Motion);
    }
    class D { public TextureHandle src, dst; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.motionVectorColor.IsValid() || target == null)
            return;
        TextureHandle dst = rg.ImportTexture(target);
        using (var b = rg.AddUnsafePass<D>("HMS Fade MV Capture", out var d))
        {
            d.src = res.motionVectorColor;
            d.dst = dst;
            b.UseTexture(d.src, AccessFlags.Read);
            b.UseTexture(d.dst, AccessFlags.Write);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
                CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd).CopyTexture(data.src, data.dst));
        }
    }
}

string root = Path.Combine(Path.GetTempPath(), "hms-lodfade") + "/";
Directory.CreateDirectory(root);
string resultPath = root + "mvtest.txt";
File.Delete(resultPath);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName}");
const int W = 640, H = 360;
const float RW = 6f;
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
float s = RW / asset.localBounds.extents.magnitude;
Vector3 O = new Vector3(4000f, 300f, 4000f);
var temps = new List<Object>();

var camGo = new GameObject("HMS_FadeMv_Cam") { hideFlags = HideFlags.DontSave };
temps.Add(camGo);
var cam = camGo.AddComponent<Camera>();
cam.enabled = false; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black; cam.fieldOfView = 50f;
var acd = cam.GetUniversalAdditionalCameraData();
acd.antialiasing = AntialiasingMode.None; acd.renderPostProcessing = false; acd.renderShadows = false;
var color = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
temps.Add(color);
cam.targetTexture = color;
var mvRt = new RenderTexture(W, H, 0, GraphicsFormat.R16G16_SFloat) { hideFlags = HideFlags.DontSave };
mvRt.Create();
temps.Add(mvRt);
var mvHandle = RTHandles.Alloc(mvRt);
var cap = new FadeMvCapture { target = mvHandle };
System.Action<ScriptableRenderContext, Camera> hook = (ctx, c) => { if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(cap); };
RenderPipelineManager.beginCameraRendering += hook;

var go = new GameObject("HMS_FadeMv_Gate") { hideFlags = HideFlags.DontSave };
temps.Add(go);
go.SetActive(false);
go.transform.localScale = Vector3.one * s;
var mr = go.AddComponent<MeshletRenderer>();
mr.asset = asset; mr.materials = new List<Material>();
mr.renderInSceneView = false; mr.collectStats = false; mr.batching = false;
mr.shadowCasting = ShadowCastingMode.Off; mr.shadowProxyCaster = false;
mr.debugMode = MeshletDebugMode.MeshletId; mr.motionVectors = MeshletMotionVectorMode.Always;
mr.lodMode = MeshletLodMode.Auto; mr.lodPixelError = 1f; mr.lodCrossFadeWidth = 1f;
mr.SyncSubmeshVisibility();
go.transform.position = O;
go.SetActive(true);
Vector3 center0 = O + asset.localBounds.center * s;
Vector3 dir = new Vector3(0.6f, 0.35f, -1f).normalized;

Vector4[] Read(RenderTexture src, bool isFloat)
{
    var tmp = RenderTexture.GetTemporary(W, H, 0, isFloat ? RenderTextureFormat.ARGBFloat : RenderTextureFormat.ARGB32);
    Graphics.Blit(src, tmp);
    var prev = RenderTexture.active;
    RenderTexture.active = tmp;
    var t = new Texture2D(W, H, isFloat ? TextureFormat.RGBAFloat : TextureFormat.RGBA32, false);
    t.ReadPixels(new Rect(0, 0, W, H), 0, 0);
    t.Apply();
    RenderTexture.active = prev;
    RenderTexture.ReleaseTemporary(tmp);
    var c = t.GetPixels();
    Object.DestroyImmediate(t);
    var v = new Vector4[c.Length];
    for (int i = 0; i < c.Length; i++) v[i] = new Vector4(c[i].r, c[i].g, c[i].b, c[i].a);
    return v;
}
string Check(string label)
{
    var c = Read(color, false);
    var m = Read(mvRt, true);
    int obj = 0, missing = 0, leak = 0;
    for (int i = 0; i < c.Length; i++)
    {
        bool isObj = c[i].x + c[i].y + c[i].z > 0.001f;
        bool hasMv = Mathf.Abs(m[i].x) > 1e-7f || Mathf.Abs(m[i].y) > 1e-7f;
        if (isObj) { obj++; if (!hasMv) missing++; }
        else if (hasMv) leak++;
    }
    return $"{label,-28} object {obj,6} px | missing MV {missing} | leaked MV {leak}";
}

// 단계: (이름, 동작, 검사?) — 거리 × 크로스페이드 (끔 / 켬), 각각 prime → settle → 물체 이동
var steps = new List<(string name, System.Action act, bool check)>();
foreach (float k in new[] { 2f, 4f, 8f })
    foreach (bool fade in new[] { false, true })
    {
        float kk = k; bool ff = fade;
        steps.Add(($"prime d{kk}R fade={ff}", () =>
        {
            mr.lodCrossFade = ff;
            go.transform.position = O;
            cam.transform.position = center0 + dir * RW * kk;
            cam.transform.LookAt(center0);
            cam.nearClipPlane = 0.1f; cam.farClipPlane = RW * kk * 4f + 50f;
        }, false));
        steps.Add(("settle", () => { }, false));
        steps.Add(($"d{kk}R fade={(ff ? "1" : "off")} move", () => { go.transform.position = O + new Vector3(0.04f, 0.02f, 0.03f) * RW; }, true));
    }

int step = 0, lastFrame = Time.frameCount;
EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    RenderPipelineManager.beginCameraRendering -= hook;
    log.AppendLine(extra);
    log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}' motionStatus='{mr.motionVectorStatus}'");
    mvHandle.Release();
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i]) Object.DestroyImmediate(temps[i]);
    log.AppendLine("DONE");
    File.WriteAllText(resultPath, log.ToString());
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame)
            return;
        lastFrame = Time.frameCount;
        if (step >= steps.Count) { Finish(""); return; }
        var st = steps[step];
        st.act();
        cam.Render();
        log.AppendLine($"[f{Time.frameCount}] " + (st.check ? Check(st.name) : st.name));
        File.WriteAllText(resultPath, log.ToString());
        step++;
    }
    catch (System.Exception e) { Finish("EXCEPTION " + e); }
};
EditorApplication.update += tick;
return $"started, frame {Time.frameCount}";
