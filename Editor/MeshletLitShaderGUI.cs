// "HuskyWork/Meshlet Lit" 머티리얼 에디터 (2026-12-01).
// URP Lit 머티리얼 에디터 (BaseShaderGUI / LitGUI) 와 같은 규칙으로 키워드 / 렌더 큐 / 알파 투 마스크를 정한다 →
// MeshletMaterialReader (URP Lit 경로) 가 같은 키워드를 읽어 MeshletRenderer 가 같은 값을 쓴다.
// 보여 주는 항목 = meshlet 이 지원하는 것만. 패럴랙스 (Height Map) 는 2026-12-02 추가.
// 2026-12-02: Surface Type (투명) / Blend Mode / Preserve Specular (MeshletSurfaceGUI), 스페큘러 하이라이트 / 환경 반사 끄기,
//             클리어코트 (URP Complex Lit 과 같은 프로퍼티 / 키워드).
// 2026-12-26: Parallax Occlusion Mapping (_PARALLAX_OCCLUSION, _ParallaxSteps) — URP Lit 에는 없는 항목.

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public sealed class MeshletLitShaderGUI : ShaderGUI
    {
        static readonly string[] k_Workflows = { "Specular", "Metallic" };
        static readonly string[] k_SmoothnessChannels = { "Metallic / Specular Alpha", "Albedo Alpha" };

        static class Styles
        {
            public static readonly GUIContent surfaceOptions = new GUIContent("Surface Options");
            public static readonly GUIContent surfaceInputs = new GUIContent("Surface Inputs");
            public static readonly GUIContent detailInputs = new GUIContent("Detail Inputs");
            public static readonly GUIContent advanced = new GUIContent("Advanced Options");
            public static readonly GUIContent workflow = new GUIContent("Workflow Mode", "Metallic 또는 Specular (_SPECULAR_SETUP)");
            public static readonly GUIContent baseMap = new GUIContent("Base Map", "알베도 (RGB), 알파 (A)");
            public static readonly GUIContent metallicMap = new GUIContent("Metallic Map", "메탈릭 (R), 스무스니스 (A)");
            public static readonly GUIContent specularMap = new GUIContent("Specular Map", "스페큘러 (RGB), 스무스니스 (A)");
            public static readonly GUIContent smoothnessSource = new GUIContent("Source", "스무스니스를 읽을 채널");
            public static readonly GUIContent normalMap = new GUIContent("Normal Map");
            public static readonly GUIContent heightMap = new GUIContent("Height Map", "패럴랙스 높이 (G) — 표면이 들어가고 나온 것처럼 UV 를 옮긴다 (_PARALLAXMAP)");
            public static readonly GUIContent parallaxOcclusion = new GUIContent("Parallax Occlusion",
                "시선을 따라 높이 맵과 만나는 곳을 찾아 깊이와 가림을 표현한다 (_PARALLAX_OCCLUSION). 끄면 URP Lit 과 같은 1 스텝 패럴랙스. " +
                "높이 1 (흰색) = 폴리곤 면, 0 = 가장 깊은 곳. 깊이는 Height Map 옆의 값 (텍스처 한 장의 폭에 대한 비율)");
            public static readonly GUIContent parallaxSteps = new GUIContent("Max Steps",
                "픽셀 하나가 높이 맵을 읽는 최대 횟수. 실제로는 파인 깊이가 화면에서 차지하는 픽셀 수만큼만 읽으므로 멀리 있는 면은 거의 읽지 않는다");
            public static readonly GUIContent occlusionMap = new GUIContent("Occlusion Map", "G 채널");
            public static readonly GUIContent emissionMap = new GUIContent("Emission Map");
            public static readonly GUIContent clearCoat = new GUIContent("Clear Coat", "투명 코팅 층 (URP Complex Lit 과 같음, _CLEARCOAT / _CLEARCOATMAP). " +
                "Deferred / Deferred+ 렌더러에서 MeshRenderer 로 그리면 코팅이 빠진다 (MeshletRenderer 는 나온다)");
            public static readonly GUIContent clearCoatMap = new GUIContent("Mask", "클리어코트 마스크 (R), 스무스니스 (G) — 아래 값에 곱한다");
            public static readonly GUIContent detailMask = new GUIContent("Mask", "디테일 마스크 (A)");
            public static readonly GUIContent detailAlbedo = new GUIContent("Base Map", "디테일 알베도 ×2 (스케일 ≠ 1 이면 _DETAIL_SCALED)");
            public static readonly GUIContent detailNormal = new GUIContent("Normal Map");
            public static readonly GUIContent specularHighlights = new GUIContent("Specular Highlights", "끄면 직접광 스페큘러 없음 (_SPECULARHIGHLIGHTS_OFF)");
            public static readonly GUIContent environmentReflections = new GUIContent("Environment Reflections",
                "끄면 반사 프로브 대신 환경 색 (_ENVIRONMENTREFLECTIONS_OFF)");
            public static readonly GUIContent screenSpaceReflections = new GUIContent("Screen Space Reflections",
                "끄면 이 머티리얼은 URP Screen Space Reflection 을 받지 않는다 (_SCREENSPACEREFLECTIONS_OFF)");
            public static readonly GUIContent note = new GUIContent(
                "UnityMeshShader 표준 Lit 과 1:1 — MeshletRenderer 가 같은 값 / 같은 셰이딩 코드 (MeshletLitShared.hlsl) 를 쓴다. " +
                "meshlet 이 지원하지 않는 URP Lit 기능 (라이트맵, 라이트 쿠키 등) 은 없다.");
        }

        public override void OnGUI(MaterialEditor editor, MaterialProperty[] props)
        {
            MaterialProperty P(string name) => FindProperty(name, props, false);

            EditorGUILayout.HelpBox(Styles.note.text, MessageType.None);
            EditorGUI.BeginChangeCheck();

            // ---- Surface Options ----
            EditorGUILayout.LabelField(Styles.surfaceOptions, EditorStyles.boldLabel);
            MaterialProperty workflowProp = P("_WorkflowMode");
            bool metallic = true;
            if (workflowProp != null)
            {
                EditorGUI.showMixedValue = workflowProp.hasMixedValue;
                int w = EditorGUILayout.Popup(Styles.workflow, (int)workflowProp.floatValue, k_Workflows);
                EditorGUI.showMixedValue = false;
                workflowProp.floatValue = w;
                metallic = w == 1;
            }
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
            editor.ShaderProperty(P("_ReceiveShadows"), "Receive Shadows");

            // ---- Surface Inputs ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(Styles.surfaceInputs, EditorStyles.boldLabel);
            MaterialProperty baseMap = P("_BaseMap");
            editor.TexturePropertySingleLine(Styles.baseMap, baseMap, P("_BaseColor"));
            if (metallic)
            {
                MaterialProperty map = P("_MetallicGlossMap");
                editor.TexturePropertySingleLine(Styles.metallicMap, map, map.textureValue == null ? P("_Metallic") : null);
            }
            else
            {
                MaterialProperty map = P("_SpecGlossMap");
                editor.TexturePropertySingleLine(Styles.specularMap, map, map.textureValue == null ? P("_SpecColor") : null);
            }
            EditorGUI.indentLevel += 2;
            editor.ShaderProperty(P("_Smoothness"), "Smoothness");
            MaterialProperty channel = P("_SmoothnessTextureChannel");
            if (channel != null)
            {
                EditorGUI.showMixedValue = channel.hasMixedValue;
                int c = EditorGUILayout.Popup(Styles.smoothnessSource, (int)channel.floatValue, k_SmoothnessChannels);
                EditorGUI.showMixedValue = false;
                channel.floatValue = c;
            }
            EditorGUI.indentLevel -= 2;
            MaterialProperty bump = P("_BumpMap");
            editor.TexturePropertySingleLine(Styles.normalMap, bump, bump.textureValue != null ? P("_BumpScale") : null);
            MaterialProperty height = P("_ParallaxMap");   // URP LitGUI DoHeightmapArea
            if (height != null)
                editor.TexturePropertySingleLine(Styles.heightMap, height, height.textureValue != null ? P("_Parallax") : null);
            MaterialProperty parallaxOcclusion = P("_ParallaxOcclusion");
            if (parallaxOcclusion != null && height != null && height.textureValue != null)
            {
                EditorGUI.indentLevel += 2;
                editor.ShaderProperty(parallaxOcclusion, Styles.parallaxOcclusion);
                if (parallaxOcclusion.floatValue > 0.5f)
                    editor.ShaderProperty(P("_ParallaxSteps"), Styles.parallaxSteps);
                EditorGUI.indentLevel -= 2;
            }
            MaterialProperty occlusion = P("_OcclusionMap");
            editor.TexturePropertySingleLine(Styles.occlusionMap, occlusion, occlusion.textureValue != null ? P("_OcclusionStrength") : null);
            // 클리어코트 (URP ComplexLit LitGUI.DoClearCoat 와 같은 배치)
            MaterialProperty clearCoat = P("_ClearCoat");
            if (clearCoat != null)
            {
                editor.ShaderProperty(clearCoat, Styles.clearCoat);
                if (clearCoat.floatValue > 0.5f)
                {
                    EditorGUI.indentLevel += 2;
                    editor.TexturePropertySingleLine(Styles.clearCoatMap, P("_ClearCoatMap"), P("_ClearCoatMask"));
                    editor.ShaderProperty(P("_ClearCoatSmoothness"), "Smoothness");
                    EditorGUI.indentLevel -= 2;
                }
            }
            if (editor.EmissionEnabledProperty())
            {
                EditorGUI.indentLevel += 2;
                editor.TexturePropertyWithHDRColor(Styles.emissionMap, P("_EmissionMap"), P("_EmissionColor"), false);
                EditorGUI.indentLevel -= 2;
            }
            editor.TextureScaleOffsetProperty(baseMap);

            // ---- Detail Inputs ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(Styles.detailInputs, EditorStyles.boldLabel);
            editor.TexturePropertySingleLine(Styles.detailMask, P("_DetailMask"));
            editor.TexturePropertySingleLine(Styles.detailAlbedo, P("_DetailAlbedoMap"), P("_DetailAlbedoMapScale"));
            editor.TexturePropertySingleLine(Styles.detailNormal, P("_DetailNormalMap"), P("_DetailNormalMapScale"));
            editor.TextureScaleOffsetProperty(P("_DetailAlbedoMap"));

            // ---- Advanced ----
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(Styles.advanced, EditorStyles.boldLabel);
            MaterialProperty highlights = P("_SpecularHighlights");
            if (highlights != null)
                editor.ShaderProperty(highlights, Styles.specularHighlights);
            MaterialProperty reflections = P("_EnvironmentReflections");
            if (reflections != null)
                editor.ShaderProperty(reflections, Styles.environmentReflections);
            MaterialProperty ssr = P("_ScreenSpaceReflections");
            if (ssr != null)
                editor.ShaderProperty(ssr, Styles.screenSpaceReflections);
            editor.EnableInstancingField();
            editor.DoubleSidedGIField();
            editor.RenderQueueField();

            if (EditorGUI.EndChangeCheck())
                foreach (Object t in editor.targets)
                    if (t is Material m)
                        SetupMaterial(m);
        }

        public override void ValidateMaterial(Material material) => SetupMaterial(material);

        public override void AssignNewShaderToMaterial(Material material, Shader oldShader, Shader newShader)
        {
            // 같은 이름의 프로퍼티 (URP Lit / Complex Lit 과 같다) 는 Unity 가 그대로 둔다 (투명 / 클리어코트 설정 포함)
            base.AssignNewShaderToMaterial(material, oldShader, newShader);
            material.SetOverrideTag("RenderType", "");
            SetupMaterial(material);
        }

        static void SetKeyword(Material m, string keyword, bool on)
        {
            if (on) m.EnableKeyword(keyword);
            else m.DisableKeyword(keyword);
        }

        static bool Has(Material m, string texture) => m.HasProperty(texture) && m.GetTexture(texture) != null;

        /// <summary>URP Lit 에디터와 같은 규칙의 키워드 / 렌더 큐 (MeshletMaterialReader 가 읽는 것과 같은 키워드).</summary>
        public static void SetupMaterial(Material m)
        {
            // Surface Type / Blend / 알파 클립 / AlphaToMask / ZWrite / 렌더 큐 (URP BaseShaderGUI 와 같은 규칙, 2026-12-02)
            MeshletSurfaceGUI.SetupSurface(m);

            bool specular = m.GetFloat("_WorkflowMode") < 0.5f;
            SetKeyword(m, "_SPECULAR_SETUP", specular);
            SetKeyword(m, "_METALLICSPECGLOSSMAP", Has(m, specular ? "_SpecGlossMap" : "_MetallicGlossMap"));
            // URP LitGUI: 알베도 알파 스무스니스는 불투명만 (투명이면 알파가 투명도)
            bool opaque = !(m.HasProperty("_Surface") && m.GetFloat("_Surface") > 0.5f);
            SetKeyword(m, "_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A", m.GetFloat("_SmoothnessTextureChannel") > 0.5f && opaque);
            SetKeyword(m, "_NORMALMAP", Has(m, "_BumpMap") || Has(m, "_DetailNormalMap"));
            SetKeyword(m, "_OCCLUSIONMAP", Has(m, "_OcclusionMap"));
            if (m.HasProperty("_ParallaxMap"))   // URP LitGUI: 높이 맵이 있으면 _PARALLAXMAP
                SetKeyword(m, "_PARALLAXMAP", Has(m, "_ParallaxMap"));
            if (m.HasProperty("_ParallaxOcclusion"))   // Parallax Occlusion Mapping (2026-12-26): 높이 맵이 있을 때만
                SetKeyword(m, "_PARALLAX_OCCLUSION", Has(m, "_ParallaxMap") && m.GetFloat("_ParallaxOcclusion") > 0.5f);

            // 이미션: URP 와 같이 GI 플래그 (Emission 체크박스) 로 켜고 끈다
            MaterialEditor.FixupEmissiveFlag(m);
            SetKeyword(m, "_EMISSION", (m.globalIlluminationFlags & MaterialGlobalIlluminationFlags.EmissiveIsBlack) == 0);

            bool detail = Has(m, "_DetailAlbedoMap") || Has(m, "_DetailNormalMap");
            bool scaled = m.GetFloat("_DetailAlbedoMapScale") != 1f;
            SetKeyword(m, "_DETAIL_MULX2", detail && !scaled);
            SetKeyword(m, "_DETAIL_SCALED", detail && scaled);

            SetKeyword(m, "_RECEIVE_SHADOWS_OFF", m.GetFloat("_ReceiveShadows") < 0.5f);

            // 스페큘러 하이라이트 / 환경 반사 끄기 (URP BaseShaderGUI: 프로퍼티 0 → 키워드)
            if (m.HasProperty("_SpecularHighlights"))
                SetKeyword(m, "_SPECULARHIGHLIGHTS_OFF", m.GetFloat("_SpecularHighlights") == 0f);
            if (m.HasProperty("_EnvironmentReflections"))
                SetKeyword(m, "_ENVIRONMENTREFLECTIONS_OFF", m.GetFloat("_EnvironmentReflections") == 0f);
            if (m.HasProperty("_ScreenSpaceReflections"))
                SetKeyword(m, "_SCREENSPACEREFLECTIONS_OFF", m.GetFloat("_ScreenSpaceReflections") == 0f);
            // 클리어코트 (URP LitGUI.SetMaterialKeywords: 켜고 맵이 있으면 _CLEARCOATMAP, 맵이 없으면 _CLEARCOAT)
            if (m.HasProperty("_ClearCoat"))
            {
                bool clearCoat = m.GetFloat("_ClearCoat") > 0f;
                bool clearCoatMap = clearCoat && Has(m, "_ClearCoatMap");
                SetKeyword(m, "_CLEARCOATMAP", clearCoatMap);
                SetKeyword(m, "_CLEARCOAT", clearCoat && !clearCoatMap);
            }
        }
    }
}
