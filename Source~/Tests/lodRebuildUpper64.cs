// 상위 레벨 meshlet 정점 64 (2026-12-03, 처리량 3 단계): 출력 정점 64 선언 PSO (k_DrawFlagSmallMeshlets) 를 LOD 에셋에서도 쓰도록
// MeshShader 의 모든 LOD 에셋 (settings.lod.enabled) 을 상위 레벨 = 레벨 0 과 같은 한도 (upperLevelMaxVertices / MaxTriangles = 0) 로 다시 빌드 + 검증 + 저장.
// 빌드 전 에셋 파일은 Captures/2026-12-03_upper-lod-64/before/<이름>.asset.bak 로 복사 (되돌리기용).
// 보고: 빌드 정보, 레벨 표, 검증기 요약 (단조성 / 잠긴 변 / 컷 크랙), 일반 Validate (레벨 0 = 원본), 이전 대비 meshlet 수.
// %TEMP%/hms-lod/upper64_dryrun.txt 가 있으면 저장하지 않는다 (목록 + 검증만, 메모리 빌드).
// Result -> %TEMP%/hms-lod/rebuild_upper64.txt (+ Captures/2026-12-03_upper-lod-64/<asset>.txt)
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.IO;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
string tmp = Path.Combine(Path.GetTempPath(), "hms-lod");
Directory.CreateDirectory(tmp);
bool dryRun = File.Exists(Path.Combine(tmp, "upper64_dryrun.txt"));
string projectRoot = Path.GetDirectoryName(Application.dataPath).Replace('\\', '/');
string capDir = projectRoot + "/Captures/2026-12-03_upper-lod-64/";
Directory.CreateDirectory(capDir + "before");
sb.AppendLine($"dryRun={dryRun}");
try
{
    var paths = AssetDatabase.FindAssets("t:MeshletAsset", new[] { "Assets" }).Select(AssetDatabase.GUIDToAssetPath).OrderBy(p => p).ToList();
    foreach (string path in paths)
    {
        var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        var s = asset != null ? asset.settings : null;
        bool lodOn = s != null && s.lod != null && s.lod.enabled;
        sb.AppendLine($"{path}: lod {lodOn}, hasLod {asset != null && asset.hasLod}" +
                      (lodOn ? $", L0 v{s.maxVertices} t{s.maxTriangles}, upper v{s.lod.upperLevelMaxVertices} t{s.lod.upperLevelMaxTriangles}, group {s.lod.groupSize}, maxLevel {s.lod.maxLevel}" : ""));
    }
    foreach (string path in paths)
    {
        var lod = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
        if (lod == null || lod.settings?.lod == null || !lod.settings.lod.enabled || !lod.hasLod) continue;
        int beforeMeshlets = lod.meshletCount, beforeBase = lod.baseMeshletCount, beforeVerts = lod.vertices.Length, beforeLevels = lod.lodLevelCount;
        MeshletAsset target = lod;
        if (dryRun)
        {
            target = ScriptableObject.CreateInstance<MeshletAsset>();
            target.hideFlags = HideFlags.DontSave; target.name = lod.name; target.sourceMesh = lod.sourceMesh; target.settings = lod.settings.Clone();
            target.settings.lod = lod.settings.lod.Clone();
        }
        else
        {
            string full = projectRoot + "/" + path;
            File.Copy(full, capDir + "before/" + Path.GetFileName(path) + ".bak", true);
        }
        target.settings.lod.upperLevelMaxVertices = 0;
        target.settings.lod.upperLevelMaxTriangles = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool ok;
        if (dryRun) { target.SetData(MeshletLodBuilder.Build(target.sourceMesh, target.settings)); ok = true; }
        else { ok = MeshletEditorUtility.Rebuild(target); EditorUtility.SetDirty(target); }
        long buildMs = sw.ElapsedMilliseconds;
        var report = MeshletLodValidator.Validate(target);
        int maxV = target.meshlets.Max(m => (int)m.vertexCount);
        var text = new StringBuilder();
        text.AppendLine($"=== {target.name}: rebuilt {ok} in {buildMs} ms | meshlets {beforeMeshlets} → {target.meshletCount} (base {beforeBase} → {target.baseMeshletCount}), " +
                        $"vertices {beforeVerts} → {target.vertices.Length}, levels {beforeLevels} → {target.lodLevelCount}, max meshlet vertices {maxV}");
        text.AppendLine(target.buildInfo);
        text.AppendLine(target.lodInfo);
        text.AppendLine(report.Summary);
        text.AppendLine(report.FormatCuts());
        text.AppendLine("base: " + report.baseValidation.Split('\n')[0]);
        File.WriteAllText(capDir + target.name + (dryRun ? "_dryrun" : "") + ".txt", text.ToString());
        var lines = report.Summary.Split('\n');
        int maxCrack = 0, maxHole = 0;
        foreach (var line in report.FormatCuts().Split('\n'))
        {
            var cols = line.Split('|');
            if (cols.Length > 7 && int.TryParse(cols[6].Trim().Split(' ')[0], out int cr)) maxCrack = Mathf.Max(maxCrack, cr);
            if (cols.Length > 8 && int.TryParse(cols[7].Trim().Split(' ')[0], out int ho)) maxHole = Mathf.Max(maxHole, ho);
        }
        sb.AppendLine($"=== {target.name}: rebuilt {ok} ({buildMs} ms) meshlets {beforeMeshlets} → {target.meshletCount} (L0 {beforeBase} → {target.baseMeshletCount}), " +
                      $"vertices {beforeVerts} → {target.vertices.Length}, levels {beforeLevels} → {target.lodLevelCount}, max meshlet vertices {maxV}");
        sb.AppendLine("  " + lines[0] + (lines.Length > 1 ? " | " + lines[1] : ""));
        sb.AppendLine($"  max DAG crack edges in any cut {maxCrack}, max in-group hole edges {maxHole} | base validation: {report.baseValidation.Split('\n')[0]}");
        if (dryRun) Object.DestroyImmediate(target);
    }
    if (!dryRun) AssetDatabase.SaveAssets();
}
catch (System.Exception e) { sb.AppendLine("EXCEPTION " + e); }
File.WriteAllText(Path.Combine(tmp, "rebuild_upper64.txt"), sb.ToString());
return sb.ToString();
