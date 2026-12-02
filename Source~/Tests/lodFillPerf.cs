// 상위 레벨 meshlet 채움 — 렌더 시간 / 화질 비교 (unity script eval, EDIT mode). 변형 에셋은 메모리 빌드 (저장 안 함).
//   base = 저장된 에셋 (64v/124t 모든 레벨), A = 레벨 1 이상 128v/128t, B = 레벨 1 이상 Flex 분할 끔 + 최소 삼각형 82
// 장면: 숲 (CherryTree LOD 1.4 만 그루, Indirect, Lit, 그림자 끔) 항공 / 숲 속, Gate 1만 격자 (MeshletId), Cliff 1만 격자 (Lit).
// 같은 세션 번갈아 (라운드마다 순서 돌림) 중앙값 ms/render + 화질 (레벨 0 = LOD Off 대비 8×8 평균 PSNR, 밝은 픽셀 비율).
// Result -> %TEMP%/hms-lod/fill_perf.txt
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
var temps = new List<Object>();
const int kRounds = 4, kN = 4;
var variants = new (string name, System.Action<MeshletLodSettings> apply)[]
{
    ("base", null),
    ("A 128v", s => { s.upperLevelMaxVertices = 128; s.upperLevelMaxTriangles = 128; }),
    ("B flex", s => { s.upperLevelSplitFactor = 0f; s.upperLevelMinTriangles = 82; }),
};
List<Material> FindMaterials(Mesh mesh)
{
    var list = new List<Material>();
    var model = mesh ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GetAssetPath(mesh)) : null;
    if (model == null) return list;
    foreach (var mf in model.GetComponentsInChildren<MeshFilter>(true))
        if (mf.sharedMesh == mesh) { var rr = mf.GetComponent<MeshRenderer>(); if (rr) list.AddRange(rr.sharedMaterials); break; }
    return list;
}
MeshletAsset[] BuildVariants(string path)
{
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
    var result = new MeshletAsset[variants.Length];
    for (int i = 0; i < variants.Length; i++)
    {
        if (variants[i].apply == null) { result[i] = saved; continue; }
        var s = saved.settings.Clone();
        variants[i].apply(s.lod);
        var a = ScriptableObject.CreateInstance<MeshletAsset>();
        a.hideFlags = HideFlags.DontSave; a.name = saved.name + "_" + variants[i].name; a.sourceMesh = saved.sourceMesh; a.settings = s;
        a.SetData(MeshletLodBuilder.Build(saved.sourceMesh, s));
        temps.Add(a);
        result[i] = a;
    }
    return result;
}
try
{
    const int W = 1920, H = 1080;
    var rt = new RenderTexture(W, H, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.DontSave };
    rt.Create();
    temps.Insert(0, rt);
    var camGo = new GameObject("HMS_FillPerfCam") { hideFlags = HideFlags.DontSave };
    temps.Add(camGo);
    var cam = camGo.AddComponent<Camera>();
    cam.enabled = false; cam.targetTexture = rt; cam.fieldOfView = 60f;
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
    Color32[] Grab()
    {
        cam.Render(); cam.Render();
        var prev = RenderTexture.active; RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, W, H), 0, 0); tex.Apply(); RenderTexture.active = prev;
        return tex.GetPixels32();
    }
    double BoxPsnr(Color32[] a, Color32[] b)
    {
        const int k = 8; double se = 0; int n = 0;
        for (int y = 0; y + k <= H; y += k)
            for (int x = 0; x + k <= W; x += k)
            {
                double ar = 0, ag = 0, ab = 0, br = 0, bg = 0, bb = 0;
                for (int j = 0; j < k; j++) for (int i = 0; i < k; i++) { var p = a[(y + j) * W + x + i]; var q = b[(y + j) * W + x + i]; ar += p.r; ag += p.g; ab += p.b; br += q.r; bg += q.g; bb += q.b; }
                double d1 = (ar - br) / 64, d2 = (ag - bg) / 64, d3 = (ab - bb) / 64;
                se += d1 * d1 + d2 * d2 + d3 * d3; n += 3;
            }
        double mse = se / n;
        return mse <= 0 ? 99 : 10 * System.Math.Log10(255.0 * 255.0 / mse);
    }
    double Bright(Color32[] p) => 100.0 * p.Count(c => 0.299 * c.r + 0.587 * c.g + 0.114 * c.b > 200) / p.Length;
    double Median(List<double> l) { var v = l.OrderBy(x => x).ToList(); return 0.5 * (v[(v.Count - 1) / 2] + v[v.Count / 2]); }

    void Scene(string title, MeshletRenderer[] rs, (string name, Vector3 pos, Vector3 look)[] views, bool quality)
    {
        foreach (var v in views)
        {
            camGo.transform.position = v.pos; camGo.transform.LookAt(v.look);
            var res = new Dictionary<int, List<double>>();
            // 0 = LOD Off (base 에셋 레벨 0), 1.. = 변형 τ 1
            int configs = rs.Length + 1;
            void Apply(int c)
            {
                for (int i = 0; i < rs.Length; i++) rs[i].gameObject.SetActive(c == 0 ? i == 0 : i == c - 1);
                rs[0].lodMode = c == 0 ? MeshletLodMode.Off : MeshletLodMode.Auto;
            }
            for (int c = 0; c < configs; c++) { Apply(c); cam.Render(); cam.Render(); }
            for (int round = 0; round < kRounds; round++)
                for (int k = 0; k < configs; k++)
                {
                    int c = (k + round) % configs;
                    Apply(c);
                    double ms = Measure();
                    if (!res.TryGetValue(c, out var l)) res[c] = l = new List<double>();
                    l.Add(ms);
                }
            var line = new StringBuilder($"{title} {v.name}: LOD Off {Median(res[0]):0.00} ms");
            Color32[] reference = null;
            if (quality) { Apply(0); reference = Grab(); line.Append($" (bright {Bright(reference):0.00}%)"); }
            for (int i = 0; i < rs.Length; i++)
            {
                line.Append($" | {variants[i].name} {Median(res[i + 1]):0.00} ms");
                if (quality) { Apply(i + 1); var img = Grab(); line.Append($" (8x8 PSNR {BoxPsnr(reference, img):0.0} dB, bright {Bright(img):0.00}%)"); }
            }
            sb.AppendLine(line.ToString());
            sb.AppendLine("   raw: " + string.Join(" / ", Enumerable.Range(0, configs).Select(c => string.Join(" ", res[c].Select(x => x.ToString("0.00"))))));
        }
        foreach (var r in rs) r.gameObject.SetActive(false);
    }
    MeshletRenderer MakeRenderer(string name, MeshletAsset a, Vector3 pos, float scale, MeshletDebugMode mode)
    {
        var go = new GameObject(name) { hideFlags = HideFlags.DontSave };
        temps.Add(go);
        go.SetActive(false);
        go.transform.position = pos; go.transform.localScale = Vector3.one * scale;
        var r = go.AddComponent<MeshletRenderer>();
        r.asset = a; r.materials = FindMaterials(a.sourceMesh); r.renderInSceneView = false; r.collectStats = false; r.motionVectors = MeshletMotionVectorMode.Off;
        r.shadowCasting = ShadowCastingMode.Off; r.shadowProxyCaster = false; r.debugMode = mode;
        r.instancing = MeshletInstancingMode.Indirect; r.lodMode = MeshletLodMode.Auto; r.lodPixelError = 1f;
        return r;
    }

    // 숲
    {
        Vector3 O = new Vector3(4000f, 300f, 4000f);
        var groundMat = new Material(Shader.Find("Universal Render Pipeline/Lit")) { hideFlags = HideFlags.DontSave };
        temps.Add(groundMat);
        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.hideFlags = HideFlags.DontSave; temps.Add(ground);
        Object.DestroyImmediate(ground.GetComponent<Collider>());
        ground.transform.position = O; ground.transform.localScale = Vector3.one * 130f;
        ground.GetComponent<MeshRenderer>().sharedMaterial = groundMat;
        cam.nearClipPlane = 0.1f; cam.farClipPlane = 1500f; cam.clearFlags = CameraClearFlags.Skybox;
        var assets = BuildVariants(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
        var rng = new System.Random(2027);
        var trees = new List<Matrix4x4>();
        for (float x = -600f; x < 600f; x += 10f)
            for (float z = -600f; z < 600f; z += 10f)
            {
                var p = new Vector3(x + ((float)rng.NextDouble() - 0.5f) * 8f, 0f, z + ((float)rng.NextDouble() - 0.5f) * 8f);
                float s = 0.8f + 0.5f * (float)rng.NextDouble();
                if (new Vector2(p.x, p.z).magnitude < 115f) continue;
                trees.Add(Matrix4x4.TRS(p, Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f), Vector3.one * s));
            }
        var rs = assets.Select((a, i) => { var r = MakeRenderer("HMS_FillForest_" + i, a, O, 1f, MeshletDebugMode.Lit); r.SetInstances(trees, false); r.SyncSubmeshVisibility(); return r; }).ToArray();
        Scene("forest", rs, new[] { ("aerial", O + new Vector3(-700f, 200f, -700f), O), ("ground", O + new Vector3(-350f, 1.7f, -250f), O + new Vector3(-250f, 0f, -215f)) }, true);
        ground.SetActive(false);
    }
    // Gate / Cliff 1만 격자
    foreach (var (name, mode) in new[] { ("Gate_400_01_LOD0_Meshlets_LOD", MeshletDebugMode.MeshletId), ("Cliff_02_LOD0_Meshlets_LOD", MeshletDebugMode.Lit) })
    {
        var assets = BuildVariants($"{MeshShaderPaths.Meshlets}/LOD/{name}.asset");
        float R = assets[0].localBounds.extents.magnitude;
        Vector3 basePos = new Vector3(8000f, 300f, 8000f);
        cam.nearClipPlane = R * 0.01f; cam.farClipPlane = R * 400f; cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = Color.black;
        var rs = assets.Select((a, i) =>
        {
            var r = MakeRenderer($"HMS_FillGrid_{name}_{i}", a, basePos, 1f, mode);
            r.instanceSource = MeshletInstanceSource.Grid; r.gridCount = new Vector3Int(100, 1, 100); r.gridSpacing = new Vector3(R * 2.2f, R, R * 2.2f);
            r.gridJitter = 0.2f; r.gridRandomYaw = 180f; r.gridScaleRange = new Vector2(0.8f, 1.2f); r.gridSeed = 3; r.SyncSubmeshVisibility();
            return r;
        }).ToArray();
        Scene(name.Split('_')[0] + " 10k", rs, new[] { ("across", basePos + new Vector3(-R * 110f, R * 1.5f, 0f), basePos + new Vector3(R * 200f, R * -2f, 0f)) }, mode == MeshletDebugMode.Lit);
    }
}
finally
{
    for (int i = temps.Count - 1; i >= 0; --i) if (temps[i] != null) Object.DestroyImmediate(temps[i]);
}
sb.AppendLine($"fails={MeshShaderNative.failCount} lastError='{MeshShaderNative.LastError}'");
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "fill_perf.txt"), sb.ToString());
return sb.ToString();
