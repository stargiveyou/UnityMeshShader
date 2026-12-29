// MeshletRenderer 머티리얼: Unity Material → 메시 셰이더 PS 가 쓰는 값(MeshletDrawData) + 텍스처 리소스
//
// Unity 셰이더를 실행하는 것이 아니라 머티리얼 "속성"을 읽어 네이티브 PS 의 URP Lit 근사 셰이딩에 넘긴다.
// 지원 속성 (앞에 있는 이름 우선):
//   Base      : _BaseMap / _BaseColorMap / _MainTex (+ ST), _BaseColor / _Color
//   Normal    : _BumpMap / _NormalMap, _BumpScale / _NormalScale / _NormalStrength
//   Metallic  : _MetallicGlossMap (R = metallic, A = smoothness), _Metallic, _Smoothness / _Glossiness (/ _GlossMapScale)
//   Occlusion : _OcclusionMap / _MaskMap (G), _OcclusionStrength
//   Emission  : _EMISSION 키워드일 때 _EmissionColor (+ _EmissionMap)
//   Alpha clip: _AlphaClip 속성 → _ALPHATEST_ON 키워드 → (속성이 없으면) 렌더 큐 AlphaTest(2450~2500). _Cutoff / _AlphaClipThreshold / _AlphaCutoff
//   양면      : _Cull / _CullMode == Off → _DoubleSidedEnable → (속성이 없으면) 알파 클립이면 양면으로 간주 (Shader Graph 가 Render Face 를 굽는 경우)
//   Unlit     : 셰이더 이름에 "Unlit" — URP Lit PS 의 Unlit 분기 (2026-12-02: URP Unlit 과 같은 식 — 베이스 색, 알파 클립, 데칼, SSAO, 포그).
//               URP Unlit / "HuskyWork/Meshlet Unlit" 은 URP 내장 셰이더 규칙 (UrpLitShader 비트: 양면 뒷면 노멀을 뒤집지 않음)
//   그림자 받기: _ReceiveShadows (URP Lit, 0 = 끔) → _RECEIVE_SHADOWS_OFF 키워드 (Shader Graph 의 Receive Shadows 끔)
//   URP Lit (2026-11-26, 셰이더 이름 "Universal Render Pipeline/Lit" / 2026-12-01 "HuskyWork/Meshlet Lit"): 맵 사용 여부를 Unity 와 같이 머티리얼 키워드로 정하고
//               (_NORMALMAP / _METALLICSPECGLOSSMAP / _OCCLUSIONMAP / _EMISSION) 텍스처가 비어 있으면 셰이더 기본 텍스처(white / bump)를 쓴다.
//               _SPECULAR_SETUP (_SpecColor, _SpecGlossMap), _DETAIL_MULX2 / _DETAIL_SCALED (_DetailMask / _DetailAlbedoMap / _DetailNormalMap),
//               _PARALLAXMAP (_ParallaxMap, _Parallax — 2026-12-02), Meshlet Lit 만: _PARALLAX_OCCLUSION (_ParallaxSteps — 2026-12-26)
//               _SPECULARHIGHLIGHTS_OFF / _ENVIRONMENTREFLECTIONS_OFF / _SCREENSPACEREFLECTIONS_OFF, Complex Lit 클리어코트 _CLEARCOAT / _CLEARCOATMAP (_ClearCoatMask /
//               _ClearCoatSmoothness / _ClearCoatMap) — 2026-12-02 ("Universal Render Pipeline/Complex Lit" 도 URP Lit 경로)
//   투명 (2026-12-02): _Surface 1 또는 렌더 큐 > 2500 → Transparent 플래그 + 블렌드 (_SrcBlend / _DstBlend / _SrcBlendAlpha / _DstBlendAlpha /
//               _BlendOp / _ZWrite, 없으면 알파 블렌드 · 깊이 쓰기 끔), _ALPHAPREMULTIPLY_ON / _ALPHAMODULATE_ON. 렌더러가 투명 패스에서 그린다
//   Lit 뷰의 셰이딩은 URP 17.6 라이팅 코드(MeshletUrpLit.hlsl)로 한다 — 추가 라이트 / 반사 프로브 / SSAO / 포그 포함.
//   커스텀 셰이더 (2026-11-27): MeshletShaderRegistry 에 등록된 Unity 셰이더 (Shader Graph 등) 는 위 공통 읽기 뒤에 그 셰이더의
//               read 함수가 텍스처 슬롯 / 파라미터 / 플래그를 채우고, 표면 계산은 Source~/Shaders/Custom/<이름>.hlsl 이 한다.
// 미지원: 등록되지 않은 셰이더의 고유 로직, Shader Graph 에 구워진 블렌드 상태 (프로퍼티가 없으면 알파 블렌드로)

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>머티리얼 하나에서 읽은 셰이딩 값. Read(null) = 머티리얼 없음 (회색 기본값).</summary>
    public struct MeshletMaterialInfo
    {
        public Material material;
        public MeshletMaterialFlags flags;
        public Color baseColor;       // 선형
        public Vector4 baseMapST;
        public Color emissionColor;   // 선형 HDR
        public float metallic, smoothness, occlusionStrength, bumpScale, alphaCutoff;
        public bool transparent;      // 투명 서피스 (2026-12-02 부터 투명 패스에서 블렌드 — flags 의 Transparent, blendState)
        /// <summary>투명 머티리얼의 블렌드 / 깊이 쓰기 (MeshletDrawParams.blendState 형식, 불투명 = 0).</summary>
        public uint blendState;
        public float clearCoatMask, clearCoatSmoothness;   // Complex Lit 클리어코트 (_ClearCoatMask / _ClearCoatSmoothness, 2026-12-02)
        public bool receiveShadows;   // 메인 라이트 그림자를 받는가 (URP _ReceiveShadows / _RECEIVE_SHADOWS_OFF)
        public bool alphaToMask;      // 알파 클립 + 렌더 상태 AlphaToMask (MSAA 에서 알파 투 커버리지, URP Lit 색 패스)
        public bool screenSpaceReflectionsOff;   // SSR 을 받지 않음 (URP Lit _SCREENSPACEREFLECTIONS_OFF, 2026-12-25)
        public Texture baseMap, normalMap, metallicGlossMap, occlusionMap, emissionMap;
        public Texture detailMask, detailAlbedoMap, detailNormalMap;   // URP Lit 디테일
        public Texture parallaxMap;       // URP Lit _ParallaxMap (슬롯 8, 2026-12-02)
        public Texture customMap9, customMap10, customMap11;          // 커스텀 셰이더 전용 슬롯 9..11
        public Color specColor;           // URP Lit _SpecColor (선형, 스페큘러 워크플로)
        public Vector4 detailAlbedoMapST;
        public float detailAlbedoMapScale, detailNormalMapScale;
        public float parallax;            // URP Lit _Parallax
        /// <summary>Parallax Occlusion Mapping 의 최대 걸음 수 (Meshlet Lit _PARALLAX_OCCLUSION + _ParallaxSteps). 0 = 끔 (URP Lit 의 1 스텝 패럴랙스).</summary>
        public float parallaxSteps;
        public bool urpLit;               // URP Lit 셰이더 (URP 라이팅 PS 로 정확히 재현하는 대상)
        /// <summary>등록된 커스텀 셰이더 (MeshletShaderRegistry). null = 표준 Lit 표면.</summary>
        public MeshletShaderDefinition shader;
        /// <summary>커스텀 셰이더 파라미터 (float4 × 8). 의미는 셰이더마다 — Custom/&lt;이름&gt;.hlsl 의 MESHLET_PARAM(i).</summary>
        public Vector4 param0, param1, param2, param3, param4, param5, param6, param7;

        public int shaderId => shader != null ? shader.id : 0;
        public bool usesVertexColor => shader != null && shader.usesVertexColor;

        public bool alphaClip => (flags & MeshletMaterialFlags.AlphaClip) != 0;
        public bool doubleSided => (flags & MeshletMaterialFlags.DoubleSided) != 0;

        public Texture GetTexture(MeshletTextureSlot slot)
        {
            switch (slot)
            {
                case MeshletTextureSlot.Base: return baseMap;
                case MeshletTextureSlot.Normal: return normalMap;
                case MeshletTextureSlot.MetallicGloss: return metallicGlossMap;
                case MeshletTextureSlot.Occlusion: return occlusionMap;
                case MeshletTextureSlot.Emission: return emissionMap;
                case MeshletTextureSlot.DetailMask: return detailMask;
                case MeshletTextureSlot.DetailAlbedo: return detailAlbedoMap;
                case MeshletTextureSlot.DetailNormal: return detailNormalMap;
                case MeshletTextureSlot.Parallax: return parallaxMap;
                case MeshletTextureSlot.Custom9: return customMap9;
                case MeshletTextureSlot.Custom10: return customMap10;
                default: return customMap11;
            }
        }

        /// <summary>텍스처 슬롯 0..11 (Custom/&lt;이름&gt;.hlsl 의 MESHLET_TEX0..11) 에 텍스처를 둔다. null 이면 셰이더는 0 을 읽는다.</summary>
        public void SetTexture(int slot, Texture texture)
        {
            switch ((MeshletTextureSlot)slot)
            {
                case MeshletTextureSlot.Base: baseMap = texture; break;
                case MeshletTextureSlot.Normal: normalMap = texture; break;
                case MeshletTextureSlot.MetallicGloss: metallicGlossMap = texture; break;
                case MeshletTextureSlot.Occlusion: occlusionMap = texture; break;
                case MeshletTextureSlot.Emission: emissionMap = texture; break;
                case MeshletTextureSlot.DetailMask: detailMask = texture; break;
                case MeshletTextureSlot.DetailAlbedo: detailAlbedoMap = texture; break;
                case MeshletTextureSlot.DetailNormal: detailNormalMap = texture; break;
                case MeshletTextureSlot.Parallax: parallaxMap = texture; break;
                case MeshletTextureSlot.Custom9: customMap9 = texture; break;
                case MeshletTextureSlot.Custom10: customMap10 = texture; break;
                case MeshletTextureSlot.Custom11: customMap11 = texture; break;
                default: throw new ArgumentOutOfRangeException(nameof(slot), "텍스처 슬롯은 0..11");
            }
        }

        /// <summary>커스텀 셰이더 파라미터 0..7 (Custom/&lt;이름&gt;.hlsl 의 MESHLET_PARAM(index)).</summary>
        public void SetParam(int index, Vector4 value)
        {
            switch (index)
            {
                case 0: param0 = value; break;
                case 1: param1 = value; break;
                case 2: param2 = value; break;
                case 3: param3 = value; break;
                case 4: param4 = value; break;
                case 5: param5 = value; break;
                case 6: param6 = value; break;
                case 7: param7 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(index), "파라미터는 0..7");
            }
        }

        /// <summary>머티리얼 값을 DrawData 에 쓴다 (컬링/조명 필드는 건드리지 않음). flipFacing 은 렌더러가 따로 OR 한다.</summary>
        public void ApplyTo(ref MeshletDrawData d)
        {
            d.materialFlags = (uint)flags | ((uint)shaderId << MeshletDrawData.k_ShaderIdShift);
            d.shaderParam0 = param0;
            d.shaderParam1 = param1;
            d.shaderParam2 = param2;
            d.shaderParam3 = param3;
            d.shaderParam4 = param4;
            d.shaderParam5 = param5;
            d.shaderParam6 = param6;
            d.shaderParam7 = param7;
            // 클리어코트 (2026-12-02): 표준 Lit 은 커스텀 파라미터를 쓰지 않으므로 마지막 칸 (MeshletUrpLit.hlsl MeshletLitMaterialFromDrawData)
            if (shaderId == 0 && (flags & (MeshletMaterialFlags.ClearCoat | MeshletMaterialFlags.ClearCoatMap)) != 0)
                d.shaderParam7 = new Vector4(clearCoatMask, clearCoatSmoothness, 0f, 0f);
            // Parallax Occlusion Mapping (2026-12-26): 같은 이유로 그 앞 칸 (MeshletRender.hlsl MeshletParallaxSteps)
            if (shaderId == 0 && (flags & MeshletMaterialFlags.Parallax) != 0)
                d.shaderParam6 = new Vector4(parallaxSteps, 0f, 0f, 0f);
            d.baseColor = baseColor;
            d.baseMapST = baseMapST;
            d.emissionColor = new Vector3(emissionColor.r, emissionColor.g, emissionColor.b);
            d.metallic = metallic;
            d.smoothness = smoothness;
            d.occlusionStrength = occlusionStrength;
            d.bumpScale = bumpScale;
            d.alphaCutoff = alphaCutoff;
            d.specColor = specColor;
            d.detailAlbedoMapST = detailAlbedoMapST;
            d.detailAlbedoMapScale = detailAlbedoMapScale;
            d.detailNormalMapScale = detailNormalMapScale;
            d.parallax = parallax;
        }

        /// <summary>인스펙터용 한 줄 요약.</summary>
        public string Summary()
        {
            if (material == null)
                return "머티리얼 없음 → 회색 기본값";
            var sb = new StringBuilder();
            void Add(string s) { if (sb.Length > 0) sb.Append(", "); sb.Append(s); }
            if (baseMap) Add("Base");
            if (normalMap) Add("Normal");
            if (metallicGlossMap) Add("Metallic");
            if (occlusionMap) Add("AO");
            if ((flags & MeshletMaterialFlags.Emission) != 0) Add(emissionMap ? "Emission(map)" : "Emission");
            if (alphaClip) Add($"AlphaClip {alphaCutoff:0.##}");
            if (doubleSided) Add("양면");
            if ((flags & MeshletMaterialFlags.Unlit) != 0) Add("Unlit");
            if ((flags & MeshletMaterialFlags.SpecularSetup) != 0) Add("Specular 워크플로");
            if ((flags & MeshletMaterialFlags.Detail) != 0) Add("Detail");
            if ((flags & MeshletMaterialFlags.Parallax) != 0) Add(parallaxSteps > 0f ? $"Parallax Occlusion {parallax:0.###} (최대 {parallaxSteps:0} 걸음)" : $"Parallax {parallax:0.###}");
            if (urpLit) Add("URP Lit");
            if (shader != null) Add($"커스텀 셰이더 '{shader.name}'");
            if (transparent) Add((flags & MeshletMaterialFlags.AlphaModulate) != 0 ? "투명 (Multiply)" :
                                 (flags & MeshletMaterialFlags.AlphaPremultiply) != 0 ? "투명 (Preserve Specular)" : "투명");
            if ((flags & (MeshletMaterialFlags.ClearCoat | MeshletMaterialFlags.ClearCoatMap)) != 0)
                Add(((flags & MeshletMaterialFlags.ClearCoatMap) != 0 ? "클리어코트(map) " : "클리어코트 ") + clearCoatMask.ToString("0.##"));
            if ((flags & MeshletMaterialFlags.SpecularHighlightsOff) != 0) Add("하이라이트 끔");
            if ((flags & MeshletMaterialFlags.EnvironmentReflectionsOff) != 0) Add("환경 반사 끔");
            if (!receiveShadows) Add("그림자 안 받음");
            return sb.Length == 0 ? "색만" : sb.ToString();
        }
    }

    public static class MeshletMaterialReader
    {
        static readonly int[] k_BaseMap = { Id("_BaseMap"), Id("_BaseColorMap"), Id("_MainTex") };
        static readonly int[] k_BaseColor = { Id("_BaseColor"), Id("_Color") };
        static readonly int[] k_NormalMap = { Id("_BumpMap"), Id("_NormalMap") };
        static readonly int[] k_NormalScale = { Id("_BumpScale"), Id("_NormalScale"), Id("_NormalStrength") };
        static readonly int[] k_OcclusionMap = { Id("_OcclusionMap"), Id("_MaskMap") };
        static readonly int[] k_Cutoff = { Id("_Cutoff"), Id("_AlphaClipThreshold"), Id("_AlphaCutoff") };
        static readonly int k_MetallicGlossMap = Id("_MetallicGlossMap");
        static readonly int k_Metallic = Id("_Metallic");
        static readonly int k_Smoothness = Id("_Smoothness");
        static readonly int k_Glossiness = Id("_Glossiness");
        static readonly int k_GlossMapScale = Id("_GlossMapScale");
        static readonly int k_SmoothnessChannel = Id("_SmoothnessTextureChannel");
        static readonly int k_OcclusionStrength = Id("_OcclusionStrength");
        static readonly int k_EmissionMap = Id("_EmissionMap");
        static readonly int k_EmissionColor = Id("_EmissionColor");
        static readonly int k_AlphaClip = Id("_AlphaClip");
        static readonly int k_Cull = Id("_Cull");
        static readonly int k_CullMode = Id("_CullMode");
        static readonly int k_DoubleSidedEnable = Id("_DoubleSidedEnable");
        static readonly int k_Surface = Id("_Surface");
        static readonly int k_AlphaToMask = Id("_AlphaToMask");
        static readonly int k_ReceiveShadows = Id("_ReceiveShadows");
        static readonly int k_SpecColor = Id("_SpecColor");
        static readonly int k_SpecGlossMap = Id("_SpecGlossMap");
        static readonly int k_DetailMask = Id("_DetailMask");
        static readonly int k_DetailAlbedoMap = Id("_DetailAlbedoMap");
        static readonly int k_DetailNormalMap = Id("_DetailNormalMap");
        static readonly int k_DetailAlbedoMapScale = Id("_DetailAlbedoMapScale");
        static readonly int k_DetailNormalMapScale = Id("_DetailNormalMapScale");
        static readonly int k_ParallaxMap = Id("_ParallaxMap");
        static readonly int k_Parallax = Id("_Parallax");
        static readonly int k_ParallaxSteps = Id("_ParallaxSteps");
        static readonly int k_SrcBlend = Id("_SrcBlend");
        static readonly int k_DstBlend = Id("_DstBlend");
        static readonly int k_SrcBlendAlpha = Id("_SrcBlendAlpha");
        static readonly int k_DstBlendAlpha = Id("_DstBlendAlpha");
        static readonly int k_BlendOp = Id("_BlendOp");
        static readonly int k_ZWrite = Id("_ZWrite");
        static readonly int k_ClearCoatMask = Id("_ClearCoatMask");
        static readonly int k_ClearCoatSmoothness = Id("_ClearCoatSmoothness");
        static readonly int k_ClearCoatMap = Id("_ClearCoatMap");
        public const string k_UrpLitShaderName = "Universal Render Pipeline/Lit";
        /// <summary>URP Complex Lit (Lit + 클리어코트, 2026-12-02): URP Lit 과 같은 경로로 읽는다.</summary>
        public const string k_UrpComplexLitShaderName = "Universal Render Pipeline/Complex Lit";
        /// <summary>
        /// UnityMeshShader 표준 Lit 과 1:1 인 Unity 셰이더 (2026-12-01, Shaders/MeshletLit/MeshletLit.shader). 프로퍼티 / 키워드가 URP Lit 과 같은
        /// 이름이라 URP Lit 과 같은 경로로 읽고, 색 패스 셰이딩 코드는 네이티브 PS 와 같은 파일 (MeshletLitShared.hlsl).
        /// </summary>
        public const string k_MeshletLitShaderName = "HuskyWork/Meshlet Lit";
        public const string k_UrpUnlitShaderName = "Universal Render Pipeline/Unlit";
        /// <summary>
        /// UnityMeshShader Unlit 과 1:1 인 Unity 셰이더 (2026-12-02, Shaders/MeshletUnlit/MeshletUnlit.shader). 프로퍼티가 URP Unlit 과 같은 이름이고,
        /// 색 패스 코드는 네이티브 PS 의 Unlit 분기와 같은 파일 (MeshletLitShared.hlsl MeshletUnlitSurface / MeshletUnlitShade).
        /// </summary>
        public const string k_MeshletUnlitShaderName = "HuskyWork/Meshlet Unlit";

        static int Id(string name) => Shader.PropertyToID(name);

        // 셰이더마다 한 번만 판정 (shader.name 은 호출마다 문자열을 만든다 — Read 는 프레임마다 불린다)
        sealed class ShaderKind
        {
            public bool urpLit, unlit;
            public bool urpUnlit;   // URP Unlit / Meshlet Unlit (URP 내장 셰이더 규칙)
            public MeshletShaderDefinition definition;
            public bool pluginChecked;   // definition 이 로드한 DLL 에 들어 있는지 확인했다
            /// <summary>[HDR] Color 프로퍼티 (이름 ID). Unity 는 이 값을 선형 색 공간에서도 감마 → 선형 변환 없이 셰이더에 넘긴다.</summary>
            public HashSet<int> hdrColors;
        }
        static readonly Dictionary<Shader, ShaderKind> s_ShaderKinds = new Dictionary<Shader, ShaderKind>();
        static int s_RegistryVersion = -1;

        static ShaderKind KindOf(Shader shader)
        {
            if (s_RegistryVersion != MeshletShaderRegistry.version)
            {
                s_ShaderKinds.Clear();
                s_RegistryVersion = MeshletShaderRegistry.version;
            }
            if (!s_ShaderKinds.TryGetValue(shader, out ShaderKind kind))
            {
                string name = shader.name;
                kind = new ShaderKind
                {
                    urpLit = name == k_UrpLitShaderName || name == k_MeshletLitShaderName || name == k_UrpComplexLitShaderName,
                    unlit = name.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0,
                    urpUnlit = name == k_UrpUnlitShaderName || name == k_MeshletUnlitShaderName,
                    definition = MeshletShaderRegistry.Find(name),
                    hdrColors = new HashSet<int>(),
                };
                for (int i = 0, n = shader.GetPropertyCount(); i < n; i++)
                    if (shader.GetPropertyType(i) == ShaderPropertyType.Color && (shader.GetPropertyFlags(i) & ShaderPropertyFlags.HDR) != 0)
                        kind.hdrColors.Add(shader.GetPropertyNameId(i));
                s_ShaderKinds.Add(shader, kind);
            }
            // DLL 을 로드한 뒤 한 번 (그 전에 인스펙터가 읽을 수 있다 — 확인하려고 DLL 을 로드하지는 않는다)
            if (kind.definition != null && !kind.pluginChecked && MeshShaderNative.isLoaded)
            {
                kind.pluginChecked = true;
                if (!MeshletShaderRegistry.IsInPlugin(kind.definition))
                    kind.definition = null;
            }
            return kind;
        }

        /// <summary>머티리얼의 2D 텍스처 (속성이 없거나 비었거나 2D 가 아니면 fallback). 커스텀 셰이더 read 함수용.</summary>
        public static Texture GetTexture(Material m, int id, Texture fallback = null)
        {
            Texture t = m.HasProperty(id) ? Valid(m.GetTexture(id)) : null;
            return t != null ? t : fallback;
        }

        /// <summary>머티리얼의 float (속성이 없으면 fallback). 커스텀 셰이더 read 함수용.</summary>
        public static float GetFloat(Material m, int id, float fallback = 0f) => m.HasProperty(id) ? m.GetFloat(id) : fallback;

        /// <summary>머티리얼의 색 — 셰이더가 받는 값 그대로 (선형 색 공간이면 선형으로, [HDR] 프로퍼티는 그대로). 커스텀 셰이더 read 함수용.</summary>
        public static Color GetColor(Material m, int id, Color fallback)
        {
            if (!m.HasProperty(id))
                return fallback;
            return ShaderColor(m, id, QualitySettings.activeColorSpace == ColorSpace.Linear);
        }

        /// <summary>머티리얼의 Vector (속성이 없으면 fallback). 커스텀 셰이더 read 함수용.</summary>
        public static Vector4 GetVector(Material m, int id, Vector4 fallback = default) => m.HasProperty(id) ? m.GetVector(id) : fallback;

        /// <summary>텍스처의 타일링 (xy) 과 오프셋 (zw) — 셰이더의 이름_ST. 커스텀 셰이더 read 함수용.</summary>
        public static Vector4 GetTiling(Material m, int textureId)
        {
            if (!m.HasProperty(textureId))
                return new Vector4(1f, 1f, 0f, 0f);
            Vector2 scale = m.GetTextureScale(textureId), offset = m.GetTextureOffset(textureId);
            return new Vector4(scale.x, scale.y, offset.x, offset.y);
        }

        /// <summary>
        /// Color 프로퍼티를 셰이더가 받는 값으로. 선형 색 공간이면 감마 → 선형 — 단 [HDR] 프로퍼티 (URP Lit _EmissionColor 등) 는 Unity 가
        /// 변환하지 않고 넘긴다 (2026-12-02 확인: URP Lit 이미션 0.5 → 선형 0.5. 그 전에는 여기서도 .linear 를 해 이미션이 0.214 로 어두웠다).
        /// </summary>
        static Color ShaderColor(Material m, int id, bool linear)
        {
            Color c = m.GetColor(id);
            if (!linear)
                return c;
            ShaderKind kind = m.shader != null ? KindOf(m.shader) : null;
            return kind != null && kind.hdrColors.Contains(id) ? c : c.linear;
        }

        /// <summary>머티리얼이 없을 때: 회색 불투명, 스무스니스 0.5 (URP Lit 기본값과 비슷).</summary>
        public static MeshletMaterialInfo Default => new MeshletMaterialInfo
        {
            baseColor = new Color(0.8f, 0.8f, 0.8f, 1f),
            baseMapST = new Vector4(1f, 1f, 0f, 0f),
            smoothness = 0.5f,
            occlusionStrength = 1f,
            bumpScale = 1f,
            alphaCutoff = 0.5f,
            receiveShadows = true,
        };

        public static MeshletMaterialInfo Read(Material m)
        {
            MeshletMaterialInfo info = Default;
            if (m == null)
                return info;
            info.material = m;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var flags = MeshletMaterialFlags.None;

            // Base
            info.baseColor = Color.white;
            int baseColorId = Find(m, k_BaseColor);
            if (baseColorId != 0)
                info.baseColor = ShaderColor(m, baseColorId, linear);
            int baseMapId = Find(m, k_BaseMap);
            if (baseMapId != 0)
            {
                info.baseMap = Valid(m.GetTexture(baseMapId));
                Vector2 scale = m.GetTextureScale(baseMapId), offset = m.GetTextureOffset(baseMapId);
                info.baseMapST = new Vector4(scale.x, scale.y, offset.x, offset.y);
            }
            if (info.baseMap) flags |= MeshletMaterialFlags.BaseMap;

            // Alpha clip
            bool alphaClip;
            if (m.HasProperty(k_AlphaClip))
                alphaClip = m.GetFloat(k_AlphaClip) > 0.5f;
            else
                alphaClip = m.IsKeywordEnabled("_ALPHATEST_ON") ||
                            (m.renderQueue >= (int)RenderQueue.AlphaTest && m.renderQueue <= (int)RenderQueue.GeometryLast);
            if (alphaClip) flags |= MeshletMaterialFlags.AlphaClip;
            int cutoffId = Find(m, k_Cutoff);
            info.alphaCutoff = cutoffId != 0 ? m.GetFloat(cutoffId) : 0.5f;

            // 양면
            bool doubleSided;
            if (m.HasProperty(k_Cull)) doubleSided = m.GetFloat(k_Cull) < 0.5f;            // CullMode.Off
            else if (m.HasProperty(k_CullMode)) doubleSided = m.GetFloat(k_CullMode) < 0.5f;
            else if (m.HasProperty(k_DoubleSidedEnable)) doubleSided = m.GetFloat(k_DoubleSidedEnable) > 0.5f;
            else doubleSided = alphaClip || m.doubleSidedGI;
            if (doubleSided) flags |= MeshletMaterialFlags.DoubleSided;

            info.transparent = IsTransparent(m);
            if (info.transparent)
            {
                // 투명 (2026-12-02): URP BaseShaderGUI 가 정한 블렌드 프로퍼티 그대로 (없으면 URP 알파 블렌드 기본값). 키워드는 URP Lit / Unlit 과 같은 뜻
                flags |= MeshletMaterialFlags.Transparent;
                if (m.IsKeywordEnabled("_ALPHAPREMULTIPLY_ON")) flags |= MeshletMaterialFlags.AlphaPremultiply;
                if (m.IsKeywordEnabled("_ALPHAMODULATE_ON")) flags |= MeshletMaterialFlags.AlphaModulate;
                info.blendState = PackBlendState(
                    m.HasProperty(k_SrcBlend) ? (int)m.GetFloat(k_SrcBlend) : (int)BlendMode.SrcAlpha,
                    m.HasProperty(k_DstBlend) ? (int)m.GetFloat(k_DstBlend) : (int)BlendMode.OneMinusSrcAlpha,
                    m.HasProperty(k_SrcBlendAlpha) ? (int)m.GetFloat(k_SrcBlendAlpha) : (int)BlendMode.One,
                    m.HasProperty(k_DstBlendAlpha) ? (int)m.GetFloat(k_DstBlendAlpha) : (int)BlendMode.OneMinusSrcAlpha,
                    m.HasProperty(k_BlendOp) ? (int)m.GetFloat(k_BlendOp) : (int)BlendOp.Add,
                    m.HasProperty(k_ZWrite) && m.GetFloat(k_ZWrite) > 0.5f);
            }
            // URP 렌더 상태 AlphaToMask[_AlphaToMask]: 머티리얼 에디터가 (알파 클립 && 불투명) 일 때 1 로 둔다.
            // 속성이 없는 Shader Graph (Material Override 끔) 는 알파 클립이면 포워드 패스에 AlphaToMask On 이 구워진다
            info.alphaToMask = alphaClip && !info.transparent && (!m.HasProperty(k_AlphaToMask) || m.GetFloat(k_AlphaToMask) > 0.5f);
            // URP Lit: _ReceiveShadows 0 → _RECEIVE_SHADOWS_OFF. Shader Graph 는 속성 없이 키워드를 굽는다
            info.receiveShadows = m.HasProperty(k_ReceiveShadows)
                ? m.GetFloat(k_ReceiveShadows) > 0.5f
                : !m.IsKeywordEnabled("_RECEIVE_SHADOWS_OFF");
            ShaderKind kind = m.shader != null ? KindOf(m.shader) : null;
            if (kind != null && kind.unlit)
                flags |= MeshletMaterialFlags.Unlit;
            // URP Unlit / Meshlet Unlit: URP UnlitDepthNormalsPass 처럼 양면 뒷면 노멀을 뒤집지 않는다 (SSAO 프리패스. Shader Graph 는 뒤집음)
            if (kind != null && kind.urpUnlit)
                flags |= MeshletMaterialFlags.UrpLitShader;

            // Normal
            int normalId = Find(m, k_NormalMap);
            if (normalId != 0) info.normalMap = Valid(m.GetTexture(normalId));
            if (info.normalMap) flags |= MeshletMaterialFlags.NormalMap;
            int normalScaleId = Find(m, k_NormalScale);
            info.bumpScale = normalScaleId != 0 ? m.GetFloat(normalScaleId) : 1f;

            // Metallic / Smoothness
            if (m.HasProperty(k_MetallicGlossMap)) info.metallicGlossMap = Valid(m.GetTexture(k_MetallicGlossMap));
            if (info.metallicGlossMap) flags |= MeshletMaterialFlags.MetallicMap;
            info.metallic = m.HasProperty(k_Metallic) ? m.GetFloat(k_Metallic) : 0f;
            if (m.HasProperty(k_Smoothness)) info.smoothness = m.GetFloat(k_Smoothness);
            else if (info.metallicGlossMap && m.HasProperty(k_GlossMapScale)) info.smoothness = m.GetFloat(k_GlossMapScale);
            else if (m.HasProperty(k_Glossiness)) info.smoothness = m.GetFloat(k_Glossiness);
            bool smoothnessFromAlbedo = (m.HasProperty(k_SmoothnessChannel) && m.GetFloat(k_SmoothnessChannel) > 0.5f) ||
                                        m.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
            if (smoothnessFromAlbedo && !alphaClip) // URP: 알파 클립이면 베이스 알파를 스무스니스로 쓰지 않는다
                flags |= MeshletMaterialFlags.SmoothnessFromAlbedoAlpha;

            // Occlusion
            int occlusionId = Find(m, k_OcclusionMap);
            if (occlusionId != 0) info.occlusionMap = Valid(m.GetTexture(occlusionId));
            if (info.occlusionMap) flags |= MeshletMaterialFlags.OcclusionMap;
            info.occlusionStrength = m.HasProperty(k_OcclusionStrength) ? m.GetFloat(k_OcclusionStrength) : 1f;

            // Emission (URP/Standard: _EMISSION 키워드로 켜고 끈다)
            if (m.HasProperty(k_EmissionColor) && m.IsKeywordEnabled("_EMISSION"))
            {
                info.emissionColor = ShaderColor(m, k_EmissionColor, linear);
                flags |= MeshletMaterialFlags.Emission;
                if (m.HasProperty(k_EmissionMap)) info.emissionMap = Valid(m.GetTexture(k_EmissionMap));
                if (info.emissionMap) flags |= MeshletMaterialFlags.EmissionMap;
            }

            if (kind != null && kind.urpLit)
                ReadUrpLit(m, ref info, ref flags, linear);

            info.screenSpaceReflectionsOff = m.IsKeywordEnabled("_SCREENSPACEREFLECTIONS_OFF"); // URP Lit / Shader Graph Lit
            info.flags = flags;
            // 등록된 커스텀 셰이더: 위의 공통 값 (표준 이름으로 읽은 것 — URP 조명을 못 쓸 때의 근사 PS 가 쓴다) 위에
            // 그 셰이더의 read 가 텍스처 슬롯 / 파라미터 / 플래그를 채운다. 표면 계산은 Custom/<이름>.hlsl
            if (kind != null && kind.definition != null && MeshletShaderRegistry.enabled)
            {
                info.shader = kind.definition;
                kind.definition.read(m, ref info);
            }
            return info;
        }

        /// <summary>
        /// URP Lit: LitInput.hlsl 와 같은 조건. 맵 사용 = 머티리얼 키워드 (URP 머티리얼 에디터가 텍스처가 있을 때 켠다),
        /// 키워드는 켜졌는데 텍스처가 비면 셰이더 프로퍼티 기본값 (white / bump / linearGrey) 을 쓴다.
        /// </summary>
        static void ReadUrpLit(Material m, ref MeshletMaterialInfo info, ref MeshletMaterialFlags flags, bool linear)
        {
            info.urpLit = true;
            flags |= MeshletMaterialFlags.UrpLitShader;
            const MeshletMaterialFlags maps = MeshletMaterialFlags.NormalMap | MeshletMaterialFlags.MetallicMap |
                                              MeshletMaterialFlags.OcclusionMap | MeshletMaterialFlags.Emission | MeshletMaterialFlags.EmissionMap;
            flags &= ~maps;
            if (info.baseMap == null)
                info.baseMap = Texture2D.whiteTexture;
            flags |= MeshletMaterialFlags.BaseMap;

            if (m.IsKeywordEnabled("_NORMALMAP"))
            {
                flags |= MeshletMaterialFlags.NormalMap;
                if (info.normalMap == null) info.normalMap = Texture2D.normalTexture;
            }
            bool specular = m.IsKeywordEnabled("_SPECULAR_SETUP");
            if (specular)
            {
                flags |= MeshletMaterialFlags.SpecularSetup;
                if (m.HasProperty(k_SpecColor))
                    info.specColor = ShaderColor(m, k_SpecColor, linear);
                info.metallicGlossMap = m.HasProperty(k_SpecGlossMap) ? Valid(m.GetTexture(k_SpecGlossMap)) : null;
            }
            if (m.IsKeywordEnabled("_METALLICSPECGLOSSMAP"))
            {
                flags |= MeshletMaterialFlags.MetallicMap;
                if (info.metallicGlossMap == null) info.metallicGlossMap = Texture2D.whiteTexture;
            }
            if (m.IsKeywordEnabled("_OCCLUSIONMAP"))
            {
                flags |= MeshletMaterialFlags.OcclusionMap;
                if (info.occlusionMap == null) info.occlusionMap = Texture2D.whiteTexture;
            }
            if (m.IsKeywordEnabled("_EMISSION") && m.HasProperty(k_EmissionColor))
            {
                info.emissionColor = ShaderColor(m, k_EmissionColor, linear);
                if (info.emissionMap == null && m.HasProperty(k_EmissionMap)) info.emissionMap = Valid(m.GetTexture(k_EmissionMap));
                if (info.emissionMap == null) info.emissionMap = Texture2D.whiteTexture;
                flags |= MeshletMaterialFlags.Emission | MeshletMaterialFlags.EmissionMap;
            }
            bool detailMulX2 = m.IsKeywordEnabled("_DETAIL_MULX2"), detailScaled = m.IsKeywordEnabled("_DETAIL_SCALED");
            if (detailMulX2 || detailScaled)
            {
                flags |= MeshletMaterialFlags.Detail;
                if (detailScaled) flags |= MeshletMaterialFlags.DetailScaled;
                info.detailMask = (m.HasProperty(k_DetailMask) ? Valid(m.GetTexture(k_DetailMask)) : null) ?? Texture2D.whiteTexture;
                info.detailAlbedoMap = (m.HasProperty(k_DetailAlbedoMap) ? Valid(m.GetTexture(k_DetailAlbedoMap)) : null) ?? Texture2D.linearGrayTexture;
                info.detailNormalMap = (m.HasProperty(k_DetailNormalMap) ? Valid(m.GetTexture(k_DetailNormalMap)) : null) ?? Texture2D.normalTexture;
                if (m.HasProperty(k_DetailAlbedoMap))
                {
                    Vector2 scale = m.GetTextureScale(k_DetailAlbedoMap), offset = m.GetTextureOffset(k_DetailAlbedoMap);
                    info.detailAlbedoMapST = new Vector4(scale.x, scale.y, offset.x, offset.y);
                }
                info.detailAlbedoMapScale = m.HasProperty(k_DetailAlbedoMapScale) ? m.GetFloat(k_DetailAlbedoMapScale) : 1f;
                info.detailNormalMapScale = m.HasProperty(k_DetailNormalMapScale) ? m.GetFloat(k_DetailNormalMapScale) : 1f;
            }
            // _PARALLAXMAP (2026-12-02): 높이 맵 G 로 UV 를 옮긴다 (색 패스 + SSAO 프리패스, URP Lit 과 같이 그림자 / 깊이 / 모션 벡터 패스는 옮기지 않음).
            // 텍스처가 비면 셰이더 기본값 "black" (URP Lit _ParallaxMap) — 높이 0 이라도 −_Parallax/2 만큼 옮긴다 (URP 와 같음)
            if (m.IsKeywordEnabled("_PARALLAXMAP"))
            {
                flags |= MeshletMaterialFlags.Parallax;
                info.parallaxMap = (m.HasProperty(k_ParallaxMap) ? Valid(m.GetTexture(k_ParallaxMap)) : null) ?? Texture2D.blackTexture;
                info.parallax = m.HasProperty(k_Parallax) ? m.GetFloat(k_Parallax) : 0.005f;
                // Parallax Occlusion Mapping (2026-12-26): Meshlet Lit 에만 있는 프로퍼티로 확인한다 (셰이더를 URP Lit 으로 바꾼 머티리얼에 키워드만 남을 수 있다)
                if (m.HasProperty(k_ParallaxSteps) && m.IsKeywordEnabled("_PARALLAX_OCCLUSION"))
                    info.parallaxSteps = Mathf.Clamp(m.GetFloat(k_ParallaxSteps), 1f, 64f);
            }
            // 하이라이트 / 환경 반사 끄기 (2026-12-02, URP Lit _SpecularHighlights / _EnvironmentReflections 0 → 키워드)
            if (m.IsKeywordEnabled("_SPECULARHIGHLIGHTS_OFF")) flags |= MeshletMaterialFlags.SpecularHighlightsOff;
            if (m.IsKeywordEnabled("_ENVIRONMENTREFLECTIONS_OFF")) flags |= MeshletMaterialFlags.EnvironmentReflectionsOff;
            // 클리어코트 (2026-12-02, Complex Lit / Meshlet Lit: _ClearCoat 켬 → _CLEARCOAT, 맵이 있으면 _CLEARCOATMAP). URP SampleClearCoat 와 같은 값
            bool clearCoatMap = m.IsKeywordEnabled("_CLEARCOATMAP");
            if (clearCoatMap || m.IsKeywordEnabled("_CLEARCOAT"))
            {
                flags |= clearCoatMap ? MeshletMaterialFlags.ClearCoatMap : MeshletMaterialFlags.ClearCoat;
                info.clearCoatMask = m.HasProperty(k_ClearCoatMask) ? m.GetFloat(k_ClearCoatMask) : 0f;
                info.clearCoatSmoothness = m.HasProperty(k_ClearCoatSmoothness) ? m.GetFloat(k_ClearCoatSmoothness) : 1f;
                if (clearCoatMap)
                    info.customMap9 = (m.HasProperty(k_ClearCoatMap) ? Valid(m.GetTexture(k_ClearCoatMap)) : null) ?? Texture2D.whiteTexture;
            }
            // URP Lit: _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A 키워드 그대로 (머티리얼 에디터가 알파 클립 조건까지 반영해 켠다)
            if (m.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A")) flags |= MeshletMaterialFlags.SmoothnessFromAlbedoAlpha;
            else flags &= ~MeshletMaterialFlags.SmoothnessFromAlbedoAlpha;
            // URP Lit 의 스무스니스는 항상 _Smoothness (맵이 있으면 맵 알파 × _Smoothness)
            if (m.HasProperty(k_Smoothness)) info.smoothness = m.GetFloat(k_Smoothness);
        }

        /// <summary>투명 서피스인가 (URP _Surface 1, 또는 렌더 큐 > 2500). 렌더러 / 배처가 프레임마다 부르는 가벼운 판정.</summary>
        public static bool IsTransparent(Material m) =>
            m != null && ((m.HasProperty(k_Surface) && m.GetFloat(k_Surface) > 0.5f) || m.renderQueue > (int)RenderQueue.GeometryLast);

        /// <summary>
        /// 불투명일 때 G 버퍼로 나타낼 수 있는 머티리얼인가 (2026-12-24, 투명은 보지 않는다): Unlit 은 조명을 받지 않고, 클리어코트는 G 버퍼에 자리가 없다
        /// (URP Complex Lit 도 Forward 로 그린다). 렌더러가 카메라마다 부르는 가벼운 판정 — 조건은 Read 의 Unlit / ClearCoat 플래그와 같다.
        /// </summary>
        public static bool FitsGBuffer(Material m)
        {
            ShaderKind kind = m != null && m.shader != null ? KindOf(m.shader) : null;
            return kind == null || !(kind.unlit || (kind.urpLit && (m.IsKeywordEnabled("_CLEARCOAT") || m.IsKeywordEnabled("_CLEARCOATMAP"))));
        }

        /// <summary>MeshletDrawParams.blendState: 블렌드 켬 | 깊이 쓰기 끔 | Unity BlendMode × 4 | BlendOp (UnityMeshShader.cpp kBlendState*).</summary>
        public static uint PackBlendState(int src, int dst, int srcAlpha, int dstAlpha, int op, bool zWrite)
        {
            uint Nibble(int v) => (uint)Mathf.Clamp(v, 0, 15);
            return MeshletDrawParams.k_BlendStateEnable | (zWrite ? 0u : MeshletDrawParams.k_BlendStateNoDepthWrite) |
                   (Nibble(src) << 4) | (Nibble(dst) << 8) | (Nibble(srcAlpha) << 12) | (Nibble(dstAlpha) << 16) | (Nibble(op) << 20);
        }

        static int Find(Material m, int[] ids)
        {
            foreach (int id in ids)
                if (m.HasProperty(id))
                    return id;
            return 0;
        }

        /// <summary>2D 텍스처만 지원 (배열/큐브/3D 는 무시).</summary>
        static Texture Valid(Texture t) => t != null && t.dimension == TextureDimension.Tex2D ? t : null;
    }

    /// <summary>
    /// Texture → ID3D12Resource* 캐시. GetNativeTexturePtr 는 렌더 스레드와 동기화하므로 매 프레임 부르지 않고
    /// Texture.updateCount 가 바뀌었을 때(Apply/재업로드)만 다시 얻는다. 에디터에서 에셋이 임포트되면 전체를 비운다
    /// (MeshletTextureCacheInvalidator). RenderTexture 는 언제든 재생성될 수 있어 매번 얻는다.
    /// 밉 스트리밍 (2026-12-02): 스트리밍이 밉을 올리거나 버리면 Unity 가 GPU 리소스를 새로 만드는데 updateCount 는 그대로다
    /// (확인: 포인터가 바뀌어도 updateCount 0) → 스트리밍 텍스처는 로드된 밉 번호도 키에 넣는다. 그 전에는 해제된 리소스를 묶을 수 있었다.
    /// </summary>
    public static class MeshletTextureCache
    {
        struct Entry
        {
            public IntPtr ptr;
            public uint updateCount;
            public int loadedMip;   // 스트리밍 밉 텍스처의 Texture2D.loadedMipmapLevel (아니면 0)
        }

        static readonly Dictionary<Texture, Entry> s_Entries = new Dictionary<Texture, Entry>();
        static readonly List<Texture> s_Dead = new List<Texture>();

        public static void Invalidate() => s_Entries.Clear();

        public static IntPtr Get(Texture t)
        {
            if (t == null)
                return IntPtr.Zero;
            if (t is RenderTexture rt)
                return rt.IsCreated() ? rt.GetNativeTexturePtr() : IntPtr.Zero;
            uint updateCount = t.updateCount;
            int loadedMip = t is Texture2D t2 && t2.streamingMipmaps ? t2.loadedMipmapLevel : 0;
            if (s_Entries.TryGetValue(t, out Entry e) && e.updateCount == updateCount && e.loadedMip == loadedMip && e.ptr != IntPtr.Zero)
                return e.ptr;
            if (s_Entries.Count > 512)
                Purge();
            IntPtr ptr = t.GetNativeTexturePtr();
            s_Entries[t] = new Entry { ptr = ptr, updateCount = updateCount, loadedMip = loadedMip };
            return ptr;
        }

        static void Purge()
        {
            s_Dead.Clear();
            foreach (var kv in s_Entries)
                if (kv.Key == null)
                    s_Dead.Add(kv.Key);
            foreach (var t in s_Dead)
                s_Entries.Remove(t);
        }
    }
}
