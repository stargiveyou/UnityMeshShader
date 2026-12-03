// Meshlet Lit / Unlit 머티리얼 에디터 공용 (2026-12-02): Surface Type / Blend Mode / Preserve Specular.
// URP BaseShaderGUI.SetupMaterialBlendModeInternal (17.6) 과 같은 규칙으로 블렌드 프로퍼티 / 키워드 / 렌더 큐 / ZWrite / AlphaToMask 를 정한다 →
// MeshletMaterialReader 가 같은 프로퍼티를 읽어 MeshletRenderer 의 투명 패스가 같은 블렌드로 그린다.

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public static class MeshletSurfaceGUI
    {
        public enum SurfaceType { Opaque = 0, Transparent = 1 }
        public enum BlendMode { Alpha = 0, Premultiply = 1, Additive = 2, Multiply = 3 }   // URP BaseShaderGUI.BlendMode

        static readonly GUIContent k_SurfaceType = new GUIContent("Surface Type",
            "Transparent: MeshletRenderer 는 투명 패스 (transparentPassEvent) 에서 렌더러 단위로 뒤에서 앞으로 정렬해 그린다");
        static readonly GUIContent k_BlendMode = new GUIContent("Blending Mode");
        static readonly GUIContent k_PreserveSpecular = new GUIContent("Preserve Specular Lighting",
            "스페큘러는 알파로 흐리지 않는다 (블렌드 One, OneMinusSrcAlpha + _ALPHAPREMULTIPLY_ON)");

        /// <summary>Surface Type / Blend Mode / Preserve Specular 행 (프로퍼티가 없으면 그리지 않음).</summary>
        public static void DrawSurfaceOptions(MaterialEditor editor, MaterialProperty[] props)
        {
            MaterialProperty surface = Find("_Surface", props);
            if (surface == null)
                return;
            Popup(editor, surface, k_SurfaceType, typeof(SurfaceType));
            if (surface.hasMixedValue || surface.floatValue < 0.5f)
                return;
            EditorGUI.indentLevel++;
            MaterialProperty blend = Find("_Blend", props);
            if (blend != null)
                Popup(editor, blend, k_BlendMode, typeof(BlendMode));
            MaterialProperty preserve = Find("_BlendModePreserveSpecular", props);
            if (preserve != null && blend != null && (blend.floatValue == (float)BlendMode.Alpha || blend.floatValue == (float)BlendMode.Additive))
                editor.ShaderProperty(preserve, k_PreserveSpecular);
            EditorGUI.indentLevel--;
        }

        static MaterialProperty Find(string name, MaterialProperty[] props)
        {
            foreach (var p in props)
                if (p != null && p.name == name)
                    return p;
            return null;
        }

        static void Popup(MaterialEditor editor, MaterialProperty prop, GUIContent label, System.Type enumType)
        {
            EditorGUI.showMixedValue = prop.hasMixedValue;
            EditorGUI.BeginChangeCheck();
            int v = EditorGUILayout.Popup(label, (int)prop.floatValue, System.Enum.GetNames(enumType));
            if (EditorGUI.EndChangeCheck())
            {
                editor.RegisterPropertyChangeUndo(label.text);
                prop.floatValue = v;
            }
            EditorGUI.showMixedValue = false;
        }

        static void SetKeyword(Material m, string keyword, bool on)
        {
            if (on) m.EnableKeyword(keyword);
            else m.DisableKeyword(keyword);
        }

        static void SetBlend(Material m, UnityEngine.Rendering.BlendMode src, UnityEngine.Rendering.BlendMode dst,
            UnityEngine.Rendering.BlendMode srcAlpha, UnityEngine.Rendering.BlendMode dstAlpha)
        {
            if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)src);
            if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)dst);
            if (m.HasProperty("_SrcBlendAlpha")) m.SetFloat("_SrcBlendAlpha", (float)srcAlpha);
            if (m.HasProperty("_DstBlendAlpha")) m.SetFloat("_DstBlendAlpha", (float)dstAlpha);
        }

        /// <summary>
        /// URP BaseShaderGUI.SetupMaterialBlendModeInternal 과 같은 규칙: _ALPHATEST_ON, _SURFACE_TYPE_TRANSPARENT, 블렌드 / ZWrite / AlphaToMask,
        /// _ALPHAPREMULTIPLY_ON (Preserve Specular, Alpha / Additive) / _ALPHAMODULATE_ON (Multiply), RenderType 태그, 렌더 큐.
        /// </summary>
        public static void SetupSurface(Material m)
        {
            bool alphaClip = m.HasProperty("_AlphaClip") && m.GetFloat("_AlphaClip") >= 0.5f;
            SetKeyword(m, "_ALPHATEST_ON", alphaClip);
            bool transparent = m.HasProperty("_Surface") && m.GetFloat("_Surface") > 0.5f;
            SetKeyword(m, "_SURFACE_TYPE_TRANSPARENT", transparent);
            bool alphaToMask = false, zWrite;
            int queue;
            if (!transparent)
            {
                if (alphaClip)
                {
                    queue = (int)RenderQueue.AlphaTest;
                    m.SetOverrideTag("RenderType", "TransparentCutout");
                    alphaToMask = true;   // URP: 알파 클립 + 불투명 → AlphaToMask (MSAA 에서 알파 투 커버리지)
                }
                else
                {
                    queue = (int)RenderQueue.Geometry;
                    m.SetOverrideTag("RenderType", "Opaque");
                }
                SetBlend(m, UnityEngine.Rendering.BlendMode.One, UnityEngine.Rendering.BlendMode.Zero,
                         UnityEngine.Rendering.BlendMode.One, UnityEngine.Rendering.BlendMode.Zero);
                zWrite = true;
                m.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                m.DisableKeyword("_ALPHAMODULATE_ON");
            }
            else
            {
                var blendMode = m.HasProperty("_Blend") ? (BlendMode)(int)m.GetFloat("_Blend") : BlendMode.Alpha;
                var src = UnityEngine.Rendering.BlendMode.One;
                var dst = UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha;
                var srcA = UnityEngine.Rendering.BlendMode.One;
                var dstA = UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha;
                switch (blendMode)
                {
                    case BlendMode.Alpha:
                        src = UnityEngine.Rendering.BlendMode.SrcAlpha;
                        dst = UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha;
                        srcA = UnityEngine.Rendering.BlendMode.One;
                        dstA = dst;
                        break;
                    case BlendMode.Premultiply:
                        src = UnityEngine.Rendering.BlendMode.One;
                        dst = UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha;
                        srcA = src;
                        dstA = dst;
                        break;
                    case BlendMode.Additive:
                        src = UnityEngine.Rendering.BlendMode.SrcAlpha;
                        dst = UnityEngine.Rendering.BlendMode.One;
                        srcA = UnityEngine.Rendering.BlendMode.One;
                        dstA = dst;
                        break;
                    case BlendMode.Multiply:
                        src = UnityEngine.Rendering.BlendMode.DstColor;
                        dst = UnityEngine.Rendering.BlendMode.Zero;
                        srcA = UnityEngine.Rendering.BlendMode.Zero;
                        dstA = UnityEngine.Rendering.BlendMode.One;
                        break;
                }
                bool preserveSpecular = m.HasProperty("_BlendModePreserveSpecular") && m.GetFloat("_BlendModePreserveSpecular") > 0 &&
                                        blendMode != BlendMode.Multiply && blendMode != BlendMode.Premultiply;
                if (preserveSpecular)
                    src = UnityEngine.Rendering.BlendMode.One;
                SetBlend(m, src, dst, srcA, dstA);
                SetKeyword(m, "_ALPHAPREMULTIPLY_ON", preserveSpecular);
                SetKeyword(m, "_ALPHAMODULATE_ON", blendMode == BlendMode.Multiply);
                m.SetOverrideTag("RenderType", "Transparent");
                zWrite = false;
                queue = (int)RenderQueue.Transparent;
            }
            if (m.HasProperty("_AlphaToMask"))
                m.SetFloat("_AlphaToMask", alphaToMask ? 1f : 0f);
            if (m.HasProperty("_ZWrite"))
                m.SetFloat("_ZWrite", zWrite ? 1f : 0f);
            m.renderQueue = queue;
        }
    }
}
