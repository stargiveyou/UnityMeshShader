// "Meshlet 셰이더 만들기" 확인 1/2 (unity script eval, 편집 모드, 2026-12-29). URP 프로젝트면 되고 씬 / 에셋은 필요 없다.
// 창이 부르는 코드 (MeshletShaderGenerator) 로 예제 셰이더를 연결한다. 순서:
//   1) 이 스크립트: CustomShader/MeshletExampleSnow.shader 를 Assets/MeshletExample 에 복사 → 프로퍼티 읽기 / 배정 → Snow.hlsl + Snow.cs 만들기 →
//      옮긴 계산 (MeshletExampleSnow.port.hlsl) 을 넣기. 프로젝트와 URP 패키지의 다른 셰이더 (Shader Graph 포함) 도 읽어 배정이 겹치지 않는지 본다
//   2) 빌드: 창의 "DLL 빌드" 또는 eval "HuskyLibs.Rendering.MeshShader.Editor.MeshletShaderBuild.Start()".
//      끝나면 MeshletShaderBuild.isRunning 이 false, 결과는 MeshletShaderBuild.lastResult
//   3) customShaderToolCompare.cs: MeshRenderer 와 화면 비교
// 다시 돌리면 예제 셰이더의 파일만 지우고 새로 만든다.
using UnityEngine;
using UnityEditor;
using HuskyLibs.Rendering.MeshShader;
using HuskyLibs.Rendering.MeshShader.Editor;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using MeshShaderPaths = HuskyLibs.Rendering.MeshShader.Editor.MeshShaderPaths;

const string ExampleFolder = "Assets/MeshletExample", UnityName = "MeshletExample/Snow", Name = "Snow";
var log = new StringBuilder();
int failed = 0;
void Check(bool ok, string text)
{
    if (!ok) failed++;
    log.AppendLine((ok ? "ok   " : "FAIL ") + text);
}

string source = Path.Combine(MeshShaderPaths.ToFullPath(MeshShaderPaths.Source), "Tests", "CustomShader");
Directory.CreateDirectory(ExampleFolder);
File.Copy(Path.Combine(source, "MeshletExampleSnow.shader"), ExampleFolder + "/MeshletExampleSnow.shader", true);
foreach (MeshletProjectShader old in MeshletShaderGenerator.FindProjectShaders().Where(s => s.unityShaderName == UnityName))
{
    AssetDatabase.DeleteAsset(old.hlslPath);
    AssetDatabase.DeleteAsset(old.csPath);
}
AssetDatabase.ImportAsset(ExampleFolder + "/MeshletExampleSnow.shader", ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
Shader shader = Shader.Find(UnityName);
if (shader == null || ShaderUtil.ShaderHasError(shader))
    return "FAIL the example shader is missing or has errors:\n" + (shader == null ? "" : string.Join("\n", ShaderUtil.GetShaderMessages(shader).Select(m => $"{m.file}:{m.line} {m.message}")));

// ---- 배정 ----
List<MeshletShaderProperty> properties = MeshletShaderGenerator.ReadProperties(shader);
MeshletShaderGenerator.AssignAll(properties);
foreach (MeshletShaderProperty p in properties)
    log.AppendLine($"  {p.name} [{p.type}] " + (p.use ? p.standard.Length > 0 ? "standard " + p.standard : p.isTexture ? "slot " + p.slot : $"param {p.param}.{p.component}" : "off: " + p.note)
                   + (p.tilingParam >= 0 ? $", tiling param {p.tilingParam}" : "") + (p.keyword.Length > 0 ? ", keyword " + p.keyword : ""));
MeshletShaderProperty Find(string n) => properties.First(p => p.name == n);
Check(MeshletShaderGenerator.Validate(properties).Count == 0, "no place is used twice");
Check(Find("_SnowMap").slot >= 9 && Find("_SnowNormal").slot >= 9, "extra textures use the slots that only custom shaders read");
Check(Find("_SnowSparkle").keyword == "_SNOW_SPARKLE", "[Toggle] is passed as its keyword");
Check(!Find("_AlphaClip").use && !Find("_Cull").use, "render state is not passed");
Check(Find("_SnowMap").useTiling && !Find("_SnowNormal").useTiling, "[NoScaleOffset] has no tiling");

// ---- 파일 ----
int id = MeshletShaderGenerator.NextId(MeshletShaderGenerator.FindProjectShaders());
Check(id >= MeshletShaderRegistry.k_FirstProjectId, $"id {id}");
MeshletProjectShader made = MeshletShaderGenerator.Create(id, Name, UnityName, properties, false);
string hlsl = File.ReadAllText(made.hlslPath), port = File.ReadAllText(Path.Combine(source, "MeshletExampleSnow.port.hlsl")).Replace("\r\n", "\n");
int begin = hlsl.IndexOf("#if defined(MESHLET_SHADER_COMMON)", StringComparison.Ordinal), end = hlsl.IndexOf("// <meshlet-undef>", StringComparison.Ordinal);
Check(begin > 0 && end > begin, "the generated file has the function part");
File.WriteAllText(made.hlslPath, hlsl.Substring(0, begin) + port.Substring(port.IndexOf("#if defined(MESHLET_SHADER_COMMON)", StringComparison.Ordinal)) + "\n" + hlsl.Substring(end));
List<MeshletShaderProperty> back = MeshletShaderGenerator.ReadProperties(shader);
MeshletShaderGenerator.ReadBindings(back, File.ReadAllText(made.hlslPath));
Check(back.Zip(properties, (a, b) => a.use == b.use && a.slot == b.slot && a.param == b.param && a.component == b.component && a.tilingParam == b.tilingParam).All(same => same), "the assignment read back from the file is the same");

// ---- 다른 셰이더: 읽고 글을 만들 수 있는가 (파일은 쓰지 않는다) ----
int graphs = 0, others = 0, withOverflow = 0;
foreach (string path in AssetDatabase.FindAssets("t:Shader").Select(AssetDatabase.GUIDToAssetPath).Distinct())
{
    var other = AssetDatabase.LoadAssetAtPath<Shader>(path);
    if (other == null || ShaderUtil.ShaderHasError(other)) continue;
    try
    {
        List<MeshletShaderProperty> list = MeshletShaderGenerator.ReadProperties(other);
        MeshletShaderGenerator.AssignAll(list);
        List<string> errors = MeshletShaderGenerator.Validate(list);
        string text = MeshletShaderGenerator.BuildHlsl(40, "Probe", other.name, list) + MeshletShaderGenerator.BuildCs(40, "Probe", other.name, list, false);
        if (errors.Count > 0 || text.Length == 0) Check(false, $"{path}: {string.Join(", ", errors)}");
        if (list.Any(p => p.note.Contains("자리가 없습니다"))) withOverflow++;
        if (path.EndsWith(".shadergraph")) graphs++; else others++;
    }
    catch (Exception e) { Check(false, $"{path}: {e.GetType().Name} {e.Message}"); }
}
Check(graphs > 0, $"read {graphs} Shader Graphs and {others} other shaders, {withOverflow} of them need more places than there are");

log.Insert(0, $"{(failed == 0 ? "PASS" : $"FAIL ({failed})")} Unity {Application.unityVersion}, {MeshShaderNative.dllName}\n");
log.AppendLine($"next: MeshletShaderBuild.Start() -> {(MeshletShaderBuild.unavailableReason ?? MeshletShaderBuild.NextDllName() + ".dll")}");
AssetDatabase.Refresh();
return log.ToString();
