// M8-1: LOD build settings experiment — builds an example asset with several MeshletLodSettings variants in memory
// (temporary MeshletAsset, never saved) and prints validator summaries + selected cuts. Edit `assetName` / variants below.
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System.Linq;
using System.Text;

string[] assetNames = { "CherryTree_01_LOD0_Meshlets", "Gate_400_01_LOD0_Meshlets", "Hull_Meshlets", "Cliff_02_LOD0_Meshlets" };
bool brief = true; // true = summary + view cuts only
var variants = new (string name, System.Action<MeshletLodSettings> apply)[]
{
    ("permissive", s => { s.permissive = true; }),
    ("strict", s => { s.permissive = false; }),
};
var sb = new StringBuilder();
foreach (string assetName in assetNames)
foreach (var (name, apply) in variants)
{
    var src = AssetDatabase.LoadAssetAtPath<MeshletAsset>($"{MeshShaderPaths.Meshlets}/{assetName}.asset");
    var settings = src.settings.Clone();
    settings.lod.enabled = true;
    apply(settings.lod);
    var tmp = ScriptableObject.CreateInstance<MeshletAsset>();
    tmp.hideFlags = HideFlags.DontSave;
    tmp.name = assetName + "_" + name;
    tmp.sourceMesh = src.sourceMesh;
    tmp.settings = settings;
    tmp.SetData(MeshletLodBuilder.Build(src.sourceMesh, settings));
    var r = MeshletLodValidator.Validate(tmp);
    sb.AppendLine($"=== {name}: {tmp.buildInfo}");
    sb.AppendLine(tmp.lodInfo);
    sb.AppendLine(r.Summary);
    foreach (var line in r.FormatCuts().Split('\n'))
        if (line.StartsWith("Cut") || line.StartsWith("L") || line.StartsWith("coarsest") || line.Contains("dir0")) sb.AppendLine(line.TrimEnd());
    Object.DestroyImmediate(tmp);
}
return sb.ToString();
