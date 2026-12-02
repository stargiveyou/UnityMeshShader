// 상위 레벨 meshlet 채움 비교 (2026-11-27): LOD 에셋 4종을 클러스터화 변형별로 메모리에서 빌드 (저장 안 함).
//   base      = 지금 (모든 레벨 64v/124t, Flex)
//   A 128v    = 레벨 1 이상만 128v/128t (Flex)
//   B fill    = 레벨 1 이상만 Spatial + 채움 가중치 0.5 (64v/124t)
//   B fill1   = 같은데 채움 가중치 1.0
//   B flex    = 레벨 1 이상만 Flex 분할 끔 (split 0) + 최소 삼각형 82 (64v/124t)
//   A+B       = 레벨 1 이상 128v/128t + Spatial 채움 0.5
// 보고: 레벨 0 바이트 동일 여부, 레벨 1 이상 meshlet 수 / 삼각형·정점 평균 / 작은 meshlet 비율 / 바운드 반지름 / 콘 컬링 가능 비율,
//       τ 1 px 컷 (1080p, FOV 60) 의 meshlet / 삼각형 수 (거리 4 ~ 128 R), 검증기 (단조성, 잠긴 변, DAG 크랙).
// Result -> %TEMP%/hms-lod/fill_variants.txt
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Linq;
using System.Text;
using System.Collections.Generic;

var variants = new (string name, System.Action<MeshletLodSettings> apply)[]
{
    ("base", s => { }),
    ("A 128v", s => { s.upperLevelMaxVertices = 128; s.upperLevelMaxTriangles = 128; }),
    ("B fill", s => { s.upperLevelSpatialClusters = true; s.upperLevelFillWeight = 0.5f; }),
    ("B fill1", s => { s.upperLevelSpatialClusters = true; s.upperLevelFillWeight = 1f; }),
    ("B flex", s => { s.upperLevelSplitFactor = 0f; s.upperLevelMinTriangles = 82; }),
    ("A+B", s => { s.upperLevelMaxVertices = 128; s.upperLevelMaxTriangles = 128; s.upperLevelSpatialClusters = true; s.upperLevelFillWeight = 0.5f; }),
};
string[] names = { "CherryTree_01_LOD0_Meshlets_LOD", "Gate_400_01_LOD0_Meshlets_LOD", "Cliff_02_LOD0_Meshlets_LOD", "Hull_Meshlets_LOD" };
float projScale = 1080f * 0.5f / Mathf.Tan(30f * Mathf.Deg2Rad);
float[] dists = { 4f, 8f, 16f, 32f, 64f, 128f };
var sb = new StringBuilder();
bool Same<T>(T[] x, T[] y) => x.Length == y.Length && x.SequenceEqual(y);
string outFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "fill_variants.txt");
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outFile));
System.IO.File.WriteAllText(outFile + ".progress", "started\n");
try {
foreach (string n in names)
{
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{n}.asset");
    float R0 = saved.localBounds.extents.magnitude;
    Vector3 C0 = saved.localBounds.center;
    sb.AppendLine($"=== {n}");
    sb.AppendLine("variant | L1+ meshlets | tri/m | vert/m | <41t | radius/L0 | cone% | τ1 cut meshlets (4/8/16/32/64/128 R) | τ1 cut tris | val: mono / locked miss / max DAG crack / ms");
    MeshletDesc[] baseL0 = null;
    foreach (var (vname, apply) in variants)
    {
        var settings = saved.settings.Clone();
        settings.lod.enabled = true;
        apply(settings.lod);
        var tmp = ScriptableObject.CreateInstance<MeshletAsset>();
        tmp.hideFlags = HideFlags.DontSave;
        tmp.name = n + "_" + vname;
        tmp.sourceMesh = saved.sourceMesh;
        tmp.settings = settings;
        tmp.SetData(MeshletLodBuilder.Build(saved.sourceMesh, settings));
        if (vname == "base")
            sb.AppendLine($"  (base == saved asset: {Same(tmp.meshlets, saved.meshlets) && Same(tmp.meshletVertices, saved.meshletVertices) && Same(tmp.lods, saved.lods) && Same(tmp.vertices, saved.vertices)})");
        // 레벨 0 = 같은가 (상위 레벨만 바꿨으니 같아야 함)
        var l0 = Enumerable.Range(0, tmp.meshletCount).Where(m => tmp.IsBaseMeshlet(m)).Select(m => tmp.meshlets[m]).ToArray();
        if (baseL0 == null) baseL0 = l0;
        bool l0Same = l0.Length == baseL0.Length && l0.Select(d => d.triangleCount).SequenceEqual(baseL0.Select(d => d.triangleCount));
        int up = 0, small = 0, coneOk = 0; long ut = 0, uv = 0; double rUp = 0, rL0 = 0; int nL0 = 0;
        for (int m = 0; m < tmp.meshletCount; m++)
        {
            var d = tmp.meshlets[m]; var b = tmp.bounds[m];
            if (tmp.IsBaseMeshlet(m)) { rL0 += b.radius; nL0++; continue; }
            up++; ut += d.triangleCount; uv += d.vertexCount; rUp += b.radius;
            if (d.triangleCount < 41) small++;
            if (b.coneCutoff < 1f) coneOk++;
        }
        var cutM = new List<int>(); var cutT = new List<int>();
        foreach (float k in dists)
        {
            Vector3 cam = C0 + new Vector3(0f, 0.5f, -1f).normalized * (R0 * k);
            int cm = 0, ct = 0;
            for (int m = 0; m < tmp.meshletCount; m++)
            {
                var l = tmp.lods[m];
                if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, cam, 0.1f, projScale) <= 1f &&
                    1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, cam, 0.1f, projScale))
                { cm++; ct += (int)tmp.meshlets[m].triangleCount; }
            }
            cutM.Add(cm); cutT.Add(ct);
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = MeshletLodValidator.Validate(tmp);
        string summary = r.Summary.Split('\n').Length > 1 ? r.Summary.Split('\n')[1] : r.Summary;
        string mono = System.Text.RegularExpressions.Regex.Match(summary, @"monotonic violations (\d+)").Groups[1].Value;
        string locked = System.Text.RegularExpressions.Regex.Match(summary, @"locked boundary edges missing (\d+/\d+)").Groups[1].Value;
        int maxCrack = 0;
        foreach (var line in r.FormatCuts().Split('\n'))
        {
            var cols = line.Split('|');
            if (cols.Length > 7 && int.TryParse(cols[6].Trim().Split(' ')[0], out int cr)) maxCrack = Mathf.Max(maxCrack, cr);
        }
        sb.AppendLine($"{vname,-8}| {up,6} | {ut / (float)up,5:0.0} | {uv / (float)up,5:0.0} | {100f * small / up,3:0}% | {(rUp / up) / (rL0 / nL0),5:0.00} | {100f * coneOk / up,3:0}% | " +
                      $"{string.Join("/", cutM)} | {string.Join("/", cutT)} | {mono} / {locked} / {maxCrack} / {sw.ElapsedMilliseconds}{(l0Same ? "" : "  (L0 DIFFERENT!)")}");
        Object.DestroyImmediate(tmp);
        System.IO.File.WriteAllText(outFile + ".progress", sb.ToString());
    }
}
} catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "fill_variants.txt"), sb.ToString());
return sb.ToString();
