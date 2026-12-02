// 5번 배칭 변형 (mvTest.cs 에서 생성): 측면 B 의 MeshletRenderer 옆에 같은 설정의 정지한 '파트너' 렌더러를 화면 밖에 두어
// B 가 2개짜리 배칭 그룹의 리더로 그려지게 한다 (케이스 1: 그룹 인스턴스 버퍼 + 멤버별 현재/이전 행렬). 케이스 2 는 인스턴싱이라 혼자 그림.
// Motion vector verification: MeshRenderer (URP motion vectors) vs MeshletRenderer (meshlet motion pass).
// Side A (MeshRenderers) at LA, side B (MeshletRenderer) at LB = LA + 30R along X. Two cameras with the same relative pose.
// An EditorApplication.update state machine advances one step per Time.frameCount (URP / meshlet history are per frame),
// captures each camera's URP motion vector texture (copy pass at AfterRenderingPostProcessing, requests Motion input),
// and compares A vs B on pixels covered by the object in both color images. Results -> mvtest_result.txt, PNGs alongside.
// Everything is DontSave and destroyed at the end. Run once; poll the result file.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Experimental.Rendering;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Collections.Generic;

class MvCapture : ScriptableRenderPass
{
    public Camera camera;
    public RTHandle target;
    public MvCapture()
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
        using (var b = rg.AddUnsafePass<D>("HMS MV Capture", out var d))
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

string outDir = "C:/Users/Husky/AppData/Local/Temp/hms-motionvectors/";
string resultPath = outDir + "mvtest_batch_result.txt";
System.IO.File.Delete(resultPath);
var log = new StringBuilder();

var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
Mesh mesh = asset.sourceMesh;
if (mesh == null)
    return "sourceMesh missing";
float R = asset.localBounds.extents.magnitude;
Vector3 LA = new Vector3(0f, 600000f, 0f);          // far above the scene (Main Camera cannot see)
Vector3 LB = LA + new Vector3(R * 30f, 0f, 0f);
const int W = 640, H = 360;

var temps = new List<Object>();
var mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
mat.SetColor("_BaseColor", new Color(0.8f, 0.8f, 0.8f, 1f));
temps.Add(mat);

Camera MakeCam(string n, out RenderTexture color, out RTHandle mvHandle, out RenderTexture mvRt)
{
    var go = new GameObject(n) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    var cam = go.AddComponent<Camera>();
    cam.enabled = false; // rendered manually
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.nearClipPlane = R * 0.05f;
    cam.farClipPlane = R * 12f;
    cam.fieldOfView = 50f;
    var data = cam.GetUniversalAdditionalCameraData();
    data.antialiasing = AntialiasingMode.None;
    data.renderPostProcessing = false;
    color = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    temps.Add(color);
    cam.targetTexture = color;
    mvRt = new RenderTexture(W, H, 0, GraphicsFormat.R16G16_SFloat) { hideFlags = HideFlags.DontSave };
    mvRt.Create();
    temps.Add(mvRt);
    mvHandle = RTHandles.Alloc(mvRt);
    return cam;
}
var camA = MakeCam("HMS_MV_CamA", out var colorA, out var mvHA, out var mvA);
var camB = MakeCam("HMS_MV_CamB", out var colorB, out var mvHB, out var mvB);
var capA = new MvCapture { camera = camA, target = mvHA };
var capB = new MvCapture { camera = camB, target = mvHB };
System.Action<ScriptableRenderContext, Camera> hook = (ctx, c) =>
{
    var cap = c == camA ? capA : c == camB ? capB : null;
    if (cap != null)
        c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(cap);
};
RenderPipelineManager.beginCameraRendering += hook;

// Side A: root + child MeshRenderers. Side B: MeshletRenderer at the root.
var rootA = new GameObject("HMS_MV_RootA") { hideFlags = HideFlags.DontSave };
temps.Add(rootA);
var rootB = new GameObject("HMS_MV_RootB") { hideFlags = HideFlags.DontSave };
temps.Add(rootB);
var mr = rootB.AddComponent<MeshletRenderer>();
mr.asset = asset;
mr.renderInSceneView = false;
mr.collectStats = false;
mr.debugMode = MeshletDebugMode.Lit;
mr.motionVectors = MeshletMotionVectorMode.Always;
var mats = new List<Material>();
for (int s = 0; s < asset.submeshCount; s++) mats.Add(mat);
mr.materials = mats;
// 배칭 파트너: 같은 설정 (같은 머티리얼 참조), 화면 밖 (카메라 원거리 클립 R*12 보다 멀리), 움직이지 않음
var partnerGo = new GameObject("HMS_MV_BatchPartner") { hideFlags = HideFlags.DontSave };
temps.Add(partnerGo);
partnerGo.SetActive(false);
partnerGo.transform.position = LB + new Vector3(0f, -R * 40f, 0f);
var partner = partnerGo.AddComponent<MeshletRenderer>();
partner.asset = asset;
partner.renderInSceneView = false;
partner.collectStats = false;
partner.debugMode = MeshletDebugMode.Lit;
partner.motionVectors = MeshletMotionVectorMode.Always;
partner.materials = new List<Material>(mats);
partnerGo.SetActive(true);
var children = new List<Transform>();

void SetInstances(Matrix4x4[] locals, MeshletInstancingMode mode, bool keepMotion)
{
    // A: children MeshRenderers
    while (children.Count < locals.Length)
    {
        var c = new GameObject("HMS_MV_A" + children.Count) { hideFlags = HideFlags.DontSave };
        c.transform.SetParent(rootA.transform, false);
        c.AddComponent<MeshFilter>().sharedMesh = mesh;
        var rend = c.AddComponent<MeshRenderer>();
        var arr = new Material[mesh.subMeshCount];
        for (int s = 0; s < arr.Length; s++) arr[s] = mat;
        rend.sharedMaterials = arr;
        rend.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
        children.Add(c.transform);
    }
    for (int i = 0; i < children.Count; i++)
    {
        bool on = i < locals.Length;
        children[i].gameObject.SetActive(on);
        if (!on) continue;
        Matrix4x4 m = locals[i];
        children[i].localPosition = m.GetColumn(3);
        children[i].localRotation = m.rotation;
        children[i].localScale = m.lossyScale;
    }
    // B
    mr.instancing = mode;
    if (mode != MeshletInstancingMode.Off)
        mr.SetInstances(locals, keepMotion);
}

void PlaceCameras(Vector3 offset, Quaternion rot)
{
    camA.transform.SetPositionAndRotation(LA + offset, rot);
    camB.transform.SetPositionAndRotation(LB + offset, rot);
}
void PlaceRoots(Vector3 pos, Quaternion rot)
{
    rootA.transform.SetPositionAndRotation(LA + pos, rot);
    rootB.transform.SetPositionAndRotation(LB + pos, rot);
}

Vector4[] Read(RenderTexture src, TextureFormat fmt, bool isFloat)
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

void SaveMv(Vector4[] a, Vector4[] b, string file, float scalePx)
{
    var t = new Texture2D(W * 2 + 4, H, TextureFormat.RGBA32, false);
    var px = new Color32[(W * 2 + 4) * H];
    for (int y = 0; y < H; y++)
    for (int x = 0; x < W; x++)
    {
        Vector4 va = a[y * W + x], vb = b[y * W + x];
        px[y * (W * 2 + 4) + x] = new Color(0.5f + va.x * W / scalePx, 0.5f + va.y * H / scalePx, 0.5f, 1f);
        px[y * (W * 2 + 4) + W + 4 + x] = new Color(0.5f + vb.x * W / scalePx, 0.5f + vb.y * H / scalePx, 0.5f, 1f);
    }
    t.SetPixels32(px);
    t.Apply();
    System.IO.File.WriteAllBytes(outDir + file, t.EncodeToPNG());
    Object.DestroyImmediate(t);
}

string Compare(string label, string png)
{
    var ca = Read(colorA, TextureFormat.RGBA32, false);
    var cb = Read(colorB, TextureFormat.RGBA32, false);
    var ma = Read(mvA, TextureFormat.RGBAFloat, true);
    var mb = Read(mvB, TextureFormat.RGBAFloat, true);
    int both = 0, onlyA = 0, onlyB = 0, over05 = 0, over01 = 0;
    double sumErr = 0, sumMag = 0, maxErr = 0;
    var errs = new List<double>();
    for (int i = 0; i < ca.Length; i++)
    {
        bool ia = ca[i].x + ca[i].y + ca[i].z > 0.01f, ib = cb[i].x + cb[i].y + cb[i].z > 0.01f;
        if (ia && !ib) onlyA++;
        if (ib && !ia) onlyB++;
        if (!(ia && ib)) continue;
        both++;
        double dx = (ma[i].x - mb[i].x) * W, dy = (ma[i].y - mb[i].y) * H;
        double e = System.Math.Sqrt(dx * dx + dy * dy);
        errs.Add(e);
        sumErr += e;
        if (e > maxErr) maxErr = e;
        if (e > 0.5) over05++;
        if (e > 0.1) over01++;
        double mx = ma[i].x * W, my = ma[i].y * H;
        sumMag += System.Math.Sqrt(mx * mx + my * my);
    }
    errs.Sort();
    double p99 = errs.Count > 0 ? errs[(int)(errs.Count * 0.99)] : 0;
    SaveMv(ma, mb, png, 40f);
    return $"{label,-34} covered {both} (A only {onlyA}, B only {onlyB}) | |MV_A| mean {(both > 0 ? sumMag / both : 0):0.000} px | err mean {(both > 0 ? sumErr / both : 0):0.0000} p99 {p99:0.0000} max {maxErr:0.000} px | >0.1px {over01} >0.5px {over05}";
}

Quaternion camRot0 = Quaternion.Euler(12f, 0f, 0f);
Vector3 camOff0 = new Vector3(0f, R * 0.9f, -R * 3.2f);
var grid = new List<Matrix4x4>();
for (int z = -1; z <= 1; z++)
for (int x = -1; x <= 1; x++)
    grid.Add(Matrix4x4.TRS(new Vector3(x * R * 0.9f, 0f, z * R * 0.9f), Quaternion.Euler(0f, (x + 2) * (z + 3) * 17f, 0f), Vector3.one * 0.4f));

// steps: (description, action before render, compare?)
var steps = new List<(string name, System.Action act, bool compare)>
{
    ("prime single", () => { SetInstances(new[] { Matrix4x4.identity }, MeshletInstancingMode.Off, false); PlaceCameras(camOff0, camRot0); PlaceRoots(Vector3.zero, Quaternion.identity); }, false),
    ("settle", () => { }, false),
    ("1a camera moves (static object)", () => { PlaceCameras(camOff0 + new Vector3(R * 0.06f, R * 0.02f, R * 0.05f), camRot0 * Quaternion.Euler(0.6f, -1.2f, 0f)); }, true),
    ("1b object moves (static camera)", () => { PlaceRoots(new Vector3(-R * 0.05f, R * 0.01f, R * 0.03f), Quaternion.Euler(0f, 2.5f, 0f)); }, true),
    ("1c camera + object move", () => { PlaceCameras(camOff0 + new Vector3(-R * 0.04f, 0f, R * 0.08f), camRot0 * Quaternion.Euler(-0.4f, 0.8f, 0f)); PlaceRoots(new Vector3(R * 0.02f, 0f, R * 0.06f), Quaternion.Euler(0f, -1.5f, 0f)); }, true),
    ("1d nothing moves", () => { }, true),
    ("prime instanced", () => { SetInstances(grid.ToArray(), MeshletInstancingMode.Indirect, false); PlaceCameras(camOff0 + new Vector3(0, R * 0.6f, -R * 0.8f), camRot0 * Quaternion.Euler(10f, 0, 0)); PlaceRoots(Vector3.zero, Quaternion.identity); }, false),
    ("settle", () => { }, false),
    ("2a inst: camera + root move", () => { PlaceCameras(camOff0 + new Vector3(R * 0.05f, R * 0.62f, -R * 0.75f), camRot0 * Quaternion.Euler(10.5f, -0.8f, 0)); PlaceRoots(new Vector3(R * 0.03f, 0f, -R * 0.02f), Quaternion.Euler(0f, 1.5f, 0f)); }, true),
    ("2b inst: per-instance move", () => {
        var moved = new Matrix4x4[grid.Count];
        for (int i = 0; i < grid.Count; i++)
            moved[i] = Matrix4x4.TRS((Vector3)grid[i].GetColumn(3) + new Vector3(0.03f * R * (i % 3 - 1), 0.02f * R * (i % 2), 0.025f * R), grid[i].rotation * Quaternion.Euler(0, 3f * (i - 4), 0), Vector3.one * 0.4f);
        SetInstances(moved, MeshletInstancingMode.Indirect, true); }, true),
    ("2c inst: nothing moves (prev reset)", () => { }, true),
};

int step = 0, lastFrame = Time.frameCount, waitFrames = 0;
EditorApplication.CallbackFunction tick = null;
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame)
            return;
        lastFrame = Time.frameCount;
        if (step >= steps.Count)
        {
            EditorApplication.update -= tick;
            RenderPipelineManager.beginCameraRendering -= hook;
            log.AppendLine($"batch: B '{mr.batchStatus}' partner '{partner.batchStatus}'");
            log.AppendLine($"native {MeshShaderNative.dllName} fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}' motionStatus='{mr.motionVectorStatus}' mvFrame={mr.motionVectorFrame}");
            mvHA.Release(); mvHB.Release();
            foreach (var o in temps) if (o) Object.DestroyImmediate(o);
            foreach (var c in children) if (c) Object.DestroyImmediate(c.gameObject);
            log.AppendLine("DONE");
            System.IO.File.WriteAllText(resultPath, log.ToString());
            return;
        }
        var s = steps[step];
        s.act();
        camA.Render();
        camB.Render();
        if (s.compare)
            log.AppendLine($"[f{Time.frameCount}] " + Compare(s.name, $"mvb_step{step}.png") + $" | B: {mr.batchStatus}");
        else
            log.AppendLine($"[f{Time.frameCount}] {s.name}");
        System.IO.File.WriteAllText(resultPath, log.ToString());
        step++;
    }
    catch (System.Exception e)
    {
        EditorApplication.update -= tick;
        RenderPipelineManager.beginCameraRendering -= hook;
        foreach (var o in temps) if (o) Object.DestroyImmediate(o);
        foreach (var c in children) if (c) Object.DestroyImmediate(c.gameObject);
        log.AppendLine("EXCEPTION " + e);
        log.AppendLine("DONE");
        System.IO.File.WriteAllText(resultPath, log.ToString());
    }
};
EditorApplication.update += tick;
return $"started: R={R:0.0}, mesh={mesh.name} ({mesh.subMeshCount} submeshes), frame {Time.frameCount}";
