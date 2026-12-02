// M8-1: example meshlet assets -> LOD copies (Meshlets/LOD/<name>_LOD.asset) + MeshletLodValidator report.
// Run:  unity --format json --no-banner command "script eval" --timeout 1800 --file <this file>
// Optional filter: edit `filter` below (substring of asset name). Reports go to Captures/<date>_m81-lod-build/<name>.txt
using UnityEngine;
using UnityEditor;
using System.IO;
using System.Linq;
using System.Text;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;

string folder = MeshShaderPaths.Meshlets;
string lodFolder = folder + "/LOD";
string reportDir = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/Captures/" + System.DateTime.Now.ToString("yyyy-MM-dd") + "_m81-lod-build/";
Directory.CreateDirectory(reportDir);
if (!AssetDatabase.IsValidFolder(lodFolder)) AssetDatabase.CreateFolder(folder, "LOD");
string filter = "";
var sb = new StringBuilder();
foreach (string guid in AssetDatabase.FindAssets("t:MeshletAsset", new[] { folder }))
{
    string path = AssetDatabase.GUIDToAssetPath(guid);
    if (path.StartsWith(lodFolder + "/")) continue;
    var src = AssetDatabase.LoadAssetAtPath<MeshletAsset>(path);
    if (src == null || src.sourceMesh == null || (filter.Length > 0 && !src.name.Contains(filter))) continue;
    string lodPath = $"{lodFolder}/{src.name}_LOD.asset";
    var lod = AssetDatabase.LoadAssetAtPath<MeshletAsset>(lodPath);
    if (lod == null)
    {
        lod = ScriptableObject.CreateInstance<MeshletAsset>();
        lod.sourceMesh = src.sourceMesh;
        lod.settings = src.settings.Clone();
        lod.settings.lod.enabled = true;
        AssetDatabase.CreateAsset(lod, lodPath);
    }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    bool built = MeshletEditorUtility.Rebuild(lod);
    double buildMs = sw.Elapsed.TotalMilliseconds;
    if (!built) { sb.AppendLine($"{src.name}: BUILD FAILED"); continue; }
    var report = MeshletLodValidator.Validate(lod);
    var text = new StringBuilder();
    text.AppendLine($"=== {lod.name} (source {src.sourceMesh.name}, {lod.sourceTriangleCount:N0} tris, {lod.vertices.Length:N0} verts) build {buildMs:0} ms");
    text.AppendLine(lod.buildInfo);
    text.AppendLine(lod.lodInfo);
    text.AppendLine(report.Summary);
    text.AppendLine(report.FormatCuts());
    text.AppendLine("base: " + report.baseValidation.Split('\n')[0]);
    File.WriteAllText(reportDir + lod.name + ".txt", text.ToString());
    sb.AppendLine(text.ToString());
}
AssetDatabase.SaveAssets();
return sb.ToString();
