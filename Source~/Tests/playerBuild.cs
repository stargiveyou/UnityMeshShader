// Player build check (next-steps #2): builds ONLY the player test scene (explicit scene list — EditorBuildSettings is not touched)
// for StandaloneWindows64 into Builds/MeshletPlayerTest/, and writes a summary of the BuildReport.
// Scene (2026-11-30): PlayerTest/Scene/MeshletPlayerTest.unity (create it with playerTestScene.cs); falls back to Meshlet.unity.
// Mode = contents of %TEMP%/hms-player/mode.txt (default "plain"):
//   plain  the project as it is.
//   sss    ray traced shadows on URP receivers need the URP keyword _MAIN_LIGHT_SHADOWS_SCREEN, which URP strips from player builds
//          unless a renderer of a pipeline asset in the build has the Screen Space Shadows feature. This mode appends a TEMPORARY
//          renderer data (copy of the pipeline's first renderer + that feature, never used by a camera) to the active pipeline
//          asset for the duration of the build, then removes it again and checks the asset file is byte-identical to before.
// Report: Captures/<date>_player-build/build_report_<mode>.txt (last line DONE)
// Run in edit mode with a long timeout:  unity --format json --no-banner command "script eval" --timeout 3600 --file <this file>
// Then run the player windowed with a log file, e.g.
//   Builds/MeshletPlayerTest/MeshletTest.exe -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -logFile Captures/<date>_player-build/player.log
// and look for "[UnityMeshShader] Ready", "Meshlet pipeline created", warnings/exceptions, DllNotFound.
using UnityEngine;
using UnityEditor;
using UnityEditor.Build.Reporting;
using System.Linq;
using System.Text;

string root = "D:/HuskyProject/Unity/URPGraphicsRenderingFeatures/";
string outExe = root + "Builds/MeshletPlayerTest/MeshletTest.exe";
string reportDir = root + "Captures/" + System.DateTime.Now.ToString("yyyy-MM-dd") + "_player-build/";
System.IO.Directory.CreateDirectory(reportDir);
string modeFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hms-player", "mode.txt");
string mode = System.IO.File.Exists(modeFile) ? System.IO.File.ReadAllText(modeFile).Trim() : "plain";
string reportFile = reportDir + "build_report_" + mode + ".txt";
System.IO.File.Delete(reportFile);
const string kTestScene = "Assets/_HuskyWork/MeshShader/PlayerTest/Scene/MeshletPlayerTest.unity";
const string kTempRenderer = "Assets/_HuskyWork/MeshShader/PlayerTest/Scene/PlayerTestSssRenderer.asset";
string buildScene = System.IO.File.Exists(root + kTestScene) ? kTestScene : "Assets/Scenes/NewRenderFeature/Meshlet.unity";

if (EditorApplication.isPlaying || EditorApplication.isCompiling)
    return "abort: editor is playing or compiling";
var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
if (scene.isDirty)
    return "abort: active scene has unsaved changes (save first)";

var options = new BuildPlayerOptions
{
    scenes = new[] { buildScene },
    locationPathName = outExe,
    target = BuildTarget.StandaloneWindows64,
    targetGroup = BuildTargetGroup.Standalone,
    options = BuildOptions.None,
    // PlayerTest/MeshletPlayerTestDriver.cs (asmdef defineConstraints) — 실행 인자 -hmsTest <폴더> 일 때만 동작
    extraScriptingDefines = new[] { "HMS_PLAYER_TEST" },
};
var sb = new StringBuilder();
sb.AppendLine($"mode={mode} scene={buildScene}");
var stripping = UnityEngine.Rendering.GraphicsSettings.GetRenderPipelineSettings<UnityEngine.Rendering.Universal.URPShaderStrippingSetting>();
sb.AppendLine($"URP stripUnusedVariants={stripping.stripUnusedVariants}");

