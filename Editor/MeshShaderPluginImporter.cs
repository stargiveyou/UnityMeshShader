// build.bat 이 새 이름으로 만든 UnityMeshShader*.dll 을 처음 임포트할 때 Editor + Win64 로 설정한다.

using UnityEditor;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    sealed class MeshShaderPluginImporter : AssetPostprocessor
    {
        void OnPreprocessAsset()
        {
            if (!(assetImporter is PluginImporter plugin) || !assetImporter.importSettingsMissing)
                return;
            if (!assetPath.StartsWith(MeshShaderPaths.Plugins + "/") || !assetPath.EndsWith(".dll"))
                return;

            plugin.SetCompatibleWithAnyPlatform(false);
            plugin.SetCompatibleWithEditor(true);
            plugin.SetEditorData("CPU", "x86_64");
            plugin.SetEditorData("OS", "Windows");
            plugin.SetCompatibleWithPlatform(BuildTarget.StandaloneWindows64, true);
            plugin.SetPlatformData(BuildTarget.StandaloneWindows64, "CPU", "x86_64");
        }
    }
}
