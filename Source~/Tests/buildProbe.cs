// Player build readiness probe: target, graphics APIs, scripting backend, defines, scenes, native plugin platform settings.
using UnityEngine;
using UnityEngine.Rendering;
using UnityEditor;
using UnityEditor.Build;
using System.Linq;
using System.Text;

var sb = new StringBuilder();
sb.AppendLine($"activeBuildTarget={EditorUserBuildSettings.activeBuildTarget} group={EditorUserBuildSettings.selectedBuildTargetGroup}");
var t = BuildTarget.StandaloneWindows64;
sb.AppendLine($"Win64 graphics: useDefault={PlayerSettings.GetUseDefaultGraphicsAPIs(t)} apis=[{string.Join(", ", PlayerSettings.GetGraphicsAPIs(t))}]");
sb.AppendLine($"editor device: {SystemInfo.graphicsDeviceType}");
sb.AppendLine($"scripting backend={PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone)} api={PlayerSettings.GetApiCompatibilityLevel(NamedBuildTarget.Standalone)}");
sb.AppendLine($"defines(Standalone)={PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Standalone)}");
sb.AppendLine($"product='{PlayerSettings.productName}' company='{PlayerSettings.companyName}' runInBackground={PlayerSettings.runInBackground} fullscreen={PlayerSettings.fullScreenMode}");
sb.AppendLine("build scenes: " + string.Join(", ", EditorBuildSettings.scenes.Select(s => (s.enabled ? "" : "(off)") + s.path)));
sb.AppendLine($"active scene: {UnityEngine.SceneManagement.SceneManager.GetActiveScene().path} dirty={UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty}");
foreach (var imp in PluginImporter.GetAllImporters())
{
    string p = imp.assetPath;
    if (!p.EndsWith(".dll") || !(p.Contains("UnityMeshShader") || p.Contains("kuanmi") || p.Contains("UnityRhi") || p.Contains("nvngx") || p.Contains("D3D12")))
        continue;
    if (!imp.isNativePlugin) continue;
    sb.AppendLine($"plugin {p}: editor={imp.GetCompatibleWithEditor()} win64={imp.GetCompatibleWithPlatform(t)} any={imp.GetCompatibleWithAnyPlatform()} cpu={imp.GetPlatformData(t, "CPU")} preload={imp.isPreloaded}");
}
return sb.ToString();
