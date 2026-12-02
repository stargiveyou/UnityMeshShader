// 5번 렌더러 간 배칭 검증 (unity script eval, EDIT mode). Docs/CG-DEV-Study/Meshlet/dev-plan-3-5-7-8.md 5절
// Temp DontSave objects at (6000, 300, 6000): URP Lit ground (URP caster), N = 100 Gate MeshletRenderers (radius ~6 m, random yaw /
// uniform scale 0.8~1.2 / 30% mirrored), offscreen camera over the field. MeshletBatcher.enabled on vs off:
//   B1 image byte-identical (MeshletId, Lit with shadow casting + receiving), shadow atlas byte-identical, plugin events per render
//   B2 group split: 10 renderers with a different material list -> 2 groups; 1 renderer with Highlight -> drawn alone; still identical
//   B3 moving members: move 5 renderers between renders -> group buffer rebuilt, image identical to unbatched
// Output: report (returned + %TEMP%/hms-batch/report.txt), PNGs in %TEMP%/hms-batch/.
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

class BatchAtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public BatchAtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public BatchAtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Batch Atlas Copy", out var d))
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-batch") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} indirect={MeshShaderNative.supportsIndirect}");
bool batcherWas = MeshletBatcher.enabled;
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new BatchAtlasCopy();
Camera testCam = null;
void OnBegin(ScriptableRenderContext ctx, Camera cam)
{
    if (cam == testCam) cam.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture);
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

