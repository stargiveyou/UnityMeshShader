// Meshlet 레이트레이싱 적용 가능성 확인 (2026-11-27, unity script eval, EDIT mode). 렌더러 / 플러그인 코드는 건드리지 않는다.
// Unity RayTracingAccelerationStructure (수동 관리) + 컴퓨트 셰이더 인라인 레이트레이싱 (RayQuery) 으로:
//   T1 meshlet 버퍼 (정점 48 B 그대로 + 펼친 인덱스) 로 만든 BLAS 가 원본 Mesh 로 만든 BLAS 와 같은가
//   T2 크기 / 빌드 시간
//   T3 인스턴스 1 만 개 TLAS (빌드, 갱신, 1080p 추적 시간)
//   T4 LOD 컷 (거친 프록시 BLAS) 을 그림자 레이에 쓸 때 거짓 그림자 비율 vs 바이어스
//   T5 알파 테스트 (꽃잎) — 후보 루프에서 알파 텍스처 샘플
// 셰이더: 같은 폴더 rtFeasibility.compute 를 모듈 폴더 (MeshShaderPaths.Root) 의 RtFeasibilityTmp/ 로 복사 → 테스트 후 삭제.
// 결과: %TEMP%/hms-rt/feasibility.txt, 이미지 Captures/2026-11-27_meshlet-raytracing/.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;

var sb = new StringBuilder();
string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-rt");
System.IO.Directory.CreateDirectory(outDir);
string outFile = System.IO.Path.Combine(outDir, "feasibility.txt");
string capDir = "Captures/2026-11-27_meshlet-raytracing";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }

