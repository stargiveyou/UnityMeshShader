// M8-3: 렌더러 간 배칭 + LOD (unity script eval, EDIT mode). batchTest.cs 와 같은 방식, LOD Gate 에셋.
// Temp DontSave objects at (6000, 300, 6000): URP Lit ground, 10x10 Gate_LOD MeshletRenderers (반지름 ~6 m, 20 m 간격, 무작위 yaw /
// 스케일 0.8~1.2 / 30% 거울상), 카메라가 앞줄 근처에서 뒷줄(~200 m) 까지 봄 → 렌더러마다 다른 컷 (L0 ~ L3).
// MeshletBatcher.enabled on vs off:
//   L1 image byte-identical: MeshletId / LodLevel / Lit + 그림자 드리우기·받기, 섀도 아틀라스 byte-identical, 이벤트 수
//   L2 그룹 분리: 10 렌더러 τ = 2 px, 10 렌더러 lodMode Off, 1 렌더러 고정 레벨 2 → 그룹 3 + 혼자 1, 여전히 동일
//   L3 멤버 이동 (5 렌더러) → 동일
//   L4 카메라 이동 (가까이 / 멀리) → 컷이 바뀌어도 동일. 엄격 비교는 프록시 캐스터 끔, 켬은 [info] (그룹 리더가 합집합 바운드 하나를
//      넘기면 URP 섀도 캐스터 바운드가 달라져 캐스케이드 뷰 행렬이 1 ulp 다를 수 있다 — 2026-11-27 M8-3, dev-plan-8-lod.md)
//   sanity: 배칭 켬에서 LOD Auto vs Off 이미지가 실제로 다른가 (LOD 가 켜져 있는가)
// Output: report (returned + %TEMP%/hms-lodbatch/report.txt), PNGs in %TEMP%/hms-lodbatch/.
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

class LodBatchAtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public LodBatchAtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public LodBatchAtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS LodBatch Atlas Copy", out var d))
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-lodbatch") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} indirect={MeshShaderNative.supportsIndirect}");
bool batcherWas = MeshletBatcher.enabled;
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new LodBatchAtlasCopy();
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

