// M3-2 shadow receiving verification (unity script eval, EDIT mode). Docs/CG-DEV-Study/Meshlet/dev-plan-3-shadows.md
// Temp DontSave objects at (4000, 300, 4000): a ground plane (a URP caster, so URP renders a real shadow map), the asset as
// MeshRenderer (A) and as MeshletRenderer (B) at the same transform (only one active at a time), an offscreen camera.
//   R1 attenuation: A = MeshRenderer with a URP shader that outputs URP MainLightShadow() (Shadows.hlsl, same keywords as Lit)
//                   B = MeshletRenderer debug view "Main Light Shadow". The ground uses the same URP shader in both.
//                   -> isolates the receiver math (cascade select, soft filter, strength, fade) from the material approximation
//   R2 variants (Gate): soft quality Low / Medium / High / hard (light override), cascade count 1 / 2 / 4 (URP asset, restored)
//   R3 full Lit: A = MeshRenderer URP Lit vs B = MeshletRenderer Lit (receive on) / B0 (receive off), and both with light shadows None
//   R4 instancing: Direct == Indirect (Lit, receive on, 3x3 grid)
// Output: report (returned + %TEMP%/hms-receive/report.txt), PNGs in %TEMP%/hms-receive/.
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-receive") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} receive={MeshShaderNative.supportsShadowReceive} failsBefore={MeshShaderNative.failCount} reversedZ={SystemInfo.usesReversedZBuffer}");
var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
log.AppendLine($"pipeline={urp?.name} shadowRes={urp?.mainLightShadowmapResolution} cascades={urp?.shadowCascadeCount} dist={urp?.shadowDistance} soft={urp?.supportsSoftShadows} softQuality(pipeline)={MeshletShadows.pipelineSoftShadowQuality}");
Light sun = RenderSettings.sun;
if (sun == null)
    sun = Object.FindObjectsByType<Light>(FindObjectsInactive.Exclude).Where(l => l.type == LightType.Directional && l.isActiveAndEnabled).OrderByDescending(l => l.intensity).FirstOrDefault();
if (sun == null || sun.shadows == LightShadows.None)
    return log + "need a directional light with shadows";
var sunData = sun.GetComponent<UniversalAdditionalLightData>();
LightShadows sunShadowsWas = sun.shadows;
SoftShadowQuality sunQualityWas = sunData != null ? sunData.softShadowQuality : SoftShadowQuality.UsePipelineSettings;
int cascadesWas = urp != null ? urp.shadowCascadeCount : 4;
log.AppendLine($"main light={sun.name} shadows={sun.shadows} strength={sun.shadowStrength} lightData={(sunData != null ? sunData.softShadowQuality.ToString() : "none")} dir={-sun.transform.forward}");

bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();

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

Color32[] Read(RenderTexture rt, Texture2D tex)
{
    var prev = RenderTexture.active;
    RenderTexture.active = rt;
    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
    tex.Apply();
    RenderTexture.active = prev;
    return tex.GetPixels32();
}

void Save(string name, Color32[] px, int w, int h)
{
    var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
    t.SetPixels32(px);
    t.Apply();
    File.WriteAllBytes(outDir + name + ".png", t.EncodeToPNG());
    Object.DestroyImmediate(t);
}

void SaveDiff(string name, Color32[] a, Color32[] b, int w, int h)
{
    var px = new Color32[a.Length];
    for (int i = 0; i < a.Length; i++)
    {
        int d = Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b)));
        byte g = (byte)(a[i].g / 3);
        px[i] = d <= 2 ? new Color32(g, g, g, 255) : new Color32((byte)Math.Min(255, 64 + d * 4), (byte)(d > 32 ? 255 : 0), 0, 255);
    }
    Save(name, px, w, h);
}

// full image PSNR + stats over the mask (object pixels)
string Compare(Color32[] a, Color32[] b, bool[] mask, out double psnr)
{
    double se = 0; long over2 = 0, over8 = 0, maskN = 0, maskOver8 = 0; double maskSum = 0;
    for (int i = 0; i < a.Length; i++)
    {
        int dr = a[i].r - b[i].r, dg = a[i].g - b[i].g, db = a[i].b - b[i].b;
        se += dr * dr + dg * dg + db * db;
        int d = Math.Max(Math.Abs(dr), Math.Max(Math.Abs(dg), Math.Abs(db)));
        if (d > 2) over2++;
        if (d > 8) over8++;
        if (mask != null && mask[i]) { maskN++; maskSum += d; if (d > 8) maskOver8++; }
    }
    double mse = se / (a.Length * 3.0);
    psnr = mse > 0 ? 10 * Math.Log10(255.0 * 255.0 / mse) : double.PositiveInfinity;
    string s = $"PSNR {psnr:0.00} dB, px >2/255 {over2} ({100.0 * over2 / a.Length:0.000}%), >8/255 {over8}";
    if (mask != null)
        s += $" | object {maskN} px: mean |d| {(maskN > 0 ? maskSum / maskN : 0):0.000}/255, >8/255 {maskOver8} ({(maskN > 0 ? 100.0 * maskOver8 / maskN : 0):0.000}%)";
    return s;
}

