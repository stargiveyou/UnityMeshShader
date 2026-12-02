// 추가 라이트 (점 / 스폿) 그림자 드리우기 검증 (2026-11-27, 편집 모드 오프스크린). 임시 DontSave 오브젝트 (4000, 300, 4000):
// URP Lit 땅 + Gate (단면 URP Lit) + CherryTree (FBX 기본 머티리얼), 임시 스폿 라이트 / 점 라이트 (그림자 Soft), 씬 태양은 그대로.
//   구성: 스폿만 / 점만 / 둘 다.  A = 캐스터 MeshRenderer (URP 기준), B = 캐스터 meshlet, none = 캐스터 없음 (땅만)
//   V1: URP 추가 라이트 섀도 아틀라스 (16 bit, Load → R32F) A vs B — 캐스터가 덮은 텍셀의 깊이 차 / 한쪽만 덮은 텍셀 수
//   V2: 화면 A vs B (전체 PSNR, 8/255 넘는 픽셀)
//   슬라이스 정보: MeshletShadows.TryGetAdditionalSlices (수, 타일, 감김 뒤집힘)
// 출력: %TEMP%/hms-addshadow/*.png + report.txt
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
using System.Collections.Generic;
using Object = UnityEngine.Object;

class AddAtlasCapture : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public bool captured;
    public string sliceReport = "";
    readonly List<MeshletShadowCascade> m_Slices = new List<MeshletShadowCascade>();
    public AddAtlasCapture() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public AddAtlasCapture owner; }

    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        captured = false;
        var res = frameData.Get<UniversalResourceData>();
        bool ok = MeshletShadows.TryGetAdditionalSlices(frameData.Get<UniversalCameraData>(), frameData.Get<UniversalLightData>(),
            frameData.Get<UniversalShadowData>(), m_Slices, out int w, out int h, out string reason);
        sliceReport = ok
            ? $"slices {m_Slices.Count}, atlas {w}x{h}: " + string.Join(" ", m_Slices.Select(s => $"[{s.slice.offsetX},{s.slice.offsetY} {s.slice.resolution}{(s.flipWinding ? " flip" : "")}]"))
            : "TryGetAdditionalSlices false: " + reason;
        if (!res.additionalShadowsTexture.IsValid())
            return;
        using (var b = rg.AddUnsafePass<D>("HMS Additional Atlas Capture", out var d))
        {
            d.src = res.additionalShadowsTexture;
            d.owner = this;
            b.UseTexture(d.src, AccessFlags.Read);
            b.AllowPassCulling(false);
            b.SetRenderFunc((D data, UnsafeGraphContext ctx) =>
            {
                RTHandle hnd = data.src;
                if (hnd == null || hnd.rt == null) return;
                var o = data.owner;
                if (o.target == null || o.target.width != hnd.rt.width || o.target.height != hnd.rt.height)
                {
                    if (o.target != null) o.target.Release();
                    o.target = new RenderTexture(hnd.rt.width, hnd.rt.height, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
                    o.target.Create();
                }
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.SetGlobalTexture("_HmsAtlas", hnd);
                cmd.SetRenderTarget(o.target);
                cmd.DrawProcedural(Matrix4x4.identity, o.copy, 0, MeshTopology.Triangles, 3);
                o.captured = true;
            });
        }
    }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-addshadow") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} punctual={MeshShaderNative.supportsPunctualShadows} failsBefore={MeshShaderNative.failCount}");
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new AddAtlasCapture();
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

ushort[] ReadAtlas()
{
    if (!capture.captured || capture.target == null) return null;
    var req = AsyncGPUReadback.Request(capture.target);
    req.WaitForCompletion();
    var f = req.GetData<float>();
    var u = new ushort[f.Length];
    for (int i = 0; i < f.Length; i++) u[i] = (ushort)Mathf.Clamp(Mathf.RoundToInt(f[i] * 65535f), 0, 65535);
    return u;
}

