// 커스텀 셰이더 등록 (2026-11-27): Unity 셰이더 이름 → meshlet 셰이더 ID + 머티리얼 읽기 함수.
//
// meshlet 은 Unity 셰이더를 실행하지 않는다. 표준 Lit 과 다른 표면 계산을 하는 셰이더 (Shader Graph 등) 는
//   HLSL : Source~/Shaders/Custom/<이름>.hlsl (_Alpha / _NormalTS / _Surface) + MeshletShaders.hlsl 목록 한 줄
//   C#   : Runtime/CustomShaders/<이름>.cs (MeshletShaderDefinition) + 아래 k_BuiltIn 한 줄
// 로 등록한다. 조명 / 그림자 / 포그 / SSAO / 패스 / PSO 는 표준 Lit 과 공통이고 셰이더 ID 로 표면 함수만 바뀐다.
// ID 는 build.bat 이 MeshletShaders.hlsl 에서 만드는 MeshletShaderIds 를 쓴다 (HLSL 과 어긋날 수 없게).
//
// 위는 모듈에 함께 배포하는 셰이더다 (ID 1..31). 프로젝트의 셰이더 (ID 32..63, 2026-12-29) 는 프로젝트 폴더의 C# 이 Register 를 부른다 —
// 에디터 메뉴 Tools > HuskyWork > Meshlet > Create Meshlet Shader 가 그 파일을 만든다. 로드한 DLL 에 그 셰이더가 들어 있는지는
// 처음 그릴 때 확인하고 (IsInPlugin), 없으면 오류를 남기고 표준 Lit 표면으로 그린다.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>
    /// 머티리얼 → 커스텀 셰이더 입력. 공통 리더가 표준 이름으로 읽은 값 (baseColor, baseMapST, alphaCutoff, flags ...) 이 들어 있는
    /// info 를 받아 텍스처 슬롯 (SetTexture) / 파라미터 (SetParam) / 플래그를 그 셰이더에 맞게 고친다.
    /// 프레임마다 불리므로 할당하지 않는다 (프로퍼티 ID 는 static readonly 로).
    /// </summary>
    public delegate void MeshletShaderReadFunc(Material material, ref MeshletMaterialInfo info);

    public sealed class MeshletShaderDefinition
    {
        /// <summary>셰이더 ID (MeshletShaderIds.&lt;이름&gt;, 1..63).</summary>
        public readonly int id;
        /// <summary>HLSL 함수 접두사와 같은 이름 (Custom/&lt;이름&gt;.hlsl).</summary>
        public readonly string name;
        /// <summary>이 정의를 쓰는 Unity 셰이더 이름들 (Shader.name — Shader Graph 는 "Shader Graphs/파일이름").</summary>
        public readonly string[] unityShaderNames;
        /// <summary>정점 색을 읽는가 (HLSL MeshletVertexColor). 에셋에 정점 색이 있을 때만 버퍼가 바인딩된다 — 없으면 흰색.</summary>
        public readonly bool usesVertexColor;
        public readonly MeshletShaderReadFunc read;

        public MeshletShaderDefinition(int id, string name, string[] unityShaderNames, MeshletShaderReadFunc read, bool usesVertexColor = false)
        {
            this.id = id;
            this.name = name;
            this.unityShaderNames = unityShaderNames ?? Array.Empty<string>();
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.usesVertexColor = usesVertexColor;
        }
    }

    public static class MeshletShaderRegistry
    {
        // ---- 등록된 셰이더 (추가할 때 여기에 한 줄) ----
        static readonly MeshletShaderDefinition[] k_BuiltIn =
        {
            CustomShaders.VegetationSSS.definition,
        };

        static readonly Dictionary<string, MeshletShaderDefinition> s_ByUnityName = new Dictionary<string, MeshletShaderDefinition>();
        static readonly List<MeshletShaderDefinition> s_Definitions = new List<MeshletShaderDefinition>();
        static bool s_Enabled = true;

        /// <summary>등록이 바뀔 때마다 증가 (MeshletMaterialReader 의 셰이더 캐시 무효화).</summary>
        public static int version { get; private set; }

        /// <summary>진단용: 끄면 등록된 셰이더도 표준 Lit 표면으로 그린다 (같은 세션에서 켬 / 끔 비교).</summary>
        public static bool enabled
        {
            get => s_Enabled;
            set
            {
                if (s_Enabled == value) return;
                s_Enabled = value;
                version++;
            }
        }

        public static IReadOnlyList<MeshletShaderDefinition> definitions => s_Definitions;

        /// <summary>프로젝트 셰이더의 첫 ID (Source~/Tools/shader_ids.py 의 FIRST_PROJECT_ID). 그 앞은 모듈의 셰이더.</summary>
        public const int k_FirstProjectId = 32;

        static MeshletShaderRegistry()
        {
            foreach (MeshletShaderDefinition d in k_BuiltIn)
                Register(d);
        }

        /// <summary>정의를 등록한다. 같은 ID / 같은 Unity 셰이더 이름이 이미 있으면 오류를 남기고 무시한다. 이미 등록한 정의를 다시 넘기면 그대로 둔다.</summary>
        public static bool Register(MeshletShaderDefinition definition)
        {
            if (definition == null)
                return false;
            if (s_Definitions.Contains(definition))
                return true;
            if (definition.id < 1 || definition.id > MeshletDrawData.k_MaxShaderId)
            {
                Debug.LogError($"[Meshlet] 커스텀 셰이더 '{definition.name}': ID {definition.id} 는 1..{MeshletDrawData.k_MaxShaderId} 범위가 아닙니다.");
                return false;
            }
            if (definition.id < k_FirstProjectId && !IsModuleShader(definition))
            {
                Debug.LogError($"[Meshlet] 커스텀 셰이더 '{definition.name}' (ID {definition.id}) 가 MeshletShaders.hlsl 의 목록과 다릅니다 " +
                               "(MESHLET_SHADER_LIST 에 추가하고 build.bat 을 다시 돌려야 합니다).");
                return false;
            }
            foreach (MeshletShaderDefinition d in s_Definitions)
                if (d.id == definition.id)
                {
                    Debug.LogError($"[Meshlet] 커스텀 셰이더 ID {definition.id} 가 겹칩니다: '{d.name}', '{definition.name}'.");
                    return false;
                }
            foreach (string unityName in definition.unityShaderNames)
                if (s_ByUnityName.TryGetValue(unityName, out MeshletShaderDefinition other))
                {
                    Debug.LogError($"[Meshlet] Unity 셰이더 '{unityName}' 는 이미 '{other.name}' 에 등록돼 있습니다.");
                    return false;
                }
            s_Definitions.Add(definition);
            foreach (string unityName in definition.unityShaderNames)
                s_ByUnityName.Add(unityName, definition);
            version++;
            return true;
        }

        static bool IsModuleShader(MeshletShaderDefinition d) =>
            d.id < MeshletShaderIds.names.Length && MeshletShaderIds.names[d.id] == d.name;

        /// <summary>로드한 DLL 에 이 셰이더가 컴파일돼 있는가. 없으면 오류를 남긴다. DLL 을 로드한 뒤에 부른다 (MeshletMaterialReader).</summary>
        internal static bool IsInPlugin(MeshletShaderDefinition definition)
        {
            bool found = MeshShaderNative.TryGetShaderName(definition.id, out string name)
                ? name == definition.name
                : IsModuleShader(definition);   // 이름 표가 없는 예전 DLL: 모듈의 셰이더만 들어 있다
            if (!found)
                Debug.LogError($"[Meshlet] 커스텀 셰이더 '{definition.name}' (ID {definition.id}) 가 {MeshShaderNative.dllName}.dll 에 없어 표준 Lit 으로 그립니다. " +
                               "Tools > HuskyWork > Meshlet > Create Meshlet Shader 창에서 DLL 을 빌드하세요.");
            return found;
        }

        /// <summary>Unity 셰이더 이름 (Shader.name) 에 등록된 정의. 없으면 null (표준 Lit).</summary>
        public static MeshletShaderDefinition Find(string unityShaderName) =>
            unityShaderName != null && s_ByUnityName.TryGetValue(unityShaderName, out MeshletShaderDefinition d) ? d : null;

        public static MeshletShaderDefinition Find(Shader shader) => shader != null ? Find(shader.name) : null;
    }
}
