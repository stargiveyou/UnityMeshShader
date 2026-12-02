// 인스턴스 거리 컬링 검증 (2026-12-01, unity script eval, EDIT mode). MeshletRenderer.instanceCullDistance
// Temp DontSave objects at (6000, 300, 6000): URP Lit ground (그림자 수신 / 캐스터), Gate 인스턴스 225개 (렌더러 1개, 15 x 15 간격 14,
// 임의 회전 / 스케일 0.8~1.2 / 30% 거울상 → 행렬식 부호 배치 2개), offscreen 카메라 + 메인 라이트 섀도 아틀라스 복사.
// 기준 = 거리 0 + "CPU 가 거리 밖이라고 예측한 인스턴스" 를 SetInstanceVisible(false) 로 숨김 (숨김 == 제거는 7번에서 검증됨).
// CPU 예측: 인스턴스 구 (에셋 구 × 인스턴스 열 길이 최대) 의 가장 가까운 점까지 거리 e = |c − cam| − r > D. D 는 e 값 사이의 가장 큰
// 틈 가운데로 골라 부동소수 경계 문제를 피한다 (틈 크기를 보고).
//   T1 Indirect 거리 D (그림자 거리 안, 아틀라스도) == 기준        T2 같은 것 D 가 그림자 거리 밖 (색만 영향)
//   T3 Direct 거리 D == 기준, Direct == Indirect                    T4 거리 0 == 거리 1e6 (켜도 다 안이면 그대로)
//   T5 모든 인스턴스가 거리 밖 → 패스 없음 (meshlet 드로우 0, 플래그) == 전부 숨김
//   T6 freezeCulling: A 에서 고정 → B 로 이동해도 A 기준 거리 판정 == A 기준 숨김 (같은 고정)
//   T7 instancing Off 렌더러는 instanceCullDistance 를 무시 (거리 0 == 아주 작은 거리)
// Output: report (returned + %TEMP%/hms-distance/report.txt), PNGs in %TEMP%/hms-distance/.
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

