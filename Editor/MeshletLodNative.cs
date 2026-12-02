// HuskyMeshopt.dll (meshoptimizer v1.3 + clusterlod) 로더 — Meshlet LOD 빌드 전용 (에디터).
// DLL 은 Editor/Native~/ 에 있다 ('~' 폴더 = Unity 가 임포트하지 않음). [DllImport] 대신 LoadLibrary / GetProcAddress 로 부르고
// 빌드가 끝나면 FreeLibrary → 파일이 잠기지 않아 에디터를 켠 채 Source~/Meshopt/build_meshopt.bat 로 다시 빌드할 수 있다.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    internal sealed class MeshletLodNative : IDisposable
    {
        const int k_WrapperVersion = 5;

        /// <summary>HuskyMeshopt.cpp HmoSettings 와 같은 배치 (76 B).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Settings
        {
            public int maxVertices;
            public int minTriangles;
            public int maxTriangles;
            public int partitionSize;
            public float simplifyRatio;
            public float simplifyThreshold;
            public float errorMergePrevious;
            public float errorMergeAdditive;
            public float errorFactorSloppy;
            public float errorEdgeLimit;
            public float clusterFillWeight;
            public float clusterSplitFactor;
            public int optimizeLevel;
            public Flags flags;
            // Flags.UpperOverride: 단순화한 레벨 (1 이상) 의 클러스터화 (레벨 0 은 위 값)
            public int upperMaxVertices;
            public int upperMinTriangles;
            public int upperMaxTriangles;
            public float upperFillWeight;  // Flags.UpperSpatial (meshopt_buildMeshletsSpatial)
            public float upperSplitFactor; // 아니면 meshopt_buildMeshletsFlex
        }

        [Flags]
        public enum Flags : uint
        {
            None = 0,
            Permissive = 1u << 0,
            FallbackPermissive = 1u << 1,
            FallbackSloppy = 1u << 2,
            ErrorClamped = 1u << 3,
            Regularize = 1u << 4,
            PreserveFolds = 1u << 5,
            PartitionSpatial = 1u << 6,
            PartitionSort = 1u << 7,
            ClusterSpatial = 1u << 8,
            OptimizeClusters = 1u << 9,
            /// <summary>clusterlod 패치: 잠긴 경계 변이 단순화 후에도 남는지 검사 → 아니면 일반 단순화로 재시도 → 그래도 아니면 말단.</summary>
            VerifyLocks = 1u << 10,
            /// <summary>clusterlod 패치: 말단(막힌) 그룹의 정점을 이후 레벨에서도 잠금 — 막힌 영역과 이웃의 경계 크랙 방지.</summary>
            LockTerminal = 1u << 11,
            /// <summary>clusterlod simplify_dilate_borders: 단순화로 줄어든 열린 경계 면적만큼 경계를 바깥으로 민다 (잎 면적 보존). 정점 위치가 바뀐다.</summary>
            DilateBorders = 1u << 12,
            /// <summary>clusterlod 패치: 민 거리를 그룹 오차에 더함 (자식 오차 + 최대 이동량) — 먼 레벨의 부푼 삼각형이 오차 예산 안인 척 선택되지 않게.</summary>
            DilateError = 1u << 13,
            /// <summary>clusterlod 패치: 레벨 1 이상을 upper* 한도 / 방식으로 클러스터화 (레벨 0 은 그대로).</summary>
            UpperOverride = 1u << 14,
            /// <summary>UpperOverride 와 함께: meshopt_buildMeshletsSpatial (채움 가중치) 로.</summary>
            UpperSpatial = 1u << 15,
        }

        /// <summary>HmoGroup (24 B): 단순화 결과의 오차 구. error = float.MaxValue 면 말단 그룹.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Group
        {
            public int depth;
            public Vector3 center;
            public float radius;
            public float error;
        }

        /// <summary>HmoCluster (48 B). vertices = 전역 정점 인덱스, triangles = la | lb &lt;&lt; 8 | lc &lt;&lt; 16 (런타임 meshlet 배치와 같음).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct Cluster
        {
            public int group;
            public int refined;
            public Vector3 center;
            public float radius;
            public float error;
            public uint vertexOffset, vertexCount;
            public uint triangleOffset, triangleCount;
            public int level;
        }

        public sealed class Output
        {
            public int verifiedGroups, retriedGroups, lockedTerminalGroups; // clusterlod 패치 카운터
            public int dilatedGroups, dilateSkippedGroups;                 // DilateBorders: 민 그룹 / 손실이 3/4 넘어 건너뛴 그룹
            public Group[] groups;
            public Cluster[] clusters;
            public uint[] vertices;
            /// <summary>vertices 와 같은 길이: 그 클러스터가 출력될 때의 정점 위치 (DilateBorders 면 입력과 다를 수 있음).</summary>
            public Vector3[] positions;
            public uint[] triangles;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VersionFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int LastErrorFn(StringBuilder buffer, int size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr BuildFn(ref Settings settings, IntPtr positions, int positionStride, IntPtr attributes, int attributeStride,
                                float[] attributeWeights, int attributeCount, uint protectMask, uint[] indices, int indexCount, int vertexCount, byte[] vertexLock);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetInfoFn(IntPtr h, out int groups, out int clusters, out int vertexRefs, out int triangles);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CopyGroupsFn(IntPtr h, [Out] Group[] output, int capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CopyClustersFn(IntPtr h, [Out] Cluster[] output, int capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CopyUIntsFn(IntPtr h, [Out] uint[] output, int capacity);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void FreeFn(IntPtr h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CopyPositionsFn(IntPtr h, [Out] Vector3[] output, int capacityFloats);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PatchStatsFn(IntPtr h, out int verified, out int retried, out int lockedTerminal, out int dilated, out int dilateSkipped);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", SetLastError = true)] static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        IntPtr m_Module;
        VersionFn m_Version;
        LastErrorFn m_LastError;
        BuildFn m_Build;
        GetInfoFn m_GetInfo;
        CopyGroupsFn m_CopyGroups;
        CopyClustersFn m_CopyClusters;
        CopyUIntsFn m_CopyVertices, m_CopyTriangles;
        CopyPositionsFn m_CopyPositions;
        FreeFn m_Free;
        PatchStatsFn m_PatchStats;

        public int version { get; private set; }
        public string path { get; private set; }

        /// <summary>DLL 의 절대 경로 — 모듈 폴더 (MeshShaderPaths) 아래 Editor/Native~.</summary>
        public static string FullPath => MeshShaderPaths.ToFullPath(MeshShaderPaths.MeshoptDll);

        /// <summary>DLL 을 읽는다. 없거나 버전이 다르면 예외 (메시지에 빌드 방법).</summary>
        public static MeshletLodNative Load()
        {
            string full = FullPath;
            if (!File.Exists(full))
                throw new FileNotFoundException($"{MeshShaderPaths.MeshoptDll} 가 없습니다. {MeshShaderPaths.Source}/Meshopt/build_meshopt.bat 로 빌드하세요.", full);
            IntPtr module = LoadLibraryW(full);
            if (module == IntPtr.Zero)
                throw new InvalidOperationException($"LoadLibrary 실패 ({Marshal.GetLastWin32Error()}): {full}");
            var lib = new MeshletLodNative { m_Module = module, path = full };
            try
            {
                lib.m_Version = lib.Get<VersionFn>("HMO_Version");
                lib.m_LastError = lib.Get<LastErrorFn>("HMO_LastError");
                lib.m_Build = lib.Get<BuildFn>("HMO_Build");
                lib.m_GetInfo = lib.Get<GetInfoFn>("HMO_GetInfo");
                lib.m_CopyGroups = lib.Get<CopyGroupsFn>("HMO_CopyGroups");
                lib.m_CopyClusters = lib.Get<CopyClustersFn>("HMO_CopyClusters");
                lib.m_CopyVertices = lib.Get<CopyUIntsFn>("HMO_CopyVertices");
                lib.m_CopyTriangles = lib.Get<CopyUIntsFn>("HMO_CopyTriangles");
                lib.m_CopyPositions = lib.Get<CopyPositionsFn>("HMO_CopyVertexPositions");
                lib.m_Free = lib.Get<FreeFn>("HMO_Free");
                lib.m_PatchStats = lib.Get<PatchStatsFn>("HMO_GetPatchStats");
                lib.version = lib.m_Version();
                if (lib.version / 10000 != k_WrapperVersion)
                    throw new InvalidOperationException($"HuskyMeshopt 버전 {lib.version / 10000} != {k_WrapperVersion} — build_meshopt.bat 로 다시 빌드하세요.");
                return lib;
            }
            catch
            {
                lib.Dispose();
                throw;
            }
        }

        T Get<T>(string name) where T : Delegate
        {
            IntPtr p = GetProcAddress(m_Module, name);
            if (p == IntPtr.Zero)
                throw new EntryPointNotFoundException($"{name} not found in {path}");
            return Marshal.GetDelegateForFunctionPointer<T>(p);
        }

        public string meshoptimizerVersion => $"{version % 10000 / 1000}.{version % 1000 / 10}";

        public void Dispose()
        {
            if (m_Module != IntPtr.Zero)
            {
                FreeLibrary(m_Module);
                m_Module = IntPtr.Zero;
            }
        }

        /// <summary>
        /// 클러스터 DAG 빌드 (서브메시 하나). vertices 전체를 위치/속성 소스로 쓰고 indices 는 이 서브메시 삼각형.
        /// attributeCount = 노멀 3 (가중치 attributeWeights) 또는 0, protectMask = 노멀 기준 float 오프셋 비트 (UV = 7, 8).
        /// vertexLock = 정점마다 meshopt_SimplifyVertex_* (1 = Lock: 모든 레벨에서 위치 고정, 예: 다른 서브메시와 맞닿은 정점), null 가능.
        /// </summary>
        public Output Build(in Settings settings, MeshletVertex[] vertices, int[] indices, float[] attributeWeights, int attributeCount, uint protectMask, byte[] vertexLock)
        {
            if (m_Module == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(MeshletLodNative));
            var idx = new uint[indices.Length];
            for (int i = 0; i < indices.Length; i++)
                idx[i] = (uint)indices[i];
            int stride = Marshal.SizeOf<MeshletVertex>();
            int normalOffset = (int)Marshal.OffsetOf<MeshletVertex>(nameof(MeshletVertex.normal));
            var pin = GCHandle.Alloc(vertices, GCHandleType.Pinned);
            IntPtr handle = IntPtr.Zero;
            try
            {
                IntPtr basePtr = pin.AddrOfPinnedObject();
                Settings s = settings;
                handle = m_Build(ref s, basePtr, stride, basePtr + normalOffset, stride, attributeWeights ?? new float[3], attributeCount, protectMask,
                                 idx, idx.Length, vertices.Length, vertexLock);
                if (handle == IntPtr.Zero)
                {
                    var sb = new StringBuilder(512);
                    m_LastError(sb, sb.Capacity);
                    throw new InvalidOperationException("HMO_Build 실패: " + sb);
                }
                m_GetInfo(handle, out int groupCount, out int clusterCount, out int vertexRefs, out int triangleCount);
                var output = new Output
                {
                    groups = new Group[groupCount],
                    clusters = new Cluster[clusterCount],
                    vertices = new uint[vertexRefs],
                    positions = new Vector3[vertexRefs],
                    triangles = new uint[triangleCount],
                };
                if (m_CopyGroups(handle, output.groups, groupCount) != groupCount || m_CopyClusters(handle, output.clusters, clusterCount) != clusterCount ||
                    m_CopyVertices(handle, output.vertices, vertexRefs) != vertexRefs || m_CopyTriangles(handle, output.triangles, triangleCount) != triangleCount ||
                    m_CopyPositions(handle, output.positions, vertexRefs * 3) != vertexRefs * 3)
                    throw new InvalidOperationException("HMO_Copy* 실패");
                m_PatchStats(handle, out output.verifiedGroups, out output.retriedGroups, out output.lockedTerminalGroups, out output.dilatedGroups, out output.dilateSkippedGroups);
                return output;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                    m_Free(handle);
                pin.Free();
            }
        }
    }
}
