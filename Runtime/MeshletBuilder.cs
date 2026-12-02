// Unity Mesh → meshlet 변환 / 검증 / 통계 / 디버그 메시 (서브메시별)
//
// 서브메시: 각 서브메시(= 머티리얼 단위)를 독립적으로 분할한다. meshlet 은 서브메시 경계를 넘지 않고,
//   같은 서브메시의 meshlet 은 연속 배치되어 MeshletSubmesh 범위로 기록된다 (서브메시별 DispatchMesh 가능).
//   정점 배열은 메시 전체를 공유한다. Triangles 가 아닌 서브메시(Lines/Points 등)는 건너뛴다.
// 분할: 인접성 기반 그리디 (meshoptimizer buildMeshlets 와 같은 계열)
//   1) 시드 삼각형에서 시작해, 현재 meshlet 정점에 붙은 미사용 삼각형 중
//      score = 새로 필요한 정점 수 + coneWeight·(1 - 노멀 정렬도) + spatialWeight·(중심 거리 / 평균 변 길이)
//      가 가장 작은 것을 정점/삼각형 상한까지 추가한다.
//   2) 인접 후보가 없으면(정점이 분리된 메시) 공간 격자로 가까운 삼각형을 fallbackGap 범위 안에서 채운다.
//   3) 꽉 차면 직전 meshlet 경계(후보)에서 가장 가까운 삼각형을 다음 시드로 삼는다.
// 바운드: AABB 중심 + 최대 거리 구, 노멀 콘은 meshoptimizer computeMeshletBounds 와 같은 방식
//   (cutoff = sqrt(1 - mindp²), apex = center - axis·maxt, 콘 각이 넓으면 cutoff = 1 → 콘 컬링 안 함).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletBuilder
    {
        public sealed class Result
        {
            public MeshletVertex[] vertices;
            /// <summary>정점 색 (원본 메시에 있을 때만, vertices 와 같은 길이). 없으면 null.</summary>
            public Color32[] colors;
            public MeshletDesc[] meshlets;
            public uint[] meshletVertices;
            public uint[] meshletTriangles;
            public MeshletBounds[] bounds;
            public MeshletSubmesh[] submeshes;
            /// <summary>클러스터 LOD (MeshletLodBuilder 가 채움, 일반 빌드는 null).</summary>
            public MeshletLod[] lods;
            public MeshletLodGroup[] lodGroups;
            public int lodLevelCount;
            public string lodInfo;
            public Bounds localBounds;
            public int sourceTriangleCount;
            public float buildMilliseconds;
            public bool faceNormalsFlipped;
            public bool hasUVs;
            public bool hasTangents;
            public string info;
        }

        /// <summary>
        /// 메시에서 읽은 원본 데이터. submeshIndices[s] 는 Triangles 토폴로지일 때만 채워진다 (아니면 빈 배열).
        /// uvs / tangents 는 null 가능 (없으면 0). tangents 는 원본에 없고 UV 가 있으면 RecalculateTangents 로 만든다.
        /// </summary>
        public sealed class SourceMesh
        {
            public string name;
            public Vector3[] positions;
            public Vector3[] normals;
            public Vector2[] uvs;
            public Vector4[] tangents;
            /// <summary>정점 색 (메시에 Color 속성이 있을 때만). 없으면 null.</summary>
            public Color32[] colors;
            public bool generatedTangents;
            public int[][] submeshIndices;
            public MeshTopology[] topologies;

            public int submeshCount => submeshIndices.Length;

            public int triangleCount
            {
                get
                {
                    int n = 0;
                    foreach (var s in submeshIndices) n += s.Length / 3;
                    return n;
                }
            }
        }

        // ------------------------------------------------------------------
        // Mesh 읽기
        // ------------------------------------------------------------------

        public static bool TryReadMesh(Mesh mesh, out SourceMesh source, out string error)
        {
            source = null;
            error = null;
            if (mesh == null)
            {
                error = "Mesh 가 없습니다.";
                return false;
            }
            if (!mesh.isReadable && !Application.isEditor)
            {
                error = $"'{mesh.name}' 은 Read/Write 가 꺼져 있어 런타임에 읽을 수 없습니다.";
                return false;
            }

            var positions = mesh.vertices;
            var normals = mesh.normals;
            var uvs = mesh.uv;
            var tangents = mesh.tangents;
            bool hasNormals = normals != null && normals.Length == positions.Length;
            bool hasUVs = uvs != null && uvs.Length == positions.Length;
            bool hasTangents = tangents != null && tangents.Length == positions.Length;
            bool generatedTangents = false;
            if (!hasNormals || (!hasTangents && hasUVs))
            {
                // 노멀/탄젠트가 없으면 복사본에서 계산 (탄젠트 계산은 노멀 + UV0 필요)
                var copy = UnityEngine.Object.Instantiate(mesh);
                if (!hasNormals)
                {
                    copy.RecalculateNormals();
                    normals = copy.normals;
                }
                if (!hasTangents && hasUVs)
                {
                    copy.RecalculateTangents();
                    tangents = copy.tangents;
                    hasTangents = generatedTangents = tangents != null && tangents.Length == positions.Length;
                }
                if (Application.isPlaying) UnityEngine.Object.Destroy(copy);
                else UnityEngine.Object.DestroyImmediate(copy);
            }

            int subCount = mesh.subMeshCount;
            var submeshIndices = new int[subCount][];
            var topologies = new MeshTopology[subCount];
            int triangles = 0;
            for (int s = 0; s < subCount; s++)
            {
                topologies[s] = mesh.GetTopology(s);
                submeshIndices[s] = topologies[s] == MeshTopology.Triangles ? mesh.GetIndices(s, true) : new int[0];
                triangles += submeshIndices[s].Length / 3;
            }
            if (positions.Length == 0 || triangles == 0)
            {
                error = $"'{mesh.name}' 에 삼각형이 없습니다.";
                return false;
            }

            Color32[] colors = mesh.HasVertexAttribute(VertexAttribute.Color) ? mesh.colors32 : null;
            source = new SourceMesh
            {
                name = mesh.name,
                positions = positions,
                normals = normals,
                uvs = hasUVs ? uvs : null,
                tangents = hasTangents ? tangents : null,
                colors = colors != null && colors.Length == positions.Length ? colors : null,
                generatedTangents = generatedTangents,
                submeshIndices = submeshIndices,
                topologies = topologies,
            };
            return true;
        }

        public static Result Build(Mesh mesh, MeshletBuildSettings settings, Action<float> progress = null)
        {
            if (!TryReadMesh(mesh, out var source, out string error))
                throw new InvalidOperationException(error);
            return Build(source, settings, progress);
        }

        /// <summary>서브메시 하나짜리로 취급해 빌드 (단일 인덱스 배열).</summary>
        public static Result Build(Vector3[] positions, Vector3[] normals, int[] indices, MeshletBuildSettings settings, Action<float> progress = null) =>
            Build(new SourceMesh
            {
                name = "Mesh",
                positions = positions,
                normals = normals,
                submeshIndices = new[] { indices },
                topologies = new[] { MeshTopology.Triangles },
            }, settings, progress);

        // ------------------------------------------------------------------
        // 빌드 (서브메시별 분할)
        // ------------------------------------------------------------------

        public static Result Build(SourceMesh src, MeshletBuildSettings settings, Action<float> progress = null)
        {
            var sw = Stopwatch.StartNew();
            Vector3[] positions = src.positions, normals = src.normals;
            int maxV = Mathf.Clamp(settings.maxVertices, 3, 128);
            int maxT = Mathf.Clamp(settings.maxTriangles, 1, 128);
            int vertexCount = positions.Length;
            int totalTriangles = src.triangleCount;

            // 1) 메시 전체 기준: 와인딩 규약(면 노멀 vs 정점 노멀) / 평균 변 길이
            bool flipped = DetectFlippedWinding(src, out float avgEdge, out int agree, out int disagree);

            // 2) 서브메시별 분할 (정점 배열 공유)
            var ctx = new PartitionContext
            {
                positions = positions,
                localIndex = new int[vertexCount],
                maxV = maxV,
                maxT = maxT,
                avgEdge = avgEdge,
                flipped = flipped,
                settings = settings,
                meshlets = new List<MeshletDesc>(totalTriangles / Math.Max(1, maxT) + 16),
                meshletVertices = new List<uint>(totalTriangles),
                meshletTriangles = new List<uint>(totalTriangles),
                bounds = new List<MeshletBounds>(totalTriangles / Math.Max(1, maxT) + 16),
                totalTriangles = totalTriangles,
                progress = progress,
            };
            for (int v = 0; v < vertexCount; v++) ctx.localIndex[v] = -1;

            var submeshes = new MeshletSubmesh[src.submeshCount];
            var perSubmesh = new StringBuilder();
            for (int s = 0; s < src.submeshCount; s++)
            {
                int[] indices = src.submeshIndices[s];
                int start = ctx.meshlets.Count;
                if (src.topologies[s] == MeshTopology.Triangles && indices.Length >= 3)
                    PartitionSubmesh(ctx, indices, (uint)s);
                submeshes[s] = new MeshletSubmesh
                {
                    meshletOffset = (uint)start,
                    meshletCount = (uint)(ctx.meshlets.Count - start),
                    triangleCount = (uint)(indices.Length / 3),
                    topology = src.topologies[s],
                };
                perSubmesh.Append(s == 0 ? "" : ", ")
                          .Append(src.topologies[s] == MeshTopology.Triangles ? $"#{s}:{submeshes[s].meshletCount}" : $"#{s}:skip({src.topologies[s]})");
            }

            var vertices = BuildVertexArray(src, out Bounds localBounds);
            Vector2[] uvs = src.uvs;
            Vector4[] tangents = src.tangents;
            string attributes = $"uv {(uvs != null ? "O" : "X")}, tangent {(tangents == null ? "X" : src.generatedTangents ? "generated" : "O")}" +
                                $", color {(src.colors != null ? "O" : "X")}";

            sw.Stop();
            return new Result
            {
                vertices = vertices,
                colors = src.colors,
                meshlets = ctx.meshlets.ToArray(),
                meshletVertices = ctx.meshletVertices.ToArray(),
                meshletTriangles = ctx.meshletTriangles.ToArray(),
                bounds = ctx.bounds.ToArray(),
                submeshes = submeshes,
                localBounds = localBounds,
                sourceTriangleCount = totalTriangles,
                buildMilliseconds = (float)sw.Elapsed.TotalMilliseconds,
                faceNormalsFlipped = flipped,
                hasUVs = uvs != null,
                hasTangents = tangents != null,
                info = $"{ctx.meshlets.Count} meshlets in {src.submeshCount} submesh(es) [{perSubmesh}] " +
                       $"(max {maxV}v/{maxT}t, cone {settings.coneWeight:0.##}, spatial {settings.spatialWeight:0.##}, " +
                       $"gap {(settings.fallbackGap <= 0f ? "∞" : settings.fallbackGap.ToString("0.#"))}), " +
                       $"{sw.Elapsed.TotalMilliseconds:0} ms, face normals {(flipped ? "flipped" : "as-is")} ({agree}/{agree + disagree} agree), {attributes}",
            };
        }

        sealed class PartitionContext
        {
            public Vector3[] positions;
            public int[] localIndex; // 전역 정점 → 현재 meshlet 로컬 인덱스 (-1 = 없음). 서브메시 간 재사용
            public int maxV, maxT;
            public float avgEdge;
            public bool flipped;
            public MeshletBuildSettings settings;
            public List<MeshletDesc> meshlets;
            public List<uint> meshletVertices, meshletTriangles;
            public List<MeshletBounds> bounds;
            public int totalTriangles, doneTriangles;
            public Action<float> progress;
        }

        static void PartitionSubmesh(PartitionContext ctx, int[] indices, uint submesh)
        {
            Vector3[] positions = ctx.positions;
            int[] localIndex = ctx.localIndex;
            int maxV = ctx.maxV, maxT = ctx.maxT;
            float avgEdge = ctx.avgEdge;
            var settings = ctx.settings;
            int vertexCount = positions.Length;
            int triCount = indices.Length / 3;

            var triNormal = new Vector3[triCount];
            var triCenter = new Vector3[triCount];
            for (int t = 0; t < triCount; t++)
            {
                Vector3 pa = positions[indices[3 * t]], pb = positions[indices[3 * t + 1]], pc = positions[indices[3 * t + 2]];
                Vector3 n = Vector3.Cross(pb - pa, pc - pa);
                float len = n.magnitude;
                triNormal[t] = len > 1e-20f ? (ctx.flipped ? -n : n) / len : Vector3.zero;
                triCenter[t] = (pa + pb + pc) / 3f;
            }

            // 정점 → 삼각형 인접 (CSR, 이 서브메시 삼각형만)
            var adjOffset = new int[vertexCount + 1];
            for (int i = 0; i < triCount * 3; i++)
                adjOffset[indices[i] + 1]++;
            for (int v = 0; v < vertexCount; v++)
                adjOffset[v + 1] += adjOffset[v];
            var adj = new int[triCount * 3];
            var fill = (int[])adjOffset.Clone();
            for (int i = 0; i < triCount * 3; i++)
                adj[fill[indices[i]]++] = i / 3;

            var emitted = new bool[triCount];
            var candStamp = new int[triCount];
            for (int t = 0; t < triCount; t++) candStamp[t] = -1;

            var mlVerts = new List<int>(maxV);
            var mlTris = new List<int>(maxT);
            var candidates = new List<int>(512);
            var seeds = new List<int>(512);
            var grid = new TriangleGrid(triCenter, avgEdge);

            int emittedCount = 0, scan = 0, meshletId = 0;
            Vector3 centerSum = Vector3.zero, normalSum = Vector3.zero, prevCenter = Vector3.zero;
            Vector3 extentMin = Vector3.zero, extentMax = Vector3.zero;
            bool hasPrev = false;
            int reportStep = Math.Max(1, ctx.totalTriangles / 50);
            int nextReport = ctx.doneTriangles + reportStep;

            void AddTriangle(int t)
            {
                emitted[t] = true;
                emittedCount++;
                grid.Remove(t);
                if (mlTris.Count == 0)
                    extentMin = extentMax = positions[indices[3 * t]];
                mlTris.Add(t);
                centerSum += triCenter[t];
                normalSum += triNormal[t];
                for (int k = 0; k < 3; k++)
                {
                    int v = indices[3 * t + k];
                    extentMin = Vector3.Min(extentMin, positions[v]);
                    extentMax = Vector3.Max(extentMax, positions[v]);
                    if (localIndex[v] >= 0)
                        continue;
                    localIndex[v] = mlVerts.Count;
                    mlVerts.Add(v);
                    for (int j = adjOffset[v]; j < adjOffset[v + 1]; j++)
                    {
                        int at = adj[j];
                        if (!emitted[at] && candStamp[at] != meshletId)
                        {
                            candStamp[at] = meshletId;
                            candidates.Add(at);
                        }
                    }
                }
            }

            int NewVertexCount(int t)
            {
                int a = indices[3 * t], b = indices[3 * t + 1], c = indices[3 * t + 2];
                int n = localIndex[a] < 0 ? 1 : 0;
                if (b != a && localIndex[b] < 0) n++;
                if (c != a && c != b && localIndex[c] < 0) n++;
                return n;
            }

            while (emittedCount < triCount)
            {
                // 시드: 직전 meshlet 경계 후보 중 가장 가까운 것 → 공간상 가장 가까운 미사용 삼각형 → 순차 스캔
                int seed = -1;
                if (hasPrev)
                {
                    float best = float.MaxValue;
                    foreach (int c in seeds)
                    {
                        if (emitted[c]) continue;
                        float d = (triCenter[c] - prevCenter).sqrMagnitude;
                        if (d < best) { best = d; seed = c; }
                    }
                    if (seed < 0)
                        seed = grid.FindNearest(prevCenter, null);
                }
                if (seed < 0)
                {
                    while (emitted[scan]) scan++;
                    seed = scan;
                }

                mlVerts.Clear();
                mlTris.Clear();
                candidates.Clear();
                centerSum = Vector3.zero;
                normalSum = Vector3.zero;
                AddTriangle(seed);

                while (mlTris.Count < maxT)
                {
                    Vector3 center = centerSum / mlTris.Count;
                    Vector3 axis = normalSum.sqrMagnitude > 1e-12f ? normalSum.normalized : Vector3.zero;
                    int bestTri = -1;
                    float bestScore = float.MaxValue;
                    for (int i = candidates.Count - 1; i >= 0; i--)
                    {
                        int t = candidates[i];
                        if (emitted[t])
                        {
                            candidates[i] = candidates[candidates.Count - 1];
                            candidates.RemoveAt(candidates.Count - 1);
                            continue;
                        }
                        int extra = NewVertexCount(t);
                        if (mlVerts.Count + extra > maxV)
                            continue;
                        float score = extra
                                      + settings.coneWeight * (1f - Vector3.Dot(triNormal[t], axis))
                                      + settings.spatialWeight * Vector3.Distance(triCenter[t], center) / avgEdge;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestTri = t;
                        }
                    }
                    if (bestTri < 0)
                    {
                        // 인접 후보가 없거나 다 안 들어감 → meshlet 중심에서 가장 가까운, 정점 한도에 맞는 미사용 삼각형
                        int room = maxV - mlVerts.Count;
                        float limit = settings.fallbackGap <= 0f
                            ? float.MaxValue
                            : (extentMax - extentMin).magnitude * 0.5f + settings.fallbackGap * avgEdge;
                        bestTri = room > 0 ? grid.FindNearest(center, t => NewVertexCount(t) <= room, limit) : -1;
                    }
                    if (bestTri < 0)
                        break;
                    AddTriangle(bestTri);
                }

                // meshlet 확정
                ctx.meshlets.Add(new MeshletDesc
                {
                    vertexOffset = (uint)ctx.meshletVertices.Count,
                    vertexCount = (uint)mlVerts.Count,
                    triangleOffset = (uint)ctx.meshletTriangles.Count,
                    triangleCount = (uint)mlTris.Count,
                });
                foreach (int v in mlVerts)
                    ctx.meshletVertices.Add((uint)v);
                foreach (int t in mlTris)
                {
                    uint la = (uint)localIndex[indices[3 * t]];
                    uint lb = (uint)localIndex[indices[3 * t + 1]];
                    uint lc = (uint)localIndex[indices[3 * t + 2]];
                    ctx.meshletTriangles.Add(la | (lb << 8) | (lc << 16));
                }
                MeshletBounds bounds = ComputeBounds(positions, indices, triNormal, mlVerts, mlTris);
                bounds.submesh = submesh;
                ctx.bounds.Add(bounds);

                prevCenter = centerSum / mlTris.Count;
                hasPrev = true;
                seeds.Clear();
                foreach (int c in candidates)
                    if (!emitted[c]) seeds.Add(c);
                foreach (int v in mlVerts)
                    localIndex[v] = -1;
                meshletId++;

                if (ctx.progress != null && ctx.doneTriangles + emittedCount >= nextReport)
                {
                    nextReport += reportStep;
                    ctx.progress((ctx.doneTriangles + emittedCount) / (float)ctx.totalTriangles);
                }
            }
            ctx.doneTriangles += triCount;
        }

        /// <summary>
        /// 삼각형 중심점의 균일 격자. 셀마다 '살아 있는(미사용)' 삼각형만 유지(swap-remove)해서
        /// 껍질(shell) 단위로 넓혀가며 가장 가까운 미사용 삼각형을 찾는다.
        /// </summary>
        sealed class TriangleGrid
        {
            readonly Vector3[] m_Centers;
            readonly Vector3 m_Origin;
            readonly float m_InvCell, m_Cell;
            readonly int m_Nx, m_Ny, m_Nz;
            readonly int[] m_CellStart, m_CellLive, m_Items, m_Slot, m_TriCell;
            readonly int[] m_Live, m_LivePos; // 전역 미사용 목록 (남은 삼각형이 적을 때 선형 검색)
            int m_LiveTotal;

            public TriangleGrid(Vector3[] centers, float avgEdge)
            {
                m_Centers = centers;
                int n = centers.Length;
                Vector3 min = centers[0], max = centers[0];
                foreach (var c in centers) { min = Vector3.Min(min, c); max = Vector3.Max(max, c); }
                Vector3 size = max - min;
                float cell = Mathf.Max(avgEdge * 2f, Mathf.Max(size.x, Mathf.Max(size.y, size.z)) / 256f, 1e-5f);
                for (int guard = 0; guard < 32; guard++) // 셀 수 상한 (메모리)
                {
                    long cells = (long)(size.x / cell + 1) * (long)(size.y / cell + 1) * (long)(size.z / cell + 1);
                    if (cells <= 4_000_000) break;
                    cell *= 1.5f;
                }
                m_Cell = cell;
                m_InvCell = 1f / cell;
                m_Origin = min;
                m_Nx = (int)(size.x * m_InvCell) + 1;
                m_Ny = (int)(size.y * m_InvCell) + 1;
                m_Nz = (int)(size.z * m_InvCell) + 1;
                int cellCount = m_Nx * m_Ny * m_Nz;

                m_TriCell = new int[n];
                m_CellStart = new int[cellCount + 1];
                for (int t = 0; t < n; t++)
                {
                    m_TriCell[t] = CellOf(centers[t]);
                    m_CellStart[m_TriCell[t] + 1]++;
                }
                for (int c = 0; c < cellCount; c++)
                    m_CellStart[c + 1] += m_CellStart[c];
                m_CellLive = new int[cellCount];
                m_Items = new int[n];
                m_Slot = new int[n];
                for (int t = 0; t < n; t++)
                {
                    int c = m_TriCell[t];
                    int slot = m_CellStart[c] + m_CellLive[c]++;
                    m_Items[slot] = t;
                    m_Slot[t] = slot;
                }
                m_Live = new int[n];
                m_LivePos = new int[n];
                for (int t = 0; t < n; t++)
                {
                    m_Live[t] = t;
                    m_LivePos[t] = t;
                }
                m_LiveTotal = n;
            }

            static int Clamp(int v, int hi) => v < 0 ? 0 : (v >= hi ? hi - 1 : v);

            int CellOf(Vector3 p)
            {
                int x = Clamp((int)((p.x - m_Origin.x) * m_InvCell), m_Nx);
                int y = Clamp((int)((p.y - m_Origin.y) * m_InvCell), m_Ny);
                int z = Clamp((int)((p.z - m_Origin.z) * m_InvCell), m_Nz);
                return (z * m_Ny + y) * m_Nx + x;
            }

            public void Remove(int t)
            {
                int c = m_TriCell[t];
                int slot = m_Slot[t];
                if (slot < 0) return;
                int last = m_CellStart[c] + --m_CellLive[c];
                int moved = m_Items[last];
                m_Items[slot] = moved;
                m_Slot[moved] = slot;
                m_Items[last] = t;
                m_Slot[t] = -1;

                int pos = m_LivePos[t];
                int tail = m_Live[--m_LiveTotal];
                m_Live[pos] = tail;
                m_LivePos[tail] = pos;
                m_Live[m_LiveTotal] = t;
                m_LivePos[t] = m_LiveTotal;
            }

            public int FindNearest(Vector3 p, Func<int, bool> accept, float maxDistance = float.MaxValue)
            {
                if (m_LiveTotal == 0) return -1;
                float maxD2 = maxDistance >= float.MaxValue ? float.MaxValue : maxDistance * maxDistance;
                int cx = Clamp((int)((p.x - m_Origin.x) * m_InvCell), m_Nx);
                int cy = Clamp((int)((p.y - m_Origin.y) * m_InvCell), m_Ny);
                int cz = Clamp((int)((p.z - m_Origin.z) * m_InvCell), m_Nz);
                int maxR = Mathf.Max(m_Nx, Mathf.Max(m_Ny, m_Nz));
                int best = -1;
                float bestD = maxD2; // 허용 거리 밖은 처음부터 제외
                for (int r = 0; r <= maxR; r++)
                {
                    if (r > 0 && (r - 1) * m_Cell > maxDistance) // 이번 껍질의 모든 점이 허용 거리 밖
                        return best;
                    if (r > 1 && 24L * r * r > m_LiveTotal) // 껍질 셀 수 > 남은 삼각형 수 → 선형 검색이 더 쌈
                    {
                        for (int i = 0; i < m_LiveTotal; i++)
                        {
                            int t = m_Live[i];
                            float d = (m_Centers[t] - p).sqrMagnitude;
                            if (d < bestD && (accept == null || accept(t)))
                            {
                                bestD = d;
                                best = t;
                            }
                        }
                        return best;
                    }
                    for (int z = cz - r; z <= cz + r; z++)
                    {
                        if (z < 0 || z >= m_Nz) continue;
                        for (int y = cy - r; y <= cy + r; y++)
                        {
                            if (y < 0 || y >= m_Ny) continue;
                            bool zyShell = Math.Abs(z - cz) == r || Math.Abs(y - cy) == r;
                            for (int x = cx - r; x <= cx + r; x++)
                            {
                                if (x < 0 || x >= m_Nx) continue;
                                if (!zyShell && Math.Abs(x - cx) != r) continue; // 껍질 셀만
                                int c = (z * m_Ny + y) * m_Nx + x;
                                int start = m_CellStart[c], end = start + m_CellLive[c];
                                for (int i = start; i < end; i++)
                                {
                                    int t = m_Items[i];
                                    float d = (m_Centers[t] - p).sqrMagnitude;
                                    if (d < bestD && (accept == null || accept(t)))
                                    {
                                        bestD = d;
                                        best = t;
                                    }
                                }
                            }
                        }
                    }
                    // 다음 껍질의 모든 점은 r·cell 이상 떨어져 있으므로 그보다 가까운 후보가 있으면 종료
                    if (best >= 0 && bestD <= (r * m_Cell) * (r * m_Cell))
                        return best;
                }
                return best;
            }
        }

        static MeshletBounds ComputeBounds(Vector3[] positions, int[] indices, Vector3[] triNormal, List<int> verts, List<int> tris)
        {
            Vector3 min = positions[verts[0]], max = min;
            foreach (int v in verts)
            {
                min = Vector3.Min(min, positions[v]);
                max = Vector3.Max(max, positions[v]);
            }
            Vector3 center = (min + max) * 0.5f;
            float radius = 0f;
            foreach (int v in verts)
                radius = Mathf.Max(radius, (positions[v] - center).magnitude);

            var b = new MeshletBounds { center = center, radius = radius, coneApex = center, coneAxis = Vector3.up, coneCutoff = 1f };

            Vector3 axisSum = Vector3.zero;
            foreach (int t in tris)
                axisSum += triNormal[t];
            if (axisSum.sqrMagnitude < 1e-12f)
                return b;
            Vector3 axis = axisSum.normalized;

            float mindp = 1f;
            foreach (int t in tris)
            {
                if (triNormal[t] == Vector3.zero) continue;
                mindp = Mathf.Min(mindp, Vector3.Dot(triNormal[t], axis));
            }
            b.coneAxis = axis;
            if (mindp <= 0.1f)
                return b; // 노멀이 너무 퍼져 있음 → 콘 컬링 불가 (cutoff = 1)

            float maxt = 0f;
            foreach (int t in tris)
            {
                Vector3 n = triNormal[t];
                if (n == Vector3.zero) continue;
                Vector3 p0 = positions[indices[3 * t]];
                float dc = Vector3.Dot(center - p0, n);
                float dn = Vector3.Dot(axis, n);
                maxt = Mathf.Max(maxt, dc / dn);
            }
            b.coneApex = center - axis * maxt;
            b.coneCutoff = Mathf.Sqrt(1f - mindp * mindp);
            return b;
        }

        // ------------------------------------------------------------------
        // 공용 도우미 (MeshletLodBuilder 등 다른 빌더가 같은 규약을 쓰도록)
        // ------------------------------------------------------------------

        /// <summary>
        /// 면 노멀(와인딩)이 정점 노멀과 대부분 반대인가 — true 면 콘 계산 시 면 노멀을 뒤집는다 (MeshletAsset.faceNormalsFlipped).
        /// avgEdge = 평균 변 길이 (메시 전체).
        /// </summary>
        public static bool DetectFlippedWinding(SourceMesh src, out float avgEdge) => DetectFlippedWinding(src, out avgEdge, out _, out _);

        public static bool DetectFlippedWinding(SourceMesh src, out float avgEdge, out int agree, out int disagree)
        {
            Vector3[] positions = src.positions, normals = src.normals;
            agree = 0;
            disagree = 0;
            double edgeSum = 0;
            foreach (int[] indices in src.submeshIndices)
            {
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    Vector3 pa = positions[a], pb = positions[b], pc = positions[c];
                    Vector3 n = Vector3.Cross(pb - pa, pc - pa);
                    edgeSum += (pb - pa).magnitude + (pc - pb).magnitude + (pa - pc).magnitude;
                    if (n.sqrMagnitude <= 1e-40f) continue;
                    float d = Vector3.Dot(n, normals[a] + normals[b] + normals[c]);
                    if (d > 0) agree++;
                    else if (d < 0) disagree++;
                }
            }
            avgEdge = Mathf.Max(1e-6f, (float)(edgeSum / Math.Max(1, 3 * src.triangleCount)));
            return disagree > agree;
        }

        /// <summary>
        /// 이미 빌드된 에셋에 원본 메시의 정점 색만 붙인다 (형상 / meshlet / LOD 는 그대로 — 다시 빌드하지 않는다).
        /// 에셋 정점 [0, 원본 정점 수) 는 원본 정점과 1:1 이고, 그 뒤 (LOD 면적 보존으로 위치가 밀린 복사본) 는 노멀 / 탄젠트 / UV 가
        /// 같은 원본 정점 중 가장 가까운 것의 색을 쓴다. 반환: 붙였는가 (원본에 정점 색이 없거나 정점이 맞지 않으면 false + reason).
        /// </summary>
