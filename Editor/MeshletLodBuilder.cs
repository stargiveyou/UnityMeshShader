// Meshlet LOD (클러스터 DAG, Nanite 식) 빌더 — Meshlet 계획 8번 M8-1 (2026-11-26).
//
// 서브메시마다 meshoptimizer clusterlod (HuskyMeshopt.dll) 로:
//   1) 원본 삼각형 → meshlet (레벨 0)
//   2) 인접 meshlet 을 그룹(기본 16개)으로 묶고, 그룹 경계 정점(다른 그룹과 공유하는 위치)을 잠근 채 삼각형을 약 50% 로 단순화
//   3) 결과를 다시 meshlet 으로 나눠 다음 레벨 — meshlet 이 하나 남거나 모든 그룹이 막힐 때까지
// 단순화는 기존 정점만 쓴다 (새 정점 없음) → 정점 버퍼는 일반 빌드와 같고, 상위 레벨 meshlet 은 그 정점의 부분집합을 가리킨다.
// 예외 (2026-11-27): 면적 보존(areaPreservation)을 켠 서브메시는 clusterlod 가 상위 레벨의 열린 경계 정점을 바깥으로 민다 →
//   위치가 바뀐 정점 참조마다 (원본 인덱스, 위치) 로 새 정점을 정점 버퍼 뒤에 붙인다 (속성은 원본 복사). 레벨 0 은 원본 정점 그대로.
//
// 배치 (MeshletAsset): 서브메시마다 [레벨 0 | 레벨 1 | ...] 연속, 같은 레벨 안에서는 그룹 순 → 그룹 멤버가 연속.
//   MeshletSubmesh.meshletCount = 레벨 0 수 (LOD 선택이 없는 런타임은 이것만 그림), lodMeshletCount = 전체.
//   MeshletLod (meshlet 마다): self = 이 meshlet 을 만든 단순화의 오차 구 (레벨 0 은 error 0), parent = 속한 그룹 단순화의 오차 구.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public static class MeshletLodBuilder
    {
        /// <summary>레벨별 통계 (빌드 직후 / 검증 보고서 공용).</summary>
        public struct LevelStats
        {
            public int level, groups, terminalGroups, meshlets, triangles;
            public float minError, medianError, maxError; // 이 레벨 그룹들의 단순화 오차 (말단 제외)
        }

        public static MeshletBuilder.Result Build(Mesh mesh, MeshletBuildSettings settings, Action<float> progress = null)
        {
            if (!MeshletBuilder.TryReadMesh(mesh, out var source, out string error))
                throw new InvalidOperationException(error);
            return Build(source, settings, progress);
        }

        public static MeshletBuilder.Result Build(MeshletBuilder.SourceMesh src, MeshletBuildSettings settings, Action<float> progress = null)
        {
            var sw = Stopwatch.StartNew();
            MeshletLodSettings lod = settings.lod ?? new MeshletLodSettings();
            int maxV = Mathf.Clamp(settings.maxVertices, 3, 128);
            int maxT = Mathf.Clamp(settings.maxTriangles, 4, 128) & ~3; // meshoptimizer: 4 의 배수

            bool flipped = MeshletBuilder.DetectFlippedWinding(src, out _);
            int lockedVertices = 0;
            MeshletVertex[] vertices = MeshletBuilder.BuildVertexArray(src, out Bounds localBounds);
            Vector3[] positions = src.positions;

            var native = new MeshletLodNative.Settings
            {
                maxVertices = maxV,
                minTriangles = maxT / 3,
                maxTriangles = maxT,
                partitionSize = Mathf.Clamp(lod.groupSize, 4, 32),
                simplifyRatio = Mathf.Clamp(lod.simplifyRatio, 0.05f, 0.95f),
                simplifyThreshold = Mathf.Clamp(lod.stuckThreshold, 0.5f, 0.99f),
                errorMergePrevious = 1f,
                errorMergeAdditive = 0f,
                errorFactorSloppy = Mathf.Max(1f, lod.sloppyErrorFactor),
                errorEdgeLimit = Mathf.Max(0f, lod.errorEdgeLimit),
                clusterFillWeight = 0f,
                clusterSplitFactor = 2f,
                optimizeLevel = 1,
                flags = MeshletLodNative.Flags.PartitionSpatial | MeshletLodNative.Flags.OptimizeClusters | MeshletLodNative.Flags.ErrorClamped |
                        (lod.permissive ? MeshletLodNative.Flags.Permissive : 0) |
                        (lod.sloppyFallback ? MeshletLodNative.Flags.FallbackSloppy : 0) |
                        (lod.preserveFolds ? MeshletLodNative.Flags.PreserveFolds : 0) |
                        (lod.regularize ? MeshletLodNative.Flags.Regularize : 0) |
                        (lod.verifyLockedBoundaries ? MeshletLodNative.Flags.VerifyLocks : 0) |
                        (lod.lockTerminalBorders ? MeshletLodNative.Flags.LockTerminal : 0),
            };
            // 레벨 1 이상 클러스터화 (2026-11-27): 한도 / 방식을 따로 (레벨 0 은 위 값 그대로)
            int upperV = maxV, upperT = maxT;
            if (lod.hasUpperLevelClusters)
            {
                upperV = lod.upperLevelMaxVertices > 0 ? Mathf.Clamp(lod.upperLevelMaxVertices, 3, 128) : maxV;
                upperT = lod.upperLevelMaxTriangles > 0 ? Mathf.Clamp(lod.upperLevelMaxTriangles, 4, 128) & ~3 : maxT;
                native.flags |= MeshletLodNative.Flags.UpperOverride | (lod.upperLevelSpatialClusters ? MeshletLodNative.Flags.UpperSpatial : 0);
                native.upperMaxVertices = upperV;
                native.upperMaxTriangles = upperT;
                native.upperMinTriangles = lod.upperLevelMinTriangles > 0 ? Mathf.Clamp(lod.upperLevelMinTriangles, 1, upperT) : Mathf.Max(1, upperT / 3);
                native.upperFillWeight = Mathf.Clamp01(lod.upperLevelFillWeight);
                native.upperSplitFactor = lod.upperLevelSplitFactor >= 0f ? lod.upperLevelSplitFactor : native.clusterSplitFactor;
            }
            int anyV = Mathf.Max(maxV, upperV), anyT = Mathf.Max(maxT, upperT);
            int attributeCount = lod.normalWeight > 0f ? 3 : 0;
            var weights = new[] { lod.normalWeight, lod.normalWeight, lod.normalWeight };
            // 속성 포인터 = MeshletVertex.normal → float 오프셋: normal 0..2, tangent 3..6, uv 7..8
            uint protectMask = lod.protectUvSeams && src.uvs != null ? (1u << 7) | (1u << 8) : 0u;

            // 서브메시 경계 잠금: 둘 이상의 서브메시가 쓰는 위치의 정점 (서브메시마다 따로 단순화하므로 경계가 움직이면 틈)
            byte[] vertexLock = lod.lockSubmeshBorders && src.submeshCount > 1 ? ComputeSubmeshBorderLocks(src, out lockedVertices) : null;

            var meshlets = new List<MeshletDesc>();
            var meshletVertices = new List<uint>();
            var meshletTriangles = new List<uint>();
            var bounds = new List<MeshletBounds>();
            var lods = new List<MeshletLod>();
            var groups = new List<MeshletLodGroup>();
            var submeshes = new MeshletSubmesh[src.submeshCount];
            var perSubmesh = new StringBuilder();
            int maxLevel = 0, retried = 0, lockedTerminal = 0, cappedMeshlets = 0;
            string meshoptVersion;

            // 면적 보존: 위치가 바뀐 정점 참조 → 새 정점 (원본 인덱스, 위치) 별로 하나
            var extVertices = new List<MeshletVertex>(vertices);
            List<Color32> extColors = src.colors != null ? new List<Color32>(src.colors) : null; // 정점 색 (있으면 정점과 함께 늘린다)
            var dilatedVertex = new Dictionary<(uint, Vector3), uint>();
            int dilatedGroups = 0, dilateSkipped = 0;
            var areaSubmeshes = new List<int>();
            bool[] areaFor = ChooseAreaPreservation(src, lod.areaPreservation);
            var localPos = new Vector3[anyV];

            using (var lib = MeshletLodNative.Load())
            {
                meshoptVersion = lib.meshoptimizerVersion;
                for (int s = 0; s < src.submeshCount; s++)
                {
                    int[] indices = src.submeshIndices[s];
                    int start = meshlets.Count;
                    int level0 = 0;
                    if (src.topologies[s] == MeshTopology.Triangles && indices.Length >= 3)
                    {
                        progress?.Invoke(s / (float)src.submeshCount);
                        MeshletLodNative.Settings ns = native;
                        if (areaFor[s])
                        {
                            ns.flags |= MeshletLodNative.Flags.DilateBorders | (lod.areaPreservationError ? MeshletLodNative.Flags.DilateError : 0);
                            areaSubmeshes.Add(s);
                        }
                        MeshletLodNative.Output o = lib.Build(ns, vertices, indices, weights, attributeCount, protectMask, vertexLock);
                        retried += o.retriedGroups;
                        lockedTerminal += o.lockedTerminalGroups;
                        dilatedGroups += o.dilatedGroups;
                        dilateSkipped += o.dilateSkippedGroups;
                        int groupBase = groups.Count;
                        var members = new int[o.groups.Length * 2]; // offset, count (그룹 멤버 = 정렬 후 연속)
                        for (int g = 0; g < o.groups.Length; g++)
                            members[2 * g] = -1;
                        // 레벨 상한 (2026-12-01, lod.maxLevel): 더 거친 레벨의 meshlet / 그룹은 버리고, 상한 레벨 그룹은 말단으로.
                        // 남는 그룹만 앞에서부터 번호를 다시 매긴다 (meshlet 의 group / refined 는 모두 상한 이하 깊이를 가리킨다)
                        int levelCap = lod.maxLevel >= 0 ? lod.maxLevel : int.MaxValue;
                        var groupIndex = new int[o.groups.Length];
                        for (int g = 0, kept = 0; g < o.groups.Length; g++)
                            groupIndex[g] = o.groups[g].depth <= levelCap ? groupBase + kept++ : -1;

                        // 레벨 → 그룹 순 (안정 정렬): 레벨 0 이 앞, 그룹 멤버가 연속
                        int[] order = Enumerable.Range(0, o.clusters.Length)
                                                .OrderBy(i => o.clusters[i].level).ThenBy(i => o.clusters[i].group).ToArray();
                        var tv = new int[anyT * 3];
                        foreach (int ci in order)
                        {
                            MeshletLodNative.Cluster c = o.clusters[ci];
                            if (c.level > levelCap)
                            {
                                cappedMeshlets++;
                                continue;
                            }
                            int limV = c.level == 0 ? maxV : upperV, limT = c.level == 0 ? maxT : upperT;
                            if (c.vertexCount == 0 || c.triangleCount == 0 || c.vertexCount > limV || c.triangleCount > limT)
                                throw new InvalidOperationException($"submesh {s}: cluster {ci} (level {c.level}) has {c.vertexCount} vertices / {c.triangleCount} triangles (max {limV}/{limT})");
                            int m = meshlets.Count;
                            if (c.level == 0) level0++;
                            maxLevel = Mathf.Max(maxLevel, c.level);
                            if (members[2 * c.group] < 0) members[2 * c.group] = m;
                            members[2 * c.group + 1]++;

                            meshlets.Add(new MeshletDesc
                            {
                                vertexOffset = (uint)meshletVertices.Count,
                                vertexCount = c.vertexCount,
                                triangleOffset = (uint)meshletTriangles.Count,
                                triangleCount = c.triangleCount,
                            });
                            for (uint i = 0; i < c.vertexCount; i++)
                            {
                                uint vi = o.vertices[c.vertexOffset + i];
                                Vector3 p = o.positions[c.vertexOffset + i];
                                Vector3 orig = positions[vi];
                                bool valid = !float.IsNaN(p.x + p.y + p.z) && !float.IsInfinity(p.x + p.y + p.z);
                                if (valid && (p.x != orig.x || p.y != orig.y || p.z != orig.z)) // 면적 보존으로 밀린 정점 → 새 정점
                                {
                                    if (!dilatedVertex.TryGetValue((vi, p), out uint ni))
                                    {
                                        ni = (uint)extVertices.Count;
                                        MeshletVertex nv = vertices[vi];
                                        nv.position = p;
                                        extVertices.Add(nv);
                                        extColors?.Add(src.colors[vi]);
                                        localBounds.Encapsulate(p);
                                        dilatedVertex[(vi, p)] = ni;
                                    }
                                    vi = ni;
                                }
                                else
                                    p = orig;
                                meshletVertices.Add(vi);
                                localPos[i] = p;
                            }
                            for (uint t = 0; t < c.triangleCount; t++)
                            {
                                uint packed = o.triangles[c.triangleOffset + t];
                                meshletTriangles.Add(packed);
                                tv[3 * t] = (int)(packed & 0xFF);
                                tv[3 * t + 1] = (int)((packed >> 8) & 0xFF);
                                tv[3 * t + 2] = (int)((packed >> 16) & 0xFF);
                            }
                            MeshletBounds b = MeshletBuilder.ComputeClusterBounds(localPos, tv, (int)c.triangleCount, flipped);
                            b.submesh = (uint)s;
                            bounds.Add(b);

                            MeshletLodNative.Group own = o.groups[c.group];
                            var l = new MeshletLod
                            {
                                parentCenter = own.center,
                                parentRadius = own.radius,
                                parentError = c.level >= levelCap ? float.MaxValue : own.error, // 상한 레벨 = 말단
                                group = groupIndex[c.group],
                                refined = c.refined >= 0 ? groupIndex[c.refined] : -1,
                            };
                            if (c.refined >= 0)
                            {
                                MeshletLodNative.Group self = o.groups[c.refined];
                                l.selfCenter = self.center;
                                l.selfRadius = self.radius;
                                l.selfError = self.error;
                            }
                            else
                            {
                                l.selfCenter = b.center;
                                l.selfRadius = b.radius;
                                l.selfError = 0f;
                            }
                            lods.Add(l);
                        }
                        for (int g = 0; g < o.groups.Length; g++)
                        {
                            MeshletLodNative.Group og = o.groups[g];
                            if (groupIndex[g] < 0)
                                continue; // 상한보다 거친 그룹
                            groups.Add(new MeshletLodGroup
                            {
                                center = og.center,
                                radius = og.radius,
                                error = og.depth >= levelCap ? float.MaxValue : og.error,
                                depth = og.depth,
                                meshletOffset = (uint)Mathf.Max(0, members[2 * g]),
                                meshletCount = (uint)members[2 * g + 1],
                            });
                        }
                    }
                    submeshes[s] = new MeshletSubmesh
                    {
                        meshletOffset = (uint)start,
                        meshletCount = (uint)level0,
                        triangleCount = (uint)(indices.Length / 3),
                        topology = src.topologies[s],
                        lodMeshletCount = (uint)(meshlets.Count - start),
                    };
                    perSubmesh.Append(s == 0 ? "" : ", ").Append(src.topologies[s] == MeshTopology.Triangles
                        ? $"#{s}:{level0}+{meshlets.Count - start - level0}"
                        : $"#{s}:skip({src.topologies[s]})");
                }
            }

            var result = new MeshletBuilder.Result
            {
                vertices = extVertices.Count == vertices.Length ? vertices : extVertices.ToArray(),
                colors = extColors?.ToArray(),
                meshlets = meshlets.ToArray(),
                meshletVertices = meshletVertices.ToArray(),
                meshletTriangles = meshletTriangles.ToArray(),
                bounds = bounds.ToArray(),
                submeshes = submeshes,
                lods = lods.ToArray(),
                lodGroups = groups.ToArray(),
                lodLevelCount = meshlets.Count > 0 ? maxLevel + 1 : 0,
                localBounds = localBounds,
                sourceTriangleCount = src.triangleCount,
                faceNormalsFlipped = flipped,
                hasUVs = src.uvs != null,
                hasTangents = src.tangents != null,
            };
            sw.Stop();
            result.buildMilliseconds = (float)sw.Elapsed.TotalMilliseconds;
            LevelStats[] levels = ComputeLevelStats(result.meshlets, result.lods, result.lodGroups, result.lodLevelCount);
            int baseCount = levels.Length > 0 ? levels[0].meshlets : 0;
            result.info = $"LOD (meshoptimizer {meshoptVersion} clusterlod): {baseCount} base + {meshlets.Count - baseCount} LOD meshlets, {result.lodLevelCount} levels, " +
                          $"{groups.Count} groups [{perSubmesh}] (max {maxV}v/{maxT}t" +
                          $"{(lod.hasUpperLevelClusters ? $", upper levels {upperV}v/{upperT}t {(lod.upperLevelSpatialClusters ? $"spatial fill {lod.upperLevelFillWeight:0.##}" : "flex")}" : "")}" +
                          $", group {native.partitionSize}, ratio {native.simplifyRatio:0.##}, " +
                          $"normal w {lod.normalWeight:0.##}, uv seams {(protectMask != 0 ? "protected" : "free")}, {(lod.permissive ? "permissive" : "strict")}, " +
                          $"submesh border {(vertexLock != null ? $"{lockedVertices} verts locked" : "free")}, " +
                          $"lock verify {(lod.verifyLockedBoundaries ? $"on (retried {retried}, kept {lockedTerminal})" : "off")}, terminal borders {(lod.lockTerminalBorders ? "locked" : "free")}" +
                          $"{(lod.sloppyFallback ? " + sloppy" : "")}, area preservation {lod.areaPreservation}{(lod.areaPreservationError ? "" : " (offset not in error)")}" +
                          $"{(areaSubmeshes.Count > 0 ? $" [submesh {string.Join(",", areaSubmeshes)}: dilated {dilatedGroups} groups, skipped {dilateSkipped}, +{extVertices.Count - vertices.Length} vertices]" : "")}" +
                          $"{(lod.maxLevel >= 0 ? $", level cap {lod.maxLevel} (dropped {cappedMeshlets} coarser meshlets)" : "")}" +
                          $"), {result.buildMilliseconds:0} ms, face normals {(flipped ? "flipped" : "as-is")}";
            result.lodInfo = FormatLevelStats(levels);
            return result;
        }

        /// <summary>둘 이상의 서브메시(Triangles)가 같은 위치를 쓰는 정점 → 1 (meshopt_SimplifyVertex_Lock).</summary>
        static byte[] ComputeSubmeshBorderLocks(MeshletBuilder.SourceMesh src, out int lockedCount)
        {
            Vector3[] positions = src.positions;
            var owner = new Dictionary<Vector3, int>(positions.Length); // 위치 → 첫 서브메시, 둘 이상이면 -1
            var stamp = new int[positions.Length];
            for (int v = 0; v < stamp.Length; v++) stamp[v] = -1;
            for (int s = 0; s < src.submeshCount; s++)
            {
                if (src.topologies[s] != MeshTopology.Triangles) continue;
                foreach (int v in src.submeshIndices[s])
                {
                    if (stamp[v] == s) continue;
                    stamp[v] = s;
                    Vector3 p = positions[v];
                    if (!owner.TryGetValue(p, out int o)) owner[p] = s;
                    else if (o != s && o != -1) owner[p] = -1;
                }
            }
            var locks = new byte[positions.Length];
            lockedCount = 0;
            for (int v = 0; v < positions.Length; v++)
                if (owner.TryGetValue(positions[v], out int o) && o == -1)
                {
                    locks[v] = 1;
                    lockedCount++;
                }
            return lockedCount > 0 ? locks : null;
        }

        /// <summary>
        /// 서브메시마다 면적 보존(clusterlod dilate borders)을 쓸지. Auto = 잎(카드) 같은 서브메시: 삼각형 절반 이상이 열린 변(같은 위치의
        /// 반대 방향 변이 없음)을 갖고, 위치로 이어진 연결 조각이 평균 16 삼각형 이하. (CherryTree 꽃잎 97% / 4.2, 줄기·Gate·Cliff ≤ 30%)
        /// </summary>
        public static bool[] ChooseAreaPreservation(MeshletBuilder.SourceMesh src, MeshletLodAreaPreservation mode)
        {
            var result = new bool[src.submeshCount];
            if (mode == MeshletLodAreaPreservation.Off)
                return result;
            Vector3[] positions = src.positions;
            int[] remap = null;
            for (int s = 0; s < src.submeshCount; s++)
            {
                if (src.topologies[s] != MeshTopology.Triangles || src.submeshIndices[s].Length < 3)
                    continue;
                if (mode == MeshletLodAreaPreservation.All)
                {
                    result[s] = true;
                    continue;
                }
                if (remap == null)
                {
                    remap = new int[positions.Length];
                    var first = new Dictionary<Vector3, int>(positions.Length);
                    for (int v = 0; v < positions.Length; v++)
                    {
                        if (!first.TryGetValue(positions[v], out int f))
                            first[positions[v]] = f = v;
                        remap[v] = f;
                    }
                }
                result[s] = IsFoliageLike(src.submeshIndices[s], remap);
            }
            return result;
        }

        static bool IsFoliageLike(int[] indices, int[] remap)
        {
            int triCount = indices.Length / 3;
            var edges = new HashSet<long>(EdgeKeyComparer.instance); // long.GetHashCode = hi ^ lo → (a << 32 | b) 키가 크게 충돌
            for (int t = 0; t < triCount * 3; t += 3)
                for (int e = 0; e < 3; e++)
                    edges.Add(((long)remap[indices[t + e]] << 32) | (uint)remap[indices[t + (e == 2 ? 0 : e + 1)]]);
            int open = 0;
            var parent = new Dictionary<int, int>();
            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }
            for (int t = 0; t < triCount * 3; t += 3)
            {
                bool isOpen = false;
                for (int e = 0; e < 3; e++)
                {
                    int a = remap[indices[t + e]], b = remap[indices[t + (e == 2 ? 0 : e + 1)]];
                    if (!edges.Contains(((long)b << 32) | (uint)a))
                        isOpen = true;
                    if (!parent.ContainsKey(a)) parent[a] = a;
                    if (!parent.ContainsKey(b)) parent[b] = b;
                    int ra = Find(a), rb = Find(b);
                    if (ra != rb) parent[rb] = ra;
                }
                if (isOpen) open++;
            }
            var roots = new HashSet<int>();
            foreach (int v in new List<int>(parent.Keys))
                roots.Add(Find(v));
            float meanComponent = triCount / (float)Mathf.Max(1, roots.Count);
            return open >= triCount * 0.5f && meanComponent <= 16f;
        }

        sealed class EdgeKeyComparer : IEqualityComparer<long>
        {
            public static readonly EdgeKeyComparer instance = new EdgeKeyComparer();
            public bool Equals(long x, long y) => x == y;
            public int GetHashCode(long k)
            {
                ulong h = (ulong)k * 0x9E3779B97F4A7C15ul;
                return (int)(h ^ (h >> 32));
            }
        }

        public static LevelStats[] ComputeLevelStats(MeshletAsset asset) =>
            asset != null && asset.hasLod ? ComputeLevelStats(asset.meshlets, asset.lods, asset.lodGroups, asset.lodLevelCount) : new LevelStats[0];

        public static LevelStats[] ComputeLevelStats(MeshletDesc[] meshlets, MeshletLod[] lods, MeshletLodGroup[] groups, int levelCount)
        {
            var stats = new LevelStats[Mathf.Max(0, levelCount)];
            var errors = new List<float>[stats.Length];
            for (int d = 0; d < stats.Length; d++)
            {
                stats[d].level = d;
                errors[d] = new List<float>();
            }
            foreach (MeshletLodGroup g in groups)
            {
                if (g.depth < 0 || g.depth >= stats.Length) continue;
                stats[g.depth].groups++;
                if (g.terminal) stats[g.depth].terminalGroups++;
                else errors[g.depth].Add(g.error);
            }
            for (int m = 0; m < lods.Length && m < meshlets.Length; m++)
            {
                int gi = lods[m].group;
                if (gi < 0 || gi >= groups.Length) continue;
                int d = groups[gi].depth;
                if (d < 0 || d >= stats.Length) continue;
                stats[d].meshlets++;
                stats[d].triangles += (int)meshlets[m].triangleCount;
            }
            for (int d = 0; d < stats.Length; d++)
            {
                List<float> e = errors[d];
                if (e.Count == 0) continue;
                e.Sort();
                stats[d].minError = e[0];
                stats[d].medianError = e[e.Count / 2];
                stats[d].maxError = e[e.Count - 1];
            }
            return stats;
        }

        public static string FormatLevelStats(LevelStats[] levels)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Level | groups (terminal) | meshlets | triangles | tri/meshlet | group error min / median / max");
            foreach (LevelStats l in levels)
            {
                string err = l.groups > l.terminalGroups ? $"{l.minError:G3} / {l.medianError:G3} / {l.maxError:G3}" : "-";
                sb.AppendLine($"L{l.level,-4} | {l.groups,6} ({l.terminalGroups}) | {l.meshlets,8:N0} | {l.triangles,9:N0} | {(l.meshlets > 0 ? l.triangles / (float)l.meshlets : 0),6:0.0} | {err}");
            }
            return sb.ToString().TrimEnd();
        }
    }
}
