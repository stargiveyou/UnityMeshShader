// 7번 동적 인스턴스 검증 (unity script eval, EDIT mode). Docs/CG-DEV-Study/Meshlet/dev-plan-3-5-7-8.md 7절
// Temp DontSave objects at (6000, 300, 6000): URP Lit ground (그림자 수신자), Gate 인스턴스 100개 (렌더러 1개, 10 x 10, 임의 회전 /
// 스케일 0.8~1.2 / 30% 거울상), offscreen 카메라 + 섀도 아틀라스 복사. 화면과 아틀라스를 바이트 단위로 비교한다.
//   D1 부분 갱신 == 전체 설정: 다른 배치(I, 거울상 부호도 다름)로 전체 설정 → SetInstanceTransforms 3구간으로 F 로 바꿈 vs 처음부터 F
//   D2 숨김 == 제거: F + 15개 숨김 vs F 에서 그 15개를 뺀 목록 (화면 / 아틀라스 / 인스턴스 수)
//   D3 틴트 == 머티리얼 색: 모든 인스턴스 틴트 T (흰 URP Lit) vs 틴트 없음 + _BaseColor = T. 일부만 틴트한 그림은 PNG
//   D4 크기 증가: 10개로 시작 → 100개 SetInstances (GPU 버퍼를 키움) == D1 의 F
//   D5 업로드 바이트: 1개 갱신 = 64 슬롯 덩어리 1개 (7 KB), 전체 = 100 x 112 B
//   D6 Direct == Indirect (숨김 + 거울상 + 틴트, Lit)
// Output: report (returned + %TEMP%/hms-dynamic/report.txt), PNGs in %TEMP%/hms-dynamic/.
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

class DynAtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public DynAtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public DynAtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Dyn Atlas Copy", out var d))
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-dynamic") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} failsBefore={MeshShaderNative.failCount} indirect={MeshShaderNative.supportsIndirect}");
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new DynAtlasCopy();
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

