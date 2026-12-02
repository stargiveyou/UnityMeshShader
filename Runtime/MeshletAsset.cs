// Unity Mesh 에서 변환한 meshlet 데이터. 배열이 크므로 바이너리 직렬화.

using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    [PreferBinarySerialization]
    public sealed class MeshletAsset : ScriptableObject
    {
#if UNITY_EDITOR
        // 에디터 전용 참조 (sourceMesh / debugMesh / debugMaterial): 플레이어 빌드에서는 필드가 없어 원본 FBX 메시와
        // 디버그 메시가 빌드에 끌려 들어가지 않는다 (2026-11-30 패키지 준비).
        [Tooltip("변환 원본. 재빌드 시 사용 (런타임 렌더링에는 필요 없음, 에디터 전용)")]
        public Mesh sourceMesh;
#endif
        public MeshletBuildSettings settings = new MeshletBuildSettings();

        [HideInInspector] public MeshletVertex[] vertices = new MeshletVertex[0];
        /// <summary>
        /// 정점 색 (2026-11-27, 선택). 비어 있거나 vertices 와 길이가 같다. 정점 색을 읽는 커스텀 셰이더 (MeshletShaderDefinition.usesVertexColor)
        /// 가 쓴다 — 없으면 흰색. 원본 메시에 정점 색이 있으면 빌드가 채우고, 예전 에셋은 MeshletBuilder.AttachVertexColors 로 형상을
        /// 바꾸지 않고 붙일 수 있다.
        /// </summary>
        [HideInInspector] public Color32[] colors = new Color32[0];
        [HideInInspector] public MeshletDesc[] meshlets = new MeshletDesc[0];
        [HideInInspector] public uint[] meshletVertices = new uint[0];
        [HideInInspector] public uint[] meshletTriangles = new uint[0];
        [HideInInspector] public MeshletBounds[] bounds = new MeshletBounds[0];
        [HideInInspector] public MeshletSubmesh[] submeshes = new MeshletSubmesh[0];

        /// <summary>
        /// 클러스터 LOD (2026-11-26 M8-1). 비어 있으면 LOD 없음. 있으면 meshlets 와 길이가 같다 (meshlet 마다 LOD 판정 데이터).
        /// 서브메시마다 [meshletOffset, +lodMeshletCount) 에 레벨 0 → 위 레벨 순서로 연속 배치, 레벨 0 은 [meshletOffset, +meshletCount).
        /// LOD 선택(AS)이 없는 런타임은 서브메시의 meshletCount (레벨 0) 만 그린다.
        /// </summary>
        [HideInInspector] public MeshletLod[] lods = new MeshletLod[0];
        [HideInInspector] public MeshletLodGroup[] lodGroups = new MeshletLodGroup[0];
        [HideInInspector] public int lodLevelCount;
        [HideInInspector] public string lodInfo = string.Empty;

        [HideInInspector] public Bounds localBounds;
        [HideInInspector] public int sourceVertexCount;
        [HideInInspector] public int sourceTriangleCount;
        [HideInInspector] public float buildMilliseconds;
        [HideInInspector] public bool faceNormalsFlipped;
        [HideInInspector] public string buildInfo = string.Empty;
        [HideInInspector] public int version;

        /// <summary>정점 포맷. 1 = position/normal (예전), 2 = + tangent/uv (머티리얼 셰이딩).</summary>
        public const int CurrentFormatVersion = 2;
        [HideInInspector] public int formatVersion = 1;
        [HideInInspector] public bool hasUVs;
        [HideInInspector] public bool hasTangents;

        /// <summary>머티리얼(텍스처/노멀 맵) 셰이딩에 필요한 정점 속성이 있는 포맷인가. false 면 Rebuild 필요.</summary>
        public bool hasMaterialAttributes => formatVersion >= CurrentFormatVersion;

#if UNITY_EDITOR
        [Tooltip("meshlet ID 를 정점 색으로 넣은 일반 Mesh (GPU MeshletId 뷰와 같은 색). 에디터에서 생성 (에디터 전용)")]
        public Mesh debugMesh;
        public Material debugMaterial;
#endif

        /// <summary>배열의 전체 meshlet 수 (LOD 에셋이면 모든 레벨 포함).</summary>
        public int meshletCount => meshlets != null ? meshlets.Length : 0;

        /// <summary>LOD 계층이 있는가 (meshlet 마다 MeshletLod).</summary>
        public bool hasLod => lods != null && lods.Length > 0 && lods.Length == meshletCount;

        /// <summary>레벨 0 (원본) meshlet 수 — 서브메시 meshletCount 합. LOD 가 없으면 meshletCount 와 같다.</summary>
        public int baseMeshletCount
        {
            get
            {
                if (!hasLod) return meshletCount;
                int n = 0;
                for (int s = 0; s < submeshCount; s++) n += (int)GetSubmesh(s).meshletCount;
                return n;
            }
        }

        /// <summary>meshlet 의 LOD 레벨 (그룹 깊이). LOD 가 없으면 0.</summary>
        public int LodLevelOf(int meshlet) =>
            hasLod && lods[meshlet].group >= 0 && lods[meshlet].group < lodGroups.Length ? lodGroups[lods[meshlet].group].depth : 0;

        /// <summary>레벨 0 meshlet 인가 (원본 삼각형).</summary>
        public bool IsBaseMeshlet(int meshlet)
        {
            if (!hasLod) return true;
            int s = SubmeshOf(meshlet);
            MeshletSubmesh sub = GetSubmesh(s);
            return meshlet >= sub.meshletOffset && meshlet < sub.meshletOffset + sub.meshletCount;
        }

        bool hasSubmeshTable => submeshes != null && submeshes.Length > 0;

        /// <summary>원본 서브메시 수. 서브메시 표가 없는 예전 에셋은 전체를 서브메시 하나로 본다.</summary>
        public int submeshCount => hasSubmeshTable ? submeshes.Length : (meshletCount > 0 ? 1 : 0);

        public MeshletSubmesh GetSubmesh(int index) => hasSubmeshTable
            ? submeshes[index]
            : new MeshletSubmesh
            {
                meshletOffset = 0,
                meshletCount = (uint)meshletCount,
                triangleCount = (uint)sourceTriangleCount,
                topology = MeshTopology.Triangles,
            };

        /// <summary>meshlet 이 속한 서브메시 인덱스.</summary>
        public int SubmeshOf(int meshlet) => hasSubmeshTable ? (int)bounds[meshlet].submesh : 0;

        /// <summary>정점 색이 있는가 (정점마다 1개).</summary>
        public bool hasVertexColors => colors != null && colors.Length > 0 && vertices != null && colors.Length == vertices.Length;

        public bool isValid =>
            meshlets != null && meshlets.Length > 0 && vertices != null && vertices.Length > 0 &&
            meshletVertices != null && meshletTriangles != null && bounds != null && bounds.Length == meshlets.Length;

        /// <summary>GPU 셰이더 플래그에 들어가는 상한 (fill 디버그 뷰 정규화용).</summary>
        public int maxVertices => settings != null ? Mathf.Max(settings.maxVertices, upperLod ? settings.lod.upperLevelMaxVertices : 0) : 64;
        public int maxTriangles => settings != null ? Mathf.Max(settings.maxTriangles, upperLod ? settings.lod.upperLevelMaxTriangles : 0) : 124;
        // LOD 상위 레벨 클러스터 한도 (2026-11-27): 레벨 1 이상이 레벨 0 보다 큰 meshlet 을 가질 수 있다
        bool upperLod => hasLod && settings.lod != null && settings.lod.enabled;

        public void SetData(MeshletBuilder.Result r)
        {
            vertices = r.vertices;
            colors = r.colors != null && r.colors.Length == r.vertices.Length ? r.colors : new Color32[0];
            meshlets = r.meshlets;
            meshletVertices = r.meshletVertices;
            meshletTriangles = r.meshletTriangles;
            bounds = r.bounds;
            submeshes = r.submeshes;
            lods = r.lods ?? new MeshletLod[0];
            lodGroups = r.lodGroups ?? new MeshletLodGroup[0];
            lodLevelCount = r.lodLevelCount;
            lodInfo = r.lodInfo ?? string.Empty;
            localBounds = r.localBounds;
            sourceVertexCount = r.vertices.Length;
            sourceTriangleCount = r.sourceTriangleCount;
            buildMilliseconds = r.buildMilliseconds;
            faceNormalsFlipped = r.faceNormalsFlipped;
            hasUVs = r.hasUVs;
            hasTangents = r.hasTangents;
            formatVersion = CurrentFormatVersion;
            buildInfo = r.info;
            version++;
        }

        /// <summary>삼각형(전역 정점 인덱스) 하나를 꺼낸다. 디버그/피킹/검증용.</summary>
        public void GetTriangle(int meshlet, int localTriangle, out int a, out int b, out int c)
        {
            MeshletDesc m = meshlets[meshlet];
            uint packed = meshletTriangles[m.triangleOffset + localTriangle];
            a = (int)meshletVertices[m.vertexOffset + (packed & 0xFF)];
            b = (int)meshletVertices[m.vertexOffset + ((packed >> 8) & 0xFF)];
            c = (int)meshletVertices[m.vertexOffset + ((packed >> 16) & 0xFF)];
        }
    }
}
