// DLSS ghosting test for meshlet motion vectors (run with `unity command "script eval" --file ...` while in PLAY mode
// in Assets/Scenes/NewRenderFeature/Meshlet.unity — its Main Camera DLSSTestController swaps in DLSSTest_URP with DLSS).
//
// Three sides far above the scene (Main Camera cannot see them), each with a checker-textured Gate, a checker ground plane,
// a DLSS camera (post-processing on → asset's temporal upscaler) and a ground-truth camera (post-processing off → native, no AA):
//   A = MeshRenderer gate (URP motion vectors, reference)    B = MeshletRenderer, motionVectors Auto    C = MeshletRenderer, Off
// Scenarios: "object" (gate moves + rotates, cameras static; slow 3.4 / fast 14 px/frame) and "camera" (cameras pan, gate static),
// on the Unity DLSS and UnityRHI DLSS backends (DLSSTestController.ApplyMode(Quality, backend); the controller is enabled for the
// test if the scene has it disabled). The last motion frame is captured and compared with a 4x4 supersampled native render of the
// same frame (anti-aliased ground truth, no temporal history): PSNR inside the gate region per side, B vs C directly, error images,
// plus a cameraDepthTexture check (B/C depth vs A depth — does the depth copy the upscaler may read contain the meshlets).
// Note: DLSSTest_URP uses the GPU Resident Drawer, so side A (MeshRenderer) can lag one frame behind the manual Render() calls
// when it moves — compare B (Auto) with C (Off), which differ only in motion vectors.
// Result 2026-11-25: B closer to the SSAA ground truth than C in all 5 runs (+0.27..+0.49 dB), both backends.
// Results -> Captures/2026-11-25_dlss-motion-vectors/result.txt (+ PNGs). Everything is DontSave and destroyed at the end.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using HuskyWork.DLSS;
using System.Text;
using System.Collections.Generic;

class DepthCapture : ScriptableRenderPass
{
    public RenderTexture target; // created lazily at the depth texture's size
    public DepthCapture() { renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing; }
    class D { public TextureHandle src; public DepthCapture owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.cameraDepthTexture.IsValid())
            return;
        using (var b = rg.AddUnsafePass<D>("HMS Depth Capture", out var d))
        {
            d.src = res.cameraDepthTexture;
            d.owner = this;
            b.UseTexture(d.src, AccessFlags.Read);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                RTHandle h = data.src;
                if (h == null || h.rt == null) return;
                var o = data.owner;
                if (o.target == null || o.target.width != h.rt.width || o.target.height != h.rt.height)
                {
                    if (o.target != null) o.target.Release();
                    o.target = new RenderTexture(h.rt.width, h.rt.height, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.DontSave };
                    o.target.Create();
                }
                CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd).Blit(h, o.target);
            });
        }
    }
}

string outDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/2026-11-25_dlss-motion-vectors/";
System.IO.Directory.CreateDirectory(outDir);
string resultPath = outDir + "result.txt";
System.IO.File.Delete(resultPath);
var log = new StringBuilder();

var controller = Object.FindFirstObjectByType<DLSSTestController>(FindObjectsInactive.Include);
if (!EditorApplication.isPlaying || controller == null)
    return "run in Play mode in Meshlet.unity (needs DLSSTestController)";
// The controller may be disabled in the scene: enable it for the test only (Play-mode change; OnDisable restores the asset)
bool controllerWasEnabled = controller.enabled;
if (!controller.enabled)
    controller.enabled = true;
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
Mesh mesh = asset.sourceMesh;
var checker = AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/_HuskyWork/DLSS/TestScene/DLSSTest_Checker.png");
float R = asset.localBounds.extents.magnitude;
const int W = 1280, H = 720;
var temps = new List<Object>();

var mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
mat.SetTexture("_BaseMap", checker);
mat.SetTextureScale("_BaseMap", new Vector2(8f, 8f));
mat.SetColor("_BaseColor", Color.white);
temps.Add(mat);
var groundMat = new Material(mat) { hideFlags = HideFlags.DontSave };
groundMat.SetTextureScale("_BaseMap", new Vector2(40f, 40f));
groundMat.SetColor("_BaseColor", new Color(0.35f, 0.45f, 0.6f, 1f));
temps.Add(groundMat);

string[] names = { "A_MeshRenderer", "B_MeshletAuto", "C_MeshletOff" };
var basePos = new Vector3[3];
var gates = new Transform[3];
var meshlets = new MeshletRenderer[3];
var dlssCams = new Camera[3];
var gtCams = new Camera[3];
var dlssRT = new RenderTexture[3];
var gtRT = new RenderTexture[3];
var depthCaps = new DepthCapture[3];

Camera MakeCam(string n, bool dlss, out RenderTexture rt)
{
    var go = new GameObject(n) { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    var cam = go.AddComponent<Camera>();
    cam.enabled = false;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = new Color(0.05f, 0.05f, 0.07f, 1f);
    cam.nearClipPlane = R * 0.05f;
    cam.farClipPlane = R * 20f;
    cam.fieldOfView = 40f;
    cam.allowMSAA = false;
    cam.allowDynamicResolution = false;
    var data = cam.GetUniversalAdditionalCameraData();
    data.antialiasing = AntialiasingMode.None; // DLSS replaces TAA (DLSSTestController convention)
    data.renderPostProcessing = dlss;          // post-processing on = temporal upscaler; off = native ground truth
    rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Add(rt);
    cam.targetTexture = rt;
    return cam;
}

for (int s = 0; s < 3; s++)
{
    basePos[s] = new Vector3(R * 40f * s, 500000f, 0f);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    ground.transform.position = basePos[s] + Vector3.down * 2f;
    ground.transform.localScale = Vector3.one * R * 0.8f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    temps.Add(ground);

    var g = new GameObject("HMS_DLSS_Gate_" + names[s]) { hideFlags = HideFlags.DontSave };
    temps.Add(g);
    g.transform.position = basePos[s];
    gates[s] = g.transform;
    if (s == 0)
    {
        g.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = g.AddComponent<MeshRenderer>();
        var arr = new Material[mesh.subMeshCount];
        for (int k = 0; k < arr.Length; k++) arr[k] = mat;
        mr.sharedMaterials = arr;
        mr.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
    }
    else
    {
        var m = g.AddComponent<MeshletRenderer>();
        m.asset = asset;
        m.renderInSceneView = false;
        m.collectStats = false;
        m.debugMode = MeshletDebugMode.Lit;
        m.motionVectors = s == 1 ? MeshletMotionVectorMode.Auto : MeshletMotionVectorMode.Off;
        var list = new List<Material>();
        for (int k = 0; k < asset.submeshCount; k++) list.Add(mat);
        m.materials = list;
        meshlets[s] = m;
    }
    dlssCams[s] = MakeCam("HMS_DLSS_Cam_" + names[s], true, out dlssRT[s]);
    gtCams[s] = MakeCam("HMS_GT_Cam_" + names[s], false, out gtRT[s]);
    depthCaps[s] = new DepthCapture();
}

System.Action<ScriptableRenderContext, Camera> hook = (ctx, c) =>
{
    for (int s = 0; s < 3; s++)
        if (c == dlssCams[s])
            c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(depthCaps[s]);
};
RenderPipelineManager.beginCameraRendering += hook;

Vector3 camOffset = new Vector3(0f, R * 0.7f, -R * 3.4f);
Quaternion camRot = Quaternion.Euler(10f, 0f, 0f);
void Place(float camPan, float objMove, float objYaw)
{
    for (int s = 0; s < 3; s++)
    {
        var p = basePos[s] + camOffset + new Vector3(camPan, 0f, 0f);
        dlssCams[s].transform.SetPositionAndRotation(p, camRot);
        gtCams[s].transform.SetPositionAndRotation(p, camRot);
        gates[s].SetPositionAndRotation(basePos[s] + new Vector3(objMove, 0f, 0f), Quaternion.Euler(0f, objYaw, 0f));
    }
}

Color[] Read(RenderTexture rt)
{
    var prev = RenderTexture.active;
    RenderTexture.active = rt;
    var t = new Texture2D(rt.width, rt.height, rt.format == RenderTextureFormat.RFloat ? TextureFormat.RFloat : TextureFormat.RGBA32, false);
    t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
    t.Apply();
    RenderTexture.active = prev;
    var px = t.GetPixels();
    Object.DestroyImmediate(t);
    return px;
}

// object mask from ground truth: pixels whose GT color differs from a GT render without the gate is not available,
// so use the gate's projected bounds (dilated) as the analysis region.
RectInt Region(Camera cam, Transform gate)
{
    var b = new Bounds(gate.TransformPoint(asset.localBounds.center), Vector3.zero);
    Vector3 e = asset.localBounds.extents;
    for (int i = 0; i < 8; i++)
        b.Encapsulate(gate.TransformPoint(asset.localBounds.center + Vector3.Scale(e, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, ((i & 4) >> 1) - 1))));
    Vector2 min = new Vector2(float.MaxValue, float.MaxValue), max = new Vector2(float.MinValue, float.MinValue);
    for (int i = 0; i < 8; i++)
    {
        Vector3 c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, ((i & 4) >> 1) - 1));
        Vector3 sp = cam.WorldToScreenPoint(c);
        min = Vector2.Min(min, sp);
        max = Vector2.Max(max, sp);
    }
    int pad = 24;
    int x0 = Mathf.Clamp((int)min.x - pad, 0, W - 1), y0 = Mathf.Clamp((int)min.y - pad, 0, H - 1);
    int x1 = Mathf.Clamp((int)max.x + pad, 0, W - 1), y1 = Mathf.Clamp((int)max.y + pad, 0, H - 1);
    return new RectInt(x0, y0, x1 - x0, y1 - y0);
}