#if UNITY_EDITOR
        public static bool AttachVertexColors(MeshletAsset asset, out string reason) =>
            AttachVertexColors(asset, asset != null ? asset.sourceMesh : null, out reason);
#endif

        /// <summary>AttachVertexColors 와 같고 원본 메시를 직접 받는다 (MeshletAsset.sourceMesh 는 에디터 전용 필드).</summary>
        public static bool AttachVertexColors(MeshletAsset asset, Mesh sourceMesh, out string reason)
        {
            reason = null;
            if (asset == null || !asset.isValid) { reason = "에셋이 유효하지 않습니다."; return false; }
            if (!TryReadMesh(sourceMesh, out SourceMesh src, out reason))
                return false;
            if (src.colors == null) { reason = $"원본 메시 '{src.name}' 에 정점 색이 없습니다."; return false; }
            int n = src.positions.Length;
            MeshletVertex[] v = asset.vertices;
            if (v.Length < n) { reason = $"에셋 정점 수 ({v.Length}) 가 원본 ({n}) 보다 적습니다 — 다시 빌드해야 합니다."; return false; }
            for (int i = 0; i < n; i++)
                if (v[i].position != src.positions[i])
                {
                    reason = $"에셋 정점 {i} 의 위치가 원본 메시와 다릅니다 (원본이 바뀜) — 다시 빌드해야 합니다.";
                    return false;
                }
            var colors = new Color32[v.Length];
            Array.Copy(src.colors, colors, n);
            if (v.Length > n)
            {
                // 복사본: (노멀, 탄젠트, UV) 가 같은 원본 정점들 중 위치가 가장 가까운 것
                var byAttributes = new Dictionary<(Vector3, Vector4, Vector2), List<int>>();
                for (int i = 0; i < n; i++)
                {
                    var key = (v[i].normal, v[i].tangent, v[i].uv);
                    if (!byAttributes.TryGetValue(key, out List<int> list))
                        byAttributes.Add(key, list = new List<int>(1));
                    list.Add(i);
                }
                for (int i = n; i < v.Length; i++)
                {
                    if (!byAttributes.TryGetValue((v[i].normal, v[i].tangent, v[i].uv), out List<int> list))
                    {
                        reason = $"에셋 정점 {i} (LOD 복사본) 의 원본 정점을 찾지 못했습니다 — 다시 빌드해야 합니다.";
                        return false;
                    }
                    int best = list[0];
                    float bestDistance = float.MaxValue;
                    foreach (int s in list)
                    {
                        float d = (src.positions[s] - v[i].position).sqrMagnitude;
                        if (d < bestDistance) { bestDistance = d; best = s; }
                    }
                    colors[i] = src.colors[best];
                }
            }
            asset.colors = colors;
            asset.version++;   // GPU 버퍼 다시 올림 (MeshletGpuAsset.Refresh)
            return true;
        }

        /// <summary>GPU 정점 배열 (48 B) + 로컬 바운드.</summary>
        public static MeshletVertex[] BuildVertexArray(SourceMesh src, out Bounds localBounds)
        {
            Vector3[] positions = src.positions, normals = src.normals;
            Vector2[] uvs = src.uvs;
            Vector4[] tangents = src.tangents;
            var vertices = new MeshletVertex[positions.Length];
            localBounds = new Bounds(positions.Length > 0 ? positions[0] : Vector3.zero, Vector3.zero);
            for (int v = 0; v < positions.Length; v++)
            {
                vertices[v] = new MeshletVertex
                {
                    position = positions[v],
                    normal = normals[v],
                    tangent = tangents != null ? tangents[v] : Vector4.zero,
                    uv = uvs != null ? uvs[v] : Vector2.zero,
                };
                localBounds.Encapsulate(positions[v]);
            }
            return vertices;
        }

        /// <summary>
        /// 삼각형 목록(전역 정점 인덱스 3개씩)의 컬링 바운드 — 일반 빌드와 같은 방식 (AABB 중심 구 + 보수적 노멀 콘).
        /// </summary>
        public static MeshletBounds ComputeClusterBounds(Vector3[] positions, int[] triangleVertices, int triangleCount, bool flipped)
        {
            var triNormal = new Vector3[triangleCount];
            var tris = new List<int>(triangleCount);
            var verts = new List<int>(triangleCount * 3);
            var seen = new HashSet<int>();
            for (int t = 0; t < triangleCount; t++)
            {
                Vector3 pa = positions[triangleVertices[3 * t]], pb = positions[triangleVertices[3 * t + 1]], pc = positions[triangleVertices[3 * t + 2]];
                Vector3 n = Vector3.Cross(pb - pa, pc - pa);
                float len = n.magnitude;
                triNormal[t] = len > 1e-20f ? (flipped ? -n : n) / len : Vector3.zero;
                tris.Add(t);
                for (int k = 0; k < 3; k++)
                    if (seen.Add(triangleVertices[3 * t + k]))
                        verts.Add(triangleVertices[3 * t + k]);
            }
            return ComputeBounds(positions, triangleVertices, triNormal, verts, tris);
        }

        // ------------------------------------------------------------------
        // 검증
        // ------------------------------------------------------------------

        public sealed class ValidationReport
        {
            public bool ok;
            public int errorCount;
            public readonly List<string> messages = new List<string>();
            public string Summary => (ok ? "OK" : $"FAILED ({errorCount} errors)") + (messages.Count > 0 ? "\n" + string.Join("\n", messages) : string.Empty);
        }

        /// <summary>
        /// 서브메시마다 원본과 비교: 그 서브메시의 모든 삼각형(와인딩 포함)이 그 서브메시의 meshlet 범위 안에 정확히 한 번씩 있는지,
        /// 범위가 연속/겹침 없이 전체 meshlet 을 덮는지, meshlet 의 submesh 태그, 상한/로컬 인덱스/중복 정점,
        /// 바운딩 구가 정점을 모두 포함하는지, 노멀 콘이 보수적인지(모든 면 노멀을 포함) 검사한다.
        /// </summary>
        public static ValidationReport Validate(MeshletAsset asset, SourceMesh source, int maxMessages = 20)
        {
            var report = new ValidationReport();
            void Error(string msg)
            {
                report.errorCount++;
                if (report.messages.Count < maxMessages) report.messages.Add(msg);
            }

            int maxV = asset.maxVertices, maxT = asset.maxTriangles;
            if (asset.submeshCount != source.submeshCount)
                Error($"submesh count {asset.submeshCount} != source {source.submeshCount} (Rebuild 필요)");

            // 정점 속성 (머티리얼 셰이딩용 UV/탄젠트)
            // LOD 에셋은 면적 보존(areaPreservation)으로 밀린 상위 레벨 전용 정점이 원본 정점 뒤에 붙을 수 있다 (2026-11-27)
            if (asset.hasLod ? asset.vertices.Length < source.positions.Length : asset.vertices.Length != source.positions.Length)
                Error($"vertex count {asset.vertices.Length} != source {source.positions.Length} (Rebuild 필요)");
            else if (!asset.hasMaterialAttributes)
                Error($"정점 포맷 {asset.formatVersion} (UV/탄젠트 없음) — 머티리얼 셰이딩을 쓰려면 Rebuild 필요");
            else
            {
                int uvMismatch = 0, tangentMismatch = 0;
                for (int v = 0; v < source.positions.Length; v++)
                {
                    Vector2 uv = source.uvs != null ? source.uvs[v] : Vector2.zero;
                    Vector4 t = source.tangents != null ? source.tangents[v] : Vector4.zero;
                    if (asset.vertices[v].uv != uv) uvMismatch++;
                    if (asset.vertices[v].tangent != t) tangentMismatch++;
                }
                if (uvMismatch > 0) Error($"UV {uvMismatch:N0}개가 원본과 다름 (Rebuild 필요)");
                if (tangentMismatch > 0) Error($"tangent {tangentMismatch:N0}개가 원본과 다름 (Rebuild 필요)");
            }

            var seen = new HashSet<uint>();
            int totalTris = 0;
            uint expectedOffset = 0;
            int subCount = Mathf.Min(asset.submeshCount, source.submeshCount);
            var summary = new StringBuilder();

            for (int s = 0; s < subCount; s++)
            {
                MeshletSubmesh sub = asset.GetSubmesh(s);
                int[] srcIdx = source.submeshIndices[s];
                if (sub.meshletOffset != expectedOffset)
                    Error($"submesh {s}: meshletOffset {sub.meshletOffset} != expected {expectedOffset} (범위가 연속이 아님)");
                expectedOffset = sub.meshletOffset + sub.totalMeshletCount;
                if (sub.topology != source.topologies[s])
                    Error($"submesh {s}: topology {sub.topology} != source {source.topologies[s]}");
                if (sub.skipped)
                {
                    if (sub.meshletCount != 0) Error($"submesh {s}: {sub.topology} 인데 meshlet {sub.meshletCount}개");
                    summary.Append($" #{s}:skip");
                    continue;
                }
                if (sub.triangleCount != srcIdx.Length / 3)
                    Error($"submesh {s}: triangleCount {sub.triangleCount} != source {srcIdx.Length / 3}");

                var counts = new Dictionary<(int, int, int), int>(srcIdx.Length / 3);
                for (int i = 0; i + 2 < srcIdx.Length; i += 3)
                {
                    var key = Canonical(srcIdx[i], srcIdx[i + 1], srcIdx[i + 2]);
                    counts.TryGetValue(key, out int n);
                    counts[key] = n + 1;
                }

                int subTris = 0, lodTris = 0;
                for (uint mi = sub.meshletOffset; mi < sub.meshletOffset + sub.totalMeshletCount && mi < asset.meshlets.Length; mi++)
                {
                    int m = (int)mi;
                    // 레벨 0 = 원본 삼각형을 정확히 한 번씩. LOD 레벨(단순화 결과)은 구조/바운드/콘만 검사 (DAG 검사는 MeshletLodValidator)
                    bool baseLevel = mi < sub.meshletOffset + sub.meshletCount;
                    MeshletDesc d = asset.meshlets[m];
                    MeshletBounds b = asset.bounds[m];
                    if (b.submesh != s) Error($"meshlet {m}: submesh tag {b.submesh} != {s}");
                    if (d.vertexCount == 0 || d.vertexCount > maxV) Error($"meshlet {m}: vertexCount {d.vertexCount} (max {maxV})");
                    if (d.triangleCount == 0 || d.triangleCount > maxT) Error($"meshlet {m}: triangleCount {d.triangleCount} (max {maxT})");
                    if (d.vertexOffset + d.vertexCount > asset.meshletVertices.Length || d.triangleOffset + d.triangleCount > asset.meshletTriangles.Length)
                    {
                        Error($"meshlet {m}: range out of bounds");
                        continue;
                    }

                    seen.Clear();
                    float r = b.radius * (1f + 1e-4f) + 1e-5f;
                    bool outside = false;
                    for (uint i = 0; i < d.vertexCount; i++)
                    {
                        uint gv = asset.meshletVertices[d.vertexOffset + i];
                        if (gv >= asset.vertices.Length) { Error($"meshlet {m}: vertex index {gv} >= {asset.vertices.Length}"); continue; }
                        if (!seen.Add(gv)) Error($"meshlet {m}: duplicate vertex {gv}");
                        if (!outside && (asset.vertices[gv].position - b.center).magnitude > r)
                        {
                            Error($"meshlet {m}: vertex {gv} outside bounding sphere");
                            outside = true;
                        }
                    }

                    float mindp = b.coneCutoff < 1f ? Mathf.Sqrt(Mathf.Max(0f, 1f - b.coneCutoff * b.coneCutoff)) : -2f;
                    for (int t = 0; t < d.triangleCount; t++)
                    {
                        uint packed = asset.meshletTriangles[d.triangleOffset + t];
                        uint la = packed & 0xFF, lb = (packed >> 8) & 0xFF, lc = (packed >> 16) & 0xFF;
                        if (la >= d.vertexCount || lb >= d.vertexCount || lc >= d.vertexCount || (packed >> 24) != 0)
                        {
                            Error($"meshlet {m} tri {t}: local index out of range ({la},{lb},{lc})");
                            continue;
                        }
                        asset.GetTriangle(m, t, out int a, out int bb, out int c);
                        if (baseLevel)
                        {
                            var key = Canonical(a, bb, c);
                            if (!counts.TryGetValue(key, out int n) || n == 0) Error($"meshlet {m} tri {t}: ({a},{bb},{c}) not in submesh {s} (or emitted twice)");
                            else counts[key] = n - 1;
                            subTris++;
                        }
                        else
                            lodTris++;

                        if (mindp > -1f)
                        {
                            Vector3 pa = asset.vertices[a].position, pb = asset.vertices[bb].position, pc = asset.vertices[c].position;
                            Vector3 fn = Vector3.Cross(pb - pa, pc - pa);
                            if (asset.faceNormalsFlipped) fn = -fn;
                            float len = fn.magnitude;
                            if (len > 1e-20f && Vector3.Dot(fn / len, b.coneAxis) < mindp - 1e-3f)
                                Error($"meshlet {m} tri {t}: face normal outside cone");
                        }
                    }
                }

                int missing = 0;
                foreach (var kv in counts) missing += kv.Value;
                if (missing > 0) Error($"submesh {s}: {missing} source triangles missing from its meshlets");
                totalTris += subTris;
                summary.Append($" #{s}:{sub.meshletCount}m/{subTris}t");
                if (sub.lodMeshletCount > 0)
                    summary.Append($" (+LOD {sub.totalMeshletCount - sub.meshletCount}m/{lodTris}t)");
            }

            if (expectedOffset != asset.meshletCount)
                Error($"submesh ranges cover {expectedOffset} meshlets, asset has {asset.meshletCount}");
            if (totalTris != source.triangleCount)
                Error($"triangle count {totalTris} != source {source.triangleCount}");

            report.ok = report.errorCount == 0;
            report.messages.Insert(0, $"{asset.meshletCount} meshlets, {totalTris}/{source.triangleCount} triangles, submeshes:{summary}");
            return report;
        }

        // 와인딩을 유지한 채 회전 정규화 (가장 작은 인덱스가 앞)
        static (int, int, int) Canonical(int a, int b, int c)
        {
            if (a <= b && a <= c) return (a, b, c);
            if (b <= a && b <= c) return (b, c, a);
            return (c, a, b);
        }

        // ------------------------------------------------------------------
        // 통계
        // ------------------------------------------------------------------

        public struct SubmeshStats
        {
            public int meshletCount, triangleCount, coneCullableCount;
            public float avgVertices, avgTriangles, avgRadius;
            public bool skipped;
            public MeshTopology topology;
        }

        public struct Stats
        {
            public int meshletCount, triangleCount, uniqueVertexCount, meshletVertexTotal;
            public float avgVertices, avgTriangles, vertexFill, triangleFill, vertexDuplication;
            public int minVertices, maxVertices, minTriangles, maxTriangles;
            public int coneCullableCount;
            public float avgConeCutoff, avgRadius;
            public int[] vertexHistogram, triangleHistogram, coneHistogram; // 각 16 bin
            public SubmeshStats[] submeshes;
        }

        public static Stats ComputeStats(MeshletAsset asset)
        {
            var s = new Stats
            {
                vertexHistogram = new int[16],
                triangleHistogram = new int[16],
                coneHistogram = new int[16],
                minVertices = int.MaxValue,
                minTriangles = int.MaxValue,
                submeshes = new SubmeshStats[0],
            };
            if (asset == null || !asset.isValid)
                return s;

            int maxV = Mathf.Max(1, asset.maxVertices), maxT = Mathf.Max(1, asset.maxTriangles);
            // LOD 에셋: 통계는 레벨 0 (원본) meshlet 만 — LOD 레벨 통계는 MeshletLodValidator
            var used = new HashSet<uint>();
            double cutoffSum = 0, radiusSum = 0;
            s.meshletCount = asset.baseMeshletCount;
            for (int mi = 0; mi < asset.meshlets.Length; mi++)
            {
                if (!asset.IsBaseMeshlet(mi)) continue;
                MeshletDesc m = asset.meshlets[mi];
                for (uint i = 0; i < m.vertexCount; i++)
                    used.Add(asset.meshletVertices[m.vertexOffset + i]);
                s.triangleCount += (int)m.triangleCount;
                s.meshletVertexTotal += (int)m.vertexCount;
                s.minVertices = Mathf.Min(s.minVertices, (int)m.vertexCount);
                s.maxVertices = Mathf.Max(s.maxVertices, (int)m.vertexCount);
                s.minTriangles = Mathf.Min(s.minTriangles, (int)m.triangleCount);
                s.maxTriangles = Mathf.Max(s.maxTriangles, (int)m.triangleCount);
                s.vertexHistogram[Mathf.Min(15, (int)((m.vertexCount - 1) * 16L / maxV))]++;
                s.triangleHistogram[Mathf.Min(15, (int)((m.triangleCount - 1) * 16L / maxT))]++;
            }
            for (int mi = 0; mi < asset.bounds.Length; mi++)
            {
                if (!asset.IsBaseMeshlet(mi)) continue;
                MeshletBounds b = asset.bounds[mi];
                radiusSum += b.radius;
                if (b.coneCutoff < 1f)
                {
                    s.coneCullableCount++;
                    cutoffSum += b.coneCutoff;
                    s.coneHistogram[Mathf.Clamp((int)(b.coneCutoff * 16f), 0, 15)]++;
                }
            }
            s.uniqueVertexCount = used.Count;
            s.avgVertices = s.meshletVertexTotal / (float)s.meshletCount;
            s.avgTriangles = s.triangleCount / (float)s.meshletCount;
            s.vertexFill = s.avgVertices / maxV;
            s.triangleFill = s.avgTriangles / maxT;
            s.vertexDuplication = s.uniqueVertexCount > 0 ? s.meshletVertexTotal / (float)s.uniqueVertexCount : 0f;
            s.avgConeCutoff = s.coneCullableCount > 0 ? (float)(cutoffSum / s.coneCullableCount) : 1f;
            s.avgRadius = (float)(radiusSum / s.meshletCount);

            s.submeshes = new SubmeshStats[asset.submeshCount];
            for (int si = 0; si < asset.submeshCount; si++)
            {
                MeshletSubmesh sub = asset.GetSubmesh(si);
                var ss = new SubmeshStats { meshletCount = (int)sub.meshletCount, skipped = sub.skipped, topology = sub.topology };
                long verts = 0;
                double rad = 0;
                for (uint m = sub.meshletOffset; m < sub.meshletOffset + sub.meshletCount; m++)
                {
                    ss.triangleCount += (int)asset.meshlets[m].triangleCount;
                    verts += asset.meshlets[m].vertexCount;
                    rad += asset.bounds[m].radius;
                    if (asset.bounds[m].coneCutoff < 1f) ss.coneCullableCount++;
                }
                if (ss.meshletCount > 0)
                {
                    ss.avgVertices = verts / (float)ss.meshletCount;
                    ss.avgTriangles = ss.triangleCount / (float)ss.meshletCount;
                    ss.avgRadius = (float)(rad / ss.meshletCount);
                }
                s.submeshes[si] = ss;
            }
            return s;
        }

        public static string FormatStats(in Stats s)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Meshlets {s.meshletCount:N0} | Triangles {s.triangleCount:N0} | Unique verts {s.uniqueVertexCount:N0} | Submeshes {s.submeshes?.Length ?? 0}");
            sb.AppendLine($"Vertices/meshlet avg {s.avgVertices:0.0} (min {s.minVertices}, max {s.maxVertices}) → fill {s.vertexFill:P0}");
            sb.AppendLine($"Triangles/meshlet avg {s.avgTriangles:0.0} (min {s.minTriangles}, max {s.maxTriangles}) → fill {s.triangleFill:P0}");
            sb.AppendLine($"Vertex duplication {s.vertexDuplication:0.00}x (meshlet 경계에서 정점 재사용 비용)");
            sb.Append($"Cone-cullable {s.coneCullableCount:N0}/{s.meshletCount:N0} ({(s.meshletCount > 0 ? s.coneCullableCount / (float)s.meshletCount : 0):P0}), avg cutoff {s.avgConeCutoff:0.00}, avg radius {s.avgRadius:0.###}");
            return sb.ToString();
        }

        // ------------------------------------------------------------------
        // CPU 디버그 메시 (일반 파이프라인으로 GPU 결과와 교차 확인)
        // ------------------------------------------------------------------

        /// <summary>
        /// meshlet 마다 정점을 복제하고 정점 색 = MeshletDebugColors.Hash(전역 meshletId) 로 만든 일반 Mesh.
        /// 원본과 같은 서브메시 구조를 유지한다 (서브메시 s = 그 서브메시의 meshlet 들).
        /// "HuskyWork/Meshlet Debug Vertex Color" 셰이더로 그리면 GPU MeshletId 뷰와 같은 색이 나온다.
        /// </summary>
        public static Mesh CreateDebugMesh(MeshletAsset asset) => CreateDebugMesh(asset, null, null);

        /// <summary>
        /// include = 넣을 meshlet (null = 레벨 0 / 원본 meshlet 만), color = meshlet 색 (null = MeshletDebugColors.Hash(id)).
        /// LOD 컷 미리보기는 include 에 선택 함수를 넘긴다.
        /// </summary>
        public static Mesh CreateDebugMesh(MeshletAsset asset, Func<int, bool> include, Func<int, Color> color)
        {
            include ??= asset.IsBaseMeshlet;
            int vCount = 0;
            for (int mi = 0; mi < asset.meshlets.Length; mi++)
                if (include(mi)) vCount += (int)asset.meshlets[mi].vertexCount;
            var pos = new Vector3[vCount];
            var nrm = new Vector3[vCount];
            var col = new Color[vCount];
            int subCount = Mathf.Max(1, asset.submeshCount);
            var subIndices = new List<int>[subCount];
            for (int s = 0; s < subCount; s++) subIndices[s] = new List<int>();

            int vo = 0;
            for (int mi = 0; mi < asset.meshlets.Length; mi++)
            {
                if (!include(mi)) continue;
                MeshletDesc m = asset.meshlets[mi];
                Color c = color != null ? color(mi) : MeshletDebugColors.Hash((uint)mi);
                for (uint i = 0; i < m.vertexCount; i++)
                {
                    MeshletVertex v = asset.vertices[asset.meshletVertices[m.vertexOffset + i]];
                    pos[vo + i] = v.position;
                    nrm[vo + i] = v.normal;
                    col[vo + i] = c;
                }
                var list = subIndices[Mathf.Clamp(asset.SubmeshOf(mi), 0, subCount - 1)];
                for (uint t = 0; t < m.triangleCount; t++)
                {
                    uint packed = asset.meshletTriangles[m.triangleOffset + t];
                    list.Add(vo + (int)(packed & 0xFF));
                    list.Add(vo + (int)((packed >> 8) & 0xFF));
                    list.Add(vo + (int)((packed >> 16) & 0xFF));
                }
                vo += (int)m.vertexCount;
            }

            var mesh = new Mesh
            {
                name = asset.name + "_MeshletDebug",
                indexFormat = vCount > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16,
            };
            mesh.SetVertices(pos);
            mesh.SetNormals(nrm);
            mesh.SetColors(col);
            mesh.subMeshCount = subCount;
            for (int s = 0; s < subCount; s++)
                mesh.SetIndices(subIndices[s], MeshTopology.Triangles, s, false);
            mesh.bounds = asset.localBounds;
            return mesh;
        }
    }
}