class DcAtlasCopy : ScriptableRenderPass
{
    public Material copy;
    public RenderTexture target;
    public DcAtlasCopy() { renderPassEvent = RenderPassEvent.BeforeRenderingPrePasses; }
    class D { public TextureHandle src; public DcAtlasCopy owner; }
    public override void RecordRenderGraph(RenderGraph rg, ContextContainer frameData)
    {
        var res = frameData.Get<UniversalResourceData>();
        if (!res.mainShadowsTexture.IsValid()) return;
        using (var b = rg.AddUnsafePass<D>("HMS Distance Atlas Copy", out var d))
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

string outDir = Path.Combine(Path.GetTempPath(), "hms-distance") + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
log.AppendLine($"dll={MeshShaderNative.dllName} loaded={MeshShaderNative.isLoaded} failsBefore={MeshShaderNative.failCount} indirect={MeshShaderNative.supportsIndirect} " +
               $"drawParams={System.Runtime.InteropServices.Marshal.SizeOf<MeshletDrawParams>()} drawData={System.Runtime.InteropServices.Marshal.SizeOf<MeshletDrawData>()}");
bool asyncWas = ShaderUtil.allowAsyncCompilation;
ShaderUtil.allowAsyncCompilation = false;
var temps = new List<Object>();
var capture = new DcAtlasCopy();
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
        "Shader \"Hidden/HmsDistanceAtlasCopy\" { SubShader { Pass { ZTest Always ZWrite Off Cull Off\n" +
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
    var camGo = new GameObject("HMS_DistanceCam") { hideFlags = HideFlags.DontSave };
    testCam = camGo.AddComponent<Camera>();
    testCam.enabled = false; testCam.targetTexture = rt; testCam.clearFlags = CameraClearFlags.SolidColor; testCam.backgroundColor = Color.black;
    testCam.fieldOfView = 60f; testCam.nearClipPlane = 0.3f; testCam.farClipPlane = 800f;
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = true;
    temps.Insert(0, rt);
    temps.Add(camGo);
    Vector3 camA = origin + new Vector3(-104f, 14f, -104f);
    Vector3 lookA = origin + new Vector3(10f, 0f, 10f);
    Vector3 camB = origin + new Vector3(104f, 40f, -40f);
    Vector3 lookB = origin + new Vector3(-30f, 0f, 20f);
    void Pose(Vector3 p, Vector3 look) { camGo.transform.position = p; camGo.transform.LookAt(look); }
    Pose(camA, lookA);
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    RenderPipelineManager.beginCameraRendering += OnBegin;

    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/Gate_400_01_LOD0_Meshlets.asset");
    var mats = FindMaterials(asset.sourceMesh);
    // MeshletGpuAsset.ComputeSphere 와 같은 에셋 구
    Vector3 sc = asset.localBounds.center;
    float sr = 0f;
    foreach (MeshletBounds b in asset.bounds) sr = Mathf.Max(sr, Vector3.Distance(b.center, sc) + b.radius);
    float baseScale = 6f / asset.localBounds.extents.magnitude;
    const int G = 15, N = G * G;
    var rng = new System.Random(7);
    var F = new Matrix4x4[N];
    for (int i = 0; i < N; i++)
    {
        int x = i % G, z = i / G;
        float s = baseScale * (0.8f + 0.4f * (float)rng.NextDouble());
        bool mirror = rng.NextDouble() < 0.3;
        F[i] = Matrix4x4.TRS(new Vector3((x - 7) * 14f, 0f, (z - 7) * 14f), Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f),
                             new Vector3(mirror ? -s : s, s, s));
    }
    // 인스턴스 구까지의 거리 (구의 가장 가까운 점, double)
    double[] Edge(Vector3 cam)
    {
        var e = new double[N];
        for (int i = 0; i < N; i++)
        {
            Matrix4x4 m = F[i];
            double ms = Math.Max(((Vector3)m.GetColumn(0)).magnitude, Math.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
            Vector3 c = origin + m.MultiplyPoint3x4(sc);
            double dx = c.x - (double)cam.x, dy = c.y - (double)cam.y, dz = c.z - (double)cam.z;
            e[i] = Math.Sqrt(dx * dx + dy * dy + dz * dz) - sr * ms;
        }
        return e;
    }
    // target 근처 (0.6..1.4 배) 에서 e 값 사이의 가장 큰 틈 가운데
    float PickD(double[] e, float target, out double gap)
    {
        var s = e.OrderBy(v => v).ToArray();
        gap = -1; double best = target;
        for (int k = 0; k + 1 < s.Length; k++)
        {
            double mid = 0.5 * (s[k] + s[k + 1]);
            if (mid < target * 0.6 || mid > target * 1.4) continue;
            if (s[k + 1] - s[k] > gap) { gap = s[k + 1] - s[k]; best = mid; }
        }
        return (float)best;
    }
    bool[] Culled(double[] e, float d) => e.Select(v => v > d).ToArray();

    var go = new GameObject("HMS_DistanceTest") { hideFlags = HideFlags.DontSave };
    temps.Add(go);
    go.SetActive(false);
    go.transform.position = origin;
    var r = go.AddComponent<MeshletRenderer>();
    r.asset = asset; r.materials = new List<Material>(mats); r.renderInSceneView = false; r.collectStats = false;
    r.motionVectors = MeshletMotionVectorMode.Off; r.debugMode = MeshletDebugMode.Lit; r.batching = false;
    // 프록시 캐스터 끔: 숨긴 인스턴스는 인스턴스 AABB (프록시 바운드) 에서 빠져 URP 캐스케이드 행렬이 1 ulp 달라진다 (M8-3 에서 본 현상) →
    // 기준 (숨김) 과 비교가 어긋난다. 섀도맵은 지면 MeshRenderer 가 캐스터라 그대로 만들어진다
    r.shadowProxyCaster = false;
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
    void Report(string label, Color32[] a, float[] atlasA, Color32[] b, float[] atlasB, string extra = "", bool extraOk = true)
    {
        int d = Diff(a, b), da = atlasA != null && atlasB != null ? DiffF(atlasA, atlasB) : 0;
        bool pass = d == 0 && da == 0 && extraOk;
        allTotal++; if (pass) allPass++;
        log.AppendLine($"{label}: image diff px {d}, atlas diff {da} -> {(pass ? "PASS" : "FAIL")}{extra}");
    }
    void HideCulled(bool[] culled)
    {
        r.SetInstancesVisible(0, N, true);
        for (int i = 0; i < N; i++) if (culled[i]) r.SetInstanceVisible(i, false);
    }

    double[] eA = Edge(camA);
    log.AppendLine($"instances {N}, asset sphere r {sr:0.###} (x scale {baseScale:0.####}), edge distance from A: min {eA.Min():0.##} max {eA.Max():0.##}, " +
                   $"URP shadow distance {(GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset)?.shadowDistance}");

    // ---- T1 / T2 Indirect: D 가 그림자 거리 안 (아틀라스도 바뀐다) / 밖 ----
    foreach (var (label, target, mode) in new[] { ("T1 Indirect near D", 40f, MeshletDebugMode.Lit), ("T1 Indirect near D", 40f, MeshletDebugMode.MeshletId),
                                                   ("T2 Indirect far D", 120f, MeshletDebugMode.Lit) })
    {
        r.debugMode = mode;
        r.instancing = MeshletInstancingMode.Indirect;
        float D = PickD(eA, target, out double gap);
        var culled = Culled(eA, D);
        int nc = culled.Count(c => c);
        r.instanceCullDistance = 0f;
        HideCulled(new bool[N]);
        var none = Shot(out var atlasNone);
        HideCulled(culled);
        var refImg = Shot(out var atlasRef);
        Save($"{label.Split(' ')[0]}_{mode}_reference_hidden");
        HideCulled(new bool[N]);
        r.instanceCullDistance = D;
        ulong draws0 = MeshShaderNative.meshletDrawCount;
        var img = Shot(out var atlasImg);
        Save($"{label.Split(' ')[0]}_{mode}_distance");
        bool flag = r.allInstancesBeyondCullDistance;
        Report($"{label} {mode} (D {D:0.###}, gap {gap:0.###} m, CPU culled {nc}/{N})", refImg, atlasRef, img, atlasImg,
            $" | vs no culling: image diff {Diff(none, img)} px, atlas diff {DiffF(atlasNone, atlasImg)}; batches {r.batchCount} ({r.effectiveInstancing}), allBeyond {flag}",
            !flag && nc > 0 && nc < N);
    }

    // ---- T3 Direct == 기준, Direct == Indirect ----
    {
        r.debugMode = MeshletDebugMode.Lit;
        float D = PickD(eA, 40f, out double gap);
        var culled = Culled(eA, D);
        r.instancing = MeshletInstancingMode.Direct;
        r.instanceCullDistance = 0f;
        HideCulled(culled);
        var refImg = Shot(out var atlasRef);
        HideCulled(new bool[N]);
        r.instanceCullDistance = D;
        var dir = Shot(out var atlasDir);
        string effDir = r.effectiveInstancing.ToString();
        Save("T3_direct_distance");
        Report($"T3 Direct distance == hidden reference (D {D:0.###})", refImg, atlasRef, dir, atlasDir, $" | {effDir}");
        r.instancing = MeshletInstancingMode.Indirect;
        var ind = Shot(out var atlasInd);
        Report("T3 Direct == Indirect (distance)", dir, atlasDir, ind, atlasInd, $" | {effDir} vs {r.effectiveInstancing}");
    }

    // ---- T4 거리 0 == 거리 1e6 ----
    {
        r.debugMode = MeshletDebugMode.Lit;
        r.instancing = MeshletInstancingMode.Indirect;
        HideCulled(new bool[N]);
        r.instanceCullDistance = 0f;
        var off = Shot(out var atlasOff);
        r.instanceCullDistance = 1e6f;
        var far = Shot(out var atlasFar);
        Report("T4 distance 0 == distance 1e6 (Indirect)", off, atlasOff, far, atlasFar);
        r.instancing = MeshletInstancingMode.Direct;
        r.instanceCullDistance = 0f;
        var offD = Shot(out var atlasOffD);
        r.instanceCullDistance = 1e6f;
        var farD = Shot(out var atlasFarD);
        Report("T4 distance 0 == distance 1e6 (Direct)", offD, atlasOffD, farD, atlasFarD);
    }

    // ---- T5 전부 거리 밖 → 패스 없음 (멀리 떨어진 카메라 C: CPU 조기 판정은 인스턴스 전체를 감싸는 구 기준) ----
    Vector3 camC = origin + new Vector3(-600f, 60f, -600f);
    double[] eC = Edge(camC);
    Pose(camC, origin);
    testCam.farClipPlane = 2000f;
    foreach (var mode in new[] { MeshletInstancingMode.Indirect, MeshletInstancingMode.Direct })
    {
        r.instancing = mode;
        r.debugMode = MeshletDebugMode.Lit;
        float D = (float)(eC.Min() * 0.5);
        r.instanceCullDistance = 0f;
        r.SetInstancesVisible(0, N, false);
        var refImg = Shot(out var atlasRef);
        r.SetInstancesVisible(0, N, true);
        r.instanceCullDistance = D;
        Shot(out _);
        ulong draws0 = MeshShaderNative.meshletDrawCount;
        var img = Shot(out var atlasImg);
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        ulong draws = MeshShaderNative.meshletDrawCount - draws0;
        bool flag = r.allInstancesBeyondCullDistance;
        // 대조: 일부만 밖이면 드로우가 있다
        float Dp = PickD(eC, (float)(eC.Min() + 40.0), out _);
        r.instanceCullDistance = Dp;
        ulong d1 = MeshShaderNative.meshletDrawCount;
        Shot(out _);
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        ulong drawsPartial = MeshShaderNative.meshletDrawCount - d1;
        bool flagPartial = r.allInstancesBeyondCullDistance;
        Report($"T5 {mode} all beyond (D {D:0.##}) == all hidden", refImg, atlasRef, img, atlasImg,
            $" | meshlet draws {draws} (expect 0), allBeyond {flag}; partial D {Dp:0.##} ({Culled(eC, Dp).Count(c => !c)} inside): draws {drawsPartial}, allBeyond {flagPartial}",
            draws == 0 && flag && drawsPartial > 0 && !flagPartial);
    }
    testCam.farClipPlane = 800f;
    Pose(camA, lookA);

    // ---- T6 freezeCulling: A 에서 고정, B 에서 그림 ----
    {
        r.instancing = MeshletInstancingMode.Indirect;
        r.debugMode = MeshletDebugMode.MeshletId;
        r.frustumCulling = false; // 고정 프러스텀은 두 쪽이 같지만, 꺼야 B 에서 보이는 인스턴스가 많다
        float D = PickD(eA, 60f, out double gap);
        var culledA = Culled(eA, D);
        var culledB = Culled(Edge(camB), D);
        int differ = Enumerable.Range(0, N).Count(i => culledA[i] != culledB[i]);
        r.freezeCulling = true;
        // 기준: A 기준 숨김 + 거리 0
        r.instanceCullDistance = 0f;
        HideCulled(culledA);
        r.ClearFrozenCulling();
        Pose(camA, lookA); Shot(out _);
        bool frozen1 = r.hasFrozenCulling;
        Pose(camB, lookB);
        var refImg = Shot(out var atlasRef);
        Save("T6_frozen_reference_hidden");
        // 테스트: 거리 D, A 에서 고정
        HideCulled(new bool[N]);
        r.instanceCullDistance = D;
        r.ClearFrozenCulling();
        Pose(camA, lookA); Shot(out _);
        bool frozen2 = r.hasFrozenCulling;
        Pose(camB, lookB);
        var img = Shot(out var atlasImg);
        Save("T6_frozen_distance");
        // 대조: 고정 없이 B 에서 같은 D (B 기준) — 다르게 나와야 테스트가 의미 있다
        r.freezeCulling = false;
        var live = Shot(out _);
        Report($"T6 frozen at A, drawn at B (D {D:0.###}, A/B culled sets differ in {differ})", refImg, atlasRef, img, atlasImg,
            $" | frozen {frozen1}/{frozen2}, unfrozen-at-B differs from frozen by {Diff(img, live)} px", frozen1 && frozen2 && differ > 0 && Diff(img, live) > 0);
        r.frustumCulling = true;
        Pose(camA, lookA);
    }

    // ---- T7 instancing Off 은 instanceCullDistance 무시 ----
    {
        HideCulled(new bool[N]);
        r.instancing = MeshletInstancingMode.Off;
        r.debugMode = MeshletDebugMode.Lit;
        go.transform.position = origin + new Vector3(-80f, 0f, -80f); // 카메라 A 앞 (약 33 m)
        go.transform.localScale = Vector3.one * baseScale;            // Gate 모델은 cm 단위
        r.instanceCullDistance = 0f;
        var a = Shot(out var atlasA);
        r.instanceCullDistance = 0.01f;
        var b = Shot(out var atlasB);
        Save("T7_off_mode");
        Report("T7 instancing Off ignores instanceCullDistance", a, atlasA, b, atlasB, $" | coverage {Coverage(b)} px, effective {r.effectiveInstanceCullDistance}",
            Coverage(b) > 0 && r.effectiveInstanceCullDistance == 0f);
        go.transform.position = origin;
        go.transform.localScale = Vector3.one;
    }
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
