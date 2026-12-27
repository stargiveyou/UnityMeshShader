// M3-3 shadow verification (unity script eval, EDIT mode). Docs/CG-DEV-Study/Meshlet/dev-plan-3-shadows.md
// Temp DontSave objects at (4000, 300, 4000), offscreen camera, main light shadow atlas copied to R32F (Load) like shadowCasterTest.
//   T1 CPU cascade culling (MeshletRenderer.s_ShadowCascadeCulling): atlas byte-identical on vs off at several renderer positions
//      (near / mid / far / beyond shadow distance / behind the camera) + an instanced grid; reports cascades used
//   T2 light-direction cone culling (s_ShadowLightConeCulling): atlas on vs off (differing texels), and vs the URP MeshRenderer caster
//      (mean |diff| LSB, same metric as M3-1 V2)
//   T3 proxy caster in a meshlet-only caster scene (ground castShadows Off): proxy off -> URP empty shadowmap, proxy on -> shadows;
//      receiver image (ground) A = MeshRenderer casts vs B = meshlet ShadowsOnly + proxy (MeshRenderer still drawn, casts nothing)
// Output: report (returned + %TEMP%/hms-m33/report.txt), PNGs in %TEMP%/hms-m33/.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RenderGraphModule;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using Object = UnityEngine.Object;

class AtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public AtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public AtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Atlas Copy", out var d))
        {
            d.src = res.mainShadowsTexture; d.owner = this;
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
                    o.target = new RenderTexture(h.rt.width, h.rt.height, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
                    o.target.Create();
                }
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.SetGlobalTexture("_HmsAtlas", h);
                cmd.SetRenderTarget(o.target);
                cmd.DrawProcedural(Matrix4x4.identity, o.copy, 0, MeshTopology.Triangles, 3);
            });
        }
    }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-m33") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");
const BindingFlags SF = BindingFlags.Static | BindingFlags.NonPublic;
FieldInfo fCascade = typeof(MeshletRenderer).GetField("s_ShadowCascadeCulling", SF);
FieldInfo fCone = typeof(MeshletRenderer).GetField("s_ShadowLightConeCulling", SF);
if (fCascade == null || fCone == null) return log + "diag fields missing";
void SetCascadeCulling(bool on) => fCascade.SetValue(null, on);
void SetConeCulling(bool on) => fCone.SetValue(null, on);
bool receiverWas = MeshletShadows.receiverCulling; // URP 캐스터와 아틀라스를 비교하는 동안 끈다 (화면에 보이지 않는 그림자는 그리지 않으므로 아틀라스가 다르다)
bool cascadeWas = (bool)fCascade.GetValue(null), coneWas = (bool)fCone.GetValue(null);

bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new AtlasCopy();
Camera testCam = null;
void OnBegin(ScriptableRenderContext ctx, Camera cam)
{
    if (cam != testCam) return;
    cam.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture);
}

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

float[] ReadAtlas()
{
    if (capture.target == null) return null;
    var req = AsyncGPUReadback.Request(capture.target);
    req.WaitForCompletion();
    return req.GetData<float>().ToArray();
}
ushort[] ToU16(float[] f) => f.Select(v => (ushort)Mathf.Clamp(Mathf.RoundToInt(v * 65535f), 0, 65535)).ToArray();
int CountDiff(float[] a, float[] b) { int n = 0; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) n++; return n; }

Color32[] ReadColor(RenderTexture rt, Texture2D tex)
{
    var prev = RenderTexture.active; RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply();
    RenderTexture.active = prev;
    return tex.GetPixels32();
}
string Psnr(Color32[] a, Color32[] b)
{
    double se = 0; int diffPx = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        if (Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db))) > 2) diffPx++;
    }
    double mse = se / (a.Length * 3.0);
    return $"PSNR {(mse > 0 ? 10 * Math.Log10(255.0 * 255.0 / mse) : double.PositiveInfinity):0.00} dB, px >2/255 {diffPx} ({100.0 * diffPx / a.Length:0.000}%)";
}
string CompareAtlas(ushort[] none, ushort[] a, ushort[] b)
{
    long both = 0, onlyA = 0, onlyB = 0, over2 = 0, sum = 0;
    for (int i = 0; i < a.Length; i++)
    {
        bool ca = a[i] != none[i], cb = b[i] != none[i];
        if (ca && cb) { int d = Math.Abs(a[i] - b[i]); both++; sum += d; if (d > 2) over2++; }
        else if (ca) onlyA++;
        else if (cb) onlyB++;
    }
    return $"covered both {both} (mean {(both > 0 ? (double)sum / both : 0):0.000} LSB, >2 LSB {(both > 0 ? 100.0 * over2 / both : 0):0.00}%), only URP {onlyA}, only meshlet {onlyB}";
}

