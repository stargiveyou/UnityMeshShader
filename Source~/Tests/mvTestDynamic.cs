// 7번 동적 인스턴스 M7-1 모션 벡터 검증 (PLAY mode): MeshRenderer 100개 (URP 모션 벡터) vs MeshletRenderer 인스턴스 100개 (Indirect),
// 인스턴스는 매 프레임 SetInstanceTransforms (부분 갱신, NativeArray / Span) 로 움직인다 — 전체 / 일부 / 1개 / 거울상으로 뒤집힘 / 숨김 / 멈춤.
// Based on mvTest.cs: Motion vector verification: MeshRenderer (URP motion vectors) vs MeshletRenderer (meshlet motion pass).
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
string resultPath = outDir + "mvtest_dynamic_result.txt";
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
var children = new List<Transform>();

// 인스턴스 상태 (A 자식 MeshRenderer 와 B 인스턴스가 같은 값). 행렬은 TRS 로만 만든다 (거울상도 A 에 그대로)
const int N = 100;
var pos = new Vector3[N];
var rot = new Quaternion[N];
var scl = new Vector3[N];
float baseScale = 0.12f;
for (int i = 0; i < N; i++)
{
    int gx = i % 10, gz = i / 10;
    pos[i] = new Vector3((gx - 4.5f) * R * 0.45f, 0f, (gz - 4.5f) * R * 0.45f);
    rot[i] = Quaternion.Euler(0f, (i * 37) % 360, 0f);
    scl[i] = Vector3.one * baseScale;
}
Matrix4x4 Local(int i) => Matrix4x4.TRS(pos[i], rot[i], scl[i]);

void PlaceChild(int i)
{
    children[i].localPosition = pos[i];
    children[i].localRotation = rot[i];
    children[i].localScale = scl[i];
}

void Prime()
{
    while (children.Count < N)
    {
        var c = new GameObject("HMS_MVD_A" + children.Count) { hideFlags = HideFlags.DontSave };
        c.transform.SetParent(rootA.transform, false);
        c.AddComponent<MeshFilter>().sharedMesh = mesh;
        var rend = c.AddComponent<MeshRenderer>();
        var arr = new Material[mesh.subMeshCount];
        for (int s = 0; s < arr.Length; s++) arr[s] = mat;
        rend.sharedMaterials = arr;
        rend.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
        children.Add(c.transform);
    }
    var all = new Matrix4x4[N];
    for (int i = 0; i < N; i++) { PlaceChild(i); all[i] = Local(i); }
    mr.instancing = MeshletInstancingMode.Indirect;
    mr.SetInstances(all, false);
}

// 부분 갱신: A 자식 + B SetInstanceTransforms (span / NativeArray / 1개)
void Apply(int start, int count, int api)
{
    var m = new Matrix4x4[count];
    for (int k = 0; k < count; k++) { PlaceChild(start + k); m[k] = Local(start + k); }
    bool ok;
    if (api == 1)
    {
        var na = new Unity.Collections.NativeArray<Matrix4x4>(m, Unity.Collections.Allocator.Temp);
        ok = mr.SetInstanceTransforms(start, na);
        na.Dispose();
    }
    else if (api == 2 && count == 1)
        ok = mr.SetInstanceTransform(start, m[0]);
    else
        ok = mr.SetInstanceTransforms(start, m);
    if (!ok) throw new System.Exception($"SetInstanceTransforms failed ({start}, {count}, api {api})");
}

void Move(int start, int count, float t)
{
    for (int i = start; i < start + count; i++)
    {
        pos[i] += new Vector3(R * 0.012f * Mathf.Sin(i * 1.3f + t), R * 0.004f * ((i % 3) - 1), R * 0.01f * Mathf.Cos(i * 0.7f + t));
        rot[i] = rot[i] * Quaternion.Euler(0f, 2f + (i % 5), 0f);
    }
}

void PlaceCameras(Vector3 offset, Quaternion q)
{
    camA.transform.SetPositionAndRotation(LA + offset, q);
    camB.transform.SetPositionAndRotation(LB + offset, q);
}
void PlaceRoots(Vector3 p, Quaternion q)
{
    rootA.transform.SetPositionAndRotation(LA + p, q);
    rootB.transform.SetPositionAndRotation(LB + p, q);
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
    System.IO.File.WriteAllBytes(outDir + "dyn_" + file, t.EncodeToPNG());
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

Quaternion camRot = Quaternion.Euler(32f, 0f, 0f);
Vector3 camOff = new Vector3(0f, R * 3.4f, -R * 5.2f);
float tt = 0f;

// steps: (description, action before render, compare?)
var steps = new List<(string name, System.Action act, bool compare)>
{
    ("prime instanced (full SetInstances)", () => { Prime(); PlaceCameras(camOff, camRot); PlaceRoots(Vector3.zero, Quaternion.identity); }, false),
    ("settle", () => { }, false),
    ("d1 all 100 move (Span)", () => { tt += 1f; Move(0, N, tt); Apply(0, N, 0); }, true),
    ("d2 all 100 move (NativeArray)", () => { tt += 1f; Move(0, N, tt); Apply(0, N, 1); }, true),
    ("d3 30 move (partial 0..29)", () => { tt += 1f; Move(0, 30, tt); Apply(0, 30, 0); }, true),
    ("d4 one moves (#55, SetInstanceTransform)", () => { tt += 1f; Move(55, 1, tt); Apply(55, 1, 2); }, true),
    ("d5 nothing set (stop -> prev reset)", () => { }, true),
    ("d6 #7 #23 flip to mirrored + move", () => {
        tt += 1f; Move(0, N, tt);
        scl[7] = new Vector3(-baseScale, baseScale, baseScale); scl[23] = new Vector3(-baseScale, baseScale, baseScale);
        Apply(0, N, 0); }, true),
    ("d7 #7 flips back + 50..59 move", () => {
        tt += 1f; Move(7, 1, tt); Move(50, 10, tt);
        scl[7] = Vector3.one * baseScale;
        Apply(7, 1, 0); Apply(50, 10, 1); }, true),
    ("d8 hide 40..49 + 0..9 move", () => {
        tt += 1f; Move(0, 10, tt); Apply(0, 10, 0);
        for (int i = 40; i < 50; i++) children[i].gameObject.SetActive(false);
        if (!mr.SetInstancesVisible(40, 10, false)) throw new System.Exception("SetInstancesVisible failed"); }, true),
    ("d9 show 40..49 again (static)", () => {
        for (int i = 40; i < 50; i++) children[i].gameObject.SetActive(true);
        mr.SetInstancesVisible(40, 10, true); }, true),
    ("d10 camera + root + 60..99 move", () => {
        tt += 1f; Move(60, 40, tt); Apply(60, 40, 1);
        PlaceCameras(camOff + new Vector3(R * 0.05f, R * 0.03f, R * 0.04f), camRot * Quaternion.Euler(0.4f, -0.6f, 0f));
        PlaceRoots(new Vector3(R * 0.02f, 0f, -R * 0.03f), Quaternion.Euler(0f, 0.8f, 0f)); }, true),
    ("d11 nothing moves", () => { }, true),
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
            log.AppendLine($"native {MeshShaderNative.dllName} fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}' motionStatus='{mr.motionVectorStatus}' mvFrame={mr.motionVectorFrame} instances {mr.instanceCount} mirrored {mr.mirroredInstanceCount} visible {mr.visibleInstanceCount} upload {MeshShaderNative.instanceUploadStats}");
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
            log.AppendLine($"[f{Time.frameCount}] " + Compare(s.name, $"mv_step{step}.png"));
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