string Psnr(Color[] a, Color[] b, RectInt r)
{
    double se = 0;
    int n = 0;
    for (int y = r.yMin; y < r.yMax; y++)
    for (int x = r.xMin; x < r.xMax; x++)
    {
        int i = y * W + x;
        double dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        n += 3;
    }
    double mse = se / System.Math.Max(1, n);
    return mse <= 1e-12 ? "inf" : (10 * System.Math.Log10(1.0 / mse)).ToString("0.00");
}

void SaveStrip(string file, Color[][] imgs)
{
    int cols = imgs.Length;
    var t = new Texture2D(W * cols / 2, H / 2, TextureFormat.RGBA32, false);
    var px = new Color[(W * cols / 2) * (H / 2)];
    for (int c = 0; c < cols; c++)
    for (int y = 0; y < H / 2; y++)
    for (int x = 0; x < W / 2; x++)
        px[y * (W * cols / 2) + c * (W / 2) + x] = imgs[c][(y * 2) * W + x * 2];
    t.SetPixels(px);
    t.Apply();
    System.IO.File.WriteAllBytes(outDir + file, t.EncodeToPNG());
    Object.DestroyImmediate(t);
}

string DepthCheck()
{
    var da = depthCaps[0].target; var db = depthCaps[1].target; var dc = depthCaps[2].target;
    if (da == null || db == null || dc == null) return "depth: not captured";
    var pa = Read(da); var pb = Read(db); var pc = Read(dc);
    int n = Mathf.Min(pa.Length, Mathf.Min(pb.Length, pc.Length));
    int geomA = 0, missB = 0, missC = 0;
    for (int i = 0; i < n; i++)
    {
        float a = pa[i].r;
        bool aGeom = a > 1e-7f;
        if (!aGeom) continue;
        geomA++;
        if (Mathf.Abs(pb[i].r - a) > 1e-3f * Mathf.Max(1e-4f, a)) missB++;
        if (Mathf.Abs(pc[i].r - a) > 1e-3f * Mathf.Max(1e-4f, a)) missC++;
    }
    return $"cameraDepthTexture {da.width}x{da.height}: geometry px A {geomA}, depth differs from A: B {missB} ({missB * 100.0 / Mathf.Max(1, geomA):0.0}%), C {missC} ({missC * 100.0 / Mathf.Max(1, geomA):0.0}%)";
}