string CompareAtlas(ushort[] none, ushort[] a, ushort[] b)
{
    if (none == null || a == null || b == null) return "atlas missing";
    if (none.Length != a.Length || a.Length != b.Length) return $"atlas size differs (none {none.Length}, URP {a.Length}, meshlet {b.Length})";
    long both = 0, onlyA = 0, onlyB = 0, over2 = 0, sum = 0; int max = 0;
    for (int i = 0; i < a.Length; i++)
    {
        bool ca = a[i] != none[i], cb = b[i] != none[i];
        if (ca && cb)
        {
            int d = Math.Abs(a[i] - b[i]);
            both++; sum += d; if (d > 2) over2++; if (d > max) max = d;
        }
        else if (ca) onlyA++;
        else if (cb) onlyB++;
    }
    return $"covered both {both} (|diff| mean {(both > 0 ? (double)sum / both : 0):0.000} LSB, max {max}, >2 LSB {over2} = {(both > 0 ? 100.0 * over2 / both : 0):0.00}%), only URP {onlyA}, only meshlet {onlyB}";
}

void SaveAtlas(string name, ushort[] a, ushort[] b, int w, int h)
{
    if (a == null || b == null || a.Length != b.Length || a.Length != w * h) return;
    var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
    var px = new Color32[w * h];
    for (int i = 0; i < px.Length; i++)
    {
        int d = a[i] - b[i];
        byte g = (byte)(a[i] >> 8);
        px[i] = Math.Abs(d) <= 2 ? new Color32(g, g, g, 255) : d > 0 ? new Color32(255, 64, 0, 255) : new Color32(0, 64, 255, 255);
    }
    tex.SetPixels32(px);
    tex.Apply();
    File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
    Object.DestroyImmediate(tex);
}

