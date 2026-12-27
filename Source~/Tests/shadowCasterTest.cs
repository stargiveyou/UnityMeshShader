// M3-1 shadow caster verification (unity script eval, EDIT mode, scene saved). Docs/CG-DEV-Study/Meshlet/dev-plan-3-shadows.md
// Temp DontSave objects far above the scene (y = 600000): URP Lit ground plane (a URP caster/receiver, so URP renders a real
// shadow map), the asset as MeshRenderer and as MeshletRenderer at the same transform, an offscreen camera.
//   V1: URP internal cascade slices (UniversalShadowData.visibleLightsShadowCullingInfos, reflection) == MeshletShadows.TryGetCascades
//   V2: shadow atlas depth (16-bit, read with Load into R32F): MeshRenderer caster (A) vs MeshletRenderer ShadowsOnly (B) for several
//       hardware depth bias candidates (HMS_SetShadowDepthBias, Unity convention) -> pick the one matching URP
//   V3: receiver image (ground): A (MeshRenderer casts) vs B (MeshRenderer castShadows Off + meshlet ShadowsOnly)
//   V4: atlas Direct == Indirect (instanced meshlet casters, 3x3 grid)
// Output: report text (returned + %TEMP%/hms-shadows/report.txt), PNGs in %TEMP%/hms-shadows/.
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
using System.Runtime.InteropServices;
using Object = UnityEngine.Object;

// 진단 export 는 지금 로드된 DLL (MeshShaderNative.dllName — 에디터를 켠 채 다시 빌드하면 UnityMeshShader_N) 에서 찾는다.
// [DllImport("UnityMeshShader")] 로 고정하면 잠긴 예전 기본 이름 DLL 을 호출해 바이어스 후보가 적용되지 않는다 (2026-11-26 발견).
static class HmsShadowDiag
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);
    delegate int SetBiasFn(int depthBias, float slopeBias);
    public static int HMS_SetShadowDepthBias(int depthBias, float slopeBias)
    {
        IntPtr p = GetProcAddress(GetModuleHandleW(MeshShaderNative.dllName + ".dll"), "HMS_SetShadowDepthBias");
        if (p == IntPtr.Zero) throw new Exception($"HMS_SetShadowDepthBias not found in {MeshShaderNative.dllName}");
        return Marshal.GetDelegateForFunctionPointer<SetBiasFn>(p)(depthBias, slopeBias);
    }
}

// Copies the main light shadow atlas into an R32F RT (Load, no sampler) and, once, compares URP's internal slices with ours.
class AtlasCapture : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public Camera camera;
    public bool checkSlices;
    public string sliceReport;
    readonly MeshletShadowCascade[] m_Cascades = new MeshletShadowCascade[4];
    public AtlasCapture() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public AtlasCapture owner; }

    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        if (checkSlices)
        {
            checkSlices = false;
            sliceReport = CompareSlices(frameData);
        }
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid())
            return;
        using (var b = rg.AddUnsafePass<D>("HMS Atlas Capture", out var d))
        {
            d.src = res.mainShadowsTexture;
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
                    o.target = new RenderTexture(h.rt.width, h.rt.height, 0, RenderTextureFormat.RFloat) { hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
                    o.target.Create();
                }
                // Blit 은 깊이 전용 RT 의 색 버퍼(없음)를 _MainTex 로 묶을 수 있다 → 전역 텍스처(깊이 SRV) + 전체 화면 삼각형으로 Load
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.SetGlobalTexture("_HmsAtlas", h);
                cmd.SetRenderTarget(o.target);
                cmd.DrawProcedural(Matrix4x4.identity, o.copy, 0, MeshTopology.Triangles, 3);
            });
        }
    }

    string CompareSlices(ContextContainer frameData)
    {
        var sb = new StringBuilder();
        var shadowData = frameData.Get<UniversalShadowData>();
        var lightData = frameData.Get<UniversalLightData>();
        if (!MeshletShadows.TryGetCascades(frameData.Get<UniversalRenderingData>(), frameData.Get<UniversalCameraData>(), lightData, shadowData,
                m_Cascades, out int count, out int w, out int h, out Vector3 dir, out string reason))
            return "V1: TryGetCascades false: " + reason;
        sb.Append($"V1: cascades {count}, atlas {w}x{h}, lightDir {dir}; ");
        const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object infos = typeof(UniversalShadowData).GetField("visibleLightsShadowCullingInfos", F).GetValue(shadowData);
        object info = infos.GetType().GetProperty("Item").GetValue(infos, new object[] { lightData.mainLightIndex });
        object slices = info.GetType().GetField("slices", F).GetValue(info);
        var item = slices.GetType().GetProperty("Item");
        float maxDiff = 0f;
        int intMismatch = 0;
        for (int c = 0; c < count; c++)
        {
            var u = (ShadowSliceData)item.GetValue(slices, new object[] { c });
            var m = m_Cascades[c].slice;
            for (int k = 0; k < 16; k++)
            {
                maxDiff = Mathf.Max(maxDiff, Mathf.Abs(u.viewMatrix[k] - m.viewMatrix[k]));
                maxDiff = Mathf.Max(maxDiff, Mathf.Abs(u.projectionMatrix[k] - m.projectionMatrix[k]));
                maxDiff = Mathf.Max(maxDiff, Mathf.Abs(u.shadowTransform[k] - m.shadowTransform[k]));
            }
            maxDiff = Mathf.Max(maxDiff, (u.splitData.cullingSphere - m.splitData.cullingSphere).magnitude);
            if (u.offsetX != m.offsetX || u.offsetY != m.offsetY || u.resolution != m.resolution) intMismatch++;
            sb.Append($"[c{c} off {m.offsetX},{m.offsetY} res {m.resolution} sphere r {m.splitData.cullingSphere.w:0.00}] ");
        }
        sb.Append($"max |URP - ours| = {maxDiff:G3}, tile mismatches {intMismatch} -> {(maxDiff == 0f && intMismatch == 0 ? "IDENTICAL" : "DIFFERENT")}");
        return sb.ToString();
    }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-shadows") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} loaded={MeshShaderNative.isLoaded} failsBefore={MeshShaderNative.failCount} reversedZ={SystemInfo.usesReversedZBuffer}");