try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsBatchAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nTexture2D<float> _HmsAtlas;\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.0, 1.0); }\n" +
        "float frag(float4 pos : SV_Position) : SV_Target { return _HmsAtlas.Load(int3(pos.xy, 0)); }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave;
    temps.Add(shader);
    capture.copy = new Material(shader) { hideFlags = HideFlags.DontSave };
    temps.Add(capture.copy);

    Vector3 origin = new Vector3(6000f, 300f, 6000f);
    var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    groundMat.SetColor("_BaseColor", new Color(0.7f, 0.7f, 0.7f, 1f));
    temps.Add(groundMat);
    var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
    ground.hideFlags = HideFlags.DontSave;
    temps.Add(ground);
    Object.DestroyImmediate(ground.GetComponent<Collider>());
    ground.transform.position = origin;
    ground.transform.localScale = Vector3.one * 20f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_BatchCam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 55f; testCam.nearClipPlane = 0.3f; testCam.farClipPlane = 600f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    // 앞쪽 줄 게이트들이 섀도 거리(50 m) 안에 들도록 (드리우기·받기가 실제로 비교되게), 뒤쪽은 거리 밖
    camGo.transform.position = origin + new Vector3(-25f, 24f, -82f);
    camGo.transform.LookAt(origin + new Vector3(0f, 0f, -25f));
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var mats = FindMaterials(asset.sourceMesh);
    float baseScale = 6f / asset.localBounds.extents.magnitude;
    var rng = new System.Random(11);
    var rends = new List<MeshletRenderer>();
    for (int z = 0; z < 10; z++)
    for (int x = 0; x < 10; x++)
    {
        var go = new GameObject($"HMS_Batch_{x}_{z}") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
        bool mirror = rng.NextDouble() < 0.3;
        go.transform.SetPositionAndRotation(origin + new Vector3((x - 4.5f) * 14f, 0f, (z - 4.5f) * 14f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f));
        go.transform.localScale = new Vector3(mirror ? -s : s, s, s);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        go.SetActive(true);
        rends.Add(r);
    }

    float[] baseAtlas = null;
    Color32[] Shot(out ulong events, out float[] atlas)
    {
        testCam.Render(); // warm (group buffer / passes)
        AsyncGPUReadback.Request(rt).WaitForCompletion(); // 플러그인 카운터는 렌더 스레드에서 증가 → 동기화한 뒤에 읽는다
        ulong d0 = MeshShaderNative.meshletDrawCount;
        testCam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        events = MeshShaderNative.meshletDrawCount - d0;
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        atlas = null;
        if (capture.target != null)
        {
            var req = AsyncGPUReadback.Request(capture.target);
            req.WaitForCompletion();
            atlas = req.GetData<float>().ToArray();
        }
        return tex.GetPixels32();
    }
    int Diff(Color32[] a, Color32[] b) { int n = 0; for (int i = 0; i < a.Length; i++) if (!a[i].Equals(b[i])) n++; return n; }
    int DiffF(float[] a, float[] b) { if (a == null || b == null) return -1; int n = 0; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) n++; return n; }
    int Coverage(Color32[] a) => a.Count(p => p.r != 0 || p.g != 0 || p.b != 0);

    void Compare(string label)
    {
        MeshletBatcher.enabled = false;
        var off = Shot(out ulong eOff, out var atlasOff);
        MeshletBatcher.enabled = true;
        var on = Shot(out ulong eOn, out var atlasOn);
        int d = Diff(off, on), da = DiffF(atlasOff, atlasOn);
        int atlasCovered = DiffF(baseAtlas, atlasOn); // meshlet 캐스터가 없을 때(바닥만)와 다른 텍셀 = meshlet 그림자가 들어간 텍셀
        var leader = rends.FirstOrDefault(x => x.batchStatus.StartsWith("그룹 리더"));
        log.AppendLine($"{label}: image diff px {d} ({(d == 0 ? "IDENTICAL" : "DIFFERENT")}), atlas diff {da} (non-background texels {atlasCovered}), events/render off {eOff} on {eOn}, " +
                       $"groups {MeshletBatcher.activeGroupCount} batched {MeshletBatcher.batchedRendererCount}/{MeshletBatcher.rendererCount}, coverage {Coverage(on)} px");
        if (leader != null) log.AppendLine($"   leader '{leader.name}': {leader.batchStatus} | shadow '{leader.shadowStatus}' | receive '{leader.shadowReceiveStatus}'");
        File.WriteAllBytes(outDir + $"{label.Replace(' ', '_')}_on.png", tex.EncodeToPNG());
        if (d != 0)
        {
            var px = new Color32[off.Length];
            for (int i = 0; i < off.Length; i++) px[i] = off[i].Equals(on[i]) ? new Color32((byte)(on[i].g / 3), (byte)(on[i].g / 3), (byte)(on[i].g / 3), 255) : new Color32(255, 0, 0, 255);
            var t = new Texture2D(W, H, TextureFormat.RGBA32, false); t.SetPixels32(px); t.Apply();
            File.WriteAllBytes(outDir + $"{label.Replace(' ', '_')}_diff.png", t.EncodeToPNG()); Object.DestroyImmediate(t);
        }
    }

    // 기준 아틀라스: meshlet 그림자 없음 (바닥만)
    foreach (var r in rends) r.shadowCasting = ShadowCastingMode.Off;
    Shot(out _, out baseAtlas);
    foreach (var r in rends) r.shadowCasting = ShadowCastingMode.On;

    // B1
    foreach (var r in rends) r.debugMode = MeshletDebugMode.MeshletId;
    Compare("B1 MeshletId");
    foreach (var r in rends) r.debugMode = MeshletDebugMode.Lit;
    Compare("B1 Lit+shadows");

    // B2 split
    for (int i = 0; i < 10; i++) rends[i * 10].materials = new List<Material>(); // 다른 머티리얼 목록 (회색 기본값) → 다른 그룹
    rends[55].highlightSelected = true; rends[55].selectedMeshlet = 3;          // 혼자 그림
    Compare("B2 split");
    log.AppendLine($"   rends[0] '{rends[0].batchStatus}', rends[55] '{rends[55].batchStatus}', rends[1] '{rends[1].batchStatus}'");
    for (int i = 0; i < 10; i++) rends[i * 10].materials = new List<Material>(mats);
    rends[55].highlightSelected = false;

    // B3 moving members (both sides see the same moved transforms)
    for (int k = 0; k < 5; k++)
    {
        var t = rends[k * 17 % 100].transform;
        t.position += new Vector3(1.5f, 0f, -2f);
        t.rotation *= Quaternion.Euler(0f, 25f, 0f);
    }
    Compare("B3 moved");
}
catch (Exception e)
{
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    MeshletBatcher.enabled = batcherWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