try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsAddShadowAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nTexture2D<float> _HmsAtlas;\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.0, 1.0); }\n" +
        "float frag(float4 pos : SV_Position) : SV_Target { return _HmsAtlas.Load(int3(pos.xy, 0)); }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave;
    temps.Add(shader);
    capture.copy = new Material(shader) { hideFlags = HideFlags.DontSave };
    temps.Add(capture.copy);

    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 6f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    var pairs = new List<(GameObject mr, GameObject ml)>();
    void Make(string assetName, Vector3 pos, float yaw)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        var mats = FindMaterials(asset.sourceMesh);
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f;
        var rot = Quaternion.Euler(0f, yaw, 0f);
        var a = new GameObject("HMS_AS_MR_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(a);
        a.transform.SetPositionAndRotation(pos, rot);
        a.transform.localScale = Vector3.one * scale;
        a.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        a.AddComponent<MeshRenderer>().sharedMaterials = mats.ToArray();
        var b = new GameObject("HMS_AS_ML_" + assetName) { hideFlags = HideFlags.DontSave };
        temps.Add(b);
        b.SetActive(false);
        b.transform.SetPositionAndRotation(pos, rot);
        b.transform.localScale = Vector3.one * scale;
        var r = b.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = mats; r.debugMode = MeshletDebugMode.Lit; r.batching = false; r.lodMode = MeshletLodMode.Off;
        r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.SyncSubmeshVisibility();
        pairs.Add((a, b));
    }
    Make("Gate_400_01_LOD0_Meshlets", origin, 20f);
    Make("CherryTree_01_LOD0_Meshlets", origin + new Vector3(6.5f, 0f, 2.5f), 0f);

    Light MakeLight(string name, LightType type, Vector3 pos, Vector3 lookAt, float intensity, float range, Color color)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.transform.position = pos;
        go.transform.LookAt(lookAt);
        var l = go.AddComponent<Light>();
        l.type = type; l.intensity = intensity; l.range = range; l.color = color; l.shadows = LightShadows.Soft; l.shadowStrength = 1f;
        if (type == LightType.Spot) { l.spotAngle = 70f; l.innerSpotAngle = 50f; }
        go.SetActive(false);
        return l;
    }
    Light spot = MakeLight("HMS_AS_Spot", LightType.Spot, origin + new Vector3(-5f, 9f, -7f), origin + new Vector3(2f, 1f, 0f), 900f, 30f, new Color(1f, 0.85f, 0.6f));
    Light point = MakeLight("HMS_AS_Point", LightType.Point, origin + new Vector3(4.5f, 3.5f, -3.5f), origin, 250f, 18f, new Color(0.6f, 0.8f, 1f));

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_AS_Cam") { hideFlags = HideFlags.DontSave }; temps.Add(camGo);
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = new Color(0.05f, 0.06f, 0.08f);
    testCam.fieldOfView = 50f; testCam.nearClipPlane = 0.1f; testCam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    Vector3 focus = origin + new Vector3(3f, 1.5f, 1f);
    camGo.transform.position = focus + new Vector3(-6f, 6f, -12f);
    camGo.transform.LookAt(focus);
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false); temps.Add(tex);

    RenderPipelineManager.beginCameraRendering += OnBegin;
    Color32[] Shot(string name, int mode, out ushort[] atlas, out string slices)
    {
        // mode 0 = 캐스터 없음, 1 = MeshRenderer, 2 = meshlet
        foreach (var p in pairs) { p.mr.SetActive(mode == 1); p.ml.SetActive(mode == 2); }
        testCam.Render(); testCam.Render();
        atlas = ReadAtlas();
        slices = capture.sliceReport;
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
        return tex.GetPixels32();
    }
    string Image(Color32[] a, Color32[] b)
    {
        double se = 0; int over = 0, max = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
            se += dr * dr + dg * dg + db * db;
            int m = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
            if (m > 8) over++;
            if (m > max) max = m;
        }
        double mse = se / (3.0 * a.Length);
        return $"PSNR {(mse <= 0 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse)):0.0} dB, >8/255 {over} px ({100.0 * over / a.Length:0.000}%), max {max}";
    }

    foreach (var cfg in new[] { ("spot", true, false), ("point", false, true), ("both", true, true) })
    {
        spot.gameObject.SetActive(cfg.Item2);
        point.gameObject.SetActive(cfg.Item3);
        Shot(cfg.Item1 + "_none", 0, out ushort[] none, out _);
        var a = Shot(cfg.Item1 + "_A_MeshRenderer", 1, out ushort[] atlasA, out string slicesA);
        var b = Shot(cfg.Item1 + "_B_meshlet", 2, out ushort[] atlasB, out string slicesB);
        log.AppendLine($"[{cfg.Item1}] slices (MR casters) {slicesA}");
        log.AppendLine($"[{cfg.Item1}] slices (meshlet)    {slicesB}");
        log.AppendLine($"[{cfg.Item1}] V1 atlas: {CompareAtlas(none, atlasA, atlasB)}");
        log.AppendLine($"[{cfg.Item1}] V2 image: {Image(a, b)}");
        if (capture.target != null)
            SaveAtlas(cfg.Item1 + "_atlas_diff", atlasA, atlasB, capture.target.width, capture.target.height);
        var mlr = pairs[0].ml.GetComponent<MeshletRenderer>();
        log.AppendLine($"[{cfg.Item1}] gate shadowStatus '{mlr.shadowStatus}'");
    }
    // V3: 같은 장면 (둘 다) 을 Direct / Indirect 인스턴싱 (인스턴스 1개) 으로 — 아틀라스가 인스턴싱 끔과 같아야 한다
    {
        Shot("both_none2", 0, out ushort[] none, out _);
        Shot("both_B_off", 2, out ushort[] off, out _);
        foreach (var mode in new[] { MeshletInstancingMode.Direct, MeshletInstancingMode.Indirect })
        {
            foreach (var p in pairs)
            {
                var r = p.ml.GetComponent<MeshletRenderer>();
                r.instancing = mode; r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(1, 1, 1); r.MarkInstancesDirty();
            }
            Shot("both_B_" + mode, 2, out ushort[] inst, out _);
            long diff = 0;
            if (off != null && inst != null && off.Length == inst.Length)
                for (int i = 0; i < off.Length; i++) if (off[i] != inst[i]) diff++;
            log.AppendLine($"[both] V3 atlas instancing Off vs {mode}: {(off == null || inst == null ? "missing" : diff == 0 ? "IDENTICAL" : diff + " texels differ")} " +
                           $"(effective {pairs[0].ml.GetComponent<MeshletRenderer>().effectiveInstancing})");
        }
    }
    log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
}
catch (Exception e) { log.AppendLine("EXCEPTION " + e); }
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"scene dirty {UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