double MeanGray(Color32[] a, bool[] mask)
{
    double s = 0; long n = 0;
    for (int i = 0; i < a.Length; i++) if (mask[i]) { s += a[i].g; n++; }
    return n > 0 ? s / n / 255.0 : 0;
}

try
{
    // URP reference: MainLightShadow() as gray. Same UnityPerMaterial as Lit (LitInput.hlsl) so the Lit passes (UsePass) agree.
    var attenShader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsShadowAtten\" {\n" +
        "Properties { [MainTexture] _BaseMap(\"Base\", 2D) = \"white\" {} [MainColor] _BaseColor(\"Color\", Color) = (1,1,1,1) _Cutoff(\"Cutoff\", Range(0,1)) = 0.5 _Cull(\"Cull\", Float) = 2 }\n" +
        "SubShader { Tags { \"RenderPipeline\"=\"UniversalPipeline\" \"RenderType\"=\"Opaque\" \"Queue\"=\"Geometry\" }\n" +
        "Pass { Name \"ForwardLit\" Tags { \"LightMode\"=\"UniversalForward\" } Cull [_Cull]\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\n" +
        "#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN\n" +
        "#pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH\n" +
        "#pragma shader_feature_local _ALPHATEST_ON\n" +
        "#include \"Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl\"\n" +
        "#include \"Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl\"\n" +
        "struct A { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };\n" +
        "struct V { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; float2 uv : TEXCOORD1; };\n" +
        "V vert(A i) { V o; VertexPositionInputs p = GetVertexPositionInputs(i.positionOS.xyz); o.positionCS = p.positionCS; o.positionWS = p.positionWS; o.uv = TRANSFORM_TEX(i.uv, _BaseMap); return o; }\n" +
        "half4 frag(V i) : SV_Target { Alpha(SampleAlbedoAlpha(i.uv, TEXTURE2D_ARGS(_BaseMap, sampler_BaseMap)).a, _BaseColor, _Cutoff);\n" +
        "  float4 sc = TransformWorldToShadowCoord(i.positionWS); half s = MainLightShadow(sc, i.positionWS, half4(1,1,1,1), half4(0,0,0,0)); return half4(s, s, s, 1); }\n" +
        "ENDHLSL }\n" +
        "UsePass \"Universal Render Pipeline/Lit/SHADOWCASTER\"\n" +
        "UsePass \"Universal Render Pipeline/Lit/DEPTHONLY\"\n" +
        "UsePass \"Universal Render Pipeline/Lit/DEPTHNORMALS\"\n" +
        "} }", true);
    attenShader.hideFlags = HideFlags.DontSave;
    temps.Add(attenShader);
    log.AppendLine($"atten shader supported={attenShader.isSupported} passes={attenShader.passCount}");

    Material MakeAtten(Material src)
    {
        var a = new Material(attenShader) { hideFlags = HideFlags.DontSave };
        temps.Add(a);
        if (src == null) return a;
        var info = MeshletMaterialReader.Read(src);
        if (info.baseMap) a.SetTexture("_BaseMap", info.baseMap);
        a.SetTextureScale("_BaseMap", new Vector2(info.baseMapST.x, info.baseMapST.y));
        a.SetTextureOffset("_BaseMap", new Vector2(info.baseMapST.z, info.baseMapST.w));
        a.SetColor("_BaseColor", src.HasProperty("_BaseColor") ? src.GetColor("_BaseColor") : Color.white);
        a.SetFloat("_Cutoff", info.alphaCutoff);
        a.SetFloat("_Cull", info.doubleSided ? 0f : 2f);
        if (info.alphaClip) a.EnableKeyword("_ALPHATEST_ON");
        return a;
    }

    var groundLit = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundLit.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundLit);
    var groundAtten = MakeAtten(null);
    Vector3 origin = new Vector3(4000f, 300f, 4000f);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 6f; // 60 m
    var groundMr = ground.GetComponent<MeshRenderer>();

    const int W = 960, H = 540;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_ReceiveCam") { hideFlags = HideFlags.DontSave };
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false;
    cam.targetTexture = rt;
    cam.clearFlags = CameraClearFlags.SolidColor;
    cam.backgroundColor = Color.black;
    cam.fieldOfView = 50f;
    cam.nearClipPlane = 0.1f;
    cam.farClipPlane = 300f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false;
    acd.antialiasing = AntialiasingMode.None;
    acd.renderShadows = true;
    temps.Insert(0, rt); // destroyed last (cameras before their RTs)
    temps.Add(camGo);
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    Color32[] Shot() { cam.Render(); cam.Render(); return Read(rt, tex); }

    foreach (var (assetName, alphaClipCopy) in new[] { ("Gate_400_01_LOD0_Meshlets", false), ("CherryTree_01_LOD0_Meshlets", false), ("CherryTree_01_LOD0_Meshlets", true) })
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
        if (asset == null) { log.AppendLine($"{assetName}: missing"); continue; }
        string tag = assetName.Split('_')[0] + (alphaClipCopy ? "_alphaclip" : "");
        var mats = FindMaterials(asset.sourceMesh);
        if (alphaClipCopy)
        {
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
        var attenMats = mats.Select(MakeAtten).ToArray();
        float R0 = asset.localBounds.extents.magnitude;
        float scale = R0 > 20f ? 6f / R0 : 1f; // Gate 모델은 cm 단위
        float R = R0 * scale;
        log.AppendLine($"== {tag}: R={R:0.00} mats={mats.Count} ({string.Join(", ", mats.Select(m => m ? $"{m.name}:{m.shader.name}" : "null"))})");

        var mrGo = new GameObject("HMS_MR") { hideFlags = HideFlags.DontSave };
        temps.Add(mrGo);
        mrGo.transform.position = origin;
        mrGo.transform.localScale = Vector3.one * scale;
        mrGo.AddComponent<MeshFilter>().sharedMesh = asset.sourceMesh;
        var mr = mrGo.AddComponent<MeshRenderer>();

        var mlGo = new GameObject("HMS_Meshlet") { hideFlags = HideFlags.DontSave };
        temps.Add(mlGo);
        mlGo.SetActive(false);
        mlGo.transform.position = origin;
        mlGo.transform.localScale = Vector3.one * scale;
        var ml = mlGo.AddComponent<MeshletRenderer>();
        ml.asset = asset;
        ml.materials = mats;
        ml.renderInSceneView = false;
        ml.collectStats = false;
        ml.motionVectors = MeshletMotionVectorMode.Off;
        ml.shadowCasting = ShadowCastingMode.On;
        ml.receiveShadows = true;

        Vector3 center = origin + asset.localBounds.center * scale;
        cam.transform.position = center + new Vector3(0.5f, 0.55f, -1f).normalized * R * 2.6f;
        cam.transform.LookAt(center + Vector3.down * R * 0.3f);

        // object mask: meshlet MeshletId with ground hidden (black background)
        groundMr.enabled = false;
        mrGo.SetActive(false);
        mlGo.SetActive(true);
        ml.debugMode = MeshletDebugMode.MeshletId;
        var maskPx = Shot();
        var mask = maskPx.Select(p => p.r != 0 || p.g != 0 || p.b != 0).ToArray();
        groundMr.enabled = true;
        log.AppendLine($"  object mask {mask.Count(x => x)} px");

        // ---- R1 attenuation ----
        groundMr.sharedMaterial = groundAtten;
        mr.sharedMaterials = attenMats;
        mlGo.SetActive(false);
        mrGo.SetActive(true);
        var attA = Shot();
        mrGo.SetActive(false);
        mlGo.SetActive(true);
        ml.debugMode = MeshletDebugMode.MainLightShadow;
        var attB = Shot();
        log.AppendLine($"  R1 attenuation URP vs meshlet: {Compare(attA, attB, mask, out _)}; mean atten on object URP {MeanGray(attA, mask):0.0000} meshlet {MeanGray(attB, mask):0.0000}; receive '{ml.shadowReceiveStatus}'");
        Save($"{tag}_R1_atten_URP", attA, W, H);
        Save($"{tag}_R1_atten_meshlet", attB, W, H);
        SaveDiff($"{tag}_R1_atten_diff", attA, attB, W, H);
        ml.receiveShadows = false;
        var attB0 = Shot();
        ml.receiveShadows = true;
        log.AppendLine($"  R1 (meshlet receive OFF, for scale): {Compare(attA, attB0, mask, out _)}");

        // ---- R2 variants (Gate only) ----
        if (tag == "Gate")
        {
            float strengthWas = sun.shadowStrength;
            var variants = new List<(string name, Action set)>();
            if (sunData != null)
            {
                variants.Add(("soft Low", () => { sun.shadows = LightShadows.Soft; sunData.softShadowQuality = SoftShadowQuality.Low; }));
                variants.Add(("soft Medium", () => { sun.shadows = LightShadows.Soft; sunData.softShadowQuality = SoftShadowQuality.Medium; }));
                variants.Add(("soft High", () => { sun.shadows = LightShadows.Soft; sunData.softShadowQuality = SoftShadowQuality.High; }));
            }
            variants.Add(("hard", () => { sun.shadows = LightShadows.Hard; }));
            variants.Add(("strength 0.5", () => { sun.shadows = sunShadowsWas; sun.shadowStrength = 0.5f; }));
            if (urp != null)
            {
                variants.Add(("cascades 1", () => { sun.shadowStrength = strengthWas; urp.shadowCascadeCount = 1; }));
                variants.Add(("cascades 2", () => { urp.shadowCascadeCount = 2; }));
            }
            try
            {
                foreach (var v in variants)
                {
                    v.set();
                    ml.debugMode = MeshletDebugMode.MainLightShadow;
                    mlGo.SetActive(false); mrGo.SetActive(true);
                    var a = Shot();
                    mrGo.SetActive(false); mlGo.SetActive(true);
                    var b = Shot();
                    log.AppendLine($"  R2 {v.name,-12}: {Compare(a, b, mask, out _)}; mean atten URP {MeanGray(a, mask):0.0000} meshlet {MeanGray(b, mask):0.0000}; '{ml.shadowReceiveStatus}'");
                    Save($"{tag}_R2_{v.name.Replace(' ', '_')}_URP", a, W, H);
                    Save($"{tag}_R2_{v.name.Replace(' ', '_')}_meshlet", b, W, H);
                }
            }
            finally
            {
                sun.shadows = sunShadowsWas;
                sun.shadowStrength = strengthWas;
                if (sunData != null) sunData.softShadowQuality = sunQualityWas;
                if (urp != null) urp.shadowCascadeCount = cascadesWas;
            }
        }

        // ---- R3 full Lit ----
        groundMr.sharedMaterial = groundLit;
        mr.sharedMaterials = mats.ToArray();
        ml.debugMode = MeshletDebugMode.Lit;
        mlGo.SetActive(false); mrGo.SetActive(true);
        var litA = Shot();
        mrGo.SetActive(false); mlGo.SetActive(true);
        var litB = Shot();
        ml.receiveShadows = false;
        var litB0 = Shot();
        ml.receiveShadows = true;
        sun.shadows = LightShadows.None;
        mlGo.SetActive(false); mrGo.SetActive(true);
        var nsA = Shot();
        mrGo.SetActive(false); mlGo.SetActive(true);
        var nsB = Shot();
        sun.shadows = sunShadowsWas;
        log.AppendLine($"  R3 Lit URP vs meshlet (receive on) : {Compare(litA, litB, mask, out _)}");
        log.AppendLine($"  R3 Lit URP vs meshlet (receive off): {Compare(litA, litB0, mask, out _)}");
        log.AppendLine($"  R3 Lit, light shadows None (material baseline): {Compare(nsA, nsB, mask, out _)}");
        Save($"{tag}_R3_lit_URP", litA, W, H);
        Save($"{tag}_R3_lit_meshlet", litB, W, H);
        Save($"{tag}_R3_lit_meshlet_receiveOff", litB0, W, H);
        SaveDiff($"{tag}_R3_lit_diff", litA, litB, W, H);

        // ---- R4 instancing (Gate) ----
        if (tag == "Gate")
        {
            ml.instancing = MeshletInstancingMode.Direct;
            ml.instanceSource = MeshletInstanceSource.Grid;
            ml.gridCount = new Vector3Int(3, 1, 3);
            ml.gridSpacing = new Vector3(R0 * 1.6f, R0, R0 * 1.6f);
            ml.gridRandomYaw = 60f;
            ml.gridSeed = 5;
            ml.MarkInstancesDirty(false);
            var keepPos = cam.transform.position; var keepRot = cam.transform.rotation;
            cam.transform.position = center + new Vector3(0.5f, 0.8f, -1f).normalized * R * 5f;
            cam.transform.LookAt(center);
            var direct = Shot();
            ml.instancing = MeshletInstancingMode.Indirect;
            ml.MarkInstancesDirty(false);
            var indirect = Shot();
            int diff = 0;
            for (int i = 0; i < direct.Length; i++) if (!direct[i].Equals(indirect[i])) diff++;
            log.AppendLine($"  R4 Direct vs Indirect Lit+receive ({ml.effectiveInstancing}, {ml.instanceCount} inst): differing px {diff} -> {(diff == 0 ? "IDENTICAL" : "DIFFERENT")}");
            Save($"{tag}_R4_instanced_lit", indirect, W, H);
            ml.instancing = MeshletInstancingMode.Off;
            cam.transform.position = keepPos; cam.transform.rotation = keepRot;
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
    sun.shadows = sunShadowsWas;
    if (sunData != null) sunData.softShadowQuality = sunQualityWas;
    if (urp != null) urp.shadowCascadeCount = cascadesWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
