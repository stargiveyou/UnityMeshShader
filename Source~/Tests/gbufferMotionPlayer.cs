// Builds the player for PlayerTest/MeshletPlayerMotionTest.cs (unity script eval, EDIT mode, 2026-12-24): motion vectors of meshlets against
// MeshRenderers in a Deferred+ and a Forward+ camera, each without and with Screen Space Reflection (2026-12-25). URP 17.7 counts motion vector frames with an engine index that stays 0 with -batchmode in the
// editor, so the comparison runs in a player.
//   build: this script. Output <project>/Builds/HmsMotionPlayer/MotionTest.exe, build_report.txt next to it.
//   run:   MotionTest.exe -screen-fullscreen 0 -screen-width 320 -screen-height 180 -hmsMotion <output folder> -logFile <log>
//          -> <output folder>/report.txt, exit code 0 PASS, 1 FAIL, 2 SKIP. About 6 s. With -batchmode the player draws no camera (SKIP).
// It needs a pipeline asset with a Deferred+ and a Forward+ renderer in the build, or URP strips their shader variants: copies of the active asset go to
// Assets/HmsMotionPlayer, every quality level uses them during the build, then the settings are put back and the folder is deleted.
// The active scene must be saved; it is opened again at the end. Building a player can make Unity save other project settings in a newer format.
// PlayerTest needs the built-in modules Image Conversion and Screen Capture in the project.
using UnityEngine;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using Object = UnityEngine.Object;

const string kFolder = "Assets/HmsMotionPlayer";
if (EditorApplication.isPlaying || EditorApplication.isCompiling)
    return "FAIL the editor is playing or compiling";
var urpAsset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
UniversalRendererData sourceRenderer = null;
if (urpAsset != null)
    foreach (ScriptableRendererData r in urpAsset.rendererDataList)
        if (sourceRenderer == null && r is UniversalRendererData u) sourceRenderer = u;
if (sourceRenderer == null)
    return "FAIL the active render pipeline is not URP with a Universal Renderer";
var active = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
if (active.isDirty)
    return "FAIL the active scene has unsaved changes";
string sceneWas = active.path;
if (AssetDatabase.IsValidFolder(kFolder))
    return $"FAIL {kFolder} already exists (left over from an interrupted build?)";

