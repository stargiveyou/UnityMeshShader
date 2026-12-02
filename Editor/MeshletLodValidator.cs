// Meshlet LOD (클러스터 DAG) 검증 — M8-1.
//
// 1) 기본: MeshletBuilder.Validate (레벨 0 이 원본 삼각형을 정확히 덮음 + 모든 레벨의 구조 / 바운드 / 콘)
// 2) DAG 구조: 그룹 멤버 연속·같은 레벨·같은 서브메시, refined 관계 (레벨 d meshlet 은 레벨 d-1 그룹이 만듦), 말단 그룹 ⇔ 부모 없음
// 3) 단조성: meshlet 마다 self.error ≤ parent.error, self 구 ⊆ parent 구 (→ 어떤 시점에서도 투영 오차가 단조 → 크랙 없는 컷)
// 4) 잠긴 경계 보존: 그룹 g 의 자식 meshlet 경계 변 중 같은 레벨의 다른 그룹과 맞닿은 변은 g 를 단순화한 부모 meshlet 에도 같은 방향으로 있어야 한다
// 5) 컷: 시점 무관 (τ = 레벨별 오차 중앙값) + 시점 의존 (거리별, 1080p 60° 1 px) 컷마다 삼각형 수, 겹침 그룹, 크랙 변
//    (크랙 변 = 컷 안의 변 중 반대 방향 변이 컷에는 없지만 다른 레벨 어딘가에는 있는 것 — 이웃이 그 변을 기대했는데 컷에서 사라짐)
// 6) 표면 오차: LOD meshlet 표본점 → 원본 표면 거리 / 기록된 self.error 비율, 시점 무관 컷에서 원본 → 컷 거리 (구멍·수축)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Editor
{
    public static class MeshletLodValidator
    {
        public sealed class CutResult
        {
            public string label;
            public float tau;
            public bool projected;
            public float distance; // 시점 의존 컷: 카메라 거리 (에셋 반지름 배수)
            public int meshlets, triangles;
            public int[] levelMeshlets;
            public int overlapGroups;
            public int crackEdges;
            public float crackLength;
            public int holeEdges;     // 그룹 안쪽 단순화로 열린 변 (반대 변이 이 meshlet 의 단순화 이력 안에만 있음 — 시임 벌어짐·구멍, DAG 크랙 아님)
            public float holeLength;
            public int openEdges;     // 레벨 0 에 없던 새 열린 경계 (반대 변이 어디에도 없음 — 단순화된 외곽선)
            public float openLength;
            public float areaRatio;
            public float backMax, backP99, backMean; // 원본 → 컷 표면 거리 (시점 무관 컷만)
            [NonSerialized] public bool[] selectedMask;
        }

        public sealed class Report
        {
            public bool ok;
            public int errorCount;
            public readonly List<string> messages = new List<string>();
            public MeshletLodBuilder.LevelStats[] levels = new MeshletLodBuilder.LevelStats[0];
            public readonly List<CutResult> cuts = new List<CutResult>();
            public string baseValidation = string.Empty;
            // 표면 오차 (LOD meshlet → 원본)
            public int errorSamples;
            public float ratioWithin1, ratioP50, ratioP90, ratioP99, ratioMax;
            public float absMax;
            public int lockedEdgesChecked, lockedEdgesMissing;
            public int monotonicViolations;
            public double milliseconds;
            public string timings = string.Empty;

            public string Summary
            {
                get
                {
                    var sb = new StringBuilder();
                    sb.AppendLine(ok ? "LOD OK" : $"LOD FAILED ({errorCount} errors)");
                    foreach (string m in messages) sb.AppendLine(m);
                    return sb.ToString().TrimEnd();
                }
            }

            public string FormatCuts()
            {
                var sb = new StringBuilder();
                sb.AppendLine("Cut | τ | meshlets | triangles | levels | overlap | DAG crack edges (length) | in-group hole edges (length) | new open edges (length) | area | base→cut max / p99 / mean");
                foreach (CutResult c in cuts)
                {
                    string lv = string.Join(" ", c.levelMeshlets.Select((n, i) => n > 0 ? $"L{i}:{n}" : null).Where(x => x != null));
                    string back = c.projected ? "-" : $"{c.backMax:G3} / {c.backP99:G3} / {c.backMean:G3}";
                    sb.AppendLine($"{c.label} | {c.tau:G3} | {c.meshlets:N0} | {c.triangles:N0} | {lv} | {c.overlapGroups} | {c.crackEdges} ({c.crackLength:G3}) | {c.holeEdges} ({c.holeLength:G3}) | {c.openEdges} ({c.openLength:G3}) | {c.areaRatio:0.000} | {back}");
                }
                return sb.ToString().TrimEnd();
            }
        }

        public sealed class Options
        {
            public float screenHeight = 1080f;
            public float fovY = 60f;
            public float pixelThreshold = 1f;
            public float[] distances = { 0.5f, 1f, 2f, 4f, 8f, 16f, 32f, 64f, 128f, 256f };
            public int maxErrorSamples = 60000;
            public int maxBackSamples = 20000;
        }

        // ------------------------------------------------------------------

        public static Report Validate(MeshletAsset asset, Options options = null)
        {
            options ??= new Options();
            var report = new Report();
            if (asset == null || !asset.hasLod)
            {
                report.messages.Add("LOD 데이터 없음");
                report.errorCount = 1;
                return report;
            }
            if (!MeshletBuilder.TryReadMesh(asset.sourceMesh, out var source, out string readError))
            {
                report.messages.Add(readError);
                report.errorCount = 1;
                return report;
            }
            var sw = Stopwatch.StartNew();
            void Error(string msg)
            {
                report.errorCount++;
                if (report.messages.Count < 40) report.messages.Add(msg);
            }

            var phase = Stopwatch.StartNew();
            var timing = new StringBuilder();
            void Mark(string name)
            {
                timing.Append($"{name} {phase.Elapsed.TotalMilliseconds:0} ms, ");
                phase.Restart();
            }

            // 1) 기본 검증
            MeshletBuilder.ValidationReport baseReport = MeshletBuilder.Validate(asset, source, 40);
            report.baseValidation = baseReport.Summary;
            if (!baseReport.ok)
                Error("기본 검증 실패: " + baseReport.Summary.Split('\n')[0]);

            report.levels = MeshletLodBuilder.ComputeLevelStats(asset);
            Mark("base");
            var ctx = new Context(asset);
            Mark("context");

            // 2) + 3) DAG 구조 / 단조성
            CheckStructure(ctx, report, Error);

            // 4) 잠긴 경계 보존
            CheckLockedBoundaries(ctx, report, Error);
            Mark("dag");

            // 6a) 표면 오차 (LOD meshlet → 원본)
            MeasureSurfaceError(ctx, report, options);
            Mark("surface");

            // 5) 컷
            var taus = new List<(string, float)> { ("L0 (τ=0)", 0f) };
            for (int d = 1; d < report.levels.Length; d++)
            {
                // 레벨 d meshlet 의 self 오차 = 레벨 d-1 그룹 오차 → 레벨 d-1 그룹 오차의 중앙값 근처에서 레벨 d 가 주로 선택된다
                MeshletLodBuilder.LevelStats prev = report.levels[d - 1];
                if (prev.groups > prev.terminalGroups)
                    taus.Add(($"L{d} (median)", prev.medianError));
            }
            taus.Add(("coarsest", float.MaxValue * 0.5f));
            foreach (var (label, tau) in taus)
            {
                CutResult cut = EvaluateCut(ctx, label, m => (ctx.lods[m].selfError, ctx.lods[m].parentError), tau, false, 0f);
                MeasureBackDistance(ctx, cut, options);
                report.cuts.Add(cut);
            }
            Mark("cuts");
            Vector3 center = asset.localBounds.center;
            float radius = Mathf.Max(1e-6f, asset.localBounds.extents.magnitude);
            float projScale = options.screenHeight * 0.5f / Mathf.Tan(options.fovY * 0.5f * Mathf.Deg2Rad);
            Vector3[] dirs = { new Vector3(0f, 0.2f, -1f).normalized, new Vector3(1f, 0.5f, 0.3f).normalized };
            foreach (float k in options.distances)
            {
                for (int di = 0; di < dirs.Length; di++)
                {
                    Vector3 cam = center + dirs[di] * (radius * k);
                    float near = 0.01f * radius;
                    (float, float) Project(int m)
                    {
                        MeshletLod l = ctx.lods[m];
                        return (ProjectedError(l.selfCenter, l.selfRadius, l.selfError, cam, near, projScale),
                                ProjectedError(l.parentCenter, l.parentRadius, l.parentError, cam, near, projScale));
                    }
                    CutResult cut = EvaluateCut(ctx, $"view {k:0.##}R dir{di}", Project, options.pixelThreshold, true, k);
                    report.cuts.Add(cut);
                }
            }
            foreach (CutResult c in report.cuts)
            {
                if (c.overlapGroups > 0) Error($"cut {c.label}: {c.overlapGroups} groups have both children and parents selected");
                if (c.label.StartsWith("L0") && (c.meshlets != asset.baseMeshletCount || c.crackEdges > 0))
                    Error($"cut {c.label}: {c.meshlets} meshlets (base {asset.baseMeshletCount}), crack edges {c.crackEdges}");
            }

            Mark("views");
            report.timings = timing.ToString().TrimEnd(' ', ',');
            sw.Stop();
            report.milliseconds = sw.Elapsed.TotalMilliseconds;
            report.ok = report.errorCount == 0;
            report.messages.Insert(0,
                $"{asset.meshletCount:N0} meshlets ({asset.baseMeshletCount:N0} base), {asset.lodGroups.Length:N0} groups, {asset.lodLevelCount} levels | " +
                $"monotonic violations {report.monotonicViolations}, locked boundary edges missing {report.lockedEdgesMissing}/{report.lockedEdgesChecked} | " +
                $"error ratio (measured/recorded) ≤1: {report.ratioWithin1:P1}, p50 {report.ratioP50:0.00}, p90 {report.ratioP90:0.00}, p99 {report.ratioP99:0.00}, max {report.ratioMax:0.00} " +
                $"({report.errorSamples:N0} samples) | {report.milliseconds:0} ms ({report.timings})");
            return report;
        }

        /// <summary>투영 오차 (픽셀): error / max(거리 − 반지름, near) × (화면 높이 / 2 × cot(fov/2)).</summary>
        public static float ProjectedError(Vector3 center, float radius, float error, Vector3 camera, float near, float projScale)
        {
            if (error >= float.MaxValue) return float.MaxValue;
            if (error <= 0f) return 0f;
            float d = Mathf.Max((center - camera).magnitude - radius, near);
            return error / d * projScale;
        }

        /// <summary>시점 무관 컷 선택: self.error ≤ τ &lt; parent.error 인 meshlet.</summary>
        public static bool[] SelectCut(MeshletAsset asset, float tau)
        {
            var sel = new bool[asset.meshletCount];
            if (!asset.hasLod)
            {
                for (int m = 0; m < sel.Length; m++) sel[m] = true;
                return sel;
            }
            for (int m = 0; m < sel.Length; m++)
                sel[m] = asset.lods[m].selfError <= tau && tau < asset.lods[m].parentError;
            return sel;
        }

        // ------------------------------------------------------------------

        sealed class Context
        {
            public readonly MeshletAsset asset;
            public readonly MeshletLod[] lods;
            public readonly MeshletLodGroup[] groups;
            public readonly int[] remap;          // 정점 → 같은 위치의 대표 정점
            public readonly int[][] triangles;    // meshlet → 전역 정점 인덱스 (3 개씩)
            public readonly int[] level;
            public readonly int[] submesh;
            public readonly List<int>[] producedBy; // 그룹 → 그 그룹 단순화로 만든 meshlet
            public readonly Dictionary<ulong, List<int>> universe = new Dictionary<ulong, List<int>>(EdgeComparer.Instance); // 모든 레벨 meshlet 의 방향 변 (remap) → meshlet
            readonly Dictionary<int, HashSet<int>> m_History = new Dictionary<int, HashSet<int>>();

            /// <summary>meshlet m 을 만든 단순화 이력의 그룹들 (refined 그룹 + 그 멤버들의 이력, 레벨 0 은 빈 집합).</summary>
            public HashSet<int> History(int m)
            {
                if (m_History.TryGetValue(m, out var h)) return h;
                h = new HashSet<int>();
                int r = lods[m].refined;
                if (r >= 0 && r < groups.Length)
                {
                    h.Add(r);
                    MeshletLodGroup g = groups[r];
                    for (uint c = g.meshletOffset; c < g.meshletOffset + g.meshletCount; c++)
                        h.UnionWith(History((int)c));
                }
                m_History[m] = h;
                return h;
            }
            public readonly HashSet<ulong> baseBoundary = new HashSet<ulong>(EdgeComparer.Instance); // 레벨 0 (원본) 의 경계 변 — 원래 열린 변
            public readonly Dictionary<int, TriangleIndex> baseIndex = new Dictionary<int, TriangleIndex>();
            public float baseArea;

            public Context(MeshletAsset a)
            {
                asset = a;
                lods = a.lods;
                groups = a.lodGroups;
                var first = new Dictionary<Vector3, int>(a.vertices.Length);
                remap = new int[a.vertices.Length];
                for (int v = 0; v < remap.Length; v++)
                {
                    Vector3 p = a.vertices[v].position;
                    if (!first.TryGetValue(p, out int r)) first[p] = r = v;
                    remap[v] = r;
                }
                int n = a.meshletCount;
                triangles = new int[n][];
                level = new int[n];
                submesh = new int[n];
                producedBy = new List<int>[groups.Length];
                for (int g = 0; g < groups.Length; g++) producedBy[g] = new List<int>();
                for (int m = 0; m < n; m++)
                {
                    MeshletDesc d = a.meshlets[m];
                    var t = new int[d.triangleCount * 3];
                    for (int i = 0; i < d.triangleCount; i++)
                    {
                        a.GetTriangle(m, i, out t[3 * i], out t[3 * i + 1], out t[3 * i + 2]);
                        for (int e = 0; e < 3; e++)
                        {
                            ulong key = EdgeKey(remap[t[3 * i + e]], remap[t[3 * i + (e + 1) % 3]]);
                            if (!universe.TryGetValue(key, out var owners)) universe[key] = owners = new List<int>(2);
                            if (owners.Count == 0 || owners[owners.Count - 1] != m) owners.Add(m);
                        }
                    }
                    triangles[m] = t;
                    level[m] = a.LodLevelOf(m);
                    submesh[m] = a.SubmeshOf(m);
                    int r = lods[m].refined;
                    if (r >= 0 && r < groups.Length) producedBy[r].Add(m);
                    if (level[m] == 0) baseArea += Area(m);
                }
                var baseEdges = new HashSet<ulong>(EdgeComparer.Instance);
                for (int m = 0; m < n; m++)
                    if (level[m] == 0)
                        for (int i = 0; i < triangles[m].Length; i += 3)
                            for (int e = 0; e < 3; e++)
                                baseEdges.Add(EdgeKey(remap[triangles[m][i + e]], remap[triangles[m][i + (e + 1) % 3]]));
                foreach (ulong e in baseEdges)
                    if (!baseEdges.Contains(Reverse(e))) baseBoundary.Add(e);
            }

            public float Area(int m)
            {
                float area = 0f;
                int[] t = triangles[m];
                for (int i = 0; i < t.Length; i += 3)
                {
                    Vector3 pa = asset.vertices[t[i]].position, pb = asset.vertices[t[i + 1]].position, pc = asset.vertices[t[i + 2]].position;
                    area += Vector3.Cross(pb - pa, pc - pa).magnitude * 0.5f;
                }
                return area;
            }

            public TriangleIndex BaseIndexFor(int sub)
            {
                if (baseIndex.TryGetValue(sub, out TriangleIndex idx)) return idx;
                MeshletSubmesh s = asset.GetSubmesh(sub);
                var tris = new List<int>();
                for (uint m = s.meshletOffset; m < s.meshletOffset + s.meshletCount; m++)
                    tris.AddRange(triangles[m]);
                idx = new TriangleIndex(asset.vertices, tris.ToArray());
                baseIndex[sub] = idx;
                return idx;
            }
        }

        static ulong EdgeKey(int a, int b) => ((ulong)(uint)a << 32) | (uint)b;

        /// <summary>
        /// ulong.GetHashCode = 상위 ^ 하위 32비트 → 변 (a, b) 키는 a ^ b 로 몰려 (정점 6만 개면 해시 6만 5천 종류) 체인이 길어진다. 섞어서 쓴다.
        /// </summary>
        sealed class EdgeComparer : IEqualityComparer<ulong>
        {
            public static readonly EdgeComparer Instance = new EdgeComparer();
            public bool Equals(ulong x, ulong y) => x == y;
            public int GetHashCode(ulong k)
            {
                k ^= k >> 33;
                k *= 0xff51afd7ed558ccdUL;
                k ^= k >> 33;
                return (int)k ^ (int)(k >> 32);
            }
        }
        static ulong Reverse(ulong e) => (e << 32) | (e >> 32);

        static void CheckStructure(Context ctx, Report report, Action<string> error)
        {
            MeshletAsset a = ctx.asset;
            MeshletLodGroup[] groups = ctx.groups;
            for (int g = 0; g < groups.Length; g++)
            {
                MeshletLodGroup gr = groups[g];
                if (gr.meshletCount == 0 || gr.meshletOffset + gr.meshletCount > a.meshletCount)
                {
                    error($"group {g}: member range {gr.meshletOffset}+{gr.meshletCount} invalid");
                    continue;
                }
                int sub = ctx.submesh[gr.meshletOffset];
                for (uint m = gr.meshletOffset; m < gr.meshletOffset + gr.meshletCount; m++)
                {
                    if (ctx.lods[m].group != g) error($"group {g}: member {m} has group {ctx.lods[m].group}");
                    if (ctx.submesh[m] != sub) error($"group {g}: member {m} in submesh {ctx.submesh[m]} != {sub}");
                }
                bool hasParents = ctx.producedBy[g].Count > 0;
                if (gr.terminal == hasParents)
                    error($"group {g} (depth {gr.depth}): terminal={gr.terminal} but produced {ctx.producedBy[g].Count} meshlets");
            }
            float eps = Mathf.Max(1e-6f, a.localBounds.extents.magnitude * 1e-5f);
            for (int m = 0; m < a.meshletCount; m++)
            {
                MeshletLod l = ctx.lods[m];
                if (l.group < 0 || l.group >= groups.Length) { error($"meshlet {m}: group {l.group} out of range"); continue; }
                int d = groups[l.group].depth;
                if (l.parentError != groups[l.group].error) error($"meshlet {m}: parentError {l.parentError} != group error {groups[l.group].error}");
                if (l.refined < 0)
                {
                    if (d != 0 || l.selfError != 0f) error($"meshlet {m}: original meshlet at level {d} with selfError {l.selfError}");
                }
                else
                {
                    if (l.refined >= groups.Length) { error($"meshlet {m}: refined {l.refined} out of range"); continue; }
                    MeshletLodGroup rg = groups[l.refined];
                    if (rg.depth != d - 1) error($"meshlet {m}: level {d} but refined group depth {rg.depth}");
                    if (l.selfError != rg.error) error($"meshlet {m}: selfError {l.selfError} != refined group error {rg.error}");
                    if (ctx.submesh[rg.meshletOffset] != ctx.submesh[m]) error($"meshlet {m}: refined group in another submesh");
                    bool bad = l.selfError > l.parentError ||
                               (l.parentError < float.MaxValue && (l.selfCenter - l.parentCenter).magnitude + l.selfRadius > l.parentRadius * (1f + 1e-5f) + eps);
                    if (bad)
                    {
                        report.monotonicViolations++;
                        error($"meshlet {m}: not monotonic (self {l.selfError:G4} r {l.selfRadius:G4}, parent {l.parentError:G4} r {l.parentRadius:G4}, " +
                              $"center dist {(l.selfCenter - l.parentCenter).magnitude:G4})");
                    }
                }
            }
        }

        static void CheckLockedBoundaries(Context ctx, Report report, Action<string> error)
        {
            MeshletLodGroup[] groups = ctx.groups;
            int maxDepth = 0;
            foreach (var g in groups) maxDepth = Mathf.Max(maxDepth, g.depth);
            for (int depth = 0; depth <= maxDepth; depth++)
            {
                // 이 깊이의 그룹 멤버 변 → 그룹 (여러 그룹이면 -2). 이전 깊이의 말단 그룹 meshlet 도 이후 모든 레벨에 남아 있으므로
                // (더 거친 버전이 없음) 이웃으로 친다 — 그 경계도 지켜져야 한다
                var owner = new Dictionary<ulong, int>(EdgeComparer.Instance);
                for (int g = 0; g < groups.Length; g++)
                {
                    if (groups[g].depth != depth && !(groups[g].terminal && groups[g].depth < depth)) continue;
                    foreach (ulong e in GroupEdges(ctx, g))
                        owner[e] = owner.TryGetValue(e, out int o) && o != g ? -2 : g;
                }
                for (int g = 0; g < groups.Length; g++)
                {
                    if (groups[g].depth != depth || groups[g].terminal) continue;
                    HashSet<ulong> children = GroupEdges(ctx, g);
                    var parents = new HashSet<ulong>(EdgeComparer.Instance);
                    foreach (int m in ctx.producedBy[g])
                        AddEdges(ctx, m, parents);
                    int missing = 0;
                    foreach (ulong e in children)
                    {
                        ulong r = Reverse(e);
                        if (children.Contains(r)) continue;                       // 그룹 안쪽 변
                        if (!owner.TryGetValue(r, out int o) || o == g) continue; // 열린 경계 (이웃 없음)
                        report.lockedEdgesChecked++;
                        if (!parents.Contains(e) || parents.Contains(r)) missing++;
                    }
                    if (missing > 0)
                    {
                        report.lockedEdgesMissing += missing;
                        error($"group {g} (depth {depth}): {missing} locked boundary edges not preserved by its simplification");
                    }
                }
            }
        }

        static HashSet<ulong> GroupEdges(Context ctx, int g)
        {
            var set = new HashSet<ulong>(EdgeComparer.Instance);
            MeshletLodGroup gr = ctx.groups[g];
            for (uint m = gr.meshletOffset; m < gr.meshletOffset + gr.meshletCount; m++)
                AddEdges(ctx, (int)m, set);
            return set;
        }

        static void AddEdges(Context ctx, int m, HashSet<ulong> set)
        {
            int[] t = ctx.triangles[m];
            for (int i = 0; i < t.Length; i += 3)
                for (int e = 0; e < 3; e++)
                    set.Add(EdgeKey(ctx.remap[t[i + e]], ctx.remap[t[i + (e + 1) % 3]]));
        }

        static CutResult EvaluateCut(Context ctx, string label, Func<int, (float self, float parent)> errors, float tau, bool projected, float distance)
        {
            MeshletAsset a = ctx.asset;
            var cut = new CutResult { label = label, tau = tau, projected = projected, distance = distance, levelMeshlets = new int[Mathf.Max(1, a.lodLevelCount)] };
            var selected = new bool[a.meshletCount];
            var edges = new HashSet<ulong>(EdgeComparer.Instance);
            float area = 0f;
            for (int m = 0; m < a.meshletCount; m++)
            {
                var (self, parent) = errors(m);
                if (!(self <= tau && tau < parent)) continue;
                selected[m] = true;
                cut.meshlets++;
                cut.triangles += (int)a.meshlets[m].triangleCount;
                cut.levelMeshlets[Mathf.Clamp(ctx.level[m], 0, cut.levelMeshlets.Length - 1)]++;
                AddEdges(ctx, m, edges);
                area += ctx.Area(m);
            }
            cut.areaRatio = ctx.baseArea > 0f ? area / ctx.baseArea : 0f;
            // 겹침: 그룹 g 의 자식과 g 가 만든 부모가 동시에 선택
            for (int g = 0; g < ctx.groups.Length; g++)
            {
                if (ctx.groups[g].terminal) continue;
                bool child = false, parent = false;
                MeshletLodGroup gr = ctx.groups[g];
                for (uint m = gr.meshletOffset; m < gr.meshletOffset + gr.meshletCount && !child; m++)
                    child = selected[m];
                foreach (int m in ctx.producedBy[g])
                    if (selected[m]) { parent = true; break; }
                if (child && parent) cut.overlapGroups++;
            }
            // 컷의 경계 변 중 원본에서는 경계가 아니었던 것 (레벨 0 에서 이웃이 있었음):
            //   반대 변이 다른 레벨 어딘가에 있고, 그 meshlet 이 이 변을 가진 선택 meshlet 의 단순화 이력 밖 = 이웃 그룹이 다른 형상 → DAG 크랙 (0 이어야 함)
            //   반대 변이 같은 영역의 다른 레벨(조상·자손)에만 있음 = 어느 레벨의 그룹 안 단순화가 면을 떼어냄 (시임 벌어짐·구멍) → holeEdges
            //   반대 변이 어디에도 없음 = 단순화된 외곽선 → openEdges
            foreach (ulong e in edges)
            {
                ulong r = Reverse(e);
                if (edges.Contains(r) || ctx.baseBoundary.Contains(e)) continue;
                int va = (int)(e >> 32), vb = (int)(e & 0xFFFFFFFF);
                float len = (a.vertices[va].position - a.vertices[vb].position).magnitude;
                if (!ctx.universe.TryGetValue(r, out List<int> others))
                {
                    cut.openEdges++;
                    cut.openLength += len;
                    continue;
                }
                bool internalHole = false;
                foreach (int m in ctx.universe[e])
                {
                    if (!selected[m]) continue;
                    HashSet<int> history = ctx.History(m);
                    int mg = ctx.lods[m].group;
                    // 반대 변이 이 meshlet 의 조상(이력)·자손(o 의 이력에 m 의 그룹)·형제(같은 그룹 — 형제의 단순화가 처음 만든 변) 에만 있음
                    //   = 그 변은 더 정밀한 레벨에서도 짝이 없던 구멍 → 그룹 안 구멍
                    foreach (int o in others)
                        if (history.Contains(ctx.lods[o].group) || ctx.History(o).Contains(mg) || ctx.lods[o].group == mg) { internalHole = true; break; }
                    if (internalHole) break;
                }
                if (internalHole)
                {
                    cut.holeEdges++;
                    cut.holeLength += len;
                }
                else
                {
                    cut.crackEdges++;
                    cut.crackLength += len;
                }
            }
            cut.selectedMask = selected;
            return cut;
        }

        static void MeasureSurfaceError(Context ctx, Report report, Options options)
        {
            MeshletAsset a = ctx.asset;
            var ratios = new List<float>();
            float absMax = 0f;
            int lodMeshlets = 0;
            for (int m = 0; m < a.meshletCount; m++) if (ctx.level[m] > 0) lodMeshlets++;
            int stride = Mathf.Max(1, lodMeshlets * 60 / Mathf.Max(1, options.maxErrorSamples));
            int counter = 0;
            for (int m = 0; m < a.meshletCount; m++)
            {
                if (ctx.level[m] == 0 || (counter++ % stride) != 0) continue;
                float recorded = ctx.lods[m].selfError;
                TriangleIndex idx = ctx.BaseIndexFor(ctx.submesh[m]);
                float worst = 0f;
                int[] t = ctx.triangles[m];
                for (int i = 0; i < t.Length; i += 3)
                {
                    Vector3 pa = a.vertices[t[i]].position, pb = a.vertices[t[i + 1]].position, pc = a.vertices[t[i + 2]].position;
                    worst = Mathf.Max(worst, idx.Distance((pa + pb + pc) / 3f));
                    worst = Mathf.Max(worst, idx.Distance((pa + pb) * 0.5f));
                    worst = Mathf.Max(worst, idx.Distance((pb + pc) * 0.5f));
                    worst = Mathf.Max(worst, idx.Distance((pc + pa) * 0.5f));
                }
                report.errorSamples += t.Length / 3 * 4;
                absMax = Mathf.Max(absMax, worst);
                ratios.Add(recorded > 0f ? worst / recorded : (worst > 0f ? float.PositiveInfinity : 0f));
            }
            report.absMax = absMax;
            if (ratios.Count == 0) return;
            ratios.Sort();
            report.ratioWithin1 = ratios.Count(r => r <= 1f) / (float)ratios.Count;
            report.ratioP50 = ratios[ratios.Count / 2];
            report.ratioP90 = ratios[Mathf.Min(ratios.Count - 1, (int)(ratios.Count * 0.9f))];
            report.ratioP99 = ratios[Mathf.Min(ratios.Count - 1, (int)(ratios.Count * 0.99f))];
            report.ratioMax = ratios[ratios.Count - 1];
        }

        static void MeasureBackDistance(Context ctx, CutResult cut, Options options)
        {
            MeshletAsset a = ctx.asset;
            bool[] sel = cut.selectedMask;
            if (sel == null) return;
            var dist = new List<float>();
            for (int sub = 0; sub < a.submeshCount; sub++)
            {
                var tris = new List<int>();
                for (int m = 0; m < a.meshletCount; m++)
                    if (sel[m] && ctx.submesh[m] == sub) tris.AddRange(ctx.triangles[m]);
                MeshletSubmesh s = a.GetSubmesh(sub);
                if (tris.Count == 0 || s.meshletCount == 0) continue;
                var idx = new TriangleIndex(a.vertices, tris.ToArray());
                int baseTris = (int)s.triangleCount;
                int stride = Mathf.Max(1, baseTris / Mathf.Max(1, options.maxBackSamples / Mathf.Max(1, a.submeshCount)));
                int k = 0;
                for (uint m = s.meshletOffset; m < s.meshletOffset + s.meshletCount; m++)
                {
                    int[] t = ctx.triangles[m];
                    for (int i = 0; i < t.Length; i += 3)
                    {
                        if ((k++ % stride) != 0) continue;
                        Vector3 c = (a.vertices[t[i]].position + a.vertices[t[i + 1]].position + a.vertices[t[i + 2]].position) / 3f;
                        dist.Add(idx.Distance(c));
                    }
                }
            }
            if (dist.Count == 0) return;
            dist.Sort();
            cut.backMax = dist[dist.Count - 1];
            cut.backP99 = dist[Mathf.Min(dist.Count - 1, (int)(dist.Count * 0.99f))];
            cut.backMean = dist.Average();
        }

        // ------------------------------------------------------------------
        // 점 → 삼각형 집합 최근접 거리 (균일 격자)
        // ------------------------------------------------------------------

        public sealed class TriangleIndex
        {
            // 삼각형 BVH (중앙값 분할, 잎 ≤ 8) + 분기 한정 최근접 탐색 — 멀리 떨어진 점(사라진 잎 등)도 빠르다
            readonly Vector3[] m_A, m_B, m_C;
            readonly int[] m_Order;
            readonly List<Node> m_Build = new List<Node>();
            readonly Node[] m_Nodes;
            int[] m_Stack = new int[64];
            float[] m_Keys;

            struct Node
            {
                public Vector3 min, max;
                public int left, right; // 내부 노드: 자식 인덱스, 잎: left = -1
                public int start, count;
            }

            public TriangleIndex(MeshletVertex[] vertices, int[] tris)
            {
                int n = tris.Length / 3;
                m_A = new Vector3[n];
                m_B = new Vector3[n];
                m_C = new Vector3[n];
                m_Order = new int[n];
                var centers = new Vector3[n];
                for (int t = 0; t < n; t++)
                {
                    m_A[t] = vertices[tris[3 * t]].position;
                    m_B[t] = vertices[tris[3 * t + 1]].position;
                    m_C[t] = vertices[tris[3 * t + 2]].position;
                    centers[t] = (m_A[t] + m_B[t] + m_C[t]) / 3f;
                    m_Order[t] = t;
                }
                m_Keys = new float[n];
                if (n > 0)
                    Build(0, n, centers);
                m_Nodes = m_Build.ToArray();
                m_Keys = null;
            }

            int Build(int start, int count, Vector3[] centers)
            {
                var node = new Node { start = start, count = count, left = -1, right = -1 };
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
                Vector3 cmin = min, cmax = max;
                for (int i = start; i < start + count; i++)
                {
                    int t = m_Order[i];
                    min = Vector3.Min(min, Vector3.Min(m_A[t], Vector3.Min(m_B[t], m_C[t])));
                    max = Vector3.Max(max, Vector3.Max(m_A[t], Vector3.Max(m_B[t], m_C[t])));
                    cmin = Vector3.Min(cmin, centers[t]);
                    cmax = Vector3.Max(cmax, centers[t]);
                }
                node.min = min;
                node.max = max;
                int index = m_Build.Count;
                m_Build.Add(node);
                if (count <= 8)
                    return index;
                Vector3 ext = cmax - cmin;
                int axis = ext.x >= ext.y && ext.x >= ext.z ? 0 : (ext.y >= ext.z ? 1 : 2);
                int half = count / 2;
                // nth_element 대신 키 정렬 (빌드는 한 번, n log² n 이면 충분)
                for (int i = start; i < start + count; i++)
                    m_Keys[i] = centers[m_Order[i]][axis];
                Array.Sort(m_Keys, m_Order, start, count);
                int left = Build(start, half, centers);
                int right = Build(start + half, count - half, centers);
                node.left = left;
                node.right = right;
                m_Build[index] = node;
                return index;
            }

            static float BoxDistanceSq(Vector3 p, Vector3 min, Vector3 max)
            {
                float dx = Mathf.Max(0f, Mathf.Max(min.x - p.x, p.x - max.x));
                float dy = Mathf.Max(0f, Mathf.Max(min.y - p.y, p.y - max.y));
                float dz = Mathf.Max(0f, Mathf.Max(min.z - p.z, p.z - max.z));
                return dx * dx + dy * dy + dz * dz;
            }

            public float Distance(Vector3 p)
            {
                if (m_Nodes.Length == 0) return float.PositiveInfinity;
                float best = float.MaxValue;
                int sp = 0;
                m_Stack[sp++] = 0;
                while (sp > 0)
                {
                    ref Node node = ref m_Nodes[m_Stack[--sp]];
                    if (BoxDistanceSq(p, node.min, node.max) >= best) continue;
                    if (node.left < 0)
                    {
                        for (int i = node.start; i < node.start + node.count; i++)
                        {
                            int t = m_Order[i];
                            float d = (ClosestPointOnTriangle(p, m_A[t], m_B[t], m_C[t]) - p).sqrMagnitude;
                            if (d < best) best = d;
                        }
                        continue;
                    }
                    // 가까운 자식을 나중에 넣어 먼저 꺼낸다
                    if (sp + 2 > m_Stack.Length) Array.Resize(ref m_Stack, m_Stack.Length * 2);
                    ref Node l = ref m_Nodes[node.left];
                    ref Node r = ref m_Nodes[node.right];
                    float dl = BoxDistanceSq(p, l.min, l.max), dr = BoxDistanceSq(p, r.min, r.max);
                    if (dl < dr)
                    {
                        if (dr < best) m_Stack[sp++] = node.right;
                        if (dl < best) m_Stack[sp++] = node.left;
                    }
                    else
                    {
                        if (dl < best) m_Stack[sp++] = node.left;
                        if (dr < best) m_Stack[sp++] = node.right;
                    }
                }
                return Mathf.Sqrt(best);
            }

            // Ericson, Real-Time Collision Detection 5.1.5
            static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 ab = b - a, ac = c - a, ap = p - a;
                float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
                if (d1 <= 0f && d2 <= 0f) return a;
                Vector3 bp = p - b;
                float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
                if (d3 >= 0f && d4 <= d3) return b;
                float vc = d1 * d4 - d3 * d2;
                if (vc <= 0f && d1 >= 0f && d3 <= 0f) return a + ab * (d1 / (d1 - d3));
                Vector3 cp = p - c;
                float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
                if (d6 >= 0f && d5 <= d6) return c;
                float vb = d5 * d2 - d1 * d6;
                if (vb <= 0f && d2 >= 0f && d6 <= 0f) return a + ac * (d2 / (d2 - d6));
                float va = d3 * d6 - d5 * d4;
                if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
                float denom = 1f / (va + vb + vc);
                float v = vb * denom, w = vc * denom;
                return a + ab * v + ac * w;
            }
        }
    }
}
