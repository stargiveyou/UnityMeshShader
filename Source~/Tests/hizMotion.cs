// HiZ 오클루전 (2026-11-27): 모션 벡터 패스 (hizMode Test — 이번 프레임 HiZ 로 인스턴스 + meshlet 판정) 동일성. EDIT mode, 오프스크린.
// hizImage.cs 의 벽 장면 + motionVectors Always. 캡처 패스 (BeforeRenderingPostProcessing 뒤) 가 URP 모션 벡터 텍스처를 RGFloat RT 로 복사.
// HiZ 끔 / 켬 마다: 같은 시작 위치에서 3 번 렌더 (히스토리 맞춤) → 카메라를 조금씩 옮기며 3 번 → 마지막 프레임의 색 + 모션 벡터 비교.
// 시점 P1 (벽 정면), P2 (벽 옆). Result -> %TEMP%/hms-hiz/motion.txt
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

class HiZMvCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public int copies;
    public HiZMvCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing + 1; }
    class D { public TextureHandle src; public HiZMvCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.motionVectorColor.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS HiZ MV Copy", out var d))
        {
            d.src = res.motionVectorColor; d.owner = this;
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
                    o.target = new RenderTexture(h.rt.width, h.rt.height, 0, RenderTextureFormat.RGFloat) { hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
                    o.target.Create();
                }
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                cmd.SetGlobalTexture("_HmsMv", h);
                cmd.SetRenderTarget(o.target);
                cmd.DrawProcedural(Matrix4x4.identity, o.copy, 0, MeshTopology.Triangles, 3);
                o.copies++;
            });
        }
    }
}

