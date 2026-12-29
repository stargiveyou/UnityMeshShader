// "Meshlet 셰이더 만들기" 창 (2026-12-29): 직접 만든 Unity 셰이더 (Shader Graph 포함) 를 meshlet 에 연결한다.
//   셰이더 고르기 → 프로퍼티 배정 확인 → 파일 만들기 → HLSL 에 계산 옮기기 (사람) → DLL 빌드
// 배정과 파일은 MeshletShaderGenerator, 빌드는 MeshletShaderBuild.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public sealed class MeshletShaderWindow : EditorWindow
    {
        [SerializeField] Shader m_Shader;
        [SerializeField] string m_Name = "";
        [SerializeField] bool m_VertexColor;
        [SerializeField] List<MeshletShaderProperty> m_Properties = new List<MeshletShaderProperty>();
        [SerializeField] bool m_Edited;          // 저장하지 않은 배정이 있다
        [SerializeField] bool m_ShowUnused;
        [SerializeField] Vector2 m_Scroll;

        List<MeshletProjectShader> m_Project = new List<MeshletProjectShader>();
        bool m_NeedsBuild;
        string m_NextDll = "";
        string m_AsmdefWarning;

        static readonly string[] k_SlotNames = Enumerable.Range(0, MeshletShaderGenerator.k_TextureSlots).Select(i => $"텍스처 {i}").ToArray();
        static readonly string[] k_ParamNames = Enumerable.Range(0, MeshletShaderGenerator.k_Params).Select(i => $"파라미터 {i}").ToArray();
        static readonly string[] k_ComponentNames = Enumerable.Range(0, MeshletShaderGenerator.k_Params * 4).Select(i => $"파라미터 {i / 4}.{"xyzw"[i % 4]}").ToArray();

        [MenuItem("Tools/HuskyWork/Meshlet/Create Meshlet Shader", false, 101)]
        static void Open() => GetWindow<MeshletShaderWindow>("Meshlet 셰이더 만들기");

        [MenuItem("Assets/HuskyWork/Create Meshlet Shader", true)]
        static bool ValidateOpenSelected() => Selection.activeObject is Shader;

        [MenuItem("Assets/HuskyWork/Create Meshlet Shader", false, 2001)]
        static void OpenSelected()
        {
            var window = GetWindow<MeshletShaderWindow>("Meshlet 셰이더 만들기");
            window.SetShader((Shader)Selection.activeObject);
        }

        void OnEnable()
        {
            minSize = new Vector2(560f, 420f);
            RefreshState();
        }

        void OnFocus() => RefreshState();
        void OnProjectChange() => RefreshState();

        // 빌드 중에는 시간을 다시 그린다. 끝나면 상태를 새로 읽는다
        bool m_WasRunning;
        void OnInspectorUpdate()
        {
            bool running = MeshletShaderBuild.isRunning;
            if (m_WasRunning && !running)
                RefreshState();
            if (m_WasRunning || running)
                Repaint();
            m_WasRunning = running;
        }

        void RefreshState()
        {
            m_Project = MeshletShaderGenerator.FindProjectShaders();
            m_NeedsBuild = m_Project.Count > 0 && MeshletShaderBuild.NeedsBuild(m_Project);
            m_NextDll = MeshletShaderBuild.unavailableReason == null ? MeshletShaderBuild.NextDllName() : "";
            m_AsmdefWarning = CheckAsmdef(MeshletShaderGenerator.Folder);
            Repaint();
        }

        // 폴더가 다른 어셈블리 (.asmdef) 에 들어 있으면 그 어셈블리가 모듈을 참조해야 만든 C# 이 컴파일된다
        static string CheckAsmdef(string folder)
        {
            string asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(folder + "/MeshletShader.cs");
            const string runtime = "UnityMeshShader.Runtime";
            if (string.IsNullOrEmpty(asmdef) || !File.Exists(asmdef))
                return null;
            string text = File.ReadAllText(asmdef);
            string guid = AssetDatabase.AssetPathToGUID(CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(runtime));
            return text.Contains($"\"{runtime}\"") || (guid.Length > 0 && text.Contains(guid)) ? null
                : $"{folder} 가 {asmdef} 에 들어 있습니다. 이 어셈블리의 참조에 {runtime} 을 추가해야 컴파일됩니다.";
        }

        void SetShader(Shader shader)
        {
            m_Shader = shader;
            m_Edited = false;
            m_Properties.Clear();
            m_Name = "";
            m_VertexColor = false;
            if (shader == null)
                return;
            m_Properties = MeshletShaderGenerator.ReadProperties(shader);
            if (Existing() is { } existing)
            {
                m_Name = existing.name;
                MeshletShaderGenerator.ReadBindings(m_Properties, File.ReadAllText(existing.hlslPath));
                m_VertexColor = File.Exists(existing.csPath) && MeshletShaderGenerator.ReadUsesVertexColor(File.ReadAllText(existing.csPath));
                return;
            }
            MeshletShaderGenerator.AssignAll(m_Properties);
            string suggested = MeshletShaderGenerator.SuggestName(shader.name);
            m_Name = suggested;
            for (int i = 2; NameProblem(m_Name) != null && i < 100; i++)
                m_Name = $"{suggested}_{i}";
        }

        MeshletProjectShader Existing() => m_Shader != null ? m_Project.FirstOrDefault(s => s.unityShaderName == m_Shader.name) : null;

        string NameProblem(string name) =>
            !MeshletShaderGenerator.IsValidName(name) ? "이름은 영문자로 시작하고 영문자, 숫자, _ 만 쓸 수 있습니다."
            : m_Project.Any(s => string.Equals(s.name, name, StringComparison.OrdinalIgnoreCase)) || MeshletShaderIds.names.Contains(name) ? $"'{name}' 은 이미 있는 이름입니다."
            : File.Exists($"{MeshletShaderGenerator.Folder}/{name}.hlsl") || File.Exists($"{MeshletShaderGenerator.Folder}/{name}.cs") ? $"{MeshletShaderGenerator.Folder}/{name} 파일이 이미 있습니다."
            : null;

        // 연결할 필요가 없거나 할 수 없는 셰이더
        static string ShaderProblem(Shader shader)
        {
            string name = shader.name;
            if (name == MeshletMaterialReader.k_UrpLitShaderName || name == MeshletMaterialReader.k_UrpComplexLitShaderName || name == MeshletMaterialReader.k_UrpUnlitShaderName ||
                name == MeshletMaterialReader.k_MeshletLitShaderName || name == MeshletMaterialReader.k_MeshletUnlitShaderName)
                return "이 셰이더의 머티리얼은 연결하지 않아도 meshlet 에 그대로 쓸 수 있습니다.";
            if (name.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0)
                return "이름에 Unlit 이 든 셰이더는 연결할 수 없습니다. meshlet 은 이런 셰이더를 URP Unlit 과 같은 식으로 그립니다.";
            MeshletShaderDefinition registered = MeshletShaderRegistry.Find(shader);
            return registered != null && registered.id < MeshletShaderRegistry.k_FirstProjectId ? "MeshShader 모듈에 이미 들어 있는 셰이더입니다." : null;
        }

        // ------------------------------------------------------------------
        // 화면
        // ------------------------------------------------------------------

        void OnGUI()
        {
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            EditorGUILayout.Space();
            DrawShader();
            EditorGUILayout.Space(12f);
            DrawProjectShaders();
            EditorGUILayout.Space(12f);
            DrawBuild();
            EditorGUILayout.EndScrollView();
        }

        void DrawShader()
        {
            EditorGUI.BeginChangeCheck();
            var shader = (Shader)EditorGUILayout.ObjectField("Unity 셰이더", m_Shader, typeof(Shader), false);
            if (EditorGUI.EndChangeCheck() && ConfirmDiscard())
                SetShader(shader);
            if (m_Shader == null)
            {
                EditorGUILayout.HelpBox("meshlet 으로 그릴 셰이더나 Shader Graph 를 넣으세요. 프로퍼티를 읽어 배정표를 만듭니다.", MessageType.Info);
                return;
            }
            if (ShaderProblem(m_Shader) is { } problem)
            {
                EditorGUILayout.HelpBox(problem, MessageType.Info);
                return;
            }

            MeshletProjectShader existing = Existing();
            string error = null;
            if (existing == null)
            {
                m_Name = EditorGUILayout.TextField("이름", m_Name);
                error = NameProblem(m_Name);
                DrawFolder();
            }
            else
                EditorGUILayout.LabelField("이름", $"{existing.name} (ID {existing.id})");
            EditorGUI.BeginChangeCheck();
            m_VertexColor = EditorGUILayout.Toggle(new GUIContent("정점 색 사용", "MeshletVertexColor(i) 로 읽습니다. MeshletAsset 에 정점 색이 있어야 합니다."), m_VertexColor);
            if (EditorGUI.EndChangeCheck())
                m_Edited = true;

            EditorGUILayout.Space();
            DrawProperties();

            List<string> errors = MeshletShaderGenerator.Validate(m_Properties);
            if (error != null)
                errors.Insert(0, error);
            int id = existing?.id ?? MeshletShaderGenerator.NextId(m_Project);
            if (id < 0)
                errors.Add($"프로젝트 셰이더는 {MeshletDrawData.k_MaxShaderId - MeshletShaderRegistry.k_FirstProjectId + 1}개까지입니다.");
            if (existing != null && !File.Exists(existing.csPath))
                errors.Add($"{existing.csPath} 가 없습니다. HLSL 과 같은 폴더, 같은 이름이어야 합니다.");
            if (errors.Count > 0)
                EditorGUILayout.HelpBox(string.Join("\n", errors), MessageType.Error);
            if (m_AsmdefWarning != null)
                EditorGUILayout.HelpBox(m_AsmdefWarning, MessageType.Warning);

            using (new EditorGUI.DisabledScope(errors.Count > 0 || (existing != null && !m_Edited)))
                if (GUILayout.Button(existing == null ? "파일 만들기" : "배정 저장", GUILayout.Height(24f)))
                    Save(existing, id);
        }

        void DrawFolder()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("만들 폴더", MeshletShaderGenerator.Folder);
                // 셰이더가 있는 채로 바꾸면 있던 셰이더가 빌드에서 빠진다
                using (new EditorGUI.DisabledScope(m_Project.Count > 0))
                    if (GUILayout.Button(new GUIContent("바꾸기", m_Project.Count > 0 ? "셰이더가 이미 있어 바꿀 수 없습니다." : "프로젝트 설정에 저장됩니다."), GUILayout.Width(60f)))
                    {
                        string picked = EditorUtility.OpenFolderPanel("Meshlet 셰이더 폴더", "Assets", "");
                        if (picked.Length > 0)
                        {
                            string folder = FileUtil.GetProjectRelativePath(picked.Replace('\\', '/'));
                            if (MeshletShaderGenerator.CheckFolder(folder, MeshShaderPaths.Root) is { } reason)
                                EditorUtility.DisplayDialog("Meshlet 셰이더 폴더", reason, "확인");
                            else
                            {
                                MeshletShaderGenerator.Folder = folder;
                                RefreshState();
                            }
                        }
                        GUIUtility.ExitGUI();
                    }
            }
        }

        void DrawProperties()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                GUILayout.Label("", GUILayout.Width(18f));
                GUILayout.Label("프로퍼티", EditorStyles.miniLabel, GUILayout.Width(150f));
                GUILayout.Label("넘기는 자리", EditorStyles.miniLabel, GUILayout.Width(120f));
                GUILayout.Label("HLSL 에서 쓰는 이름", EditorStyles.miniLabel, GUILayout.Width(150f));
                GUILayout.Label("타일링", EditorStyles.miniLabel, GUILayout.Width(110f));
                GUILayout.FlexibleSpace();
            }
            bool reassign = false;
            EditorGUI.BeginChangeCheck();
            foreach (MeshletShaderProperty p in m_Properties)
                if (p.use || m_ShowUnused)
                    reassign |= DrawProperty(p);
            if (EditorGUI.EndChangeCheck())
                m_Edited = true;
            if (reassign)
                MeshletShaderGenerator.AssignFree(m_Properties);

            int unused = m_Properties.Count(p => !p.use);
            if (unused > 0)
                m_ShowUnused = EditorGUILayout.ToggleLeft($"넘기지 않는 프로퍼티 {unused}개도 보기", m_ShowUnused);
            // 자리가 없어 빠진 것은 접어 두지 않는다
            foreach (MeshletShaderProperty p in m_Properties.Where(p => p.note.Contains("자리가 없습니다")))
                EditorGUILayout.HelpBox($"{p.name}: {p.note}. 쓰지 않는 프로퍼티를 끄면 자리가 생깁니다.", MessageType.Warning);
        }

        /// <summary>한 줄. 반환 = 자리를 새로 정해야 하는가.</summary>
        static bool DrawProperty(MeshletShaderProperty p)
        {
            bool reassign = false;
            using (new EditorGUILayout.HorizontalScope())
            {
                bool twoD = !p.isTexture || !p.note.StartsWith("2D", StringComparison.Ordinal);
                using (new EditorGUI.DisabledScope(!twoD))
                {
                    bool use = EditorGUILayout.Toggle(p.use, GUILayout.Width(18f));
                    if (use != p.use)
                    {
                        p.use = use;
                        p.useTiling = use && p.isTexture && p.hasTiling && p.standard.Length == 0;
                        p.note = "";
                        reassign = true;
                    }
                }
                GUILayout.Label(new GUIContent(p.name, p.description), GUILayout.Width(150f));
                if (!p.use)
                    GUILayout.Label(p.note.Length > 0 ? p.note : "끔", EditorStyles.miniLabel);
                else
                {
                    if (p.standard.Length > 0)
                        GUILayout.Label(new GUIContent("자동", "URP Lit 과 같은 이름이라 자동으로 읽습니다."), GUILayout.Width(120f));
                    else if (p.isTexture)
                        p.slot = EditorGUILayout.Popup(p.slot, k_SlotNames, GUILayout.Width(120f));
                    else if (p.isVector)
                        p.param = EditorGUILayout.Popup(p.param, k_ParamNames, GUILayout.Width(120f));
                    else
                    {
                        int place = EditorGUILayout.Popup(p.param * 4 + p.component, k_ComponentNames, GUILayout.Width(120f));
                        p.param = place / 4;
                        p.component = place % 4;
                    }
                    GUILayout.Label(p.isTexture ? p.sampleName + "(uv)" : p.hlslName, GUILayout.Width(150f));
                    if (p.isTexture && p.standard == "MESHLET_TEX0")
                        GUILayout.Label(new GUIContent("자동", p.tilingName), GUILayout.Width(110f));
                    else if (p.isTexture && p.hasTiling)
                    {
                        bool tiling = EditorGUILayout.Toggle(p.useTiling, GUILayout.Width(18f));
                        if (tiling != p.useTiling)
                        {
                            p.useTiling = tiling;
                            reassign = true;
                        }
                        if (p.useTiling && p.tilingParam >= 0)
                            p.tilingParam = EditorGUILayout.Popup(p.tilingParam, k_ParamNames, GUILayout.Width(90f));
                    }
                    if (p.note.Length > 0)
                        GUILayout.Label(new GUIContent(p.note, p.note), EditorStyles.miniLabel);
                }
                GUILayout.FlexibleSpace();
            }
            return reassign;
        }

        void Save(MeshletProjectShader existing, int id)
        {
            try
            {
                MeshletProjectShader saved = existing;
                if (existing == null)
                    saved = MeshletShaderGenerator.Create(id, m_Name, m_Shader.name, m_Properties, m_VertexColor);
                else
                    MeshletShaderGenerator.Update(existing, m_Properties, m_VertexColor);
                m_Edited = false;
                AssetDatabase.Refresh();
                RefreshState();
                EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(saved.hlslPath));
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
            {
                EditorUtility.DisplayDialog("Meshlet 셰이더 만들기", e.Message, "확인");
            }
            GUIUtility.ExitGUI();
        }

        bool ConfirmDiscard() =>
            !m_Edited || EditorUtility.DisplayDialog("Meshlet 셰이더 만들기", "저장하지 않은 배정이 있습니다. 버릴까요?", "버리기", "취소");

        void DrawProjectShaders()
        {
            EditorGUILayout.LabelField("이 프로젝트의 meshlet 셰이더", EditorStyles.boldLabel);
            if (m_Project.Count == 0)
            {
                EditorGUILayout.LabelField("없음", EditorStyles.miniLabel);
                return;
            }
            foreach (MeshletProjectShader s in m_Project)
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label($"{s.id}", GUILayout.Width(24f));
                    GUILayout.Label(new GUIContent(s.name, s.hlslPath), GUILayout.Width(180f));
                    GUILayout.Label(s.unityShaderName, EditorStyles.miniLabel);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("HLSL 열기", GUILayout.Width(80f)))
                        AssetDatabase.OpenAsset(AssetDatabase.LoadMainAssetAtPath(s.hlslPath));
                    if (GUILayout.Button("배정 보기", GUILayout.Width(80f)) && ConfirmDiscard())
                    {
                        Shader shader = Shader.Find(s.unityShaderName);
                        if (shader != null)
                            SetShader(shader);
                        else
                            EditorUtility.DisplayDialog("Meshlet 셰이더 만들기", $"'{s.unityShaderName}' 셰이더를 찾지 못했습니다. 이름을 바꿨으면 {s.hlslPath} 의 @unity-shader 줄도 고치세요.", "확인");
                        GUIUtility.ExitGUI();
                    }
                }
        }

        void DrawBuild()
        {
            EditorGUILayout.LabelField("DLL 빌드", EditorStyles.boldLabel);
            if (MeshletShaderBuild.unavailableReason is { } reason)
            {
                EditorGUILayout.HelpBox(reason, MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField("지금 쓰는 DLL", MeshShaderNative.dllName);
            if (MeshletShaderBuild.isRunning)
            {
                EditorGUILayout.HelpBox(MeshletShaderBuild.Progress(), MessageType.Info);
                return;
            }
            EditorGUILayout.LabelField("빌드할 DLL", m_NextDll);
            if (m_NeedsBuild)
                EditorGUILayout.HelpBox("DLL 을 빌드한 뒤에 바뀐 셰이더가 있습니다. 빌드해야 화면에 나옵니다.", MessageType.Warning);
            using (new EditorGUI.DisabledScope(m_Project.Count == 0 || EditorApplication.isCompiling))
                if (GUILayout.Button("DLL 빌드", GUILayout.Height(24f)))
                {
                    MeshletShaderBuild.Start();
                    m_WasRunning = true;
                }
            if (MeshletShaderBuild.lastResult.Length > 0)
                EditorGUILayout.HelpBox(MeshletShaderBuild.lastResult, MeshletShaderBuild.lastResult.StartsWith("빌드 실패", StringComparison.Ordinal) ? MessageType.Error : MessageType.None);
        }
    }
}