int failures = 0;
try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsLodBatchAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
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
    ground.transform.localScale = Vector3.one * 40f;
    ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;

    const int W = 1280, H = 720;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    var camGo = new GameObject("HMS_LodBatchCam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 55f; testCam.nearClipPlane = 0.3f; testCam.farClipPlane = 1000f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    void Pose(Vector3 pos, Vector3 look) { camGo.transform.position = origin + pos; camGo.transform.LookAt(origin + look); }
    Pose(new Vector3(-30f, 14f, -100f), new Vector3(0f, 0f, -20f)); // 앞줄 ~10 m ~ 뒷줄 ~200 m
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    if (asset == null || !asset.hasLod) throw new Exception("LOD Gate asset missing");
    var mats = FindMaterials(asset.sourceMesh);
    float baseScale = 6f / asset.localBounds.extents.magnitude;
    var rng = new System.Random(11);
    var rends = new List<MeshletRenderer>();
    for (int z = 0; z < 10; z++)
    for (int x = 0; x < 10; x++)
    {
        var go = new GameObject($"HMS_LodBatch_{x}_{z}") { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
        bool mirror = rng.NextDouble() < 0.3;
        go.transform.SetPositionAndRotation(origin + new Vector3((x - 4.5f) * 20f, 0f, (z - 4.5f) * 20f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f));
        go.transform.localScale = new Vector3(mirror ? -s : s, s, s);
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f; r.lodForceLevel = -1;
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
    float maxAtlasD = 0f;
    int DiffF(float[] a, float[] b) { maxAtlasD = 0f; if (a == null || b == null) return -1; if (a.Length != b.Length) return -2; int n = 0; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) { n++; maxAtlasD = Mathf.Max(maxAtlasD, Mathf.Abs(a[i] - b[i])); } return n; }
    int Coverage(Color32[] a) => a.Count(p => p.r != 0 || p.g != 0 || p.b != 0);

    void Compare(string label, bool strict = true)
    {
        MeshletBatcher.enabled = false;
        var off = Shot(out ulong eOff, out var atlasOff);
        MeshletBatcher.enabled = true;
        var on = Shot(out ulong eOn, out var atlasOn);
        int d = Diff(off, on), da = DiffF(atlasOff, atlasOn);
        float maxD = maxAtlasD;
        if (strict && (d != 0 || da != 0)) failures++;
        int atlasCovered = DiffF(baseAtlas, atlasOn);
        var leader = rends.FirstOrDefault(x => x.batchStatus.StartsWith("그룹 리더"));
        log.AppendLine($"{label}{(strict ? "" : " [info]")}: image diff px {d} ({(d == 0 ? "IDENTICAL" : "DIFFERENT")}), atlas diff {da} (max |d| {maxD:0.000000}) (meshlet shadow texels {atlasCovered}), events/render off {eOff} on {eOn}, " +
                       $"groups {MeshletBatcher.activeGroupCount} batched {MeshletBatcher.batchedRendererCount}/{MeshletBatcher.rendererCount}, coverage {Coverage(on)} px");
        if (leader != null) log.AppendLine($"   leader '{leader.name}': {leader.batchStatus} | shadow '{leader.shadowStatus}' | receive '{leader.shadowReceiveStatus}'");
        File.WriteAllBytes(outDir + $"{label.Replace(' ', '_').Replace('+', '_')}_on.png", tex.EncodeToPNG());
        if (d != 0)
        {
            var px = new Color32[off.Length];
            for (int i = 0; i < off.Length; i++) px[i] = off[i].Equals(on[i]) ? new Color32((byte)(on[i].g / 3), (byte)(on[i].g / 3), (byte)(on[i].g / 3), 255) : new Color32(255, 0, 0, 255);
            var t = new Texture2D(W, H, TextureFormat.RGBA32, false); t.SetPixels32(px); t.Apply();
            File.WriteAllBytes(outDir + $"{label.Replace(' ', '_').Replace('+', '_')}_diff.png", t.EncodeToPNG()); Object.DestroyImmediate(t);
        }
    }

    // 기준 아틀라스: meshlet 그림자 없음 (바닥만)
    foreach (var r in rends) r.shadowCasting = ShadowCastingMode.Off;
    Shot(out _, out baseAtlas);
    foreach (var r in rends) r.shadowCasting = ShadowCastingMode.On;

    // sanity: LOD 가 실제로 컷을 바꾸는가 (배칭 켬, MeshletId)
    MeshletBatcher.enabled = true;
    foreach (var r in rends) { r.debugMode = MeshletDebugMode.MeshletId; r.lodMode = MeshletLodMode.Off; }
    var l0 = Shot(out _, out _);
    foreach (var r in rends) r.lodMode = MeshletLodMode.Auto;
    var auto = Shot(out _, out _);
    log.AppendLine($"sanity: batched MeshletId LOD Off vs Auto differ in {Diff(l0, auto)} px (expected > 0)");

    // L1
    Compare("L1 MeshletId");
    foreach (var r in rends) r.debugMode = MeshletDebugMode.LodLevel;
    Compare("L1 LodLevel");
    foreach (var r in rends) r.debugMode = MeshletDebugMode.Lit;
    Compare("L1 Lit+shadows");

    // L2 split by LOD settings
    for (int i = 0; i < 10; i++) rends[i * 10 + 1].lodPixelError = 2f;
    for (int i = 0; i < 10; i++) rends[i * 10 + 2].lodMode = MeshletLodMode.Off;
    rends[55].lodForceLevel = 2;
    foreach (var r in rends) r.debugMode = MeshletDebugMode.LodLevel;
    Compare("L2 split");
    log.AppendLine($"   rends[1] τ2 '{rends[1].batchStatus}' | rends[2] Off '{rends[2].batchStatus}' | rends[55] L2 '{rends[55].batchStatus}' | rends[3] '{rends[3].batchStatus}'");
    for (int i = 0; i < 10; i++) { rends[i * 10 + 1].lodPixelError = 1f; rends[i * 10 + 2].lodMode = MeshletLodMode.Auto; }
    rends[55].lodForceLevel = -1;

    // L3 moving members
    for (int k = 0; k < 5; k++)
    {
        var t = rends[k * 17 % 100].transform;
        t.position += new Vector3(1.5f, 0f, -2f);
        t.rotation *= Quaternion.Euler(0f, 25f, 0f);
    }
    Compare("L3 moved");

    // L4 camera poses (cut changes). 프록시 캐스터 켬: 그룹 리더는 멤버 합집합 바운드 하나를 URP 에 넘기므로 (멤버별 바운드 대신)
    // URP 섀도 캐스터 바운드가 달라지고 Unity 가 방향광 캐스케이드 뷰 행렬을 그에 맞춰 잡는다 → 아틀라스가 1 ulp 수준으로 다를 수 있다 (정보).
    // 엄격 비교는 프록시 끔 (바닥이 URP 캐스터라 섀도맵은 그대로 만들어진다).
    void PoseCompare(string label)
    {
        foreach (var r in rends) r.shadowProxyCaster = false;
        Compare(label);
        foreach (var r in rends) r.shadowProxyCaster = true;
        Compare(label + " proxy", false);
    }
    Pose(new Vector3(-8f, 3f, -88f), new Vector3(10f, 2f, -60f));
    PoseCompare("L4 near");
    Pose(new Vector3(0f, 120f, -320f), new Vector3(0f, 0f, 0f));
    PoseCompare("L4 far");
    foreach (var r in rends) r.debugMode = MeshletDebugMode.Lit;
    PoseCompare("L4 far Lit");
    Pose(new Vector3(-8f, 3f, -88f), new Vector3(10f, 2f, -60f));
    PoseCompare("L4 near Lit");
}
catch (Exception e)
{
    failures++;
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
log.AppendLine($"failures {failures} fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