string kTmpDir = MeshShaderPaths.Root + "/RtFeasibilityTmp";
string kSrc = MeshShaderPaths.Source + "/Tests/rtFeasibility.compute";
var temps = new List<Object>();
var buffers = new List<GraphicsBuffer>();
var structs = new List<RayTracingAccelerationStructure>();
try
{
    if (!AssetDatabase.IsValidFolder(kTmpDir)) AssetDatabase.CreateFolder(MeshShaderPaths.Root, "RtFeasibilityTmp");
    System.IO.File.Copy(kSrc, kTmpDir + "/MeshletRtFeasibility.compute", true);
    AssetDatabase.ImportAsset(kTmpDir + "/MeshletRtFeasibility.compute", ImportAssetOptions.ForceSynchronousImport);
    var cs = AssetDatabase.LoadAssetAtPath<ComputeShader>(kTmpDir + "/MeshletRtFeasibility.compute");
    if (cs == null) throw new System.Exception("compute shader import failed");
    int kTrace = cs.FindKernel("CSTrace"), kAlpha = cs.FindKernel("CSTraceAlpha");
    Log($"supportsRayTracing={SystemInfo.supportsRayTracing} inline={SystemInfo.supportsInlineRayTracing} kernels {kTrace}/{kAlpha} supported={cs.IsSupported(kTrace)}/{cs.IsSupported(kAlpha)}");

    var mat = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { hideFlags = HideFlags.DontSave };
    temps.Add(mat);
    var attrs = new[]
    {
        new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
        new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 0),
        new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4, 0),
        new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 0),
    };
    var rtasSettings = new RayTracingAccelerationStructure.Settings(RayTracingAccelerationStructure.ManagementMode.Manual, RayTracingAccelerationStructure.RayTracingModeMask.Everything, -1);
    RayTracingAccelerationStructure NewRtas() { var r = new RayTracingAccelerationStructure(rtasSettings); structs.Add(r); return r; }

    // ---- meshlet → 펼친 인덱스 (서브메시별 연속 범위) ----
    (uint[] indices, List<(int sub, int start, int count)> ranges) Flatten(MeshletAsset a, System.Func<int, bool> select)
    {
        var idx = new List<uint>();
        var ranges = new List<(int, int, int)>();
        for (int s = 0; s < a.submeshCount; s++)
        {
            var sub = a.GetSubmesh(s);
            if (sub.skipped) continue;
            int start = idx.Count;
            uint total = a.hasLod && sub.lodMeshletCount > 0 ? sub.lodMeshletCount : sub.meshletCount;
            for (uint m = sub.meshletOffset; m < sub.meshletOffset + total; m++)
            {
                if (!select((int)m)) continue;
                MeshletDesc d = a.meshlets[m];
                for (uint t = 0; t < d.triangleCount; t++)
                {
                    uint packed = a.meshletTriangles[d.triangleOffset + t];
                    idx.Add(a.meshletVertices[d.vertexOffset + (packed & 0xFF)]);
                    idx.Add(a.meshletVertices[d.vertexOffset + ((packed >> 8) & 0xFF)]);
                    idx.Add(a.meshletVertices[d.vertexOffset + ((packed >> 16) & 0xFF)]);
                }
            }
            if (idx.Count > start) ranges.Add((s, start, idx.Count - start));
        }
        return (idx.ToArray(), ranges);
    }
    string vbTargetNote = "";
    GraphicsBuffer MakeVertexBuffer(MeshletAsset a)
    {
        GraphicsBuffer vb;
        try { vb = new GraphicsBuffer(GraphicsBuffer.Target.Vertex | GraphicsBuffer.Target.Structured, a.vertices.Length, 48); vbTargetNote = "Vertex|Structured OK"; }
        catch (System.Exception e) { vb = new GraphicsBuffer(GraphicsBuffer.Target.Vertex, a.vertices.Length, 48); vbTargetNote = "Vertex|Structured FAILED: " + e.Message; }
        vb.SetData(a.vertices); buffers.Add(vb); return vb;
    }
    GraphicsBuffer MakeIndexBuffer(uint[] idx)
    {
        GraphicsBuffer ib;
        try { ib = new GraphicsBuffer(GraphicsBuffer.Target.Index | GraphicsBuffer.Target.Structured, idx.Length, 4); }
        catch { ib = new GraphicsBuffer(GraphicsBuffer.Target.Index, idx.Length, 4); }
        ib.SetData(idx); buffers.Add(ib); return ib;
    }
    // nonOpaqueSub: 그 서브메시만 any-hit 대상 (불투명 플래그 없음). 인스턴스 ID = idBase + 서브메시.
    List<int> AddGeometry(RayTracingAccelerationStructure r, MeshletAsset a, GraphicsBuffer vb, GraphicsBuffer ib, List<(int sub, int start, int count)> ranges, Matrix4x4 m, int nonOpaqueSub = -1, uint idBase = 0)
    {
        var handles = new List<int>();
        foreach (var (sub, start, count) in ranges)
        {
            var cfg = new RayTracingGeometryInstanceConfig
            {
                vertexBuffer = vb, vertexAttributes = attrs, vertexStart = 0, vertexCount = a.vertices.Length,
                indexBuffer = ib, indexStart = (uint)start, indexCount = count,
                material = mat, enableTriangleCulling = false,
                subMeshFlags = sub == nonOpaqueSub ? RayTracingSubMeshFlags.Enabled : RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly,
            };
            handles.Add(r.AddInstance(cfg, m, null, idBase + (uint)sub));
        }
        return handles;
    }

    // ---- 추적 ----
    var rts = new Dictionary<(int, int), RenderTexture>();
    RenderTexture GetRT(int w, int h)
    {
        if (!rts.TryGetValue((w, h), out var rt))
        {
            rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { enableRandomWrite = true, hideFlags = HideFlags.DontSave };
            rt.Create(); temps.Add(rt); rts[(w, h)] = rt;
        }
        return rt;
    }
    Vector3 lightDir = new Vector3(0.4f, 0.8f, 0.3f).normalized;
    void SetCamera(Vector3 pos, Vector3 target, float vfovDeg, int w, int h)
    {
        Vector3 fwd = (target - pos).normalized;
        Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
        Vector3 up = Vector3.Cross(fwd, right);
        float tv = Mathf.Tan(vfovDeg * Mathf.Deg2Rad * 0.5f), th = tv * w / h;
        cs.SetVector("_CamPos", pos); cs.SetVector("_CamFwd", fwd);
        cs.SetVector("_CamRight", right * th); cs.SetVector("_CamUp", up * tv);
        cs.SetVector("_LightDir", lightDir);
    }
    void Dispatch(int kernel, RayTracingAccelerationStructure prim, RayTracingAccelerationStructure shad, float bias, int w, int h)
    {
        cs.SetVector("_Params", new Vector4(w, h, bias, 1e7f));
        cs.SetRayTracingAccelerationStructure(kernel, "_TlasPrimary", prim);
        cs.SetRayTracingAccelerationStructure(kernel, "_TlasShadow", shad);
        cs.SetTexture(kernel, "_Result", GetRT(w, h));
        cs.Dispatch(kernel, (w + 7) / 8, (h + 7) / 8, 1);
    }
    Vector4[] Read(int w, int h)
    {
        var req = AsyncGPUReadback.Request(GetRT(w, h), 0, TextureFormat.RGBAFloat);
        req.WaitForCompletion();
        if (req.hasError) throw new System.Exception("readback error");
        return req.GetData<Vector4>().ToArray();
    }
    bool rebuildBeforeTrace = true;   // false 로 두면 다른 RTAS 를 Build 한 뒤 예전 RTAS 가 일부 인스턴스를 놓친다 (2026-11-27 확인)
    Vector4[] Trace(int kernel, RayTracingAccelerationStructure prim, RayTracingAccelerationStructure shad, float bias, int w, int h)
    {
        if (rebuildBeforeTrace) { prim.Build(); if (shad != prim) shad.Build(); }
        Dispatch(kernel, prim, shad, bias, w, h);
        return Read(w, h);
    }
    double TraceMs(int kernel, RayTracingAccelerationStructure prim, RayTracingAccelerationStructure shad, float bias, int w, int h, int n = 400)
    {
        Trace(kernel, prim, shad, bias, w, h);
        double best = double.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++) Dispatch(kernel, prim, shad, bias, w, h);
            Read(w, h);
            double t1 = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            for (int i = 0; i < 10 + n; i++) Dispatch(kernel, prim, shad, bias, w, h);
            Read(w, h);
            best = System.Math.Min(best, (sw.Elapsed.TotalMilliseconds - t1) / n);
        }
        return best;
    }
    void SavePng(Vector4[] px, int w, int h, string name)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        var cols = new Color32[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                Vector4 p = px[y * w + x];
                Color32 c;
                if (p.x < 0) c = new Color32(28, 34, 48, 255);
                else
                {
                    uint hsh = (uint)p.w * 2654435761u ^ ((uint)p.z + 1u) * 40503u;
                    float tint = 0.72f + 0.28f * ((hsh >> 8) & 0xFF) / 255f;
                    float v = (p.y > 0.5f ? 1f : 0.32f) * tint;
                    Color baseCol = Color.HSVToRGB((((uint)p.z * 0.61803f) % 1f), 0.22f, 1f);
                    c = (Color32)(baseCol * v);
                    c.a = 255;
                }
                cols[(h - 1 - y) * w + x] = c;
            }
        tex.SetPixels32(cols); tex.Apply();
        System.IO.File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
    }
    (int hit, int shadowed) Count(Vector4[] px) => (px.Count(p => p.x >= 0), px.Count(p => p.x >= 0 && p.y < 0.5f));

    const int W = 1024, H = 1024;
    MeshletAsset LoadLod(string name) => AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{name}_LOD.asset");

    // ================= T1 / T2 / T4: 에셋별 =================
    foreach (string name in new[] { "Gate_400_01_LOD0_Meshlets", "CherryTree_01_LOD0_Meshlets", "Cliff_02_LOD0_Meshlets" })
    {
        try
        {
            var a = LoadLod(name);
            Mesh mesh = a.sourceMesh;
            float R = a.localBounds.extents.magnitude;
            Vector3 C = a.localBounds.center;
            Log($"\n=== {name}: verts {a.vertices.Length} (source {a.sourceVertexCount}), source tris {a.sourceTriangleCount}, meshlets {a.meshletCount} (L0 {a.baseMeshletCount}), levels {a.lodLevelCount}, R {R:F3}");

            var (idx0, ranges0) = Flatten(a, m => a.IsBaseMeshlet(m));
            var vb = MakeVertexBuffer(a);
            var ib0 = MakeIndexBuffer(idx0);
            Log($"L0 flat: {idx0.Length / 3} tris, vertex {a.vertices.Length * 48 / 1024.0:F0} KB + index {idx0.Length * 4 / 1024.0:F0} KB (meshlet 포맷 인덱스 {(a.meshletTriangles.Length * 4 + a.meshletVertices.Length * 4) / 1024.0:F0} KB), {vbTargetNote}");

            // A: 원본 Mesh
            var rtA = NewRtas();
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                var cfg = new RayTracingMeshInstanceConfig(mesh, (uint)s, mat) { subMeshFlags = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly, enableTriangleCulling = false };
                rtA.AddInstance(cfg, Matrix4x4.identity, null, (uint)s);
            }
            var sw = Stopwatch.StartNew();
            rtA.Build();
            SetCamera(C + new Vector3(1f, 0.5f, -1f).normalized * R * 2.6f, C, 40f, W, H);
            var pxA = Trace(kTrace, rtA, rtA, R * 1e-3f, W, H);
            double buildA = sw.Elapsed.TotalMilliseconds;

            // B: meshlet 버퍼
            var rtB = NewRtas();
            AddGeometry(rtB, a, vb, ib0, ranges0, Matrix4x4.identity);
            sw.Restart();
            rtB.Build();
            var pxB = Trace(kTrace, rtB, rtB, R * 1e-3f, W, H);
            double buildB = sw.Elapsed.TotalMilliseconds;

            int maskDiff = 0, shadowDiff = 0, idDiff = 0; double maxDt = 0;
            for (int i = 0; i < pxA.Length; i++)
            {
                bool ha = pxA[i].x >= 0, hb = pxB[i].x >= 0;
                if (ha != hb) { maskDiff++; continue; }
                if (!ha) continue;
                maxDt = System.Math.Max(maxDt, System.Math.Abs(pxA[i].x - pxB[i].x));
                if ((pxA[i].y < 0.5f) != (pxB[i].y < 0.5f)) shadowDiff++;
                if (pxA[i].z != pxB[i].z) idDiff++;
            }
            var (hitA, shA) = Count(pxA);
            Log($"T1 Mesh BLAS vs meshlet-buffer BLAS ({W}x{H}): hit px {hitA}, 실루엣 불일치 {maskDiff}, 그림자 불일치 {shadowDiff}, 서브메시 ID 불일치 {idDiff}, max |dt| {maxDt:G4} (R 대비 {maxDt / R:G3}), 그림자 px {shA}");
            Log($"T2 크기: Mesh RTAS {rtA.GetSize() / 1024.0:F0} KB / meshlet-buffer RTAS {rtB.GetSize() / 1024.0:F0} KB; 빌드+첫 추적 {buildA:F1} / {buildB:F1} ms; 추적 {W}x{H} 1차+그림자 {TraceMs(kTrace, rtB, rtB, R * 1e-3f, W, H):F3} ms");
            SavePng(pxB, W, H, $"{name}_L0_rt.png");
            ulong sizeB0 = rtB.GetSize();

            // T4: LOD 컷을 그림자 레이용 프록시로
            float[] biasF = { 0.0005f, 0.002f, 0.005f, 0.01f, 0.02f };
            var truth = biasF.Select(bf => Trace(kTrace, rtB, rtB, R * bf, W, H)).ToArray();
            foreach (float f in new[] { 0.001f, 0.003f, 0.01f, 0.03f })
            {
                float e = f * R;
                var (idx, ranges) = Flatten(a, m => a.lods[m].selfError <= e && a.lods[m].parentError > e);
                var ib = MakeIndexBuffer(idx);
                var rtC = NewRtas();
                AddGeometry(rtC, a, vb, ib, ranges, Matrix4x4.identity);
                rtC.Build();
                var pxC = Trace(kTrace, rtC, rtC, R * 1e-3f, W, H);
                int sil = 0; double sumDt = 0; int both = 0;
                for (int i = 0; i < pxC.Length; i++)
                {
                    bool h0 = pxB[i].x >= 0, h1 = pxC[i].x >= 0;
                    if (h0 != h1) sil++;
                    else if (h0) { sumDt += System.Math.Abs(pxB[i].x - pxC[i].x); both++; }
                }
                var line = new StringBuilder($"T4 컷 오차 {f * 100:F1}% R: {idx.Length / 3} tris ({100.0 * idx.Length / idx0.Length:F1}%), RTAS {rtC.GetSize() / 1024.0:F0} KB, 1차 레이 실루엣 차이 {100.0 * sil / hitA:F2}% 평균 |dt| {(both > 0 ? sumDt / both / R * 100 : 0):F3}% R | 그림자 프록시 (1차=L0, 그림자=컷) 거짓 그림자 / 놓친 그림자 % @bias:");
                for (int b = 0; b < biasF.Length; b++)
                {
                    var px = Trace(kTrace, rtB, rtC, R * biasF[b], W, H);
                    int falseSh = 0, missSh = 0, hits = 0;
                    for (int i = 0; i < px.Length; i++)
                    {
                        if (px[i].x < 0) continue;
                        hits++;
                        bool s1 = px[i].y < 0.5f, s0 = truth[b][i].y < 0.5f;
                        if (s1 && !s0) falseSh++; else if (!s1 && s0) missSh++;
                    }
                    line.Append($" [{biasF[b] * 100:F2}%R: {100.0 * falseSh / hits:F2} / {100.0 * missSh / hits:F2}]");
                    if (hits != hitA) line.Append($" (!! 1차 hit {hits} != {hitA})");
                    if (f == 0.01f && (b == 0 || b == 3)) SavePng(px, W, H, $"{name}_proxy1pct_bias{biasF[b] * 100:F2}.png");
                }
                Log(line.ToString());
            }
            // 다른 RTAS 를 여러 번 Build 한 뒤: 재빌드 없이 예전 RTAS 를 쓰면?
            rebuildBeforeTrace = false;
            var pxStale = Trace(kTrace, rtB, rtB, R * 1e-3f, W, H);
            rebuildBeforeTrace = true;
            var pxFresh = Trace(kTrace, rtB, rtB, R * 1e-3f, W, H);
            Log($"재빌드 없이 다시 추적: hit {Count(pxStale).hit} (처음 {hitA}) / Build 후 {Count(pxFresh).hit}; meshlet-buffer RTAS 크기 처음 {sizeB0 / 1024.0:F0} KB → 지금 {rtB.GetSize() / 1024.0:F0} KB, Mesh RTAS {rtA.GetSize() / 1024.0:F0} KB");
        }
        catch (System.Exception e) { Log("EXCEPTION " + name + ": " + e); }
    }

    // ================= T3: 인스턴스 1 만 개 =================
    try
    {
        var a = LoadLod("Gate_400_01_LOD0_Meshlets");
        float R = a.localBounds.extents.magnitude;
        var (idx0, ranges0) = Flatten(a, m => a.IsBaseMeshlet(m));
        var vb = MakeVertexBuffer(a);
        var ib0 = MakeIndexBuffer(idx0);
        const int N = 100;
        float spacing = R * 2.2f;
        var rt = NewRtas();
        var handles = new List<int>();
        var mats = new List<Matrix4x4>();
        var sw = Stopwatch.StartNew();
        for (int z = 0; z < N; z++)
            for (int x = 0; x < N; x++)
            {
                var m = Matrix4x4.TRS(new Vector3(x * spacing, 0, z * spacing), Quaternion.Euler(0, (x * 37 + z * 11) % 360, 0), Vector3.one);
                mats.Add(m);
                handles.AddRange(AddGeometry(rt, a, vb, ib0, ranges0, m));
            }
        double addMs = sw.Elapsed.TotalMilliseconds;
        const int TW = 1920, TH = 1080;
        Vector3 center = new Vector3(N * spacing * 0.5f, 0, N * spacing * 0.5f);
        SetCamera(new Vector3(-spacing * 2, R * 6f, -spacing * 2), center + new Vector3(0, -R * 4, 0), 60f, TW, TH);
        sw.Restart();
        rt.Build();
        var px = Trace(kTrace, rt, rt, R * 1e-3f, TW, TH);
        double buildMs = sw.Elapsed.TotalMilliseconds;
        var (hit, shadowed) = Count(px);
        Log($"\n=== T3 Gate x {N * N} 인스턴스 (TLAS 인스턴스 {handles.Count}, BLAS 는 서브메시 {ranges0.Count} 개 공유, 총 {(long)idx0.Length / 3 * N * N / 1e6:F0} M tris)");
        Log($"AddInstance CPU {addMs:F1} ms, Build+첫 추적 {buildMs:F1} ms, RTAS 크기 {rt.GetSize() / 1048576.0:F1} MB, hit {100.0 * hit / px.Length:F1}% 그림자 {100.0 * shadowed / System.Math.Max(1, hit):F1}%");
        Log($"추적 {TW}x{TH} 1차+그림자 {TraceMs(kTrace, rt, rt, R * 1e-3f, TW, TH):F3} ms");
        SavePng(px, TW, TH, "gate_10k_instances_rt.png");
        // 모든 인스턴스 이동 → TLAS 재빌드. (11 회 − 1 회) / 10 으로 리드백 지연을 뺀다.
        int perInst = ranges0.Count;
        double cpuUpdate = 0;
        double Rebuild(int times, float offset)
        {
            var swr = Stopwatch.StartNew();
            for (int t = 0; t < times; t++)
            {
                var swc = Stopwatch.StartNew();
                for (int i = 0; i < mats.Count; i++)
                {
                    var m = mats[i]; m.m13 += offset * (t + 1);
                    for (int k = 0; k < perInst; k++) rt.UpdateInstanceTransform(handles[i * perInst + k], m);
                }
                cpuUpdate = swc.Elapsed.TotalMilliseconds;
                rt.Build();
            }
            Dispatch(kTrace, rt, rt, R * 1e-3f, 64, 64); Read(64, 64);
            return swr.Elapsed.TotalMilliseconds;
        }
        Rebuild(1, 0.01f);
        double best = double.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            double t1 = Rebuild(1, 0.02f), t11 = Rebuild(11, 0.03f);
            best = System.Math.Min(best, (t11 - t1) / 10.0);
        }
        Log($"전체 인스턴스 ({handles.Count}) 트랜스폼 갱신 + TLAS 재빌드: {best:F2} ms / 회 (그 중 UpdateInstanceTransform CPU {cpuUpdate:F2} ms)");
    }
    catch (System.Exception e) { Log("EXCEPTION T3: " + e); }

    // ================= T5: 알파 테스트 (꽃잎) =================
    try
    {
        var a = LoadLod("CherryTree_01_LOD0_Meshlets");
        float R = a.localBounds.extents.magnitude;
        Vector3 C = a.localBounds.center;
        var sceneTree = Object.FindObjectsByType<MeshletRenderer>(FindObjectsInactive.Include).FirstOrDefault(r => r.asset != null && r.asset.sourceMesh == a.sourceMesh && r.materials != null && r.materials.Count > 3);
        if (sceneTree == null) throw new System.Exception("씬에 CherryTree MeshletRenderer 없음 (머티리얼을 못 찾음)");
        int leafSub = -1; MeshletMaterialInfo leafInfo = default;
        for (int s = 0; s < sceneTree.materials.Count; s++)
        {
            var info = MeshletMaterialReader.Read(sceneTree.materials[s]);
            Log($"  서브메시 {s}: {sceneTree.materials[s].name} alphaClip {info.alphaClip} cutoff {info.alphaCutoff} tris {a.GetSubmesh(s).triangleCount}");
            if (s == 3) { leafSub = s; leafInfo = info; }   // 꽃잎 (CherryAtlas) — 네 머티리얼 모두 alphaClip 이라 이름으로 고정
        }
        if (leafSub < 0 || leafInfo.baseMap == null) throw new System.Exception("알파 클립 서브메시 / 베이스맵 없음");
        var (idx0, ranges0) = Flatten(a, m => a.IsBaseMeshlet(m));
        var vb = MakeVertexBuffer(a);
        var ib0 = MakeIndexBuffer(idx0);
        var rt = NewRtas();
        AddGeometry(rt, a, vb, ib0, ranges0, Matrix4x4.identity, leafSub);
        rt.Build();
        var leafRange = ranges0.First(r => r.sub == leafSub);
        cs.SetBuffer(kAlpha, "_Vertices", vb); cs.SetBuffer(kAlpha, "_Indices", ib0);
        cs.SetTexture(kAlpha, "_AlphaTex", leafInfo.baseMap);
        cs.SetVector("_AlphaParams", new Vector4(leafInfo.alphaCutoff, leafSub, leafRange.start, 0));
        SetCamera(C + new Vector3(1f, 0.5f, -1f).normalized * R * 2.6f, C, 40f, W, H);
        var pxO = Trace(kTrace, rt, rt, R * 1e-3f, W, H);
        var pxT = Trace(kAlpha, rt, rt, R * 1e-3f, W, H);
        var (hitO, shO) = Count(pxO); var (hitT, shT) = Count(pxT);
        Log($"\n=== T5 CherryTree 알파 테스트 (서브메시 {leafSub}, cutoff {leafInfo.alphaCutoff}, {leafRange.count / 3} tris, {vbTargetNote})");
        Log($"불투명 강제: hit {hitO} px, 그림자 {100.0 * shO / hitO:F1}% | 알파 테스트: hit {hitT} px ({100.0 * hitT / hitO:F1}%), 그림자 {100.0 * shT / hitT:F1}%");
        Log($"추적 {W}x{H}: 불투명 강제 {TraceMs(kTrace, rt, rt, R * 1e-3f, W, H):F3} ms, 알파 테스트 {TraceMs(kAlpha, rt, rt, R * 1e-3f, W, H):F3} ms");
        SavePng(pxO, W, H, "cherry_opaque_rt.png"); SavePng(pxT, W, H, "cherry_alphatest_rt.png");
        // 가까이서 (화면을 꽃잎이 채움 — 최악에 가까운 경우)
        SetCamera(C + new Vector3(1f, 0.6f, -1f).normalized * R * 0.9f, C + Vector3.up * R * 0.2f, 40f, 1920, 1080);
        var pxNear = Trace(kAlpha, rt, rt, R * 1e-3f, 1920, 1080);
        Log($"가까이 1920x1080 (hit {100.0 * Count(pxNear).hit / pxNear.Length:F0}%): 불투명 강제 {TraceMs(kTrace, rt, rt, R * 1e-3f, 1920, 1080):F3} ms, 알파 테스트 {TraceMs(kAlpha, rt, rt, R * 1e-3f, 1920, 1080):F3} ms");
        SavePng(pxNear, 1920, 1080, "cherry_alphatest_near_rt.png");

        // ---- T6: 숲 (CherryTree 14,400 그루, 꽃잎 알파 테스트) ----
        const int FN = 120;
        float fsp = R * 0.9f;
        var rtF = NewRtas();
        var rnd = new System.Random(1);
        var swf = Stopwatch.StartNew();
        for (int z = 0; z < FN; z++)
            for (int x = 0; x < FN; x++)
            {
                var m = Matrix4x4.TRS(new Vector3((x + (float)rnd.NextDouble() * 0.5f) * fsp, 0, (z + (float)rnd.NextDouble() * 0.5f) * fsp),
                    Quaternion.Euler(0, (float)rnd.NextDouble() * 360f, 0), Vector3.one * (0.8f + 0.4f * (float)rnd.NextDouble()));
                AddGeometry(rtF, a, vb, ib0, ranges0, m, leafSub);
            }
        double addF = swf.Elapsed.TotalMilliseconds;
        swf.Restart();
        rtF.Build();
        float ext = FN * fsp;
        SetCamera(new Vector3(-R * 3, R * 6, -R * 3), new Vector3(ext * 0.3f, 0, ext * 0.3f), 60f, 1920, 1080);
        Trace(kTrace, rtF, rtF, R * 1e-3f, 64, 64);
        Log($"\n=== T6 숲: CherryTree x {FN * FN} (TLAS 인스턴스 {FN * FN * ranges0.Count}, {(long)idx0.Length / 3 * FN * FN / 1e6:F0} M tris), AddInstance CPU {addF:F0} ms, Build+첫 추적 {swf.Elapsed.TotalMilliseconds:F0} ms, RTAS {rtF.GetSize() / 1048576.0:F1} MB");
        var views = new (string name, Vector3 pos, Vector3 target)[]
        {
            ("aerial", new Vector3(-R * 3, R * 6, -R * 3), new Vector3(ext * 0.3f, 0, ext * 0.3f)),
            ("ground", new Vector3(ext * 0.5f, R * 0.22f, ext * 0.25f), new Vector3(ext * 0.55f, R * 0.3f, ext * 0.9f)),
            ("canopy", new Vector3(ext * 0.5f, R * 0.75f, ext * 0.25f), new Vector3(ext * 0.55f, R * 0.7f, ext * 0.9f)),
        };
        foreach (var v in views)
        {
            SetCamera(v.pos, v.target, 60f, 1920, 1080);
            var pO = Trace(kTrace, rtF, rtF, R * 1e-3f, 1920, 1080);
            var pT = Trace(kAlpha, rtF, rtF, R * 1e-3f, 1920, 1080);
            double msO = TraceMs(kTrace, rtF, rtF, R * 1e-3f, 1920, 1080, 60), msT = TraceMs(kAlpha, rtF, rtF, R * 1e-3f, 1920, 1080, 60);
            Log($"{v.name} 1920x1080: 불투명 강제 hit {100.0 * Count(pO).hit / pO.Length:F0}% {msO:F2} ms | 알파 테스트 hit {100.0 * Count(pT).hit / pT.Length:F0}% 그림자 {100.0 * Count(pT).shadowed / System.Math.Max(1, Count(pT).hit):F0}% {msT:F2} ms");
            SavePng(pT, 1920, 1080, $"forest_{v.name}_alphatest_rt.png");
        }
    }
    catch (System.Exception e) { Log("EXCEPTION T5: " + e); }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    foreach (var r in structs) r?.Dispose();
    foreach (var b in buffers) b?.Dispose();
    for (int i = temps.Count - 1; i >= 0; --i)
        if (temps[i] != null) Object.DestroyImmediate(temps[i]);
    AssetDatabase.DeleteAsset(kTmpDir);
}
Log("DONE");
return sb.ToString();