try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsShadowAtlasCopy2\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nTexture2D<float> _HmsAtlas;\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.0, 1.0); }\n" +
        "float frag(float4 pos : SV_Position) : SV_Target { return _HmsAtlas.Load(int3(pos.xy, 0)); }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave;
    temps.Add(shader);
    capture.copy = new Material(shader) { hideFlags = HideFlags.DontSave };
    temps.Add(capture.copy);

    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 30f; // 300 m
    var groundMr = ground.GetComponent<MeshRenderer>();
    groundMr.sharedMaterial = groundMat;

    const int W = 960, H = 540;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_M33Cam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 50f; testCam.nearClipPlane = 0.1f; testCam.farClipPlane = 400f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    var colorTex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(colorTex);
    RenderPipelineManager.beginCameraRendering += OnBegin;
    void RenderTwice() { testCam.Render(); testCam.Render(); }

    var treeAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/CherryTree_01_LOD0_Meshlets.asset");
    var gateAsset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    MeshletRenderer MakeMeshlet(MeshletAsset asset, Vector3 pos, float scale)
    {
        var go = new GameObject("HMS_M33_" + asset.name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = pos;
        go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.debugMode = MeshletDebugMode.Lit;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        return r;
    }

    // camera: at origin looking +z, 3 m high
    testCam.transform.position = origin + new Vector3(0f, 3f, 0f);
    testCam.transform.rotation = Quaternion.LookRotation(new Vector3(0f, -0.1f, 1f));

    // ---------------- T1: CPU cascade culling ----------------
    var tree = MakeMeshlet(treeAsset, origin, 1f);
    tree.gameObject.SetActive(true);
    foreach (var (label, offset) in new[] { ("near 6 m", new Vector3(1f, 0f, 6f)), ("mid 20 m", new Vector3(-4f, 0f, 20f)), ("far 40 m", new Vector3(6f, 0f, 40f)),
                                            ("beyond 90 m", new Vector3(0f, 0f, 90f)), ("behind 25 m", new Vector3(0f, 0f, -25f)), ("side 60 m", new Vector3(60f, 0f, 10f)) })
    {
        tree.transform.position = origin + offset;
        SetCascadeCulling(false);
        RenderTwice();
        var off = ReadAtlas();
        string statusOff = tree.shadowStatus;
        SetCascadeCulling(true);
        RenderTwice();
        var on = ReadAtlas();
        int d = CountDiff(off, on);
        log.AppendLine($"T1 tree {label,-12}: culling ON '{tree.shadowStatus}' | OFF '{statusOff}' | atlas diff texels {d} -> {(d == 0 ? "IDENTICAL" : "DIFFERENT")}");
    }
    tree.gameObject.SetActive(false);
    {
        var grid = MakeMeshlet(gateAsset, origin + new Vector3(0f, 0f, 30f), 6f / gateAsset.localBounds.extents.magnitude);
        grid.instancing = MeshletInstancingMode.Indirect;
        grid.gridCount = new Vector3Int(3, 1, 3);
        float R0 = gateAsset.localBounds.extents.magnitude;
        grid.gridSpacing = new Vector3(R0 * 3f, R0, R0 * 3f);
        grid.gridRandomYaw = 90f;
        grid.gameObject.SetActive(true);
        foreach (var z in new[] { 30f, 120f })
        {
            grid.transform.position = origin + new Vector3(0f, 0f, z);
            SetCascadeCulling(false); RenderTwice(); var off = ReadAtlas();
            SetCascadeCulling(true); RenderTwice(); var on = ReadAtlas();
            int d = CountDiff(off, on);
            log.AppendLine($"T1 gate grid 3x3 (Indirect) at z {z,4}: '{grid.shadowStatus}' atlas diff {d} -> {(d == 0 ? "IDENTICAL" : "DIFFERENT")}");
        }
        grid.gameObject.SetActive(false);
    }
    SetCascadeCulling(cascadeWas);

    // ---------------- T2: light-direction cone culling ----------------
    MeshletShadows.receiverCulling = false;
    foreach (var (asset, scale) in new[] { (gateAsset, 6f / gateAsset.localBounds.extents.magnitude), (treeAsset, 1f) })
    {
        Vector3 pos = origin + new Vector3(0f, 0f, 8f);
        var mats = FindMaterials(asset.sourceMesh);
        var mrGo = new GameObject("HMS_M33_MR") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos; mrGo.transform.localScale = Vector3.one * scale;
        mrGo.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        mr.sharedMaterials = mats.ToArray();
        var ml = MakeMeshlet(asset, pos, scale);
        ml.shadowCasting = ShadowCastingMode.ShadowsOnly;

        mr.shadowCastingMode = ShadowCastingMode.Off; ml.gameObject.SetActive(false);
        RenderTwice(); var none = ToU16(ReadAtlas());
        mr.shadowCastingMode = ShadowCastingMode.On;
        RenderTwice(); var urp = ToU16(ReadAtlas());
        mr.shadowCastingMode = ShadowCastingMode.Off; ml.gameObject.SetActive(true);
        SetConeCulling(false); RenderTwice(); var coneOff = ReadAtlas();
        SetConeCulling(true); RenderTwice(); var coneOn = ReadAtlas();
        int d = CountDiff(coneOff, coneOn);
        var uOff = ToU16(coneOff); var uOn = ToU16(coneOn);
        int maxLsb = 0; for (int i = 0; i < uOff.Length; i++) maxLsb = Math.Max(maxLsb, Math.Abs(uOff[i] - uOn[i]));
        log.AppendLine($"T2 {asset.name}: cone ON vs OFF atlas diff texels {d} (max {maxLsb} LSB) -> {(d == 0 ? "IDENTICAL" : "DIFFERENT")}");
        log.AppendLine($"   vs URP caster  cone OFF: {CompareAtlas(none, urp, uOff)}");
        log.AppendLine($"   vs URP caster  cone ON : {CompareAtlas(none, urp, uOn)}");
        mrGo.SetActive(false);
        ml.gameObject.SetActive(false);
    }

    SetConeCulling(coneWas);
    MeshletShadows.receiverCulling = receiverWas;

    // ---------------- T3: proxy caster, meshlet-only caster scene ----------------
    groundMr.shadowCastingMode = ShadowCastingMode.Off; // the ground no longer casts -> no URP casters unless MeshRenderer / proxy
    testCam.transform.position = origin + new Vector3(6f, 7f, -6f);
    testCam.transform.LookAt(origin + new Vector3(0f, 1.5f, 8f));
    {
        Vector3 pos = origin + new Vector3(0f, 0f, 8f);
        var mats = FindMaterials(treeAsset.sourceMesh);
        var mrGo = new GameObject("HMS_M33_MRtree") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = pos;
        mrGo.AddComponent<MeshFilter>().sharedMesh = treeAsset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        mr.sharedMaterials = mats.ToArray();
        var ml = MakeMeshlet(treeAsset, pos, 1f);

        // A: URP reference — the MeshRenderer is the only caster
        mr.shadowCastingMode = ShadowCastingMode.On;
        RenderTwice(); var a = ReadColor(rt, colorTex);
        File.WriteAllBytes(outDir + "T3_A_MeshRenderer_casts.png", colorTex.EncodeToPNG());
        // B: MeshRenderer drawn but casting nothing, meshlet ShadowsOnly — proxy off then on
        mr.shadowCastingMode = ShadowCastingMode.Off;
        ml.shadowCasting = ShadowCastingMode.ShadowsOnly;
        ml.gameObject.SetActive(true);
        ml.shadowProxyCaster = false;
        RenderTwice(); var b0 = ReadColor(rt, colorTex);
        File.WriteAllBytes(outDir + "T3_B0_meshlet_proxyOff.png", colorTex.EncodeToPNG());
        log.AppendLine($"T3 proxy OFF: shadow '{ml.shadowStatus}' | receiver image vs A: {Psnr(a, b0)}");
        ml.shadowProxyCaster = true;
        RenderTwice(); var b1 = ReadColor(rt, colorTex);
        File.WriteAllBytes(outDir + "T3_B1_meshlet_proxyOn.png", colorTex.EncodeToPNG());
        log.AppendLine($"T3 proxy ON : shadow '{ml.shadowStatus}' | receiver image vs A: {Psnr(a, b1)}");
        // C: meshlet only (MeshRenderer hidden), Lit, casting + receiving with the proxy
        mrGo.SetActive(false);
        ml.shadowCasting = ShadowCastingMode.On;
        RenderTwice();
        File.WriteAllBytes(outDir + "T3_C_meshlet_only.png", ReadColorPng());
        log.AppendLine($"T3 meshlet-only Lit: shadow '{ml.shadowStatus}' receive '{ml.shadowReceiveStatus}'");
        byte[] ReadColorPng() { ReadColor(rt, colorTex); return colorTex.EncodeToPNG(); }
        ml.gameObject.SetActive(false);
    }
}
catch (Exception e)
{
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    MeshletShadows.receiverCulling = receiverWas;
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    SetCascadeCulling(cascadeWas);
    SetConeCulling(coneWas);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
