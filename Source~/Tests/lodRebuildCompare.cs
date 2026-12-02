// LOD 빌더 회귀: Meshlets/LOD/*_LOD.asset 마다 저장된 설정 그대로 메모리에서 다시 빌드 → 저장된 데이터와 배열별 바이트 비교 (저장 안 함).
// 잎 면적 보존 (2026-11-27) 추가 뒤: areaPreservation 기본 Auto 가 잎 같은 서브메시가 없는 에셋을 바꾸지 않는지 확인.
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
bool Same<T>(T[] x, T[] y) => x.Length == y.Length && x.SequenceEqual(y);
foreach (var path in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets + "/LOD" }).Select(AssetDatabase.GUIDToAssetPath))
{
    var saved = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
    MeshletBuilder.TryReadMesh(saved.sourceMesh, out var src, out string err);
    var choose = MeshletLodBuilder.ChooseAreaPreservation(src, saved.settings.lod.areaPreservation);
    var r = MeshletLodBuilder.Build(src, saved.settings);
    bool same = Same(r.vertices, saved.vertices) && Same(r.meshlets, saved.meshlets) && Same(r.meshletVertices, saved.meshletVertices) &&
                Same(r.meshletTriangles, saved.meshletTriangles) && Same(r.bounds, saved.bounds) && Same(r.lods, saved.lods) && Same(r.lodGroups, saved.lodGroups);
    sb.AppendLine($"{saved.name}: areaPreservation {saved.settings.lod.areaPreservation} → submeshes [{string.Join(",", choose.Select(c => c ? "dilate" : "-"))}], " +
                  $"rebuild == saved: {same} (vertices {r.vertices.Length} vs {saved.vertices.Length})");
}
return sb.ToString();