int allPass = 0, allTotal = 0;
try
{
    var shader = ShaderUtil.CreateShaderAsset(
        "Shader \"Hidden/HmsDynAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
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
    var camGo = new GameObject("HMS_DynCam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 55f; testCam.nearClipPlane = 0.3f; testCam.farClipPlane = 600f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    camGo.transform.position = origin + new Vector3(-25f, 24f, -82f);
    camGo.transform.LookAt(origin + new Vector3(0f, 0f, -25f));
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var mats = FindMaterials(asset.sourceMesh);
    float baseScale = 6f / asset.localBounds.extents.magnitude;
    const int N = 100;
    var rng = new System.Random(11);
    Matrix4x4 Make(int x, int z, bool mirror, float yaw, float s) =>
        Matrix4x4.TRS(new Vector3((x - 4.5f) * 14f, 0f, (z - 4.5f) * 14f), Quaternion.Euler(0f, yaw, 0f), new Vector3(mirror ? -s : s, s, s));
    var F = new Matrix4x4[N];  // 최종 배치
    var I = new Matrix4x4[N];  // 다른 시작 배치 (부호도 다름)
    int mirroredF = 0;
    for (int i = 0; i < N; i++)
    {
        int x = i % 10, z = i / 10;
        float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
        bool mirror = rng.NextDouble() < 0.3;
        mirroredF += mirror ? 1 : 0;
        F[i] = Make(x, z, mirror, (float)rng.NextDouble() * 360f, s);
        I[i] = Make(9 - x, z, !mirror ^ (i % 3 == 0), (float)rng.NextDouble() * 360f, s * 0.9f);
    }

    var go = new GameObject("HMS_DynTest") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.batching = false;
    r.instancing = MeshletInstancingMode.Indirect;
    r.SetInstances(F, false);
    go.SetActive(true);

    Color32[] Shot(out float[] atlas)
    {
        testCam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        testCam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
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
    void Save(string name) => File.WriteAllBytes(outDir + name + ".png", tex.EncodeToPNG());
    int MaxDiff(Color32[] a, Color32[] b)
    {
        int m = 0;
        for (int i = 0; i < a.Length; i++)
            m = Math.Max(m, Math.Max(Math.Abs(a[i].r - b[i].r), Math.Max(Math.Abs(a[i].g - b[i].g), Math.Abs(a[i].b - b[i].b))));
        return m;
    }
    void Report(string label, Color32[] a, float[] atlasA, Color32[] b, float[] atlasB, string extra = "", int tolerance = 0)
    {
        int d = Diff(a, b), da = atlasA != null && atlasB != null ? DiffF(atlasA, atlasB) : 0, md = MaxDiff(a, b);
        bool pass = da == 0 && (d == 0 || md <= tolerance);
        allTotal++; if (pass) allPass++;
        string verdict = d == 0 && da == 0 ? "IDENTICAL" : pass ? $"PASS (max channel diff {md} <= {tolerance})" : $"DIFFERENT (max channel diff {md})";
        log.AppendLine($"{label}: image diff px {d}, atlas diff {da} -> {verdict} (coverage {Coverage(a)} / {Coverage(b)} px){extra}");
    }

    // ---- D1 부분 갱신 == 전체 설정 (MeshletId / Lit+그림자) ----
    foreach (var mode in new[] { MeshletDebugMode.MeshletId, MeshletDebugMode.Lit })
    {
        r.debugMode = mode;
        r.SetInstances(F, false);
        var full = Shot(out var atlasFull);
        int mirFull = r.mirroredInstanceCount;
        Save($"D1_{mode}_full");
        r.SetInstances(I, false);
        Shot(out _);
        int mirI = r.mirroredInstanceCount;
        bool ok = r.SetInstanceTransforms(0, new ReadOnlySpan<Matrix4x4>(F, 0, 37), teleport: true)
                & r.SetInstanceTransforms(37, new ReadOnlySpan<Matrix4x4>(F, 37, 43), teleport: true)
                & r.SetInstanceTransforms(80, new ReadOnlySpan<Matrix4x4>(F, 80, 20), teleport: true);
        var part = Shot(out var atlasPart);
        Save($"D1_{mode}_partial");
        Report($"D1 partial==full {mode}", full, atlasFull, part, atlasPart,
            $" | api ok {ok}, mirrored full {mirFull} (expect {mirroredF}) / start {mirI} / after partial {r.mirroredInstanceCount}");
    }

    // ---- D2 숨김 == 제거 (Lit + 그림자) ----
    r.debugMode = MeshletDebugMode.Lit;
    var hiddenIdx = Enumerable.Range(0, N).Where(i => i % 7 == 3).ToArray();
    r.SetInstances(F, false);
    Shot(out _);
    foreach (int i in hiddenIdx) r.SetInstanceVisible(i, false);
    var hid = Shot(out var atlasHid);
    int visHid = r.visibleInstanceCount;
    Save("D2_hidden");
    r.SetInstances(F, true);   // 같은 수 → 숨김 유지
    Shot(out _);
    int visKeep = r.visibleInstanceCount;
    var keptList = Enumerable.Range(0, N).Where(i => i % 7 != 3).Select(i => F[i]).ToArray();
    r.SetInstances(keptList, false);
    var rem = Shot(out var atlasRem);
    Report("D2 hidden==removed Lit+shadows", hid, atlasHid, rem, atlasRem, $" | hidden {hiddenIdx.Length}, visible {visHid}/{N}, after same-count SetInstances {visKeep} (keep), removed-list count {r.instanceCount} visible {r.visibleInstanceCount} (reset)");

    // ---- D3 틴트 == 머티리얼 색 (흰 URP Lit) ----
    var white = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    white.SetColor("_BaseColor", Color.white);
    temps.Add(white);
    Color T = new Color(0.85f, 0.35f, 0.2f, 1f);
    var colored = new Material(white) { hideFlags = HideFlags.DontSave };
    colored.SetColor("_BaseColor", T);
    temps.Add(colored);
    var whiteList = Enumerable.Repeat(white, asset.submeshCount).ToList();
    var coloredList = Enumerable.Repeat(colored, asset.submeshCount).ToList();
    r.SetInstances(F, false);   // 수가 바뀜 (86 → 100) → 틴트 / 숨김 기본값
    r.materials = coloredList;
    var matShot = Shot(out _);
    Save("D3_material_color");
    r.materials = whiteList;
    var colors = Enumerable.Repeat(T, N).ToArray();
    bool okTint = r.SetInstanceColors(0, colors);
    var tintShot = Shot(out _);
    Save("D3_tint_all");
    Report("D3 tint==material color", matShot, null, tintShot, null, $" | api ok {okTint} (tint = half4 → 1 LSB 허용)", tolerance: 1);
    // 일부만 틴트 (그림 확인용) + 원래 머티리얼
    r.materials = new List<Material>(mats);
    for (int i = 0; i < N; i++)
        r.SetInstanceColor(i, i % 3 == 0 ? Color.white : Color.HSVToRGB((i * 0.137f) % 1f, 0.6f, 1f));
    Shot(out _);
    Save("D3_tint_mixed_textured");
    r.SetInstanceColors(0, Enumerable.Repeat(Color.white, N).ToArray());

    // ---- D4 크기 증가 (10 → 100) == F ----
    r.debugMode = MeshletDebugMode.Lit;
    r.SetInstances(F, false);
    var ref4 = Shot(out var atlasRef4);
    r.instancing = MeshletInstancingMode.Off; // 버퍼 해제
    Shot(out _);
    r.instancing = MeshletInstancingMode.Indirect;
    r.SetInstances(F.Take(10).ToArray(), false);
    Shot(out _);
    r.SetInstances(F, false);
    var grown = Shot(out var atlasGrown);
    Report("D4 grow 10->100 == F", ref4, atlasRef4, grown, atlasGrown, $" | count {r.instanceCount}");

    // ---- D5 업로드 바이트 ----
    Shot(out _);
    ulong b0 = MeshShaderNative.instanceUploadStats.bytes;
    r.SetInstanceTransform(42, F[42] * Matrix4x4.Translate(new Vector3(0f, 0f, 1f)));
    testCam.Render();
    AsyncGPUReadback.Request(rt).WaitForCompletion();
    ulong one = MeshShaderNative.instanceUploadStats.bytes - b0;
    testCam.Render();
    AsyncGPUReadback.Request(rt).WaitForCompletion();
    ulong after = MeshShaderNative.instanceUploadStats.bytes - b0 - one;
    b0 = MeshShaderNative.instanceUploadStats.bytes;
    r.SetInstanceTransforms(0, F);
    testCam.Render();
    AsyncGPUReadback.Request(rt).WaitForCompletion();
    ulong all = MeshShaderNative.instanceUploadStats.bytes - b0;
    bool d5 = one == 64 * 112 && after == 0 && all == N * 112;
    allTotal++; if (d5) allPass++;
    log.AppendLine($"D5 upload bytes: 1 instance -> {one} B (expect {64 * 112}), next render without changes -> {after} B (edit mode: same frame), all -> {all} B (expect {N * 112}) -> {(d5 ? "OK" : "UNEXPECTED")}");

    // ---- D6 Direct == Indirect (숨김 + 거울상 + 틴트, Lit) ----
    r.SetInstances(F, false);
    foreach (int i in hiddenIdx) r.SetInstanceVisible(i, false);
    for (int i = 0; i < N; i += 4) r.SetInstanceColor(i, new Color(0.3f, 0.6f, 1f));
    r.instancing = MeshletInstancingMode.Indirect;
    var ind = Shot(out var atlasInd);
    string effInd = r.effectiveInstancing.ToString();
    r.instancing = MeshletInstancingMode.Direct;
    var dir = Shot(out var atlasDir);
    Save("D6_direct_hidden_tint");
    Report("D6 Direct==Indirect (hidden+mirrored+tint)", ind, atlasInd, dir, atlasDir, $" | {effInd} vs {r.effectiveInstancing}, batches {r.batchCount}");
}
catch (Exception e)
{
    log.AppendLine("EXCEPTION " + e);
}
finally
{
    RenderPipelineManager.beginCameraRendering -= OnBegin;
    ShaderUtil.allowAsyncCompilation = asyncWas;
    if (capture.target != null) { capture.target.Release(); Object.DestroyImmediate(capture.target); }
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
log.AppendLine($"passed {allPass}/{allTotal}, fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
File.WriteAllText(outDir + "report.txt", log.ToString());
return log.ToString();
