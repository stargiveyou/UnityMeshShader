// M8-4 계층 컬링 검증 (unity script eval, EDIT mode): MeshletRenderer.lodChunkCulling 켬 (청크 컬링 CS → 청크 작업 디스패치) vs
// 끔 (모든 레벨 meshlet 을 AS 가 평평하게 판정) 이 바이트 동일한가. 임시 DontSave 오브젝트, 오프스크린 RT 1280×720.
// LOD 에셋 4종 × Indirect 인스턴스 12×12 격자 (회전 / 스케일 0.7~1.3 / 거울상 30%, 카메라가 격자 모서리에서 비스듬히 → 가까운 것 L0 ~ 먼 것 말단):
//   LodLevel / Lit 뷰, τ 0.5 / 1 / 4 px, 고정 레벨 0 / 2 / 5, 정사영 카메라, 아주 가까이 (거의 모두 L0), 그림자 아틀라스 (Lit + 바닥).
// 배칭 그룹 (렌더러 16개, Indirect) 도 한 번.
// Output: report (returned + %TEMP%/hms-lod/chunk_test.txt), 다른 경우 diff PNG.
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

class ChunkAtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public ChunkAtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public ChunkAtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Chunk Atlas Copy", out var d))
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-lod", "chunk") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount}");
bool chunkWas = MeshletRenderer.lodChunkCulling;
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new ChunkAtlasCopy();
Camera cam = null;
void OnBegin(ScriptableRenderContext ctx, Camera c) { if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture); }
int failures = 0, checks = 0;

