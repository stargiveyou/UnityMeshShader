// 상위 레벨 128 정점 / 128 삼각형 채택 (2026-11-27): Meshlets/LOD/*_LOD.asset 을 새 기본값으로 다시 빌드 + 검증 + 저장.
// 보고: 빌드 정보, 레벨 표, 검증기 요약 (단조성 / 잠긴 변 / 컷 크랙), 일반 Validate (레벨 0 = 원본), 이전 대비 meshlet 수.
// Result -> %TEMP%/hms-lod/rebuild_upper.txt (+ Captures/2026-11-27_meshlet-fill/<asset>.txt)
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.IO;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
string capDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/2026-11-27_meshlet-fill/";
Directory.CreateDirectory(capDir);
try
{
    foreach (string path in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p))
    {
        var lod = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        int beforeMeshlets = lod.meshletCount, beforeBase = lod.baseMeshletCount, beforeVerts = lod.vertices.Length;
        lod.settings.lod.enabled = true;
        lod.settings.lod.upperLevelMaxVertices = 128;
        lod.settings.lod.upperLevelMaxTriangles = 128;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ok = MeshletEditorUtility.Rebuild(lod);
        long buildMs = sw.ElapsedMilliseconds;
        EditorUtility.SetDirty(lod);
        var report = MeshletLodValidator.Validate(lod);
        var text = new StringBuilder();
        text.AppendLine($"=== {lod.name}: rebuilt {ok} in {buildMs} ms | meshlets {beforeMeshlets} → {lod.meshletCount} (base {beforeBase} → {lod.baseMeshletCount}), vertices {beforeVerts} → {lod.vertices.Length}");
        text.AppendLine(lod.buildInfo);
        text.AppendLine(lod.lodInfo);
        text.AppendLine(report.Summary);
        text.AppendLine(report.FormatCuts());
        text.AppendLine("base: " + report.baseValidation.Split('\n')[0]);
        File.WriteAllText(capDir + lod.name + ".txt", text.ToString());
        var lines = report.Summary.Split('\n');
        int maxCrack = 0, maxHole = 0;
        foreach (var line in report.FormatCuts().Split('\n'))
        {
            var cols = line.Split('|');
            if (cols.Length > 7 && int.TryParse(cols[6].Trim().Split(' ')[0], out int cr)) maxCrack = Mathf.Max(maxCrack, cr);
            if (cols.Length > 8 && int.TryParse(cols[7].Trim().Split(' ')[0], out int ho)) maxHole = Mathf.Max(maxHole, ho);
        }
        sb.AppendLine($"=== {lod.name}: rebuilt {ok} ({buildMs} ms) meshlets {beforeMeshlets} → {lod.meshletCount} (L0 {beforeBase} → {lod.baseMeshletCount}), vertices {beforeVerts} → {lod.vertices.Length}");
        sb.AppendLine("  " + lines[0] + (lines.Length > 1 ? " | " + lines[1] : ""));
        sb.AppendLine($"  max DAG crack edges in any cut {maxCrack}, max in-group hole edges {maxHole} | base validation: {report.baseValidation.Split('\n')[0]}");
    }
    AssetDatabase.SaveAssets();
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
File.WriteAllText(Path.Combine(Path.GetTempPath(), "hms-lod", "rebuild_upper.txt"), sb.ToString());
return sb.ToString();