var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
log.AppendLine($"pipeline={urp?.name} shadowRes={urp?.mainLightShadowmapResolution} cascades={urp?.shadowCascadeCount} dist={urp?.shadowDistance} depthBias={urp?.shadowDepthBias} normalBias={urp?.shadowNormalBias} soft={urp?.supportsSoftShadows}");
Light sun = RenderSettings.sun;
if (sun == null)
    sun = Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional && l.isActiveAndEnabled).OrderByDescending(l => l.intensity).FirstOrDefault();
log.AppendLine($"main light={(sun ? sun.name : "none")} shadows={(sun ? sun.shadows.ToString() : "-")} dir={(sun ? (-sun.transform.forward).ToString() : "-")}");
if (sun == null || sun.shadows == LightShadows.None)
    return log + "need a directional light with shadows";

bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new AtlasCapture();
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

string atlasStats = "";
ushort[] ReadAtlas()
{
    var req = AsyncGPUReadback.Request(capture.target);
    req.WaitForCompletion();
    var f = req.GetData<float>();
    var u = new ushort[f.Length];
    for (int i = 0; i < f.Length; i++) u[i] = (ushort)Mathf.Clamp(Mathf.RoundToInt(f[i] * 65535f), 0, 65535);
    int zeros = 0, ones = 0; ushort mn = ushort.MaxValue, mx = 0;
    foreach (var v in u) { if (v == 0) zeros++; else if (v == 65535) ones++; if (v < mn) mn = v; if (v > mx) mx = v; }
    atlasStats = $"atlas {capture.target.width}x{capture.target.height} min {mn} max {mx} zeros {zeros} ones {ones}";
    return u;
}

Color32[] ReadColor(RenderTexture rt, Texture2D tex)
{
    var prev = RenderTexture.active;
    RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
    tex.Apply();
    RenderTexture.active = prev;
    return tex.GetPixels32();
}

// atlas compare: pixels covered by the caster in a or b (differs from the ground-only atlas)
string CompareAtlas(ushort[] none, ushort[] a, ushort[] b, out double meanBoth)
{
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
    meanBoth = both > 0 ? (double)sum / both : double.NaN;
    return $"covered both {both} (|diff| mean {meanBoth:0.000} LSB, max {max}, >2 LSB {over2} = {(both > 0 ? 100.0 * over2 / both : 0):0.00}%), only URP {onlyA}, only meshlet {onlyB}";
}

void SaveAtlasDiff(string name, ushort[] a, ushort[] b, int w, int h)
{
    var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
    var px = new Color32[w * h];
    for (int i = 0; i < px.Length; i++)
    {
        int d = a[i] - b[i];
        byte g = (byte)(a[i] >> 8);
        px[i] = d == 0 ? new Color32(g, g, g, 255) : d > 0 ? new Color32(255, (byte)Mathf.Max(0, 255 - Math.Abs(d) * 16), 0, 255) : new Color32(0, (byte)Mathf.Max(0, 255 - Math.Abs(d) * 16), 255, 255);
    }
    tex.SetPixels32(px);
    tex.Apply();
    File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
    Object.DestroyImmediate(tex);
}