string outDir = Path.Combine(Path.GetTempPath(), "hms-hiz") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
var temps = new List<Object>();
var capture = new HiZMvCopy();
Camera cam = null;
void OnBegin(ScriptableRenderContext ctx, Camera c) { if (c == cam) c.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(capture); }
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
Vector3 O = new Vector3(8000f, 200f, 8000f);
const int W = 1280, H = 720;
bool hizWas = MeshletHiZ.enabled;
ulong fails0 = MeshShaderNative.failCount;
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
int failures = 0;
try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsHiZMvCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
        "HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nTexture2D<float2> _HmsMv;\n" +
        "float4 vert(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * 2.0 - 1.0, 0.0, 1.0); }\n" +
        "float2 frag(float4 pos : SV_Position) : SV_Target { return _HmsMv.Load(int3(pos.xy, 0)); }\nENDHLSL } } }", true);
    shader.hideFlags = HideFlags.DontSave; temps.Add(shader);
    capture.copy = new Material(shader) { hideFlags = HideFlags.DontSave }; temps.Add(capture.copy);

    var tree = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
    var gate = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Gate_400_01_LOD0_Meshlets_LOD.asset");
    var rock = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/Cliff_02_LOD0_Meshlets_LOD.asset");
    var all = new List<MeshletRenderer>();
    MeshletRenderer Make(string name, MeshletAsset a, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.SetPositionAndRotation(pos, rot);
        go.transform.localScale = scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = FindMaterials(a.sourceMesh); r.renderInSceneView = false; r.collectStats = false;
        r.motionVectors = MeshletMotionVectorMode.Always; r.debugMode = MeshletDebugMode.Lit;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false;
        r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        r.SyncSubmeshVisibility();
        all.Add(r);
        return r;
    }
    var mat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    temps.Add(mat);
    void Prim(PrimitiveType t, Vector3 pos, Vector3 scale)
    {
        var go = GameObject.CreatePrimitive(t);
        go.hideFlags = HideFlags.DontSave;
        temps.Add(go);
        Object.DestroyImmediate(go.GetComponent<Collider>());
        go.transform.position = pos;
        go.transform.localScale = scale;
        go.GetComponent<MeshRenderer>().sharedMaterial = mat;
    }
    Prim(PrimitiveType.Plane, O, Vector3.one * 40f);
    Prim(PrimitiveType.Cube, O + new Vector3(0f, 6f, 40f), new Vector3(60f, 12f, 1f));
    var rng = new System.Random(7);
    float Rand() => (float)rng.NextDouble();
    var trees = new List<Matrix4x4>();
    for (int i = 0; i < 30; i++)
        for (int j = 0; j < 30; j++)
            trees.Add(Matrix4x4.TRS(new Vector3(-90f + 6f * i + (Rand() - 0.5f) * 3f, 0f, 50f + 6f * j + (Rand() - 0.5f) * 3f),
                Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.7f + 0.5f * Rand())));
    var forest = Make("HMS_HiZMv_Forest", tree, O, Quaternion.identity, Vector3.one);
    forest.instancing = MeshletInstancingMode.Indirect;
    forest.SetInstances(trees, false);
    var rocks = new List<Matrix4x4>();
    for (int i = 0; i < 120; i++)
        rocks.Add(Matrix4x4.TRS(new Vector3((Rand() - 0.5f) * 200f, -1f, 45f + Rand() * 200f), Quaternion.Euler(0f, Rand() * 360f, 0f), Vector3.one * (0.3f + 0.4f * Rand())));
    var rockR = Make("HMS_HiZMv_Rocks", rock, O, Quaternion.identity, Vector3.one);
    rockR.instancing = MeshletInstancingMode.Indirect;
    rockR.SetInstances(rocks, false);
    for (int i = 0; i < 12; i++)
    {
        float s = 0.01f * (0.9f + 0.2f * Rand());
        Make("HMS_HiZMv_Gate_" + i, gate, O + new Vector3(-40f + 7f * i, 0f, 60f + 8f * (i % 4)), Quaternion.Euler(0f, 90f * (i % 4), 0f), new Vector3(s, s, s));
    }
    foreach (var r in all) r.gameObject.SetActive(true);

    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave, antiAliasing = 1 };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_HiZMvCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.nearClipPlane = 0.1f; cam.farClipPlane = 800f; cam.clearFlags = CameraClearFlags.Skybox;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    (Vector3 pos, Vector3 look)[] views = { (new Vector3(0f, 1.7f, 0f), new Vector3(0f, 3f, 100f)), (new Vector3(45f, 4f, 20f), new Vector3(0f, 2f, 130f)) };
    (Color32[] color, float[] mv) Run(int v)
    {
        for (int k = 0; k < 6; k++)
        {
            float step = Mathf.Max(0, k - 2) * 0.35f; // 처음 3 번은 같은 위치 (히스토리), 그 뒤 옆 / 앞으로
            camGo.transform.position = O + views[v].pos + new Vector3(step, 0.05f * step, 0.5f * step);
            camGo.transform.LookAt(O + views[v].look);
            cam.Render();
        }
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        float[] mv = null;
        if (capture.target != null) { var req = AsyncGPUReadback.Request(capture.target); req.WaitForCompletion(); mv = req.GetData<float>().ToArray(); }
        return (tex.GetPixels32(), mv);
    }
    for (int v = 0; v < views.Length; v++)
    {
        MeshletHiZ.enabled = false;
        var a = Run(v);
        MeshletHiZ.enabled = true;
        var b = Run(v);
        int dc = 0; for (int i = 0; i < a.color.Length; i++) if (!a.color[i].Equals(b.color[i])) dc++;
        int dm = -1, moving = 0;
        if (a.mv != null && b.mv != null && a.mv.Length == b.mv.Length)
        {
            dm = 0;
            for (int i = 0; i < a.mv.Length; i++) if (a.mv[i] != b.mv[i]) dm++;
            for (int i = 0; i < a.mv.Length; i += 2) if (a.mv[i] != 0f || a.mv[i + 1] != 0f) moving++;
        }
        if (dc != 0 || dm != 0) failures++;
        sb.AppendLine($"P{v + 1}: color diff px {dc}, motion vector diff values {dm} (non-zero MV px {moving}) → {(dc == 0 && dm == 0 ? "IDENTICAL" : "DIFFERENT")}");
    }
    sb.AppendLine($"captures {capture.copies}, participants last camera {MeshletHiZ.lastParticipantCount}, motion status '{forest.motionVectorStatus}'");
}
catch (Exception e) { sb.AppendLine("EXCEPTION " + e); failures++; }
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    MeshletHiZ.enabled = hizWas;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"failures {failures}, fails +{MeshShaderNative.failCount - fails0} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "motion.txt", sb.ToString());
return sb.ToString();
