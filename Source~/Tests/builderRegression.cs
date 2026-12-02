// Builder regression: rebuilds every example (non-LOD) MeshletAsset in memory with MeshletBuilder.Build and compares all arrays
// with the stored asset (byte-identical expected unless the builder algorithm changed on purpose). Does not modify assets.
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
foreach (string guid in AssetDatabase.FindAssets("t:MeshletAsset", new[] { MeshShaderPaths.Meshlets }))
{
    string path = AssetDatabase.GUIDToAssetPath(guid);
    var a = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
    if (a == null || a.sourceMesh == null || a.hasLod || (a.settings.lod != null && a.settings.lod.enabled)) continue;
    var r = MeshletBuilder.Build(a.sourceMesh, a.settings);
    bool v = r.vertices.SequenceEqual(a.vertices), m = r.meshlets.SequenceEqual(a.meshlets),
         mv = r.meshletVertices.SequenceEqual(a.meshletVertices), mt = r.meshletTriangles.SequenceEqual(a.meshletTriangles),
         b = r.bounds.SequenceEqual(a.bounds), s = r.submeshes.SequenceEqual(a.submeshes);
    bool ok = v && m && mv && mt && b && s && r.faceNormalsFlipped == a.faceNormalsFlipped && r.localBounds == a.localBounds;
    sb.AppendLine($"{a.name}: {(ok ? "IDENTICAL" : "DIFF")} vertices={v} meshlets={m} meshletVertices={mv} meshletTriangles={mt} bounds={b} submeshes={s} flipped={r.faceNormalsFlipped == a.faceNormalsFlipped}");
}
return sb.ToString();