// ---- schedule: per run: warm-up 20 frames at the start pose, motion frames, capture the last motion frame ----
// Ground truth = the same frame rendered natively at 4x4 supersampling (5120x2880, post-processing off) and box-downsampled:
// an anti-aliased "correct" image without temporal history. DLSS output closer to it = better.
var runs = new List<(DLSSBackend backend, string scenario, bool fast)>
{
    (DLSSBackend.Unity, "object", false), (DLSSBackend.Unity, "object", true), (DLSSBackend.Unity, "camera", true),
    (DLSSBackend.UnityRHI, "object", true), (DLSSBackend.UnityRHI, "camera", true),
};
const int Warm = 20, SS = 4;
var ssaaRT = new RenderTexture(W * SS, H * SS, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
ssaaRT.Create();
temps.Add(ssaaRT);
int run = 0, frameInRun = -1, lastFrame = Time.frameCount;
log.AppendLine($"start frame {Time.frameCount}, controller mode {controller.mode} backend {controller.backend}, R={R:0.0}");

Color[] Supersampled(Camera cam)
{
    var prevTarget = cam.targetTexture;
    cam.targetTexture = ssaaRT;
    cam.Render();
    cam.targetTexture = prevTarget;
    var prev = RenderTexture.active;
    RenderTexture.active = ssaaRT;
    var t = new Texture2D(W * SS, H * SS, TextureFormat.RGBA32, false);
    t.ReadPixels(new Rect(0, 0, W * SS, H * SS), 0, 0);
    t.Apply();
    RenderTexture.active = prev;
    var big = t.GetPixels32();
    Object.DestroyImmediate(t);
    var outPx = new Color[W * H];
    float inv = 1f / (SS * SS * 255f);
    for (int y = 0; y < H; y++)
    for (int x = 0; x < W; x++)
    {
        int r = 0, g = 0, b = 0;
        for (int sy = 0; sy < SS; sy++)
        {
            int row = (y * SS + sy) * W * SS + x * SS;
            for (int sx = 0; sx < SS; sx++) { var c = big[row + sx]; r += c.r; g += c.g; b += c.b; }
        }
        outPx[y * W + x] = new Color(r * inv, g * inv, b * inv, 1f);
    }
    return outPx;
}

Color[] AbsDiff(Color[] a, Color[] b, float gain)
{
    var d = new Color[a.Length];
    for (int i = 0; i < a.Length; i++)
    {
        float e = Mathf.Clamp01((Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b)) * gain / 3f);
        d[i] = new Color(e, e, e, 1f);
    }
    return d;
}