List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsChunkAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nTexture2D<float> _HmsAtlas;\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.0, 1.0); }\n" +
        "float frag(float4 pos : SV_Position) : SV_Target { return _HmsAtlas.Load(int3(pos.xy, 0)); }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave; temps.Add(shader);
    capture.copy = new Material(shader) { hideFlags = HideFlags.DontSave }; temps.Add(capture.copy);

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_ChunkTestCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    Color32[] Shot(out float[] atlas)
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        atlas = null;
        if (capture.target != null) { var req = AsyncGPUReadback.Request(capture.target); req.WaitForCompletion(); atlas = req.GetData<float>().ToArray(); }
        return tex.GetPixels32();
    }
    int Coverage(Color32[] p) => p.Count(c => c.r != 0 || c.g != 0 || c.b != 0);
    void Compare(string label)
    {
        MeshletRenderer.lodChunkCulling = false;
        var a = Shot(out var atlasA);
        MeshletRenderer.lodChunkCulling = true;
        var b = Shot(out var atlasB);
        int d = 0; for (int i = 0; i < a.Length; i++) if (!a[i].Equals(b[i])) d++;
        int da = 0; if (atlasA != null && atlasB != null && atlasA.Length == atlasB.Length) for (int i = 0; i < atlasA.Length; i++) if (atlasA[i] != atlasB[i]) da++;
        checks++;
        if (d != 0 || da != 0) failures++;
        log.AppendLine($"  {label}: diff px {d} atlas diff {da} {(d == 0 && da == 0 ? "IDENTICAL" : "DIFFERENT")} (coverage {Coverage(b)} px)");
        if (d != 0)
        {
            var px = new Color32[a.Length];
            for (int i = 0; i < a.Length; i++) px[i] = a[i].Equals(b[i]) ? new Color32((byte)(b[i].g / 3), (byte)(b[i].g / 3), (byte)(b[i].g / 3), 255) : new Color32(255, 0, 0, 255);
            var t = new Texture2D(W, H, TextureFormat.RGBA32, false); t.SetPixels32(px); t.Apply();
            File.WriteAllBytes(outDir + label.Replace(' ', '_').Replace('/', '_') + "_diff.png", t.EncodeToPNG()); Object.DestroyImmediate(t);
        }
    }

    Vector3 origin = new Vector3(7000f, 300f, 7000f);
    foreach (string name in new[] { "Gate_400_01_LOD0_Meshlets_LOD", "CherryTree_01_LOD0_Meshlets_LOD", "Cliff_02_LOD0_Meshlets_LOD", "Hull_Meshlets_LOD" })
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        float R = asset.localBounds.extents.magnitude;
        float spacing = R * 2.2f;
        var go = new GameObject("HMS_ChunkTest_" + name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = origin;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = FindMaterials(asset.sourceMesh); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false;
        r.instancing = MeshletInstancingMode.Indirect; r.instanceSource = MeshletInstanceSource.Grid;
        r.gridCount = new Vector3Int(12, 1, 12); r.gridSpacing = new Vector3(spacing, R, spacing);
        r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.7f, 1.3f); r.gridMirrorRatio = 0.3f; r.gridSeed = 7;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; r.lodForceLevel = -1;
        r.SyncSubmeshVisibility();
        go.SetActive(true);
        log.AppendLine($"{name} (R {R:0.0}, {asset.meshletCount} meshlets, levels {asset.lodLevelCount}):");
        float half = spacing * 6f;
        cam.orthographic = false; cam.nearClipPlane = R * 0.01f; cam.farClipPlane = R * 200f;
        camGo.transform.position = origin + new Vector3(-half - R, R * 1.2f, -half - R);
        camGo.transform.LookAt(origin + new Vector3(half, 0f, half));
        foreach (var mode in new[] { MeshletDebugMode.LodLevel, MeshletDebugMode.Lit })
        {
            r.debugMode = mode;
            foreach (float tau in new[] { 0.5f, 1f, 4f }) { r.lodPixelError = tau; Compare($"{mode} τ{tau}"); }
        }
        r.debugMode = MeshletDebugMode.LodLevel; r.lodPixelError = 1f;
        foreach (int lv in new[] { 0, 2, 5 }) { r.lodForceLevel = lv; Compare($"force L{lv}"); }
        r.lodForceLevel = -1;
        // 아주 가까이 (가까운 인스턴스는 모두 L0)
        camGo.transform.position = origin + new Vector3(-half + spacing * 0.5f, R * 0.4f, -half + spacing * 0.5f);
        camGo.transform.LookAt(origin + new Vector3(-half + spacing * 2f, 0f, -half + spacing * 2f));
        Compare("near");
        // 정사영
        cam.orthographic = true; cam.orthographicSize = half * 0.6f;
        camGo.transform.position = origin + new Vector3(0f, R * 50f, -half * 1.5f);
        camGo.transform.LookAt(origin);
        Compare("ortho");
        cam.orthographic = false;
        go.SetActive(false);
    }

    // 그림자 (드리우기 + 받기, URP 바닥) — CherryTree, Lit
    {
        var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
        temps.Add(groundMat);
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.position = origin; ground.transform.localScale = Vector3.one * 30f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
        var go = temps.OfType<GameObject>().First(g => g.name == "HMS_ChunkTest_CherryTree_01_LOD0_Meshlets_LOD");
        var r = go.GetComponent<MeshletRenderer>();
        r.debugMode = MeshletDebugMode.Lit; r.shadowCasting = ShadowCastingMode.On; r.shadowProxyCaster = true; r.lodPixelError = 1f;
        go.SetActive(true);
        cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f;
        camGo.transform.position = origin + new Vector3(-40f, 6f, -40f);
        camGo.transform.LookAt(origin + new Vector3(0f, 0f, 0f));
        log.AppendLine("CherryTree shadows:");
        Compare("Lit + shadows");
        go.SetActive(false);
    }

    // 배칭 그룹 (렌더러 16개 → Indirect 그룹)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
        float s = 6f / asset.localBounds.extents.magnitude;
        var mats = FindMaterials(asset.sourceMesh);
        var rng = new System.Random(3);
        for (int i = 0; i < 16; i++)
        {
            var go = new GameObject("HMS_ChunkBatch_" + i) { hideFlags = HideFlags.DontSave };
            temps.Add(go);
            go.SetActive(false);
            go.transform.SetPositionAndRotation(origin + new Vector3((i % 4) * 14f, 0f, (i / 4) * 30f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f));
            go.transform.localScale = new Vector3(i % 3 == 0 ? -s : s, s, s);
            var r = go.AddComponent<MeshletRenderer>();
            r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
            r.motionVectors = MeshletMotionVectorMode.Off; r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false;
            r.debugMode = MeshletDebugMode.LodLevel; r.lodMode = MeshletLodMode.Auto;
            go.SetActive(true);
        }
        camGo.transform.position = origin + new Vector3(20f, 5f, -15f);
        camGo.transform.LookAt(origin + new Vector3(20f, 0f, 60f));
        log.AppendLine("Gate batch group (16 renderers):");
        Compare("batched LodLevel");
    }
}
catch (Exception e) { failures++; log.AppendLine("EXCEPTION " + e); }
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    MeshletRenderer.lodChunkCulling = chunkWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"checks {checks}, failures {failures}, fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(Path.Combine(Path.GetTempPath(), "hms-lod", "chunk_test.txt"), log.ToString());
return log.ToString();