bool receiverWas = MeshletShadows.receiverCulling; // 아틀라스를 URP 캐스터와 비교한다: 화면에 보이지 않는 그림자도 그려야 한다
try
{
    MeshletShadows.receiverCulling = false;
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsShadowAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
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
    Vector3 origin = new Vector3(4000f, 300f, 4000f); // y = 600000 has 6 cm float steps (URP ground self-shadow acne)
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 6f; // 60 m
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    const int W = 960, H = 540;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_ShadowCam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false;
    testCam.targetTexture = rt;
    testCam.clearFlags = CameraClearFlags.SolidColor;
    testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 50f;
    testCam.nearClipPlane = 0.1f;
    testCam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    acd.renderShadows = true;
    temps.Insert(0, rt); // destroyed last (temps are destroyed in reverse order: cameras before their RTs)
    temps.Add(camGo);
    var colorTex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(colorTex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    // sceneMats(이름은 그대로): 알파 클립 + 양면 URP Lit 복사본 → 그림자 알파 클립 PS 경로
    foreach (var (assetName, sceneMats) in new[] { ("Gate_400_01_LOD0_Meshlets", false), ("CherryTree_01_LOD0_Meshlets", false), ("CherryTree_01_LOD0_Meshlets", true) })
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        if (asset == null) { log.AppendLine($"{assetName}: missing"); continue; }
        var mats = FindMaterials(asset.sourceMesh);
        if (sceneMats)
        {
            // 알파 클립 그림자 경로: FBX 의 URP Lit 머티리얼 복사본에 Alpha Clipping(_ALPHATEST_ON, cutoff 0.5) + 양면(_Cull 0).
            // (씬의 VegetationSSS 그래프는 시간에 따라 정점이 움직여 URP 캐스터 자체가 매번 달라 비교 불가 — meshlet 은 그래프 정점 애니메이션 미지원)
            mats = mats.Select(m =>
            {
                if (m == null) return null;
                var c = new Material(m) { hideFlags = HideFlags.DontSave, name = m.name + " (alpha clip)" };
                c.SetFloat("_AlphaClip", 1f);
                c.SetFloat("_Cutoff", 0.5f);
                c.EnableKeyword("_ALPHATEST_ON");
                c.SetFloat("_Cull", 0f);
                c.renderQueue = (int)RenderQueue.AlphaTest;
                temps.Add(c);
                return c;
            }).ToList();
        }
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f; // Gate 모델은 cm 단위 (R = 768)
        float R = R0 * scale;
        log.AppendLine($"== {assetName}: R={R0:0.00} scale={scale:0.0000} -> {R:0.00} mats={mats.Count} ({string.Join(", ", mats.Select(m => m ? $"{m.name}:{m.shader.name}{(MeshletMaterialReader.Read(m).alphaClip ? " [alphaClip]" : "")}{(MeshletMaterialReader.Read(m).doubleSided ? " [2-sided]" : "")}" : "null"))})");

        var mrGo = new GameObject("HMS_MR") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = origin;
        mrGo.transform.localScale = Vector3.one * scale;
        mrGo.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();
        mr.sharedMaterials = mats.ToArray();

        var mlGo = new GameObject("HMS_Meshlet") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = origin;
        mlGo.transform.localScale = Vector3.one * scale;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = asset;
        ml.materials = mats;
        ml.debugMode = MeshletDebugMode.Lit;
        ml.renderInSceneView = false;
        ml.collectStats = false;
        ml.motionVectors = MeshletMotionVectorMode.Off;
        ml.shadowCasting = ShadowCastingMode.ShadowsOnly;

        Vector3 center = origin + asset.localBounds.center * scale;
        testCam.transform.position = center + new Vector3(0.5f, 0.55f, -1f).normalized * R * 2.6f;
        testCam.transform.LookAt(center + Vector3.down * R * 0.3f);

        void RenderTwice() { testCam.Render(); testCam.Render(); }

        // ground only
        mr.shadowCastingMode = ShadowCastingMode.Off;
        mlGo.SetActive(false);
        capture.checkSlices = true;
        RenderTwice();
        log.AppendLine("  " + capture.sliceReport);
        ushort[] none = ReadAtlas();
        log.AppendLine("  ground only: " + atlasStats);
        int aw = capture.target.width, ah = capture.target.height;

        // A: MeshRenderer casts
        mr.shadowCastingMode = ShadowCastingMode.On;
        RenderTwice();
        ushort[] atlasA = ReadAtlas();
        log.AppendLine("  A: " + atlasStats);
        {
            // 결정성 확인: 잠시 뒤 A 를 다시 그려 같은지 (시간에 따라 움직이는 정점 애니메이션이면 다름)
            System.Threading.Thread.Sleep(300);
            RenderTwice();
            ushort[] atlasA2 = ReadAtlas();
            log.AppendLine("  A vs A (re-render 0.3 s later): " + CompareAtlas(none, atlasA, atlasA2, out _));
        }
        Color32[] colorA = ReadColor(rt, colorTex);
        File.WriteAllBytes(outDir + $"{assetName}{(sceneMats ? "_alphaclip" : "")}_A_color.png", colorTex.EncodeToPNG());

        // B: meshlet ShadowsOnly (MeshRenderer still drawn in color, casts nothing)
        mr.shadowCastingMode = ShadowCastingMode.Off;
        mlGo.SetActive(true);
        var candidates = new (int bias, float slope)[] { (1, 2.5f), (0, 0f), (1, 0f), (0, 2.5f), (2, 5f), (-1, -2.5f) };
        double bestMean = double.MaxValue; string best = "";
        foreach (var cnd in candidates)
        {
            HmsShadowDiag.HMS_SetShadowDepthBias(cnd.bias, cnd.slope);
            RenderTwice();
            ushort[] atlasB = ReadAtlas();
            string cmp = CompareAtlas(none, atlasA, atlasB, out double mean);
            log.AppendLine($"  V2 bias ({cnd.bias}, {cnd.slope}): {cmp}");
            if (mean < bestMean) { bestMean = mean; best = $"({cnd.bias}, {cnd.slope})"; }
            if (cnd.bias == 1 && cnd.slope == 2.5f)
            {
                SaveAtlasDiff($"{assetName}{(sceneMats ? "_alphaclip" : "")}_atlas_A_vs_B", atlasA, atlasB, aw, ah);
                Color32[] colorB = ReadColor(rt, colorTex);
                File.WriteAllBytes(outDir + $"{assetName}{(sceneMats ? "_alphaclip" : "")}_B_color.png", colorTex.EncodeToPNG());
                double se = 0; int diffPx = 0;
                for (int i = 0; i < colorA.Length; i++)
                {
                    int dr = colorA[i].r - colorB[i].r, dg = colorA[i].g - colorB[i].g, db = colorA[i].b - colorB[i].b;
                    se += dr * dr + dg * dg + db * db;
                    if (Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db))) > 2) diffPx++;
                }
                double mse = se / (colorA.Length * 3.0);
                log.AppendLine($"  V3 receiver color A vs B: PSNR {(mse > 0 ? 10 * Math.Log10(255.0 * 255.0 / mse) : double.PositiveInfinity):0.00} dB, pixels >2/255: {diffPx} ({100.0 * diffPx / colorA.Length:0.000}%)");
                log.AppendLine($"  shadowStatus: {ml.shadowStatus}");
            }
        }
        HmsShadowDiag.HMS_SetShadowDepthBias(int.MinValue, 0f);
        log.AppendLine($"  V2 best bias candidate {best} (mean {bestMean:0.000} LSB)");

        // V4: instanced casters, Direct vs Indirect (meshlet only)
        if (assetName.StartsWith("Gate"))
        {
            mrGo.SetActive(false);
            ml.instancing = MeshletInstancingMode.Direct;
            ml.instanceSource = MeshletInstanceSource.Grid;
            ml.gridCount = new Vector3Int(3, 1, 3);
            ml.gridSpacing = new Vector3(R0 * 1.6f, R0, R0 * 1.6f); // 렌더러 로컬 단위
            ml.gridRandomYaw = 60f;
            ml.gridSeed = 5;
            ml.MarkInstancesDirty(false);
            testCam.transform.position = center + new Vector3(0.5f, 0.8f, -1f).normalized * R * 5f;
            testCam.transform.LookAt(center);
            RenderTwice();
            ushort[] direct = ReadAtlas();
            ml.instancing = MeshletInstancingMode.Indirect;
            ml.MarkInstancesDirty(false);
            RenderTwice();
            ushort[] indirect = ReadAtlas();
            int diff = 0, covered = 0;
            for (int i = 0; i < direct.Length; i++) { if (direct[i] != indirect[i]) diff++; if (direct[i] != none[i]) covered++; }
            log.AppendLine($"  V4 Direct vs Indirect atlas ({ml.effectiveInstancing}, {ml.instanceCount} instances): differing texels {diff} of {direct.Length}, texels differing from ground-only {covered} -> {(diff == 0 ? "IDENTICAL" : "DIFFERENT")}");
            ml.instancing = MeshletInstancingMode.Off;
        }
        mrGo.SetActive(false);
        mlGo.SetActive(false);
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
    HmsShadowDiag.HMS_SetShadowDepthBias(int.MinValue, 0f);
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
