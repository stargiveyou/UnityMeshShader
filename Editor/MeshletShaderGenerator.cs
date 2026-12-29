// 프로젝트 셰이더 파일 만들기 (2026-12-29): Unity 셰이더의 프로퍼티 → 텍스처 슬롯 / 파라미터 배정 → <이름>.hlsl + <이름>.cs.
// 화면은 MeshletShaderWindow, DLL 빌드는 MeshletShaderBuild. 이 파일은 배정과 글 만들기만 한다.
//
// 두 파일은 프로젝트 폴더 (기본 Assets/MeshletShaders) 에 두고 모듈에는 아무것도 쓰지 않는다. 빌드는 Source~/Tools/shader_ids.py 가
// 그 폴더에서 "// @meshlet-shader id=NN" 줄이 있는 .hlsl 을 찾는다.
// 배정은 <meshlet-bindings> 블록 안에만 적는다 → 배정을 바꾸면 그 블록만 다시 쓰고, 사람이 옮겨 적은 계산은 그대로 둔다.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    /// <summary>Unity 셰이더의 프로퍼티 하나와 그것을 넘기는 자리.</summary>
    [Serializable]
    public sealed class MeshletShaderProperty
    {
        public string name;
        public string description;
        public ShaderPropertyType type;
        public string defaultTexture = "";     // 텍스처: 비어 있을 때 쓰는 기본 텍스처 이름 ("white", "bump" ...)
        public Vector4 defaultValue;           // Color / Vector 는 전체, 나머지는 x
        public string keyword = "";            // [Toggle(키워드)]: 값 대신 키워드가 켜졌는지 넘긴다
        public bool hasTiling;                 // 텍스처: 머티리얼에 타일링 / 오프셋이 있다

        /// <summary>meshlet 셰이더로 넘기는가.</summary>
        public bool use;
        /// <summary>공통 리더가 이미 읽는 값의 HLSL 식 (예: D.baseColor). 비어 있으면 아래 자리에 넣는다.</summary>
        public string standard = "";
        public int slot = -1;                  // 텍스처 슬롯 0..11
        public int param = -1;                 // 파라미터 0..7
        public int component = -1;             // 파라미터의 성분 0..3 (Color / Vector 는 전체 = -1)
        public bool useTiling;
        public int tilingParam = -1;
        /// <summary>쓰지 않는 이유, 주의할 점.</summary>
        public string note = "";

        public bool isTexture => type == ShaderPropertyType.Texture;
        public bool isVector => type == ShaderPropertyType.Color || type == ShaderPropertyType.Vector;

        /// <summary>HLSL 에서 쓰는 이름. 앞에 _ 가 없는 프로퍼티는 붙인다 (SurfaceData 의 smoothness 같은 이름과 겹치지 않게).</summary>
        public string hlslName => name.StartsWith("_", StringComparison.Ordinal) ? name : "_" + name;
        public string sampleName => "Sample" + hlslName;
        public string tilingName => hlslName + "_ST";
    }

    /// <summary>프로젝트 폴더에 있는 셰이더 하나.</summary>
    public sealed class MeshletProjectShader
    {
        public int id;
        public string name;
        public string hlslPath;        // 프로젝트 상대 경로
        public string unityShaderName;
        public string csPath => Path.ChangeExtension(hlslPath, ".cs").Replace('\\', '/');
    }

    public static class MeshletShaderGenerator
    {
        public const int k_TextureSlots = 12, k_Params = 8;
        public const string k_DefaultFolder = "Assets/MeshletShaders";
        const string k_SettingsPath = "ProjectSettings/MeshletShaders.json";   // Source~/Tools/shader_ids.py 도 읽는다
        const string k_BlockBegin = "// <meshlet-bindings>", k_BlockEnd = "// </meshlet-bindings>";
        const string k_UndefBegin = "// <meshlet-undef>", k_UndefEnd = "// </meshlet-undef>";
        const string k_Unused = "// 넘기지 않음:";

        // MeshletMaterialReader 의 공통 리더가 읽는 이름. 한 줄에서 셰이더에 있는 첫 이름만 읽는다 (같은 순서)
        static readonly (string[] names, int slot)[] k_StandardTextures =
        {
            (new[] { "_BaseMap", "_BaseColorMap", "_MainTex" }, 0),
            (new[] { "_BumpMap", "_NormalMap" }, 1),
            (new[] { "_MetallicGlossMap" }, 2),
            (new[] { "_OcclusionMap", "_MaskMap" }, 3),
            (new[] { "_EmissionMap" }, 4),
        };
        static readonly (string[] names, string hlsl)[] k_StandardValues =
        {
            (new[] { "_BaseColor", "_Color" }, "D.baseColor"),
            (new[] { "_BumpScale", "_NormalScale", "_NormalStrength" }, "D.bumpScale"),
            (new[] { "_Metallic" }, "D.metallic"),
            (new[] { "_Smoothness" }, "D.smoothness"),
            (new[] { "_OcclusionStrength" }, "D.occlusionStrength"),
            (new[] { "_Cutoff", "_AlphaClipThreshold", "_AlphaCutoff" }, "D.alphaCutoff"),
            (new[] { "_EmissionColor" }, k_EmissionColor),
        };
        const string k_EmissionColor = "float4(D.emissionColor, 1.0)";

        // 공통 리더가 렌더 상태로 읽거나 URP 가 쓰는 것. 표면 계산에는 필요 없다
        static readonly HashSet<string> k_RenderState = new HashSet<string>
        {
            "_Surface", "_Blend", "_BlendOp", "_SrcBlend", "_DstBlend", "_SrcBlendAlpha", "_DstBlendAlpha", "_BlendModePreserveSpecular",
            "_ZWrite", "_ZWriteControl", "_ZTest", "_Cull", "_CullMode", "_DoubleSidedEnable", "_AlphaClip", "_AlphaToMask", "_QueueOffset", "_QueueControl",
            "_WorkflowMode", "_ReceiveShadows", "_CastShadows", "_SmoothnessTextureChannel", "_SpecularHighlights", "_EnvironmentReflections",
            "_ScreenSpaceReflections", "_AddPrecomputedVelocity", "_XRMotionVectorsPass", "unity_Lightmaps", "unity_LightmapsInd", "unity_ShadowMasks",
        };
        // 남는 텍스처를 넣는 순서: 커스텀 전용 → URP Lit 만 채우는 디테일 / 패럴랙스 자리 → 이 셰이더에 표준 텍스처가 없어 빈 자리
        static readonly int[] k_FreeSlotOrder = { 9, 10, 11, 8, 7, 6, 5, 4, 3, 2, 1, 0 };

        // ------------------------------------------------------------------
        // 프로젝트 폴더
        // ------------------------------------------------------------------

        [Serializable] sealed class Settings { public string folder = ""; }

        /// <summary>프로젝트 셰이더 폴더 (프로젝트 상대 경로).</summary>
        public static string Folder
        {
            get
            {
                if (!File.Exists(k_SettingsPath))
                    return k_DefaultFolder;
                var settings = JsonUtility.FromJson<Settings>(File.ReadAllText(k_SettingsPath));
                return string.IsNullOrEmpty(settings?.folder) ? k_DefaultFolder : settings.folder;
            }
            set => File.WriteAllText(k_SettingsPath, JsonUtility.ToJson(new Settings { folder = value }, true) + "\n");
        }

        /// <summary>프로젝트 셰이더 폴더로 쓸 수 있는가. 반환 = 안 되는 이유, 되면 null.</summary>
        public static string CheckFolder(string folder, string moduleRoot)
        {
            if (string.IsNullOrEmpty(folder) || !(folder + "/").StartsWith("Assets/", StringComparison.Ordinal))
                return "Assets 아래의 폴더여야 합니다.";
            if ((folder + "/").StartsWith(moduleRoot + "/", StringComparison.Ordinal))
                return "MeshShader 모듈 폴더 안에는 둘 수 없습니다. 모듈 저장소에 프로젝트의 셰이더가 섞입니다.";
            if (folder.Split('/').Contains("Editor"))
                return "Editor 폴더 안에는 둘 수 없습니다. 플레이어에 들어가지 않습니다.";
            return null;
        }

        /// <summary>폴더에 있는 프로젝트 셰이더, ID 순.</summary>
        public static List<MeshletProjectShader> FindProjectShaders()
        {
            var result = new List<MeshletProjectShader>();
            string folder = Folder;
            if (!Directory.Exists(folder))
                return result;
            foreach (string path in Directory.GetFiles(folder, "*.hlsl", SearchOption.AllDirectories))
            {
                string text = File.ReadAllText(path);
                Match id = Regex.Match(text, @"^\s*//\s*@meshlet-shader\s+id=(\d+)\s*$", RegexOptions.Multiline);
                if (!id.Success)
                    continue;
                Match unity = Regex.Match(text, @"^\s*//\s*@unity-shader\s+(.+?)\s*$", RegexOptions.Multiline);
                result.Add(new MeshletProjectShader
                {
                    id = int.Parse(id.Groups[1].Value, CultureInfo.InvariantCulture),
                    name = Path.GetFileNameWithoutExtension(path),
                    hlslPath = path.Replace('\\', '/'),
                    unityShaderName = unity.Success ? unity.Groups[1].Value : "",
                });
            }
            result.Sort((a, b) => a.id.CompareTo(b.id));
            return result;
        }

        /// <summary>쓰지 않는 ID. 다 찼으면 -1.</summary>
        public static int NextId(IEnumerable<MeshletProjectShader> existing)
        {
            var used = new HashSet<int>(existing.Select(s => s.id));
            for (int id = MeshletShaderRegistry.k_FirstProjectId; id <= MeshletDrawData.k_MaxShaderId; id++)
                if (!used.Contains(id))
                    return id;
            return -1;
        }

        /// <summary>Unity 셰이더 이름 → 파일 이름 / HLSL 함수 접두사 ("Shader Graphs/Snow Rock" → "Snow_Rock").</summary>
        public static string SuggestName(string unityShaderName)
        {
            string last = unityShaderName.Substring(unityShaderName.LastIndexOf('/') + 1);
            string name = Regex.Replace(last, "[^A-Za-z0-9]+", "_").Trim('_');
            if (name.Length == 0)
                return "MyShader";
            return char.IsDigit(name[0]) ? "S" + name : name;
        }

        public static bool IsValidName(string name) => Regex.IsMatch(name ?? "", "^[A-Za-z][A-Za-z0-9_]*$");

        // ------------------------------------------------------------------
        // 프로퍼티 읽기와 배정
        // ------------------------------------------------------------------

        /// <summary>셰이더의 프로퍼티 (Shader Graph 포함). 배정은 AssignAll.</summary>
        public static List<MeshletShaderProperty> ReadProperties(Shader shader)
        {
            var result = new List<MeshletShaderProperty>();
            // 셰이더 (그래프) 자체에 정해 둔 기본 텍스처가 있는지 보는 임시 머티리얼
            var probe = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            EditorMaterialUtility.ResetDefaultTextures(probe, true);
            for (int i = 0, n = shader.GetPropertyCount(); i < n; i++)
            {
                ShaderPropertyFlags flags = shader.GetPropertyFlags(i);
                var p = new MeshletShaderProperty
                {
                    name = shader.GetPropertyName(i),
                    description = shader.GetPropertyDescription(i),
                    type = shader.GetPropertyType(i),
                };
                p.use = (flags & ShaderPropertyFlags.HideInInspector) == 0;
                if (!p.use)
                    p.note = "인스펙터에서 숨긴 프로퍼티";
                switch (p.type)
                {
                    case ShaderPropertyType.Texture:
                        p.defaultTexture = shader.GetPropertyTextureDefaultName(i) ?? "";
                        p.hasTiling = (flags & ShaderPropertyFlags.NoScaleOffset) == 0;
                        if (shader.GetPropertyTextureDimension(i) != TextureDimension.Tex2D)
                        {
                            p.use = false;
                            p.note = "2D 텍스처만 넘길 수 있습니다";
                        }
                        else if (probe.GetTexture(p.name) != null)
                            p.note = "셰이더에 정해 둔 기본 텍스처는 읽지 못합니다. 머티리얼에 직접 넣으세요";
                        break;
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        p.defaultValue = shader.GetPropertyDefaultVectorValue(i);
                        break;
                    case ShaderPropertyType.Int:
                        p.defaultValue = new Vector4(shader.GetPropertyDefaultIntValue(i), 0f, 0f, 0f);
                        break;
                    default:
                        p.defaultValue = new Vector4(shader.GetPropertyDefaultFloatValue(i), 0f, 0f, 0f);
                        p.keyword = ToggleKeyword(p.name, shader.GetPropertyAttributes(i));
                        break;
                }
                result.Add(p);
            }
            UnityEngine.Object.DestroyImmediate(probe);
            return result;
        }

        /// <summary>[Toggle] / [Toggle(키워드)] 의 키워드. 없으면 빈 값.</summary>
        public static string ToggleKeyword(string property, string[] attributes)
        {
            foreach (string attribute in attributes ?? Array.Empty<string>())
            {
                Match m = Regex.Match(attribute, @"^Toggle(?:\(\s*(\w+)\s*\))?$");
                if (m.Success)
                    return m.Groups[1].Success ? m.Groups[1].Value : property.ToUpperInvariant() + "_ON";
            }
            return "";
        }

        /// <summary>처음 배정: 표준 이름은 공통 리더의 자리, 나머지는 빈 자리.</summary>
        public static void AssignAll(List<MeshletShaderProperty> properties)
        {
            MarkStandard(properties);
            foreach (MeshletShaderProperty p in properties)
            {
                if (k_RenderState.Contains(p.name))
                {
                    p.use = false;
                    p.note = "렌더 상태 (자동으로 읽습니다)";
                }
                // 표준 텍스처의 타일링은 베이스 맵의 것을 함께 쓴다 (URP Lit 과 같다)
                p.useTiling = p.use && p.isTexture && p.hasTiling && p.standard.Length == 0;
            }
            AssignFree(properties);
        }

        static void MarkStandard(List<MeshletShaderProperty> properties)
        {
            MeshletShaderProperty Find(string[] names, bool texture) =>
                names.Select(n => properties.FirstOrDefault(p => p.name == n)).FirstOrDefault(p => p != null) is { } found && found.isTexture == texture ? found : null;
            foreach ((string[] names, int slot) in k_StandardTextures)
                if (Find(names, true) is { } p)
                {
                    p.standard = $"MESHLET_TEX{slot}";
                    p.slot = slot;
                }
            foreach ((string[] names, string hlsl) in k_StandardValues)
                if (Find(names, false) is { } p)
                    p.standard = hlsl;
        }

        /// <summary>쓰기로 했는데 자리가 없는 프로퍼티에 빈 자리를 준다. 남는 자리가 없으면 끄고 이유를 적는다.</summary>
        public static void AssignFree(List<MeshletShaderProperty> properties)
        {
            foreach (MeshletShaderProperty p in properties)
            {
                if (!p.use)
                    p.useTiling = false;
                if (!p.use && p.standard.Length == 0)
                    p.slot = p.param = p.component = -1;
                if (!p.useTiling)
                    p.tilingParam = -1;
            }
            var usedSlots = new HashSet<int>(properties.Where(p => p.slot >= 0).Select(p => p.slot));
            foreach (MeshletShaderProperty p in properties.Where(p => p.use && p.isTexture && p.slot < 0))
            {
                int free = Array.FindIndex(k_FreeSlotOrder, s => !usedSlots.Contains(s));
                if (free < 0)
                {
                    p.use = p.useTiling = false;
                    p.note = $"텍스처 자리가 없습니다 (최대 {k_TextureSlots}개)";
                    continue;
                }
                p.slot = k_FreeSlotOrder[free];
                usedSlots.Add(p.slot);
            }

            var used = new bool[k_Params * 4];
            void Mark(int param, int component)
            {
                for (int c = 0; c < 4; c++)
                    if (param >= 0 && (component < 0 || component == c))
                        used[param * 4 + c] = true;
            }
            foreach (MeshletShaderProperty p in properties)
            {
                Mark(p.param, p.component);
                Mark(p.tilingParam, -1);
            }
            int FreeParam()
            {
                for (int i = 0; i < k_Params; i++)
                    if (!used[i * 4] && !used[i * 4 + 1] && !used[i * 4 + 2] && !used[i * 4 + 3])
                    {
                        Mark(i, -1);
                        return i;
                    }
                return -1;
            }
            // 큰 것부터: 색 / 벡터 → 숫자 (한 파라미터에 넷) → 타일링 (자리가 남을 때)
            foreach (MeshletShaderProperty p in properties.Where(p => p.use && p.isVector && p.standard.Length == 0 && p.param < 0))
                if ((p.param = FreeParam()) < 0)
                    Overflow(p);
            foreach (MeshletShaderProperty p in properties.Where(p => p.use && !p.isTexture && !p.isVector && p.standard.Length == 0 && p.param < 0))
            {
                int free = Array.IndexOf(used, false);
                if (free < 0)
                {
                    Overflow(p);
                    continue;
                }
                p.param = free / 4;
                p.component = free % 4;
                used[free] = true;
            }
            foreach (MeshletShaderProperty p in properties.Where(p => p.useTiling && p.tilingParam < 0 && !UsesBaseTiling(p)))
                if ((p.tilingParam = FreeParam()) < 0)
                {
                    p.useTiling = false;
                    p.note = "타일링을 넘길 자리가 없습니다";
                }

            static void Overflow(MeshletShaderProperty p)
            {
                p.use = false;
                p.note = $"파라미터 자리가 없습니다 (Vector4 {k_Params}개)";
            }
        }

        /// <summary>베이스 맵의 타일링은 공통 리더가 읽는다 (D.baseMapST).</summary>
        static bool UsesBaseTiling(MeshletShaderProperty p) => p.isTexture && p.standard == "MESHLET_TEX0";

        /// <summary>사람이 바꾼 배정의 문제. 없으면 빈 목록.</summary>
        public static List<string> Validate(List<MeshletShaderProperty> properties)
        {
            var errors = new List<string>();
            var owners = new Dictionary<string, string>();
            void Claim(string place, MeshletShaderProperty p)
            {
                if (owners.TryGetValue(place, out string other))
                    errors.Add($"{other} 와 {p.name} 의 자리가 겹칩니다: {place}");
                else
                    owners[place] = p.name;
            }
            foreach (MeshletShaderProperty p in properties.Where(p => p.use))
            {
                Claim("이름 " + p.hlslName, p);
                if (p.isTexture)
                    Claim($"텍스처 {p.slot}", p);
                for (int c = 0; c < 4; c++)
                {
                    if (p.param >= 0 && (p.component < 0 || p.component == c))
                        Claim($"파라미터 {p.param}.{"xyzw"[c]}", p);
                    if (p.tilingParam >= 0)
                        Claim($"파라미터 {p.tilingParam}.{"xyzw"[c]}", p);
                }
            }
            return errors;
        }

        // ------------------------------------------------------------------
        // HLSL
        // ------------------------------------------------------------------

        public static string BuildHlsl(int id, string name, string unityShaderName, List<MeshletShaderProperty> properties)
        {
            MeshletShaderProperty baseMap = properties.FirstOrDefault(p => p.use && p.standard == "MESHLET_TEX0");
            MeshletShaderProperty normalMap = properties.FirstOrDefault(p => p.use && p.standard == "MESHLET_TEX1");
            const string baseUv = "uv * D.baseMapST.xy + D.baseMapST.zw";
            var sb = new StringBuilder();
            sb.Append($@"// @meshlet-shader id={id}
// @unity-shader {unityShaderName}
//
// 위 Unity 셰이더를 meshlet 으로 그릴 때의 표면 계산입니다. 머티리얼 값을 읽는 쪽은 {name}.cs 입니다.
// meshlet-bindings 와 meshlet-undef 로 묶은 부분은 ""Meshlet 셰이더 만들기"" 창이 다시 씁니다. 나머지를 고치세요.
// 고친 뒤에는 창에서 DLL 을 빌드해야 화면에 나옵니다. ID 와 파일 이름은 빌드한 DLL 과 이어져 있으니 바꾸면 다시 빌드하세요.
//
// 원본의 계산을 옮길 때
//   프로퍼티          원래 이름 그대로 (_BaseColor, _BaseMap_ST ...)
//   텍스처            SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv) → Sample_BaseMap(uv)
//   키워드            [Toggle] 프로퍼티는 키워드가 켜지면 1, 꺼지면 0. #if 대신 if (이름 > 0.5)
//   픽셀의 값          i.uv (타일링 전 UV0), i.positionWS, i.positionCS, i.normalWS (정규화 전), i.tangentWS, i.frontFace
//   정점 색           MeshletVertexColor(i) (창에서 정점 색 사용을 켜야 합니다)

");
            sb.Append(BuildHlslBindings(properties)).Append("\n\n");
            sb.Append($@"#if defined(MESHLET_SHADER_COMMON)
// ---- 모든 패스 공통 (색, 그림자, 깊이, 모션 벡터). 여기서는 URP 함수를 쓸 수 없습니다 ----

// 알파 클립에 쓰는 알파
float {name}_Alpha(float2 uv)
{{
    return {(baseMap != null ? $"{baseMap.sampleName}({baseUv}).a * D.baseColor.a" : "D.baseColor.a")};
}}

// 탄젠트 공간 노멀
float3 {name}_NormalTS(MeshletPixel i)
{{
    return {(normalMap != null ? $"MeshletUnpackNormalRGorAG({normalMap.sampleName}(i.{baseUv}), D.bumpScale)" : "float3(0.0, 0.0, 1.0)")};
}}

#elif defined(MESHLET_SHADER_SURFACE)
// ---- 색 패스. URP ShaderLibrary 의 함수를 쓸 수 있습니다. 조명, 그림자, 포그, 알파 클립은 이 함수 뒤에 공통 코드가 합니다 ----

SurfaceData {name}_Surface(MeshletPixel i)
{{
    SurfaceData s = MeshletStandardSurface(i);   // URP Lit 과 같은 이름의 프로퍼티만으로 만든 표면
    s.alpha = half({name}_Alpha(i.uv));
    s.normalTS = half3({name}_NormalTS(i));

    // 여기에 원본 셰이더의 계산을 옮깁니다.
    // s.albedo, s.metallic, s.smoothness, s.occlusion, s.emission 을 바꾸면 됩니다.

    return s;
}}

#endif

");
            sb.Append(BuildHlslUndef(properties)).Append('\n');
            return sb.ToString();
        }

        /// <summary>프로퍼티 이름 → 자리의 매크로. 줄 끝의 주석이 Unity 프로퍼티 이름이고, 창이 이 줄로 배정을 되읽는다 (ReadBindings).</summary>
        static string BuildHlslBindings(List<MeshletShaderProperty> properties)
        {
            var sb = new StringBuilder(k_BlockBegin + " 창이 쓰는 부분입니다. 여기는 고치지 마세요\n");
            foreach (MeshletShaderProperty p in properties.Where(p => p.use))
            {
                if (p.isTexture)
                {
                    sb.Append($"#define {p.sampleName}(uv) MESHLET_TEX{p.slot}(uv) // {p.name}\n");
                    if (UsesBaseTiling(p))
                        sb.Append($"#define {p.tilingName} (D.baseMapST) // {p.name}_ST\n");
                    else if (p.useTiling)
                        sb.Append($"#define {p.tilingName} (MESHLET_PARAM({p.tilingParam})) // {p.name}_ST\n");
                }
                else if (p.standard.Length > 0)
                    sb.Append($"#define {p.hlslName} ({p.standard}) // {p.name}\n");
                else
                    sb.Append($"#define {p.hlslName} (MESHLET_PARAM({p.param}){(p.component >= 0 ? "." + "xyzw"[p.component] : "")}) // {p.name}\n");
            }
            string unused = string.Join(" ", properties.Where(p => !p.use).Select(p => p.name));
            if (unused.Length > 0)
                sb.Append($"{k_Unused} {unused}\n");
            return sb.Append(k_BlockEnd).ToString();
        }

        // 셰이더 파일은 모두 한 번에 컴파일된다 → 다른 셰이더의 같은 이름과 섞이지 않게 끝에서 지운다
        static string BuildHlslUndef(List<MeshletShaderProperty> properties)
        {
            var sb = new StringBuilder(k_UndefBegin + "\n");
            foreach (MeshletShaderProperty p in properties.Where(p => p.use))
            {
                sb.Append($"#undef {(p.isTexture ? p.sampleName : p.hlslName)}\n");
                if (p.isTexture && (UsesBaseTiling(p) || p.useTiling))
                    sb.Append($"#undef {p.tilingName}\n");
            }
            return sb.Append(k_UndefEnd).ToString();
        }

        /// <summary>
        /// 만들어 둔 HLSL 의 배정을 되읽는다 (AssignAll 대신). 파일에 없는 프로퍼티는 그 뒤에 셰이더에 추가된 것 → 빈 자리를 준다.
        /// </summary>
        public static void ReadBindings(List<MeshletShaderProperty> properties, string hlsl)
        {
            AssignAll(properties);
            Match block = Block(hlsl, k_BlockBegin, k_BlockEnd);
            if (!block.Success)
                return;
            var lines = new Dictionary<string, Match>();
            foreach (Match m in Regex.Matches(block.Value,
                         @"^#define \S+ (?:MESHLET_TEX(?<slot>\d+)\(uv\)|\(MESHLET_PARAM\((?<param>\d)\)(?:\.(?<component>[xyzw]))?\)|\(.+\)) // (?<name>\S+)\s*$", RegexOptions.Multiline))
                lines[m.Groups["name"].Value] = m;
            var unused = new HashSet<string>(Regex.Matches(block.Value, "^" + k_Unused + "(.*)$", RegexOptions.Multiline).Cast<Match>()
                .SelectMany(m => m.Groups[1].Value.Split(new[] { ' ', '\r' }, StringSplitOptions.RemoveEmptyEntries)));

            foreach (MeshletShaderProperty p in properties)
            {
                bool known = lines.TryGetValue(p.name, out Match line);
                if (!known && !unused.Contains(p.name))
                {
                    if (p.use)
                        p.note = "새로 추가된 프로퍼티";
                    if (p.standard.Length == 0)
                        p.slot = -1;                       // 아래 AssignFree 가 남은 자리에 넣는다
                    p.param = p.component = p.tilingParam = -1;
                    continue;
                }
                p.use = known;
                p.param = p.component = p.tilingParam = -1;
                p.useTiling = false;
                if (!known)
                {
                    if (p.standard.Length == 0)
                        p.slot = -1;
                    continue;
                }
                if (p.isTexture && line.Groups["slot"].Success)
                    p.slot = int.Parse(line.Groups["slot"].Value, CultureInfo.InvariantCulture);
                if (!p.isTexture && line.Groups["param"].Success)
                {
                    p.param = int.Parse(line.Groups["param"].Value, CultureInfo.InvariantCulture);
                    p.component = line.Groups["component"].Success ? "xyzw".IndexOf(line.Groups["component"].Value[0]) : -1;
                    if (p.isVector != p.component < 0)     // 셰이더에서 종류가 바뀌었다
                        p.param = p.component = -1;
                }
                if (p.isTexture && lines.TryGetValue(p.name + "_ST", out Match tiling) && tiling.Groups["param"].Success)
                {
                    p.useTiling = true;
                    p.tilingParam = int.Parse(tiling.Groups["param"].Value, CultureInfo.InvariantCulture);
                }
            }
            AssignFree(properties);
        }

        // ------------------------------------------------------------------
        // C#
        // ------------------------------------------------------------------

        public static string BuildCs(int id, string name, string unityShaderName, List<MeshletShaderProperty> properties, bool usesVertexColor)
        {
            return $@"// Unity 셰이더 ""{unityShaderName}"" 의 머티리얼 값을 meshlet 셰이더로 넘깁니다. 표면 계산은 {name}.hlsl 입니다.
// meshlet-bindings 로 묶은 부분은 ""Meshlet 셰이더 만들기"" 창이 다시 씁니다. 고칠 것은 Read 에 적으세요.

#if UNITY_EDITOR || UNITY_STANDALONE_WIN
using HuskyLibs.Rendering.MeshShader;
using UnityEngine;

namespace MeshletProjectShaders
{{
    static class {name}MeshletShader
    {{
        // 머티리얼마다 불립니다. 할당하지 마세요.
        static void Read(Material m, ref MeshletMaterialInfo info)
        {{
            ReadBindings(m, ref info);
            // 머티리얼이 아니라 셰이더에 정해진 값은 여기서 넣습니다. 예: Shader Graph 에 숫자로 적은 알파 클립 값
            // info.alphaCutoff = 0.5f;
        }}

{BuildCsBindings(id, name, unityShaderName, properties, usesVertexColor)}
    }}
}}
#endif
";
        }

        static string BuildCsBindings(int id, string name, string unityShaderName, List<MeshletShaderProperty> properties, bool usesVertexColor)
        {
            const string pad = "        ";
            var lines = new List<string> { k_BlockBegin + " 창이 쓰는 부분입니다. 여기는 고치지 마세요" };
            // 표준 값은 공통 리더가 이미 읽었다. 텍스처는 비어 있을 때의 기본 텍스처가 셰이더마다 달라 표준 자리도 다시 넣는다
            var read = properties.Where(p => p.use && (p.isTexture || p.standard.Length == 0 || p.standard == k_EmissionColor)).ToList();
            foreach (MeshletShaderProperty p in read.Where(p => p.keyword.Length == 0 || p.standard.Length > 0))
                lines.Add($"static readonly int k{p.hlslName} = Shader.PropertyToID({Quote(p.name)});");
            lines.Add("");
            lines.Add("static readonly MeshletShaderDefinition s_Definition = new MeshletShaderDefinition(");
            lines.Add($"    {id}, {Quote(name)}, new[] {{ {Quote(unityShaderName)} }}, Read, usesVertexColor: {(usesVertexColor ? "true" : "false")});");
            lines.Add("");
            lines.Add("#if UNITY_EDITOR");
            lines.Add("[UnityEditor.InitializeOnLoadMethod]");
            lines.Add("#endif");
            lines.Add("[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]");
            lines.Add("static void Register() => MeshletShaderRegistry.Register(s_Definition);");
            lines.Add("");
            lines.Add("static void ReadBindings(Material m, ref MeshletMaterialInfo info)");
            lines.Add("{");
            foreach (MeshletShaderProperty p in read.Where(p => p.isTexture))
                lines.Add($"    info.SetTexture({p.slot}, MeshletMaterialReader.GetTexture(m, k{p.hlslName}, {DefaultTexture(p.defaultTexture)}));");
            foreach (MeshletShaderProperty p in read.Where(p => p.standard == k_EmissionColor))
                lines.Add($"    info.emissionColor = MeshletMaterialReader.GetColor(m, k{p.hlslName}, Color.black);");
            for (int i = 0; i < k_Params; i++)
            {
                MeshletShaderProperty whole = read.FirstOrDefault(p => p.param == i && p.component < 0);
                MeshletShaderProperty tiling = read.FirstOrDefault(p => p.tilingParam == i);
                var parts = Enumerable.Range(0, 4).Select(c => read.FirstOrDefault(p => p.param == i && p.component == c)).ToArray();
                if (whole != null)
                    lines.Add($"    info.SetParam({i}, " + (whole.type == ShaderPropertyType.Color
                        ? $"MeshletMaterialReader.GetColor(m, k{whole.hlslName}, new Color({Numbers(whole.defaultValue)})));"
                        : $"MeshletMaterialReader.GetVector(m, k{whole.hlslName}, new Vector4({Numbers(whole.defaultValue)})));"));
                else if (tiling != null)
                    lines.Add($"    info.SetParam({i}, MeshletMaterialReader.GetTiling(m, k{tiling.hlslName}));");
                else if (parts.Any(p => p != null))
                {
                    lines.Add($"    info.SetParam({i}, new Vector4(");
                    for (int c = 0; c < 4; c++)
                        lines.Add($"        {(parts[c] != null ? ScalarExpression(parts[c]) : "0f")}{(c < 3 ? "," : "));")}");
                }
            }
            lines.Add("}");
            lines.Add(k_BlockEnd);
            return string.Join("\n", lines.Select(l => l.Length == 0 || l[0] == '#' ? l : pad + l));
        }

        static string ScalarExpression(MeshletShaderProperty p)
        {
            if (p.keyword.Length > 0)
                return $"m.IsKeywordEnabled({Quote(p.keyword)}) ? 1f : 0f";
            return p.type == ShaderPropertyType.Int
                ? $"m.HasInteger(k{p.hlslName}) ? m.GetInteger(k{p.hlslName}) : {Number(p.defaultValue.x)}"
                : $"MeshletMaterialReader.GetFloat(m, k{p.hlslName}, {Number(p.defaultValue.x)})";
        }

        // ShaderLab 의 기본 텍스처 이름. 비었거나 모르는 이름은 Unity 와 같이 회색
        static string DefaultTexture(string name)
        {
            switch (name)
            {
                case "white": return "Texture2D.whiteTexture";
                case "black": return "Texture2D.blackTexture";
                case "bump": return "Texture2D.normalTexture";
                case "red": return "Texture2D.redTexture";
                case "linearGray":
                case "linearGrey": return "Texture2D.linearGrayTexture";
                default: return "Texture2D.grayTexture";
            }
        }

        static string Number(float v) => v.ToString("R", CultureInfo.InvariantCulture) + "f";
        static string Numbers(Vector4 v) => $"{Number(v.x)}, {Number(v.y)}, {Number(v.z)}, {Number(v.w)}";
        static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        public static bool ReadUsesVertexColor(string cs) => cs.Contains("usesVertexColor: true");

        // ------------------------------------------------------------------
        // 쓰기
        // ------------------------------------------------------------------

        /// <summary>새 셰이더의 파일 두 개를 만든다. 같은 이름의 파일이 있으면 예외 (덮어쓰지 않는다).</summary>
        public static MeshletProjectShader Create(int id, string name, string unityShaderName, List<MeshletShaderProperty> properties, bool usesVertexColor)
        {
            var shader = new MeshletProjectShader { id = id, name = name, unityShaderName = unityShaderName, hlslPath = $"{Folder}/{name}.hlsl" };
            foreach (string path in new[] { shader.hlslPath, shader.csPath })
                if (File.Exists(path))
                    throw new IOException($"{path} 가 이미 있습니다.");
            Directory.CreateDirectory(Folder);
            File.WriteAllText(shader.hlslPath, BuildHlsl(id, name, unityShaderName, properties));
            File.WriteAllText(shader.csPath, BuildCs(id, name, unityShaderName, properties, usesVertexColor));
            return shader;
        }

        /// <summary>배정만 바꾼다: 두 파일의 창이 쓰는 블록만 다시 쓴다.</summary>
        public static void Update(MeshletProjectShader shader, List<MeshletShaderProperty> properties, bool usesVertexColor)
        {
            string hlsl = ReplaceBlock(File.ReadAllText(shader.hlslPath), k_BlockBegin, k_BlockEnd, BuildHlslBindings(properties), shader.hlslPath);
            hlsl = ReplaceBlock(hlsl, k_UndefBegin, k_UndefEnd, BuildHlslUndef(properties), shader.hlslPath);
            string cs = ReplaceBlock(File.ReadAllText(shader.csPath), k_BlockBegin, k_BlockEnd,
                BuildCsBindings(shader.id, shader.name, shader.unityShaderName, properties, usesVertexColor).TrimStart(), shader.csPath);
            File.WriteAllText(shader.hlslPath, hlsl);
            File.WriteAllText(shader.csPath, cs);
        }

        static Match Block(string text, string begin, string end) =>
            Regex.Match(text, Regex.Escape(begin) + ".*?" + Regex.Escape(end), RegexOptions.Singleline);

        public static string ReplaceBlock(string text, string begin, string end, string block, string path)
        {
            Match m = Block(text, begin, end);
            if (!m.Success)
                throw new InvalidDataException($"{path} 에서 {begin} ... {end} 부분을 찾지 못했습니다.");
            if (text.Contains("\r\n"))
                block = block.Replace("\n", "\r\n");
            return text.Substring(0, m.Index) + block + text.Substring(m.Index + m.Length);
        }
    }
}
