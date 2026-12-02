// Shader Graphs/VegetationSSS_Graph (Assets/Scenes/Garden/Shaders/VegetationSSS_Graph.shadergraph) → meshlet 커스텀 셰이더.
// HLSL 쪽: Source~/Shaders/Custom/VegetationSSS.hlsl (슬롯 / 파라미터 배치는 그 파일 머리말과 같아야 한다)

using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.CustomShaders
{
    static class VegetationSSS
    {
        static readonly int k_BaseMap = Shader.PropertyToID("_BaseMap");
        static readonly int k_NormalMap = Shader.PropertyToID("_NormalMap");
        static readonly int k_MaskMap = Shader.PropertyToID("_MaskMap");
        static readonly int k_ScatteringColor = Shader.PropertyToID("_ScatteringColor");
        static readonly int k_Smoothness = Shader.PropertyToID("_Smoothness");
        static readonly int k_NormalStrength = Shader.PropertyToID("_NormalStrength");
        static readonly int k_VertexColorAO = Shader.PropertyToID("_Vertex_Color_AO");
        static readonly int k_ScatteringIntensity = Shader.PropertyToID("_ScatteringIntensity");
        static readonly int k_FresnelDamping = Shader.PropertyToID("_FresnelDamping");

        public static readonly MeshletShaderDefinition definition = new MeshletShaderDefinition(
            MeshletShaderIds.VegetationSSS, "VegetationSSS",
            new[] { "Shader Graphs/VegetationSSS_Graph" },
            Read, usesVertexColor: true);

        static void Read(Material m, ref MeshletMaterialInfo info)
        {
            // 텍스처: 비어 있으면 그래프 프로퍼티의 기본 텍스처 (White / Bump)
            info.SetTexture(0, MeshletMaterialReader.GetTexture(m, k_BaseMap, Texture2D.whiteTexture));
            info.SetTexture(1, MeshletMaterialReader.GetTexture(m, k_NormalMap, Texture2D.normalTexture));
            info.SetTexture(3, MeshletMaterialReader.GetTexture(m, k_MaskMap, Texture2D.whiteTexture));
            info.SetTexture(4, MeshletMaterialReader.GetTexture(m, k_ScatteringColor, Texture2D.whiteTexture));
            info.SetParam(0, new Vector4(
                MeshletMaterialReader.GetFloat(m, k_Smoothness, 1f),
                MeshletMaterialReader.GetFloat(m, k_NormalStrength, 1f),
                MeshletMaterialReader.GetFloat(m, k_VertexColorAO, 0f),
                m.IsKeywordEnabled("_ENABLE_SSS") ? 1f : 0f));
            info.SetParam(1, new Vector4(
                MeshletMaterialReader.GetFloat(m, k_ScatteringIntensity, 1f),
                MeshletMaterialReader.GetFloat(m, k_FresnelDamping, 0f), 0f, 0f));

            // 그래프 설정 (Allow Material Override 꺼짐 → 머티리얼이 바꿀 수 없다): 불투명, 알파 클립 (임계값 0.5 상수), Render Face = Both
            info.flags |= MeshletMaterialFlags.AlphaClip | MeshletMaterialFlags.DoubleSided;
            info.alphaCutoff = 0.5f;
            info.transparent = false;
            info.alphaToMask = true;   // 알파 클립 Shader Graph 의 포워드 패스 = AlphaToMask On
        }
    }
}
