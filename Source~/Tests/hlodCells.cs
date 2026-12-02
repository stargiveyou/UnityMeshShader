// HLOD 가능성 확인 (2026-12-01) B2: 에셋 종류별 셀 프록시 (unity script eval, EDIT mode, CPU 만).
// 에셋을 월드 반지름 6 m 로 맞춰 n×n 격자 (간격 = 반지름 × spacing, 무작위 회전) 에 두고, 인스턴스마다 월드 오차 e_s 컷을 한 메시로 합쳐
// (정점 공유 유지) clusterlod DAG (레벨 0 도 128 정점 / 128 삼각형 meshlet) 를 만든다.
// 비교: 오차 E = e_s × {1, 2, 4, 8, 16} 에서 인스턴스 컷 합 vs 프록시 컷 (내부 오차 E − e_s, 보수적) 의 meshlet / 삼각형.
// 결과: %TEMP%/hms-hlod/cells.txt
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;

string outDir = Path.Combine(Path.GetTempPath(), "hms-hlod") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
const float RW = 6f;
float projScale = 1080f * 0.5f / Mathf.Tan(30f * Mathf.Deg2Rad);
sb.AppendLine("asset | grid × spacing | e_s (m) | dist@1080p τ1 | build ms | proxy MB | E multiple: instances meshlets/tris (tris per meshlet) -> proxy meshlets/tris (tris per meshlet) [proxy/instance tris]");
var cases = new (string name, int n, float spacing, float[] es)[]
{
    ("CherryTree_01_LOD0_Meshlets_LOD", 4, 1.6f, new[] { 0.25f, 0.5f, 1f }),   // 10 m 간격 (숲과 같음)
    ("Gate_400_01_LOD0_Meshlets_LOD", 6, 2.4f, new[] { 0.05f, 0.1f, 0.2f }),
    ("Cliff_02_LOD0_Meshlets_LOD", 6, 1.2f, new[] { 0.05f, 0.1f, 0.2f }),       // 바위: 서로 겹치게 (지형처럼)
};
foreach (var cs in cases)
{
    var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{cs.name}.asset");
    int M = asset.meshletCount;
    var lods = asset.lods;
    float baseScale = RW / asset.localBounds.extents.magnitude;
    var rng = new System.Random(7);
    var inst = new List<(Vector3 p, Quaternion r, float s)>();
    for (int z = 0; z < cs.n; z++)
        for (int x = 0; x < cs.n; x++)
            inst.Add((new Vector3((x - (cs.n - 1) * 0.5f) * RW * cs.spacing, 0f, (z - (cs.n - 1) * 0.5f) * RW * cs.spacing),
                      Quaternion.Euler(0f, (float)rng.NextDouble() * 360f, 0f), baseScale * (0.85f + 0.3f * (float)rng.NextDouble())));
    (int m, long t) CutSize(float objError)
    {
        int n = 0; long t = 0;
        for (int m = 0; m < M; m++)
            if (lods[m].selfError <= objError && objError < lods[m].parentError) { n++; t += asset.meshlets[m].triangleCount; }
        return (n, t);
    }
    var settings = asset.settings.Clone();
    settings.lod = asset.settings.lod.Clone();
    settings.lod.enabled = true;
    settings.maxVertices = 128; settings.maxTriangles = 128; // 프록시 레벨 0 = 이미 단순화된 형상 → 상위 레벨과 같은 크기
    int subCount = asset.submeshCount;
    foreach (float es in cs.es)
    {
        var pos = new List<Vector3>(); var nrm = new List<Vector3>(); var tan = new List<Vector4>(); var uv = new List<Vector2>();
        var sub = new List<int>[subCount];
        for (int s = 0; s < subCount; s++) sub[s] = new List<int>();
        foreach (var t in inst)
        {
            var map = new Dictionary<uint, int>();
            float oe = es / t.s;
            for (int m = 0; m < M; m++)
            {
                if (!(lods[m].selfError <= oe && oe < lods[m].parentError)) continue;
                var d = asset.meshlets[m];
                int sm = Mathf.Clamp(asset.SubmeshOf(m), 0, subCount - 1);
                for (uint i = 0; i < d.triangleCount; i++)
                {
                    uint packed = asset.meshletTriangles[d.triangleOffset + i];
                    for (int k = 0; k < 3; k++)
                    {
                        uint gv = asset.meshletVertices[d.vertexOffset + ((packed >> (8 * k)) & 0xFF)];
                        if (!map.TryGetValue(gv, out int idx))
                        {
                            var vx = asset.vertices[gv];
                            idx = pos.Count;
                            map[gv] = idx;
                            pos.Add(t.p + t.r * (vx.position * t.s));
                            nrm.Add(t.r * vx.normal);
                            Vector3 t3 = t.r * new Vector3(vx.tangent.x, vx.tangent.y, vx.tangent.z);
                            tan.Add(new Vector4(t3.x, t3.y, t3.z, vx.tangent.w));
                            uv.Add(vx.uv);
                        }
                        sub[sm].Add(idx);
                    }
                }
            }
        }
        var src = new MeshletBuilder.SourceMesh
        {
            name = $"hlod_{cs.name}_e{es}",
            positions = pos.ToArray(), normals = nrm.ToArray(), tangents = tan.ToArray(), uvs = uv.ToArray(),
            submeshIndices = sub.Select(l => l.ToArray()).ToArray(),
            topologies = Enumerable.Repeat(MeshTopology.Triangles, subCount).ToArray(),
        };
        var sw = Stopwatch.StartNew();
        var res = MeshletLodBuilder.Build(src, settings);
        long ms = sw.ElapsedMilliseconds;
        var proxy = ScriptableObject.CreateInstance<MeshletAsset>();
        proxy.hideFlags = HideFlags.DontSave;
        proxy.SetData(res);
        long bytes = (long)proxy.vertices.Length * 48 + proxy.meshletVertices.Length * 4L + proxy.meshletTriangles.Length * 4L + proxy.meshlets.Length * (16L + 48L + 48L);
        var line = new StringBuilder($"{cs.name.Split('_')[0],-10} | {cs.n}x{cs.n} × {cs.spacing:0.#}R | {es,5:0.00} | {es * projScale,6:0} m | {ms,6} | {bytes / 1048576.0,6:0.0} |");
        foreach (float k in new[] { 1f, 2f, 4f, 8f, 16f })
        {
            float E = es * k;
            int im = 0; long it = 0;
            foreach (var t in inst) { var c = CutSize(E / t.s); im += c.m; it += c.t; }
            float inner = E - es;
            int pm = 0; long pt = 0;
            for (int m = 0; m < proxy.meshletCount; m++)
            {
                var l = proxy.lods[m];
                if (l.selfError <= inner && inner < l.parentError) { pm++; pt += proxy.meshlets[m].triangleCount; }
            }
            line.Append($" {k:0}x: {im}/{it} ({it / (double)Mathf.Max(1, im):0}) -> {pm}/{pt} ({pt / (double)Mathf.Max(1, pm):0}) [{pt / (double)Mathf.Max(1, it):0.00}];");
        }
        sb.AppendLine(line.ToString());
        Object.DestroyImmediate(proxy);
    }
}
File.WriteAllText(outDir + "cells.txt", sb.ToString());
return "done";
