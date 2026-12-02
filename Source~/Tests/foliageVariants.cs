// 잎 면적 보존 (2026-11-27): CherryTree 를 areaPreservation 변형별로 (Off / Auto / Auto 오차 미반영) 메모리에서 빌드 (저장 안 함) →
//   (1) Off 빌드 == 저장된 LOD 에셋 (래퍼 v4 / 빌더 변경 회귀: 정점·meshlet·LOD 배열 바이트 동일)
//   (2) 서브메시별 고정 레벨 면적 비 (레벨 0 = 1), τ 1 px 컷 면적 비 (거리 4 ~ 128 R, 1080p / FOV 60), 정점 수
//   (3) MeshletLodValidator 요약 (단조성, 잠긴 경계, DAG 크랙)
// Result -> %TEMP%/hms-lod/foliage_variants.txt
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Linq;
using System.Text;
using System.Collections.Generic;

string assetName = "CherryTree_01_LOD0_Meshlets";
var variants = new (string name, System.Action<MeshletLodSettings> apply)[]
{
    ("Off", s => { s.areaPreservation = MeshletLodAreaPreservation.Off; }),
    ("Auto", s => { s.areaPreservation = MeshletLodAreaPreservation.Auto; s.areaPreservationError = true; }),
    ("Auto, offset not in error", s => { s.areaPreservation = MeshletLodAreaPreservation.Auto; s.areaPreservationError = false; }),
};
var sb = new StringBuilder();
var src = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/LOD/{assetName}_LOD.asset");
float projScale = 1080f * 0.5f / Mathf.Tan(30f * Mathf.Deg2Rad);

float TriArea(MeshletAsset a, int m, int t)
{
    var d = a.meshlets[m];
    uint p = a.meshletTriangles[d.triangleOffset + t];
    Vector3 A = a.vertices[a.meshletVertices[d.vertexOffset + (p & 0xFF)]].position;
    Vector3 B = a.vertices[a.meshletVertices[d.vertexOffset + ((p >> 8) & 0xFF)]].position;
    Vector3 C = a.vertices[a.meshletVertices[d.vertexOffset + ((p >> 16) & 0xFF)]].position;
    return Vector3.Cross(B - A, C - A).magnitude * 0.5f;
}
bool Same<T>(T[] x, T[] y) => x.Length == y.Length && x.SequenceEqual(y);

foreach (var (name, apply) in variants)
{
    var settings = saved.settings.Clone();
    settings.lod.enabled = true;
    apply(settings.lod);
    var tmp = ScriptableObject.CreateInstance<MeshletAsset>();
    tmp.hideFlags = HideFlags.DontSave;
    tmp.name = assetName + "_" + name;
    tmp.sourceMesh = src.sourceMesh;
    tmp.settings = settings;
    var sw = System.Diagnostics.Stopwatch.StartNew();
    tmp.SetData(MeshletLodBuilder.Build(src.sourceMesh, settings));
    sb.AppendLine($"=== {name} ({sw.ElapsedMilliseconds} ms): vertices {tmp.vertices.Length} (source {src.sourceMesh.vertexCount}), meshlets {tmp.meshletCount}, localBounds {tmp.localBounds}");
    sb.AppendLine(tmp.buildInfo);
    if (name == "Off")
        sb.AppendLine($"  == saved LOD asset: vertices {Same(tmp.vertices, saved.vertices)}, meshlets {Same(tmp.meshlets, saved.meshlets)}, meshletVertices {Same(tmp.meshletVertices, saved.meshletVertices)}, " +
                      $"triangles {Same(tmp.meshletTriangles, saved.meshletTriangles)}, bounds {Same(tmp.bounds, saved.bounds)}, lods {Same(tmp.lods, saved.lods)}, groups {Same(tmp.lodGroups, saved.lodGroups)}");
    var sm = tmp.submeshes;
    for (int s = 0; s < sm.Length; s++)
    {
        int off = (int)sm[s].meshletOffset, total = (int)sm[s].totalMeshletCount;
        double l0 = 0;
        for (int m = off; m < off + (int)sm[s].meshletCount; m++) for (int t = 0; t < tmp.meshlets[m].triangleCount; t++) l0 += TriArea(tmp, m, t);
        var line = new StringBuilder($"  s{s} forced level area: ");
        for (int L = 1; L < tmp.lodLevelCount; L++)
        {
            double area = 0; int tris = 0;
            for (int m = off; m < off + total; m++)
            {
                int lv = tmp.LodLevelOf(m);
                if (!(lv == L || (lv < L && tmp.lods[m].parentError >= 3.0e38f))) continue;
                for (int t = 0; t < tmp.meshlets[m].triangleCount; t++) { tris++; area += TriArea(tmp, m, t); }
            }
            line.Append($"L{L} {area / l0:0.00} ({tris}) ");
        }
        sb.AppendLine(line.ToString());
        float R = tmp.localBounds.extents.magnitude;
        var cut = new StringBuilder($"  s{s} τ1 cut area: ");
        foreach (float k in new[] { 4f, 8f, 16f, 32f, 64f, 128f })
        {
            Vector3 cam = src.localBounds.center + new Vector3(0f, 0.5f, -1f).normalized * (src.localBounds.extents.magnitude * k);
            double area = 0; int tris = 0;
            for (int m = off; m < off + total; m++)
            {
                var l = tmp.lods[m];
                if (MeshletLodValidator.ProjectedError(l.selfCenter, l.selfRadius, l.selfError, cam, 0.1f, projScale) <= 1f &&
                    1f < MeshletLodValidator.ProjectedError(l.parentCenter, l.parentRadius, l.parentError, cam, 0.1f, projScale))
                    for (int t = 0; t < tmp.meshlets[m].triangleCount; t++) { tris++; area += TriArea(tmp, m, t); }
            }
            cut.Append($"{k}R {area / l0:0.00} ({tris}) ");
        }
        sb.AppendLine(cut.ToString());
    }
    var r = MeshletLodValidator.Validate(tmp);
    sb.AppendLine(r.Summary);
    foreach (var line in r.FormatCuts().Split('\n'))
        if (line.StartsWith("Cut") || line.StartsWith("L") || line.StartsWith("coarsest") || line.Contains("dir0")) sb.AppendLine(line.TrimEnd());
    sb.AppendLine("base: " + r.baseValidation.Split('\n')[0]);
    Object.DestroyImmediate(tmp);
}
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod"));
System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-lod", "foliage_variants.txt"), sb.ToString());
return sb.ToString();