EditorApplication.CallbackFunction tick = null;
void Finish(string extra)
{
    EditorApplication.update -= tick;
    RenderPipelineManager.beginCameraRendering -= hook;
    controller.ApplyMode(DLSSTestMode.Quality, DLSSBackend.Unity);
    controller.enabled = controllerWasEnabled; // OnDisable restores the URP asset / upscaler
    foreach (var dc in depthCaps) if (dc.target != null) dc.target.Release();
    foreach (var o in temps) if (o) Object.DestroyImmediate(o);
    log.AppendLine(extra);
    log.AppendLine("DONE");
    System.IO.File.WriteAllText(resultPath, log.ToString());
}
tick = () =>
{
    try
    {
        if (Time.frameCount == lastFrame) return;
        lastFrame = Time.frameCount;
        if (run >= runs.Count) { Finish($"native {MeshShaderNative.dllName} fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'"); return; }
        var (backend, scenario, fast) = runs[run];
        int motion = fast ? 30 : 60;
        if (frameInRun < 0)
        {
            controller.ApplyMode(DLSSTestMode.Quality, backend);
            var cur = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            log.AppendLine($"--- run {run}: {backend} / {scenario} / {(fast ? "fast" : "slow")} (controller {controller.mode}/{controller.backend}, asset {cur?.name} upscaler '{cur?.upscalerName}') frame {Time.frameCount}");
            if (controller.backend != backend || controller.mode != DLSSTestMode.Quality)
            {
                log.AppendLine("  skipped: backend/mode not available");
                run++;
                return;
            }
            frameInRun = 0;
        }
        int k = Mathf.Clamp(frameInRun - Warm, 0, motion);
        if (scenario == "object")
        {
            float speed = fast ? R * 0.05f : R * 0.012f, yaw = fast ? 3f : 0.9f;
            Place(0f, -speed * motion * 0.5f + speed * k, yaw * k);
        }
        else
        {
            float speed = fast ? R * 0.04f : R * 0.01f;
            Place(-speed * motion * 0.5f + speed * k, 0f, 25f);
        }
        for (int s = 0; s < 3; s++) dlssCams[s].Render();
        frameInRun++;
        if (frameInRun < Warm + motion + 1) return;

        // capture: DLSS output of the last motion frame vs 4x4 SSAA ground truth of the same frame
        var dl = new Color[3][];
        var gt = new Color[3][];
        for (int s = 0; s < 3; s++) { dl[s] = Read(dlssRT[s]); gt[s] = Supersampled(gtCams[s]); }
        float pxPerFrame = (scenario == "object" ? (fast ? 0.05f : 0.012f) : (fast ? 0.04f : 0.01f)) * R * W / (2f * camOffset.magnitude * Mathf.Tan(20f * Mathf.Deg2Rad) * W / H);
        var lines = new StringBuilder();
        lines.AppendLine($"  motion ≈ {pxPerFrame:0.0} px/frame | " + DepthCheck());
        for (int s = 0; s < 3; s++)
        {
            RectInt r = Region(dlssCams[s], gates[s]);
            string mv = meshlets[s] != null ? $"MV {meshlets[s].motionVectors}" : "MV URP (GRD, may lag a frame in this manual-render test)";
            lines.AppendLine($"  {names[s],-16} PSNR(DLSS moving vs SSAA GT, region {r.width}x{r.height}) {Psnr(dl[s], gt[s], r)} dB | {mv}");
        }
        RectInt rb = Region(dlssCams[1], gates[1]);
        lines.AppendLine($"  B vs C (same renderer, MV differs): DLSS {Psnr(dl[1], dl[2], rb)} dB | SSAA GT {Psnr(gt[1], gt[2], rb)} dB");
        log.Append(lines);
        string tag = $"{backend}_{scenario}_{(fast ? "fast" : "slow")}";
        SaveStrip($"{tag}_dlss_A_B_C.png", dl);
        SaveStrip($"{tag}_ssaaGT_A_B_C.png", gt);
        SaveStrip($"{tag}_errx3_A_B_C.png", new[] { AbsDiff(dl[0], gt[0], 3f), AbsDiff(dl[1], gt[1], 3f), AbsDiff(dl[2], gt[2], 3f) });
        System.IO.File.WriteAllText(resultPath, log.ToString());
        run++;
        frameInRun = -1;
    }
    catch (System.Exception e)
    {
        Finish("EXCEPTION " + e);
    }
};
EditorApplication.update += tick;
return $"started at frame {Time.frameCount}; controller {controller.mode}/{controller.backend}";
