// LOD 레벨 상한 (2026-12-01, MeshletLodSettings.maxLevel): 벚나무 LOD 에셋을 레벨 0 ~ 3 으로.
// 1) 메모리 빌드 (상한 3) 를 상한 없는 기존 에셋과 비교: 남은 meshlet 이 같은 데이터인지 (상한 레벨의 parent 만 말단으로), 검증기 (크랙 / 단조성)
// 2) 이상 없으면 기존 에셋 Meshlets/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset 의 설정을 maxLevel 3 으로 바꾸고 Rebuild (저장).
//    되돌리기: maxLevel -1 → Rebuild (빌드는 결정적이라 예전과 같은 데이터)
// 결과: %TEMP%/hms-lodcap/apply.txt
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Text;
using System.Linq;
using System.IO;

string outDir = Path.Combine(Path.GetTempPath(), "hms-lodcap") + "/";
Directory.CreateDirectory(outDir);
var sb = new StringBuilder();
const int Cap = 3;
string path = MeshShaderPaths.Meshlets + "/LOD/CherryTree_01_LOD0_Meshlets_LOD.asset";
var asset = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
sb.AppendLine($"before: levels {asset.lodLevelCount}, meshlets {asset.meshletCount}, vertices {asset.vertices.Length}, maxLevel setting {asset.settings.lod.maxLevel}");

// 1) 메모리 빌드
var settings = asset.settings.Clone();
settings.lod = asset.settings.lod.Clone();
settings.lod.maxLevel = Cap;
var capped = ScriptableObject.CreateInstance<MeshletAsset>();
capped.hideFlags = HideFlags.DontSave;
capped.sourceMesh = asset.sourceMesh;
capped.settings = settings;
capped.SetData(MeshletLodBuilder.Build(asset.sourceMesh, settings));
sb.AppendLine($"capped build: levels {capped.lodLevelCount}, meshlets {capped.meshletCount}, vertices {capped.vertices.Length}");
sb.AppendLine("  " + capped.buildInfo);
sb.AppendLine("  " + capped.lodInfo.Replace("\n", "\n  "));

// 서브메시마다 [L0 | L1 | ...] — 상한 빌드는 각 서브메시 구간의 앞부분 (레벨 ≤ 3) 과 같아야 한다
int mismatch = 0, checkedM = 0, capParentOk = 0, capLevelMeshlets = 0, levelViolations = 0;
for (int s = 0; s < asset.submeshCount; s++)
{
    var a = asset.GetSubmesh(s);
    var c = capped.GetSubmesh(s);
    for (int i = 0; i < c.totalMeshletCount; i++)
    {
        int ma = (int)a.meshletOffset + i, mc = (int)c.meshletOffset + i;
        checkedM++;
        int la = asset.LodLevelOf(ma), lc = capped.LodLevelOf(mc);
        if (lc > Cap) levelViolations++;
        var x = asset.lods[ma];
        var y = capped.lods[mc];
        bool sameGeom = asset.meshlets[ma].triangleCount == capped.meshlets[mc].triangleCount && asset.meshlets[ma].vertexCount == capped.meshlets[mc].vertexCount;
        bool sameSelf = x.selfError == y.selfError && x.selfCenter == y.selfCenter && x.selfRadius == y.selfRadius;
        bool parentOk = lc == Cap ? y.parentError >= float.MaxValue : (x.parentError == y.parentError && x.parentCenter == y.parentCenter);
        if (lc == Cap) { capLevelMeshlets++; if (y.parentError >= float.MaxValue) capParentOk++; }
        if (la != lc || !sameGeom || !sameSelf || !parentOk) mismatch++;
    }
}
sb.AppendLine($"compare kept meshlets with uncapped asset: checked {checkedM}, mismatches {mismatch}, level > cap {levelViolations}, level-{Cap} meshlets {capLevelMeshlets} (terminal parent {capParentOk})");
var report = MeshletLodValidator.Validate(capped);
sb.AppendLine($"validator: ok {report.ok}, errors {report.errorCount}, monotonic violations {report.monotonicViolations}, locked edges missing {report.lockedEdgesMissing}/{report.lockedEdgesChecked}");
foreach (var cut in report.cuts)
    sb.AppendLine($"  cut {cut.label}: meshlets {cut.meshlets} tris {cut.triangles} crack edges {cut.crackEdges} holes {cut.holeEdges} open {cut.openEdges} area {cut.areaRatio:0.###}");
foreach (var msg in report.messages.Take(10)) sb.AppendLine("  " + msg);
Object.DestroyImmediate(capped);

// 2) 적용
if (mismatch == 0 && levelViolations == 0 && capParentOk == capLevelMeshlets && report.monotonicViolations == 0)
{
    Undo.RecordObject(asset, "LOD max level 3");
    asset.settings.lod.maxLevel = Cap;
    EditorUtility.SetDirty(asset);
    bool ok = MeshletEditorUtility.Rebuild(asset);
    sb.AppendLine($"applied: rebuild {ok}, levels {asset.lodLevelCount}, meshlets {asset.meshletCount}, vertices {asset.vertices.Length}, version saved");
}
else
    sb.AppendLine("NOT applied (check failed)");
File.WriteAllText(outDir + "apply.txt", sb.ToString());
return sb.ToString();