string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../Builds/HmsMotionPlayer")) + "/";
Directory.CreateDirectory(outDir);
var log = new StringBuilder();
string defaultWas = AssetDatabase.GetAssetPath(GraphicsSettings.defaultRenderPipeline); // 경로로 기억한다: 씬을 열거나 빌드하면 에셋 참조가 끊긴다
var quality = new SerializedObject(AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/QualitySettings.asset")[0]);
SerializedProperty levels = quality.FindProperty("m_QualitySettings");
var levelsWere = new List<string>();
for (int i = 0; i < levels.arraySize; i++)
    levelsWere.Add(AssetDatabase.GetAssetPath(levels.GetArrayElementAtIndex(i).FindPropertyRelative("customRenderPipeline").objectReferenceValue));

bool ok = false;
AssetDatabase.CreateFolder("Assets", Path.GetFileName(kFolder));
try
{
    // SSR (2026-12-25): 불투명 앞에서 이전 프레임의 색을 모션 벡터로 옮겨 읽는다 → meshlet 모션 벡터도 프리패스 뒤로 당겨진다
    Type ssrFeature = typeof(UniversalRenderPipelineAsset).Assembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceReflectionRendererFeature");
    Type ssrVolume = typeof(UniversalRenderPipelineAsset).Assembly.GetType("UnityEngine.Rendering.Universal.ScreenSpaceReflectionVolumeSettings");
    UniversalRendererData Renderer(string name, RenderingMode mode, bool ssr = false)
    {
        var data = Object.Instantiate(sourceRenderer); // 렌더러 기능은 뺀다
        var so = new SerializedObject(data);
        so.FindProperty("m_RendererFeatures").arraySize = 0;
        so.FindProperty("m_RendererFeatureMap").arraySize = 0;
        so.ApplyModifiedPropertiesWithoutUndo();
        data.renderingMode = mode;
        AssetDatabase.CreateAsset(data, $"{kFolder}/{name}.asset");
        if (ssr)
        {
            var feature = (ScriptableRendererFeature)ScriptableObject.CreateInstance(ssrFeature);
            feature.name = "SSR";
            AssetDatabase.AddObjectToAsset(feature, data);
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string _, out long id);
            so = new SerializedObject(data);
            so.FindProperty("m_RendererFeatures").arraySize = 1;
            so.FindProperty("m_RendererFeatures").GetArrayElementAtIndex(0).objectReferenceValue = feature;
            so.FindProperty("m_RendererFeatureMap").arraySize = 1;
            so.FindProperty("m_RendererFeatureMap").GetArrayElementAtIndex(0).longValue = id;
            so.ApplyModifiedPropertiesWithoutUndo();
        }
        return data;
    }
    // 순서 = MeshletPlayerMotionTest.Start 의 paths
    var renderers = new List<UniversalRendererData> { Renderer("Deferred", RenderingMode.DeferredPlus), Renderer("Forward", RenderingMode.ForwardPlus) };
    if (ssrFeature != null && ssrVolume != null)
    {
        renderers.Add(Renderer("DeferredSsr", RenderingMode.DeferredPlus, true));
        renderers.Add(Renderer("ForwardSsr", RenderingMode.ForwardPlus, true));
    }
    var pipeline = Object.Instantiate(urpAsset);
    var pso = new SerializedObject(pipeline);
    pso.FindProperty("m_RendererDataList").arraySize = renderers.Count;
    for (int i = 0; i < renderers.Count; i++)
        pso.FindProperty("m_RendererDataList").GetArrayElementAtIndex(i).objectReferenceValue = renderers[i];
    pso.FindProperty("m_DefaultRendererIndex").intValue = 0;
    pso.FindProperty("m_RenderScale").floatValue = 1f;
    pso.FindProperty("m_MSAA").intValue = 1;
    SerializedProperty residentDrawer = pso.FindProperty("m_GPUResidentDrawerMode");
    if (residentDrawer != null) residentDrawer.intValue = 0;
    pso.ApplyModifiedPropertiesWithoutUndo();
    AssetDatabase.CreateAsset(pipeline, kFolder + "/Pipeline.asset");

    var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
    material.SetColor("_BaseColor", new Color(0.8f, 0.8f, 0.8f));
    material.EnableKeyword("_EMISSION"); // 빛을 받지 않아도 검은 배경과 구분되게
    material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
    material.SetColor("_EmissionColor", new Color(0.3f, 0.3f, 0.3f));
    AssetDatabase.CreateAsset(material, kFolder + "/Lit.mat");

    var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
    pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(kFolder + "/Pipeline.asset");
    material = AssetDatabase.LoadAssetAtPath<Material>(kFolder + "/Lit.mat");
    var template = GameObject.CreatePrimitive(PrimitiveType.Cube);
    template.name = "HMS Motion Template";
    template.GetComponent<MeshRenderer>().sharedMaterial = material;
    var sun = new GameObject("Directional Light").AddComponent<Light>();
    sun.type = LightType.Directional;
    sun.shadows = LightShadows.Soft;
    sun.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
    if (ssrVolume != null) // 기능이 없는 렌더러에는 영향이 없다
    {
        var profile = ScriptableObject.CreateInstance<VolumeProfile>();
        AssetDatabase.CreateAsset(profile, kFolder + "/Volume.asset");
        VolumeComponent component = profile.Add(ssrVolume, false);
        AssetDatabase.AddObjectToAsset(component, profile);
        object mode = ssrVolume.GetField("mode").GetValue(component);
        ((VolumeParameter)mode).overrideState = true;
        var value = mode.GetType().GetProperty("value");
        value.SetValue(mode, Enum.Parse(value.PropertyType, "OpaquesOnly"));
        EditorUtility.SetDirty(component);
        EditorUtility.SetDirty(profile);
        var volume = new GameObject("HMS Motion Volume").AddComponent<Volume>();
        volume.isGlobal = true;
        volume.sharedProfile = profile;
    }
    EditorSceneManager.SaveScene(scene, kFolder + "/Scene.unity");

    GraphicsSettings.defaultRenderPipeline = pipeline;
    quality.Update();
    for (int i = 0; i < levels.arraySize; i++)
        levels.GetArrayElementAtIndex(i).FindPropertyRelative("customRenderPipeline").objectReferenceValue = pipeline;
    quality.ApplyModifiedPropertiesWithoutUndo();
    AssetDatabase.SaveAssets();

    BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
    {
        scenes = new[] { kFolder + "/Scene.unity" },
        locationPathName = outDir + "MotionTest.exe",
        target = BuildTarget.StandaloneWindows64,
        targetGroup = BuildTargetGroup.Standalone,
        options = BuildOptions.None,
        extraScriptingDefines = new[] { "HMS_PLAYER_TEST" },
    });
    BuildSummary s = report.summary;
    ok = s.result == BuildResult.Succeeded;
    log.AppendLine($"{s.result}, {s.totalTime}, {s.totalSize / (1024.0 * 1024.0):0.0} MB, errors {s.totalErrors}, warnings {s.totalWarnings}, {s.outputPath}");
    log.AppendLine($"graphics APIs {string.Join(", ", PlayerSettings.GetGraphicsAPIs(BuildTarget.StandaloneWindows64))}");
    foreach (BuildStep step in report.steps)
        foreach (BuildStepMessage m in step.messages)
            if (m.type == LogType.Error || m.type == LogType.Exception || m.type == LogType.Assert)
                log.AppendLine($"[{m.type}] {step.name}: {m.content}");
    foreach (BuildFile f in report.GetFiles().Where(f => f.path.EndsWith(".dll") && f.path.Contains("UnityMeshShader")))
        log.AppendLine($"file {f.path} ({f.size} B)");
}
catch (Exception e)
{
    log.AppendLine(e.ToString());
}
finally
{
    GraphicsSettings.defaultRenderPipeline = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(defaultWas);
    quality.Update();
    for (int i = 0; i < levels.arraySize; i++)
        levels.GetArrayElementAtIndex(i).FindPropertyRelative("customRenderPipeline").objectReferenceValue =
            AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(levelsWere[i]);
    quality.ApplyModifiedPropertiesWithoutUndo();
    if (string.IsNullOrEmpty(sceneWas)) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
    else EditorSceneManager.OpenScene(sceneWas, OpenSceneMode.Single);
    AssetDatabase.DeleteAsset(kFolder);
    AssetDatabase.SaveAssets();
}
quality.Update();
bool restored = AssetDatabase.GetAssetPath(GraphicsSettings.defaultRenderPipeline) == defaultWas;
for (int i = 0; i < levels.arraySize; i++)
    restored &= AssetDatabase.GetAssetPath(levels.GetArrayElementAtIndex(i).FindPropertyRelative("customRenderPipeline").objectReferenceValue) == levelsWere[i];
if (!restored)
    log.AppendLine("the render pipelines of the Graphics / Quality settings were NOT restored: " + defaultWas + "; " + string.Join("; ", levelsWere));
string result = (ok && restored ? "PASS" : "FAIL") + "\n" + log;
File.WriteAllText(outDir + "build_report.txt", result);
return result;
