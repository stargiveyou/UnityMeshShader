// LOD 레벨 상한 (2026-12-01) 영향: hlodFeasibility.cs A 와 같은 숲 / 시점에서 지금 LOD 에셋 (상한 적용 후) 의 CPU 컷 작업량.
// 숲 (lodFadePerf / lodChunkPerf 와 같은 배치: CherryTree LOD 13,982 그루, 1.2 km) 을 기준으로
//  A. 1080p τ 1 px 에서 나무마다 CPU 컷 (GPU 와 같은 식, 인스턴스 구 프러스텀 판정) → 거리대별 나무 / meshlet / 삼각형 / meshlet 채움
//  B. 셀 프록시 빌드: 셀 (40 m / 80 m) 안 나무들의 "월드 오차 e_s 컷" 을 한 메시로 합쳐 (정점 공유 유지) clusterlod DAG 를 만든다.
//     인스턴스들의 컷 (오차 E) vs 프록시 컷 (내부 오차 E − e_s, 보수적) 의 meshlet / 삼각형, 빌드 시간, 메모리.
// 결과: %TEMP%/hms-hlod/feasibility.txt
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;

string outDir = Path.Combine(Path.GetTempPath(), "hms-lodcap") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset");
int M = asset.meshletCount;
var lods = asset.lods;

// 숲 배치 (lodFadePerf.cs 와 같은 난수)
var rng = new System.Random(2027);
var trees = new List<(Vector3 p, float yaw, float s)>();
for (float x = -600f; x < 600f; x += 10f)
    for (float z = -600f; z < 600f; z += 10f)
    {
        var p = new Vector3(x + ((float)rng.NextDouble() - 0.5f) * 8f, 0f, z + ((float)rng.NextDouble() - 0.5f) * 8f);
        float s = 0.8f + 0.5f * (float)rng.NextDouble();
        if (new Vector2(p.x, p.z).magnitude < 115f) continue;
        trees.Add((p, (float)rng.NextDouble() * 360f, s));
    }
sb.AppendLine($"trees {trees.Count}, asset {asset.name}: meshlets {M}, levels {asset.lodLevelCount}");

// ---------------- A. 거리대별 작업량 ----------------
const float H = 1080f, Fov = 60f, Tau = 1f, Near = 0.1f;
float projScale = H * 0.5f / Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad) / Tau;
Vector3 sphereC = asset.localBounds.center;
float sphereR = asset.localBounds.extents.magnitude;
float[] bands = { 100f, 200f, 400f, 700f, 1000f, 1e9f };
foreach (var v in new (string name, Vector3 pos, Vector3 look)[] { ("aerial", new Vector3(-700f, 200f, -700f), Vector3.zero), ("forest", new Vector3(-350f, 1.7f, -250f), new Vector3(-250f, 0f, -215f)) })
{
    var view = Matrix4x4.LookAt(v.pos, v.look, Vector3.up).inverse;
    view = Matrix4x4.Scale(new Vector3(1, 1, -1)) * view;
    var proj = Matrix4x4.Perspective(Fov, 16f / 9f, Near, 1500f);
    var planes = GeometryUtility.CalculateFrustumPlanes(proj * view);
    var nTrees = new int[bands.Length]; var nMeshlets = new long[bands.Length]; var nTris = new long[bands.Length];
    var stopwatch = Stopwatch.StartNew();
    foreach (var t in trees)
    {
        var rot = Quaternion.Euler(0f, t.yaw, 0f);
        Vector3 c = t.p + rot * (sphereC * t.s);
        float r = sphereR * t.s;
        bool inside = true;
        foreach (var pl in planes) if (pl.GetDistanceToPoint(c) < -r) { inside = false; break; }
        if (!inside) continue;
        float dist = (c - v.pos).magnitude;
        int b = 0; while (dist > bands[b]) b++;
        nTrees[b]++;
        // 카메라를 나무의 오브젝트 공간으로 (회전 + 균일 스케일): 오차 / 반지름은 오브젝트 단위, 거리는 월드 → 오브젝트 공간에서 계산하면 같은 비
        Vector3 camObj = Quaternion.Inverse(rot) * (v.pos - t.p) / t.s;
        float ps = projScale; // 오브젝트 공간 거리 / 오차 비율은 스케일과 무관 (near 만 스케일로 나눔)
        for (int m = 0; m < M; m++)
        {
            var l = lods[m];
            float es = MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, camObj, Near / t.s, ps);
            if (es > 1f) continue;
            float ep = MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, camObj, Near / t.s, ps);
            if (ep <= 1f) continue;
            nMeshlets[b]++;
            nTris[b] += asset.meshlets[m].triangleCount;
        }
    }
    sb.AppendLine($"\n== A. {v.name} view (1080p, FOV {Fov}, τ {Tau}) — CPU cut per tree in frustum ({stopwatch.ElapsedMilliseconds} ms)");
    sb.AppendLine("  band (m)      | trees | meshlets  | triangles   | tris/meshlet | meshlets/tree");
    long tm = nMeshlets.Sum(), tt = nTris.Sum();
    float lo = 0;
    for (int b = 0; b < bands.Length; b++)
    {
        string name = bands[b] > 1e8f ? $"{lo:0}+" : $"{lo:0}-{bands[b]:0}";
        sb.AppendLine($"  {name,-13} | {nTrees[b],5} | {nMeshlets[b],9:N0} | {nTris[b],11:N0} | {(nMeshlets[b] > 0 ? nTris[b] / (double)nMeshlets[b] : 0),12:0.0} | {(nTrees[b] > 0 ? nMeshlets[b] / (double)nTrees[b] : 0),6:0.0}  ({(tm > 0 ? nMeshlets[b] / (double)tm : 0):P0} of meshlets)");
        lo = bands[b];
    }
    sb.AppendLine($"  total         | {nTrees.Sum(),5} | {tm,9:N0} | {tt,11:N0} | {tt / (double)Mathf.Max(1, tm),12:0.0}");
}

File.WriteAllText(outDir + "forest_cut.txt", sb.ToString());
return sb.ToString();