// ---- sss 모드: 임시 렌더러 데이터 (Screen Space Shadows 기능 포함) 를 파이프라인 에셋의 렌더러 목록 끝에 잠깐 넣는다 ----
var urp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset;
string urpPath = urp != null ? AssetDatabase.GetAssetPath(urp) : null;
byte[] urpBackup = null;
bool appended = false;
if (mode == "sss")
{
    if (urp == null) return "abort: no URP asset";
    urpBackup = System.IO.File.ReadAllBytes(root + urpPath);
    var uso = new SerializedObject(urp);
    var list = uso.FindProperty("m_RendererDataList");
    string source = AssetDatabase.GetAssetPath(list.GetArrayElementAtIndex(0).objectReferenceValue);
    AssetDatabase.DeleteAsset(kTempRenderer);
    if (!AssetDatabase.CopyAsset(source, kTempRenderer)) return "abort: could not copy " + source;
    var rd = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.Universal.ScriptableRendererData>(kTempRenderer);
    var featureType = typeof(UnityEngine.Rendering.Universal.UniversalRendererData).Assembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceShadows");
    var feature = (UnityEngine.Rendering.Universal.ScriptableRendererFeature)ScriptableObject.CreateInstance(featureType);
    feature.name = "ScreenSpaceShadows";
    AssetDatabase.AddObjectToAsset(feature, rd);
    AssetDatabase.SaveAssets();
    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string _, out long localId);
    var rso = new SerializedObject(rd);
    var features = rso.FindProperty("m_RendererFeatures");
    var map = rso.FindProperty("m_RendererFeatureMap");
    features.arraySize++;
    features.GetArrayElementAtIndex(features.arraySize - 1).objectReferenceValue = feature;
    map.arraySize++;
    map.GetArrayElementAtIndex(map.arraySize - 1).longValue = localId;
    rso.ApplyModifiedPropertiesWithoutUndo();
    EditorUtility.SetDirty(rd);
    list.arraySize++;
    list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = rd;
    uso.ApplyModifiedPropertiesWithoutUndo();
    EditorUtility.SetDirty(urp);
    AssetDatabase.SaveAssets();
    appended = true;
    sb.AppendLine($"sss: appended {kTempRenderer} (copy of {source} + ScreenSpaceShadows, features [{string.Join(", ", rd.rendererFeatures.Select(f => f ? f.GetType().Name : "null"))}]) to {urpPath} as renderer {list.arraySize - 1}");
}

var sw = System.Diagnostics.Stopwatch.StartNew();
BuildReport report;
try
{
    report = BuildPipeline.BuildPlayer(options);
}
finally
{
    sw.Stop();
    if (appended)
    {
        var uso = new SerializedObject(urp);
        var list = uso.FindProperty("m_RendererDataList");
        int before = list.arraySize;
        list.DeleteArrayElementAtIndex(before - 1);
        if (list.arraySize == before)
            list.DeleteArrayElementAtIndex(before - 1); // 첫 호출이 참조만 비우고 원소를 남기는 Unity 버전
        uso.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(urp);
        AssetDatabase.SaveAssets();
        AssetDatabase.DeleteAsset(kTempRenderer);
        bool identical = System.IO.File.ReadAllBytes(root + urpPath).SequenceEqual(urpBackup);
        if (!identical)
        {
            System.IO.File.WriteAllBytes(root + urpPath, urpBackup);
            AssetDatabase.ImportAsset(urpPath, ImportAssetOptions.ForceUpdate);
        }
        sb.AppendLine($"sss: removed the temporary renderer; {urpPath} {(identical ? "is byte-identical to before" : "differed -> restored from the backup bytes")}");
    }
}

var s = report.summary;
sb.AppendLine($"result={s.result} time={s.totalTime} (wall {sw.Elapsed}) size={s.totalSize / (1024.0 * 1024.0):0.0} MB errors={s.totalErrors} warnings={s.totalWarnings}");
sb.AppendLine($"output={s.outputPath}");
sb.AppendLine($"graphics APIs (Win64): {string.Join(", ", PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64))}");
foreach (var step in report.steps)
    foreach (var m in step.messages.Where(m => m.type == LogType.Error || m.type == LogType.Exception || m.type == LogType.Assert))
        sb.AppendLine($"[{m.type}] ({step.name}) {m.content}");
int shown = 0;
foreach (var step in report.steps)
    foreach (var m in step.messages.Where(m => m.type == LogType.Warning))
        if (shown++ < 40) sb.AppendLine($"[Warning] ({step.name}) {m.content.Split('\n')[0]}");
var plugins = report.GetFiles().Where(f => f.path.EndsWith(".dll") && (f.path.Contains("UnityMeshShader") || f.path.Contains("UnityRHI") || f.path.Contains("D3D12") || f.path.Contains("nvngx")));
foreach (var f in plugins)
    sb.AppendLine($"file {f.path} ({f.size} B)");
foreach (var f in report.GetFiles().Where(f => f.path.Contains("UnityMeshShader.") && !f.path.EndsWith("UnityMeshShader.dll")))
    sb.AppendLine($"assembly {f.path} ({f.size} B)");
sb.AppendLine("DONE");
System.IO.File.WriteAllText(reportFile, sb.ToString());
return sb.ToString();
