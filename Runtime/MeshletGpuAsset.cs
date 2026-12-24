// MeshletAsset 의 GPU 버퍼 (정점 / meshlet / 로컬 인덱스 / 삼각형 / 바운드) 를 에셋마다 한 벌만 만들어 렌더러들이 함께 쓴다 (2026-11-26, 5번 배칭).
// 예전에는 MeshletRenderer 마다 같은 에셋을 따로 올려, 같은 에셋 렌더러 1,000개 = 같은 버퍼 1,000벌이었다.
// 참조 수가 0 이 되면 해제한다. 에셋을 다시 빌드하면(version 변경) 다음 Acquire/Refresh 에서 새로 올린다 — 모든 사용자가 이 객체의
// 필드를 드로우 때 읽으므로 함께 바뀐다.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    internal sealed class MeshletGpuAsset
    {
        static readonly Dictionary<MeshletAsset, MeshletGpuAsset> s_Cache = new Dictionary<MeshletAsset, MeshletGpuAsset>();

        public readonly MeshletAsset asset;
        public int version { get; private set; } = -1;
        public int refCount { get; private set; }
        GraphicsBuffer m_Vertices, m_Meshlets, m_MeshletVertices, m_MeshletTriangles, m_Bounds, m_Lods, m_VertexColors;
        /// <summary>정점 색 (Color32, t18). 에셋에 정점 색이 없으면 Zero (2026-11-27 커스텀 셰이더).</summary>
        public IntPtr vertexColorsPtr;
        public IntPtr verticesPtr, meshletsPtr, meshletVerticesPtr, meshletTrianglesPtr, boundsPtr;
        /// <summary>Meshlet LOD 데이터 (MeshletLodGpu, t16). 에셋에 LOD 가 없으면 Zero (2026-11-26 M8-2).</summary>
        public IntPtr lodsPtr;
        public bool hasLod => lodsPtr != IntPtr.Zero;
        /// <summary>
        /// M8-4 계층 컬링 (2026-11-27): 서브메시마다 LOD 청크 범위 (Lods[] 인덱스 — meshlet 데이터 뒤에 이어 붙음) 와 개수.
        /// 청크 = 같은 LOD 그룹의 연속 meshlet ≤ 32 개 (MeshletRender.hlsl LodChunkKeep). LOD 가 없으면 빈 배열.
        /// </summary>
        public uint[] lodChunkOffset = Array.Empty<uint>(), lodChunkCount = Array.Empty<uint>();
        /// <summary>서브메시 하나의 최대 청크 수 (Indirect 컬링 버퍼의 청크 작업 영역 = 인스턴스 수 × 이 값).</summary>
        public int maxLodChunksPerSubmesh { get; private set; }
        // 서브메시마다 meshlet 정점 수 최댓값: 레벨 0 만 (LOD 끔) / LOD 전체 레벨 (2026-12-03, MaxMeshletVertices)
        int[] m_MaxVerticesLevel0 = Array.Empty<int>(), m_MaxVerticesAll = Array.Empty<int>();
        /// <summary>에셋 전체를 감싸는 구 (object space, xyz 중심 / w 반지름).</summary>
        public Vector4 sphere { get; private set; }
        public bool isUploaded => m_Vertices != null;
        /// <summary>
        /// 정점 버퍼. 압축 (MeshletPackedVertex 20 B, isPacked) 또는 예전 배치 (MeshletVertex 48 B). 48 B 일 때는 Vertex | Structured 라 레이트레이싱
        /// 가속 구조 (BLAS) 의 정점 입력으로도 쓴다. 압축이면 BLAS 가 읽을 수 없어 MeshletRayTracing 이 위치만 (12 B) 따로 올린다 (2026-12-23).
        /// </summary>
        public GraphicsBuffer vertexBuffer => m_Vertices;
        /// <summary>정점이 압축돼 있는가 (드로우에 k_DrawFlagPackedVertices). MeshletVertexPacking.enabled 이고 압축할 수 있는 에셋일 때.</summary>
        public bool isPacked { get; private set; }
        MeshletVertexDecode[] m_VertexDecodes = Array.Empty<MeshletVertexDecode>();
        /// <summary>서브메시의 정점을 푸는 상수 (isPacked 일 때). 위치 상수는 모든 서브메시가 같다.</summary>
        public MeshletVertexDecode VertexDecode(int submesh) => m_VertexDecodes[submesh];
        /// <summary>버퍼를 올릴 때마다 1 씩 는다 (에셋 버전이 같아도 압축 스위치가 바뀌면 다시 올린다).</summary>
        public int uploadSerial { get; private set; }
        /// <summary>올라가 있는 버퍼 크기 합 (bytes, 진단용).</summary>
        public long gpuBytes { get; private set; }
        bool m_PackingRequested;

        /// <summary>지금 GPU 에 올라가 있는 에셋 수 (진단용).</summary>
        public static int cachedCount => s_Cache.Count;

        MeshletGpuAsset(MeshletAsset asset) { this.asset = asset; }

        /// <summary>에셋의 공유 버퍼를 얻는다 (참조 +1). 버전이 바뀌었으면 다시 올린다.</summary>
        public static MeshletGpuAsset Acquire(MeshletAsset asset)
        {
            if (asset == null)
                return null;
            if (!s_Cache.TryGetValue(asset, out var gpu))
            {
                gpu = new MeshletGpuAsset(asset);
                s_Cache.Add(asset, gpu);
            }
            gpu.refCount++;
            gpu.Refresh();
            return gpu;
        }

        /// <summary>참조 -1. 0 이 되면 버퍼를 해제하고 캐시에서 뺀다.</summary>
        public void Release()
        {
            if (refCount <= 0)
                return;
            if (--refCount > 0)
                return;
            ReleaseBuffers();
            if (s_Cache.TryGetValue(asset, out var cur) && cur == this)
                s_Cache.Remove(asset);
        }

        /// <summary>에셋이 다시 빌드됐으면(version) 다시 올린다. 반환: 지금 쓸 수 있는가.</summary>
        public bool Refresh()
        {
            if (asset == null || !asset.isValid)
                return false;
            if (isUploaded && version == asset.version && m_PackingRequested == MeshletVertexPacking.enabled)
                return true;
            ReleaseBuffers();
            // 정점 / 정점 번호 압축 (2026-12-23, MeshletVertexPacking). 에셋 데이터는 그대로 두고 올릴 때만 줄인다
            m_PackingRequested = MeshletVertexPacking.enabled;
            int[] vertexOwner = null;
            isPacked = false;
            if (m_PackingRequested)
            {
                var submeshes = new MeshletSubmesh[asset.submeshCount];
                for (int s = 0; s < submeshes.Length; s++)
                    submeshes[s] = asset.GetSubmesh(s);
                isPacked = MeshletVertexPacking.TryGetDecodes(asset.vertices, asset.meshlets, asset.meshletVertices, submeshes, out m_VertexDecodes, out vertexOwner);
            }
            m_Vertices = isPacked
                ? Create(MeshletVertexPacking.PackVertices(asset.vertices, m_VertexDecodes, vertexOwner), $"{asset.name} Packed Vertices")
                : Create(asset.vertices, $"{asset.name} Vertices", GraphicsBuffer.Target.Vertex | GraphicsBuffer.Target.Structured);
            m_Meshlets = Create(MeshletVertexPacking.PackMeshlets(asset.meshlets, asset.meshletVertices, isPacked, out uint[] vertexIndices), $"{asset.name} Meshlets");
            m_MeshletVertices = Create(vertexIndices, $"{asset.name} MeshletVertices");
            m_MeshletTriangles = Create(asset.meshletTriangles, $"{asset.name} MeshletTriangles");
            m_Bounds = Create(asset.bounds, $"{asset.name} MeshletBounds");
            // GetNativeBufferPtr 는 렌더 스레드와 동기화하므로 생성 시 한 번만 호출해 캐시한다.
            verticesPtr = m_Vertices.GetNativeBufferPtr();
            meshletsPtr = m_Meshlets.GetNativeBufferPtr();
            meshletVerticesPtr = m_MeshletVertices.GetNativeBufferPtr();
            meshletTrianglesPtr = m_MeshletTriangles.GetNativeBufferPtr();
            boundsPtr = m_Bounds.GetNativeBufferPtr();
            if (asset.hasLod)
            {
                m_Lods = Create(BuildLodData(asset, out lodChunkOffset, out lodChunkCount), $"{asset.name} MeshletLods");
                lodsPtr = m_Lods.GetNativeBufferPtr();
                maxLodChunksPerSubmesh = 0;
                foreach (uint n in lodChunkCount)
                    maxLodChunksPerSubmesh = Mathf.Max(maxLodChunksPerSubmesh, (int)n);
            }
            if (asset.hasVertexColors)
            {
                m_VertexColors = Create(asset.colors, $"{asset.name} VertexColors");
                vertexColorsPtr = m_VertexColors.GetNativeBufferPtr();
            }
            gpuBytes = 0;
            foreach (GraphicsBuffer b in new[] { m_Vertices, m_Meshlets, m_MeshletVertices, m_MeshletTriangles, m_Bounds, m_Lods, m_VertexColors })
                gpuBytes += b != null ? (long)b.count * b.stride : 0;
            uploadSerial++;
            version = asset.version;
            sphere = ComputeSphere(asset);
            ComputeMaxVertices(asset, out m_MaxVerticesLevel0, out m_MaxVerticesAll);
            return true;
        }

        /// <summary>
        /// 서브메시가 디스패치하는 meshlet 의 정점 수 최댓값 (데이터 기준 — 빌드 설정이 아니라). lod = LOD 켬 (모든 레벨), 아니면 레벨 0 만.
        /// 64 이하면 드로우에 k_DrawFlagSmallMeshlets (출력 정점 64 선언 PSO). 범위 밖 서브메시는 128 (= 큰 PSO).
        /// </summary>
        public int MaxMeshletVertices(int submesh, bool lod)
        {
            int[] table = lod ? m_MaxVerticesAll : m_MaxVerticesLevel0;
            return submesh >= 0 && submesh < table.Length ? table[submesh] : 128;
        }

        static void ComputeMaxVertices(MeshletAsset a, out int[] level0, out int[] all)
        {
            int submeshCount = a.submeshCount;
            level0 = new int[submeshCount];
            all = new int[submeshCount];
            for (int s = 0; s < submeshCount; s++)
            {
                MeshletSubmesh sm = a.GetSubmesh(s);
                int start = (int)sm.meshletOffset;
                int end0 = Mathf.Min(start + (int)sm.meshletCount, a.meshlets.Length);
                int endAll = Mathf.Min(start + (int)sm.totalMeshletCount, a.meshlets.Length);
                int max = 0;
                for (int m = start; m < endAll; m++)
                {
                    if (m == end0)
                        level0[s] = max;
                    max = Mathf.Max(max, (int)a.meshlets[m].vertexCount);
                }
                if (endAll <= end0)
                    level0[s] = max;
                all[s] = max;
            }
        }

        void ReleaseBuffers()
        {
            // 정점 버퍼는 가속 구조가 아직 참조할 수 있다 → 가속 구조가 있는 동안은 MeshletRayTracing 이 몇 번의 동기화 뒤에 지운다
            MeshletRayTracing.ReleaseSharedVertexBuffer(m_Vertices);
            m_Meshlets?.Release();
            m_MeshletVertices?.Release();
            m_MeshletTriangles?.Release();
            m_Bounds?.Release();
            m_Lods?.Release();
            m_VertexColors?.Release();
            m_Vertices = m_Meshlets = m_MeshletVertices = m_MeshletTriangles = m_Bounds = m_Lods = m_VertexColors = null;
            verticesPtr = meshletsPtr = meshletVerticesPtr = meshletTrianglesPtr = boundsPtr = lodsPtr = vertexColorsPtr = IntPtr.Zero;
            lodChunkOffset = lodChunkCount = Array.Empty<uint>();
            maxLodChunksPerSubmesh = 0;
            isPacked = false;
            m_VertexDecodes = Array.Empty<MeshletVertexDecode>();
            gpuBytes = 0;
            m_MaxVerticesLevel0 = m_MaxVerticesAll = Array.Empty<int>();
            version = -1;
        }

        /// <summary>
        /// MeshletLod (그룹 인덱스) → GPU 판정 데이터 (레벨). 자식의 parent 와 부모의 self 는 같은 그룹 값을 그대로 복사한 것이라
        /// 비트 단위로 같다 → AS 의 두 판정이 정확히 보완 관계.
        /// 그 뒤에 M8-4 LOD 청크 (같은 MeshletLodGpu 배치, 2026-11-27): 서브메시의 meshlet 을 순서대로 훑어 같은 그룹 (같은 parent) 의
        /// 연속 meshlet 을 32 개까지 묶는다.
        ///   parent / parentError = 그룹 값 (멤버와 같음), self = 멤버 self 중심을 감싸는 구 (평균 중심, 반지름 = 최대 중심 거리),
        ///   selfError = 멤버 selfError 최솟값, level = 첫 meshlet (전역), pad = 개수 | 그룹 깊이 &lt;&lt; 8.
        /// </summary>
        static MeshletLodGpu[] BuildLodData(MeshletAsset a, out uint[] chunkOffset, out uint[] chunkCount)
        {
            var data = new List<MeshletLodGpu>(a.meshletCount + a.meshletCount / 8);
            for (int m = 0; m < a.meshletCount; m++)
            {
                MeshletLod l = a.lods[m];
                data.Add(new MeshletLodGpu
                {
                    self = new Vector4(l.selfCenter.x, l.selfCenter.y, l.selfCenter.z, l.selfRadius),
                    parent = new Vector4(l.parentCenter.x, l.parentCenter.y, l.parentCenter.z, l.parentRadius),
                    selfError = l.selfError,
                    parentError = l.parentError,
                    level = (uint)Mathf.Max(0, a.LodLevelOf(m)),
                });
            }
            int submeshCount = a.submeshCount;
            chunkOffset = new uint[submeshCount];
            chunkCount = new uint[submeshCount];
            for (int s = 0; s < submeshCount; s++)
            {
                MeshletSubmesh sm = a.GetSubmesh(s);
                chunkOffset[s] = (uint)data.Count;
                int start = (int)sm.meshletOffset, end = start + (int)sm.totalMeshletCount;
                for (int m = start; m < end;)
                {
                    MeshletLod first = a.lods[m];
                    int n = 1;
                    while (n < 32 && m + n < end && SameParent(a.lods[m + n], first))
                        n++;
                    Vector3 c = Vector3.zero;
                    float minSelfError = float.MaxValue;
                    for (int k = 0; k < n; k++)
                    {
                        c += a.lods[m + k].selfCenter;
                        minSelfError = Mathf.Min(minSelfError, a.lods[m + k].selfError);
                    }
                    c /= n;
                    float spread = 0f;
                    for (int k = 0; k < n; k++)
                        spread = Mathf.Max(spread, Vector3.Distance(a.lods[m + k].selfCenter, c));
                    spread = spread * 1.0001f + 1e-6f; // 반올림 여유 (하한이 실제보다 커지지 않게)
                    data.Add(new MeshletLodGpu
                    {
                        self = new Vector4(c.x, c.y, c.z, spread),
                        parent = new Vector4(first.parentCenter.x, first.parentCenter.y, first.parentCenter.z, first.parentRadius),
                        selfError = minSelfError,
                        parentError = first.parentError,
                        level = (uint)m,
                        pad = (uint)n | ((uint)Mathf.Clamp(a.LodLevelOf(m), 0, 255) << 8),
                    });
                    m += n;
                }
                chunkCount[s] = (uint)data.Count - chunkOffset[s];
            }
            return data.ToArray();
        }

        static bool SameParent(in MeshletLod x, in MeshletLod y) =>
            x.group == y.group && x.parentCenter == y.parentCenter && x.parentRadius == y.parentRadius && x.parentError == y.parentError;

        static GraphicsBuffer Create<T>(T[] data, string label, GraphicsBuffer.Target target = GraphicsBuffer.Target.Structured) where T : struct
        {
            int stride = System.Runtime.InteropServices.Marshal.SizeOf<T>();
            var buffer = new GraphicsBuffer(target, Mathf.Max(1, data.Length), stride) { name = label };
            if (data.Length > 0)
                buffer.SetData(data);
            return buffer;
        }

        /// <summary>에셋 전체를 감싸는 구 (object space). meshlet 구를 모두 포함하므로 인스턴스 컬링이 meshlet 컬링보다 보수적이다.</summary>
        static Vector4 ComputeSphere(MeshletAsset a)
        {
            Vector3 c = a.localBounds.center;
            float r = 0f;
            foreach (MeshletBounds b in a.bounds)
                r = Mathf.Max(r, Vector3.Distance(b.center, c) + b.radius);
            return new Vector4(c.x, c.y, c.z, r);
        }
    }
}
