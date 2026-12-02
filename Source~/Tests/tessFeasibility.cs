// Meshlet 테셀레이션 적용 가능성 확인 (2026-11-27, unity script eval, EDIT mode). 렌더러 / 플러그인 코드는 건드리지 않는다.
//   A. 런타임 변위 (노멀 방향) 를 할 때 틈이 벌어질 정점 비율 — 같은 위치인데 노멀이 다른 정점 (하드 에지) / UV 만 다른 정점 (UV 이음매)
//   B. 빌드 시점 테셀레이션: Cliff 원본을 1→4 분할 1 회 (x4) / 2 회 (x16) + 절차적 변위 → 기존 LOD 빌더로 메모리 빌드 (저장 안 함)
//      빌드 시간 / 크기 / 검증, 같은 화면에서 base vs x4 vs x16 렌더 시간과 컷 삼각형 수 (가까이 / 중간 / 멀리 / 1 만 격자)
// 결과: %TEMP%/hms-tess/feasibility.txt, 이미지 Captures/2026-11-27_meshlet-tessellation/.
using UnityEngine;
using UnityEditor;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;

var sb = new StringBuilder();
string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-tess");
System.IO.Directory.CreateDirectory(outDir);
string outFile = System.IO.Path.Combine(outDir, "feasibility.txt");
string capDir = "Captures/2026-11-27_meshlet-tessellation";
System.IO.Directory.CreateDirectory(capDir);
void Log(string s) { sb.AppendLine(s); System.IO.File.WriteAllText(outFile, sb.ToString()); }
var temps = new List<Object>();
const bool kValidate = true;   // 검증은 x4 7 s / x16 17 s — 렌더만 다시 잴 때 false
const string kLodDir = "Assets/_HuskyWork/MeshShader/Meshlets/LOD/";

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
    // ================= A. 이음매 통계 =================
    Log("=== A. 변위 시 틈 위험 (원본 정점 기준) ===");
    foreach (string n in new[] { "Cliff_02_LOD0_Meshlets", "Gate_400_01_LOD0_Meshlets", "Hull_Meshlets", "CherryTree_01_LOD0_Meshlets" })
    {
        var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(kLodDir + n + "_LOD.asset");
        Mesh mesh = a.sourceMesh;
        var pos = mesh.vertices; var nrm = mesh.normals; var uv = mesh.uv;
        var groups = new Dictionary<Vector3, List<int>>();
        for (int i = 0; i < pos.Length; i++)
        {
            if (!groups.TryGetValue(pos[i], out var l)) groups[pos[i]] = l = new List<int>(1);
            l.Add(i);
        }
        int hard = 0, uvOnly = 0;
        foreach (var g in groups.Values)
        {
            if (g.Count < 2) continue;
            bool normalSplit = false, uvSplit = false;
            for (int i = 1; i < g.Count; i++)
            {
                if (Vector3.Dot(nrm[g[0]], nrm[g[i]]) < 0.9998f) normalSplit = true;
                if (uv.Length == pos.Length && (uv[g[0]] - uv[g[i]]).sqrMagnitude > 1e-10f) uvSplit = true;
            }
            if (normalSplit) hard += g.Count; else if (uvSplit) uvOnly += g.Count;
        }
        int tris = mesh.triangles.Length / 3;
        Log($"{n}: 정점 {pos.Length}, 삼각형 {tris} (정점/삼각형 {pos.Length / (float)tris:F2}), 고유 위치 {groups.Count} | 노멀이 갈라진 정점 (하드 에지) {100.0 * hard / pos.Length:F1}%, UV 만 갈라진 정점 {100.0 * uvOnly / pos.Length:F1}%");
    }

    // ================= B. 빌드 시점 테셀레이션 =================
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(kLodDir + "Cliff_02_LOD0_Meshlets_LOD.asset");
    Mesh src = saved.sourceMesh;
    float R = saved.localBounds.extents.magnitude;
    Vector3 C = saved.localBounds.center;

    float Height(Vector3 p)
    {
        float h = 0f, amp = 0.25f, f = 1f / 0.6f;   // 옥타브 0 이 대략 ±5 cm
        for (int o = 0; o < 3; o++)
        {
            float x = p.x * f + 13.1f * o, y = p.y * f + 7.7f * o, z = p.z * f + 3.3f * o;
            h += amp * ((Mathf.PerlinNoise(x, y) + Mathf.PerlinNoise(y + 17.3f, z) + Mathf.PerlinNoise(z + 31.7f, x + 5.1f)) / 3f - 0.5f);
            amp *= 0.5f; f *= 2f;
        }
        return h;
    }
    Mesh Tessellate(Mesh m, int levels, bool displace, out double avgEdge, out string dispInfo)
    {
        var pos = new List<Vector3>(m.vertices); var nrm = new List<Vector3>(m.normals); var uv = new List<Vector2>(m.uv);
        var subs = new List<int[]>();
        for (int s = 0; s < m.subMeshCount; s++) subs.Add(m.GetTriangles(s));
        for (int level = 0; level < levels; level++)
        {
            var mid = new Dictionary<(int, int), int>();
            int Mid(int a, int b)
            {
                var key = a < b ? (a, b) : (b, a);
                if (mid.TryGetValue(key, out int v)) return v;
                v = pos.Count;
                pos.Add((pos[key.Item1] + pos[key.Item2]) * 0.5f);
                nrm.Add((nrm[key.Item1] + nrm[key.Item2]).normalized);
                uv.Add((uv[key.Item1] + uv[key.Item2]) * 0.5f);
                mid[key] = v;
                return v;
            }
            for (int s = 0; s < subs.Count; s++)
            {
                int[] t = subs[s];
                var o = new int[t.Length * 4];
                for (int i = 0, k = 0; i < t.Length; i += 3)
                {
                    int a = t[i], b = t[i + 1], c = t[i + 2];
                    int ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                    o[k++] = a; o[k++] = ab; o[k++] = ca;
                    o[k++] = ab; o[k++] = b; o[k++] = bc;
                    o[k++] = ca; o[k++] = bc; o[k++] = c;
                    o[k++] = ab; o[k++] = bc; o[k++] = ca;
                }
                subs[s] = o;
            }
        }
        // 위치로 용접한 그룹: 변위 방향 (매끈한 노멀) 과 높이가 같은 위치에서 같아야 틈이 없다
        dispInfo = "변위 없음";
        var groupOf = new int[pos.Count];
        var groupIds = new Dictionary<Vector3, int>();
        for (int i = 0; i < pos.Count; i++)
        {
            if (!groupIds.TryGetValue(pos[i], out int g)) groupIds[pos[i]] = g = groupIds.Count;
            groupOf[i] = g;
        }
        if (displace)
        {
            // 면 노멀을 위치 그룹에 누적 (변위 전 / 후) — 원래 노멀 (매끈한 셰이딩) 에 변위로 생긴 기울기 차이만 더한다
            Vector3[] FaceNormals()
            {
                var acc = new Vector3[groupIds.Count];
                foreach (var t in subs)
                    for (int i = 0; i < t.Length; i += 3)
                    {
                        Vector3 fn = Vector3.Cross(pos[t[i + 1]] - pos[t[i]], pos[t[i + 2]] - pos[t[i]]);
                        acc[groupOf[t[i]]] += fn; acc[groupOf[t[i + 1]]] += fn; acc[groupOf[t[i + 2]]] += fn;
                    }
                for (int g = 0; g < acc.Length; g++) acc[g] = acc[g].normalized;
                return acc;
            }
            var flat = FaceNormals();
            var smooth = new Vector3[groupIds.Count];
            for (int i = 0; i < pos.Count; i++) smooth[groupOf[i]] += nrm[i];
            double sq = 0; float hMin = float.MaxValue, hMax = float.MinValue;
            for (int i = 0; i < pos.Count; i++)
            {
                float h = Height(pos[i]);
                sq += h * h; hMin = Mathf.Min(hMin, h); hMax = Mathf.Max(hMax, h);
                pos[i] += smooth[groupOf[i]].normalized * h;
            }
            dispInfo = $"변위 {hMin * 100:F1} ~ {hMax * 100:F1} cm, RMS {System.Math.Sqrt(sq / pos.Count) * 100:F1} cm";
            var bumped = FaceNormals();
            for (int i = 0; i < pos.Count; i++) nrm[i] = (nrm[i] + bumped[groupOf[i]] - flat[groupOf[i]]).normalized;
        }
        double sum = 0; long count = 0;
        foreach (var t in subs)
            for (int i = 0; i < t.Length; i += 3) { sum += (pos[t[i]] - pos[t[i + 1]]).magnitude + (pos[t[i + 1]] - pos[t[i + 2]]).magnitude + (pos[t[i + 2]] - pos[t[i]]).magnitude; count += 3; }
        avgEdge = sum / count;
        var mesh = new Mesh { name = m.name + "_tess" + levels, hideFlags = HideFlags.DontSave, indexFormat = IndexFormat.UInt32 };
        mesh.SetVertices(pos); mesh.SetNormals(nrm); mesh.SetUVs(0, uv);
        mesh.subMeshCount = subs.Count;
        for (int s = 0; s < subs.Count; s++) mesh.SetTriangles(subs[s], s);
        mesh.RecalculateBounds(); mesh.RecalculateTangents();
        temps.Add(mesh);
        return mesh;
    }
    long AssetBytes(MeshletAsset a) => (long)a.vertices.Length * 48 + a.meshlets.Length * 16L + a.meshletVertices.Length * 4L + a.meshletTriangles.Length * 4L + a.bounds.Length * 48L + a.lods.Length * 48L;

    Tessellate(src, 0, false, out double edge0, out _);
    Log($"\n=== B. 빌드 시점 테셀레이션: {src.name} (삼각형 {saved.sourceTriangleCount}, R {R:F2} m, 평균 변 {edge0 * 100:F1} cm), 절차적 변위 (파장 60 / 30 / 15 cm) ===");
    Log($"base: 정점 {saved.vertices.Length}, meshlet {saved.meshletCount} (L0 {saved.baseMeshletCount}), 레벨 {saved.lodLevelCount}, {AssetBytes(saved) / 1048576.0:F2} MB");
    var variants = new List<(string name, MeshletAsset asset)> { ("base", saved) };
    foreach (int levels in new[] { 1, 2 })
    {
        var sw = Stopwatch.StartNew();
        Mesh tm = Tessellate(src, levels, true, out double edge, out string dispInfo);
        double tessMs = sw.Elapsed.TotalMilliseconds;
        var a = ScriptableObject.CreateInstance<MeshletAsset>();
        a.hideFlags = HideFlags.DontSave; a.name = $"Cliff_x{1 << (2 * levels)}"; a.sourceMesh = tm; a.settings = saved.settings.Clone();
        sw.Restart();
        a.SetData(MeshletLodBuilder.Build(tm, a.settings));
        double buildMs = sw.Elapsed.TotalMilliseconds;
        temps.Add(a);
        variants.Add(($"x{1 << (2 * levels)}", a));
        Log($"x{1 << (2 * levels)}: 삼각형 {a.sourceTriangleCount} (평균 변 {edge * 100:F1} cm, {dispInfo}), 정점 {a.vertices.Length}, meshlet {a.meshletCount} (L0 {a.baseMeshletCount}), 레벨 {a.lodLevelCount}, {AssetBytes(a) / 1048576.0:F2} MB | 분할+변위 {tessMs:F0} ms, LOD 빌드 {buildMs / 1000:F1} s");
        if (kValidate) try
        {
            sw.Restart();
            var rep = MeshletLodValidator.Validate(a);
            Log($"   검증 {(rep.ok ? "OK" : "FAIL")} (오류 {rep.errorCount}, 단조 위반 {rep.monotonicViolations}, 잠긴 경계 손실 {rep.lockedEdgesMissing}/{rep.lockedEdgesChecked}, {sw.Elapsed.TotalSeconds:F1} s) {string.Join(" / ", rep.messages.Take(3))}");
        }
        catch (System.Exception e) { Log("   검증 예외: " + e.Message); }
    }

    // ---- 렌더 ----
    const int W = 1920, H = 1080, kRounds = 5, kN = 4;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create(); temps.Insert(0, rt);
    var camGo = new GameObject("HMS_TessCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = new Color(0.1f, 0.12f, 0.16f);
    var acd = camGo.AddComponent<UniversalAdditionalCameraData>();
    acd.renderPostProcessing = false; acd.antialiasing = AntialiasingMode.None; acd.renderShadows = false;
    var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
    temps.Add(tex);
    double Measure()
    {
        cam.Render(); cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < kN; ++i) cam.Render();
        AsyncGPUReadback.Request(rt).WaitForCompletion();
        return sw.Elapsed.TotalMilliseconds / kN;
    }
    void SavePng(string name)
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        System.IO.File.WriteAllBytes(capDir + "/" + name, tex.EncodeToPNG());
    }
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }
    // CPU 컷 (컬링 전): 투영(self) ≤ 1 < 투영(parent), 렌더러와 같은 식
    (int meshlets, long tris) Cut(MeshletAsset a, Vector3 camLocal, float near)
    {
        float projScale = H * 0.5f / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        int n = 0; long t = 0;
        for (int m = 0; m < a.meshletCount; m++)
        {
            var l = a.lods[m];
            if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camLocal, near, projScale) <= 1f &&
                MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camLocal, near, projScale) > 1f) { n++; t += a.meshlets[m].triangleCount; }
        }
        return (n, t);
    }
    // 머티리얼: 회색 URP Lit (Cliff 의 LayeredLit 그래프는 meshlet 에서 근사라 색이 달라 변위가 잘 안 보인다)
    var gray = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
    gray.SetColor("_BaseColor", new Color(0.55f, 0.55f, 0.55f)); gray.SetFloat("_Smoothness", 0.2f);
    temps.Add(gray);
    MeshletRenderer MakeRenderer(string name, MeshletAsset a, Vector3 p, MeshletDebugMode mode, bool instanced = false)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = p;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = Enumerable.Repeat(gray, Mathf.Max(1, a.submeshCount)).ToList(); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = mode;
        r.instancing = instanced ? MeshletInstancingMode.Indirect : MeshletInstancingMode.Off; r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        return r;
    }
    void Run(string title, MeshletRenderer[] rs, Vector3 origin, (string name, Vector3 pos, Vector3 look)[] views, bool single, string pngPrefix)
    {
        foreach (var v in views)
        {
            camGo.transform.position = v.pos; camGo.transform.LookAt(v.look);
            void Apply(int c) { for (int i = 0; i < rs.Length; i++) rs[i].gameObject.SetActive(i == c); }
            var res = new List<double>[rs.Length];
            for (int c = 0; c < rs.Length; c++) { res[c] = new List<double>(); Apply(c); cam.Render(); cam.Render(); }
            for (int round = 0; round < kRounds; round++)
                for (int k = 0; k < rs.Length; k++)
                {
                    int c = (k + round) % rs.Length;
                    Apply(c);
                    res[c].Add(Measure());
                }
            var line = new StringBuilder($"{title} {v.name}:");
            for (int c = 0; c < rs.Length; c++)
            {
                line.Append($" | {variants[c].name} {Median(res[c]):0.00} ms");
                if (single) { var cut = Cut(variants[c].asset, v.pos - origin, cam.nearClipPlane); line.Append($" (컷 {cut.meshlets} meshlet / {cut.tris} tris)"); }
                if (pngPrefix != null) { Apply(c); SavePng($"{pngPrefix}_{v.name}_{variants[c].name}.png"); }
            }
            Log(line.ToString());
        }
        foreach (var r in rs) r.gameObject.SetActive(false);
    }

    Vector3 O = new Vector3(8000f, 300f, 8000f);
    cam.nearClipPlane = 0.05f; cam.farClipPlane = R * 400f;
    Vector3 dir = new Vector3(-0.35f, 0.25f, 1f).normalized;
    foreach (var mode in new[] { MeshletDebugMode.Lit, MeshletDebugMode.MeshletId })
    {
        var rs = variants.Select((v, i) => MakeRenderer($"HMS_Tess_{mode}_{i}", v.asset, O, mode)).ToArray();
        Log($"\n--- 한 개, {mode}, 1920x1080, LOD Auto 1 px (ms = cam.Render 1 회, URP 고정 비용 포함) ---");
        Run("single", rs, O, new[]
        {
            ("d0.35R", O + C + dir * R * 0.35f, O + C),
            ("d0.7R", O + C + dir * R * 0.7f, O + C),
            ("d1.5R", O + C + dir * R * 1.5f, O + C),
            ("d4R", O + C + dir * R * 4f, O + C),
            ("d16R", O + C + dir * R * 16f, O + C),
        }, true, mode == MeshletDebugMode.Lit ? "cliff_lit" : "cliff_id");
    }
    {
        var rs = variants.Select((v, i) =>
        {
            var r = MakeRenderer($"HMS_TessGrid_{i}", v.asset, O, MeshletDebugMode.Lit, true);
            r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
            r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3; r.SyncSubmeshVisibility();
            return r;
        }).ToArray();
        Log("\n--- 1 만 격자 (Indirect, Lit) ---");
        Run("grid 10k", rs, O, new[]
        {
            ("across", O + new Vector3(-R * 110f, R * 1.5f, 0f), O + new Vector3(R * 200f, R * -2f, 0f)),
            ("inside", O + new Vector3(R * 100f, R * 0.6f, R * 100f), O + new Vector3(R * 140f, R * 0.2f, R * 130f)),
        }, false, null);
    }
}
catch (System.Exception e) { Log("EXCEPTION: " + e); }
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
Log($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
Log("DONE");
return sb.ToString();
