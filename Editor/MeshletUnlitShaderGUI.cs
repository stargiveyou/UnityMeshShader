// "HuskyWork/Meshlet Unlit" 머티리얼 에디터 (2026-12-02).
// URP Unlit 머티리얼 에디터 (BaseShaderGUI / UnlitShader) 와 같은 규칙으로 키워드 / 렌더 큐 / 알파 투 마스크를 정한다 →
// MeshletMaterialReader 가 같은 프로퍼티 / 키워드를 읽어 MeshletRenderer 가 같은 값을 쓴다.
// 보여 주는 항목 = meshlet 이 지원하는 것만. 투명 (Surface Type / Blend Mode) 은 2026-12-02 추가 (MeshletSurfaceGUI).

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public sealed class MeshletUnlitShaderGUI : ShaderGUI
    {
        static class Styles
        {
            public static readonly GUIContent surfaceOptions = new GUIContent("Surface Options");
            public static readonly GUIContent surfaceInputs = new GUIContent("Surface Inputs");
            public static readonly GUIContent advanced = new GUIContent("Advanced Options");
            public static readonly GUIContent baseMap = new GUIContent("Base Map", "색 (RGB), 알파 (A)");
            public static readonly GUIContent note = new GUIContent(
                "UnityMeshShader Unlit 과 1:1 — MeshletRenderer 가 같은 값 / 같은 셰이딩 코드 (MeshletLitShared.hlsl MeshletUnlitShade) 를 쓴다. " +
                "URP Unlit 과 같은 식 (베이스 색, 알파 클립, 데칼, SSAO, 포그, 투명 블렌드). " +
                "URP Unlit 과 달리 그림자를 드리운다 (MeshletRenderer 와 같게) — 끄려면 렌더러의 Cast Shadows 를 끈다.");
        }

        public override void OnGUI(MaterialEditor editor, MaterialProperty[] props)
        {
            MaterialProperty P(string name) => FindProperty(name, props, false);

            EditorGUILayout.HelpBox(Styles.note.text, MessageType.None);
            EditorGUI.BeginChangeCheck();

            // ---- Surface Options ----
            EditorGUILayout.LabelField(Styles.surfaceOptions, EditorStyles.boldLabel);
            MeshletSurfaceGUI.DrawSurfaceOptions(editor, props);
            editor.ShaderProperty(P("_Cull"), "Render Face");
            MaterialProperty alphaClip = P("_AlphaClip");
            editor.ShaderProperty(alphaClip, "Alpha Clipping");
            if (alphaClip.floatValue > 0.5f)
            {
                EditorGUI.indentLevel++;
                editor.ShaderProperty(P("_Cutoff"), "Threshold");
                EditorGUI.indentLevel--;
            }

            // ---- Surface Inputs ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(Styles.surfaceInputs, EditorStyles.boldLabel);
            MaterialProperty baseMap = P("_BaseMap");
            editor.TexturePropertySingleLine(Styles.baseMap, baseMap, P("_BaseColor"));
            editor.TextureScaleOffsetProperty(baseMap);

            // ---- Advanced ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(Styles.advanced, EditorStyles.boldLabel);
            editor.EnableInstancingField();
            editor.RenderQueueField();

            if (EditorGUI.EndChangeCheck())
                foreach (Object t in editor.targets)
                    if (t is Material m)
                        SetupMaterial(m);
        }

        public override void ValidateMaterial(Material material) => SetupMaterial(material);

        public override void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            // 같은 이름의 프로퍼티 (URP Unlit 과 같다 — 투명 설정 포함) 는 Unity 가 그대로 둔다
            base.AssignNewShaderToMaterial(material, oldShader, newShader);
            material.SetOverrideTag("RenderType", "");
            SetupMaterial(material);
        }

        /// <summary>URP Unlit 에디터와 같은 규칙의 키워드 / 렌더 큐 / 블렌드 (MeshletMaterialReader 가 읽는 것과 같은 키워드 / 프로퍼티).</summary>
        public static void SetupMaterial(Material m)
        {
            // 알파 클립 / AlphaToMask / Surface Type / Blend (URP BaseShaderGUI 와 같은 규칙 — Unlit 은 Preserve Specular 프로퍼티가 없다)
            MeshletSurfaceGUI.SetupSurface(m);
        }
    }
}
