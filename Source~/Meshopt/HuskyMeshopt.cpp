// HuskyMeshopt: editor-only native helper for the meshlet LOD (cluster DAG) builder (Meshlet plan item 8, M8-1).
// Wraps meshoptimizer v1.3 (MIT, Source~/ThirdParty/meshoptimizer) + its demo/clusterlod.h (Nanite-style DAG builder).
// Loaded by C# (Editor/MeshletLodNative.cs) with LoadLibrary/FreeLibrary around each build, so the DLL file is not kept locked.
//
// C API (cdecl):
//   HMO_Version()                                   -> wrapper version * 10000 + MESHOPTIMIZER_VERSION
//   HMO_Build(settings, mesh arrays)                -> opaque result handle (NULL on failure, see HMO_LastError)
//   HMO_GetInfo(h, &groups, &clusters, &vertexRefs, &triangles)
//   HMO_CopyGroups / HMO_CopyClusters / HMO_CopyVertices / HMO_CopyTriangles / HMO_CopyVertexPositions
//   HMO_Free(h)
// Clusters are returned in the order clodBuild emits them (group by group). Each cluster's local data uses the meshlet
// layout of the Unity runtime: vertices = global vertex indices, triangles = packed la | lb << 8 | lc << 16.
// With kFlagDilateBorders (area preservation for foliage, 2026-11-27) clodBuild moves unlocked open-border vertices of simplified
// clusters in place, so the wrapper works on a private copy of the positions and records each vertex reference's position at the
// time its cluster is output (HMO_CopyVertexPositions, 3 floats per vertex reference). The caller turns references whose position
// differs from the input into new vertices. Level 0 clusters are output before any dilation, so they keep the input positions.

#define CLUSTERLOD_IMPLEMENTATION
#include "../ThirdParty/meshoptimizer/src/meshoptimizer.h"
#include "../ThirdParty/meshoptimizer/demo/clusterlod.h"

#include <cfloat>
#include <cstring>
#include <exception>
#include <string>
#include <vector>

#define HMO_EXPORT extern "C" __declspec(dllexport)

namespace
{
constexpr int kWrapperVersion = 5; // 2: simplify_verify_locks patch + HMO_GetPatchStats, 3: lock_terminal_borders, 4: dilate borders + vertex positions,
                                   // 5: upper-level clusterization (HmoSettings 76 B)

// must match C# MeshletLodNative.Settings (sequential, 4-byte fields)
struct HmoSettings
{
    int maxVertices;
    int minTriangles;
    int maxTriangles;
    int partitionSize;
    float simplifyRatio;
    float simplifyThreshold;
    float errorMergePrevious;
    float errorMergeAdditive;
    float errorFactorSloppy;
    float errorEdgeLimit;
    float clusterFillWeight;
    float clusterSplitFactor;
    int optimizeLevel;
    unsigned flags;
    // kFlagUpperOverride: clusterization of simplified levels (level 0 uses the fields above)
    int upperMaxVertices;
    int upperMinTriangles;
    int upperMaxTriangles;
    float upperFillWeight;  // meshopt_buildMeshletsSpatial fill weight (kFlagUpperSpatial)
    float upperSplitFactor; // meshopt_buildMeshletsFlex split factor (otherwise)
};

enum : unsigned
{
    kFlagPermissive = 1u << 0,
    kFlagFallbackPermissive = 1u << 1,
    kFlagFallbackSloppy = 1u << 2,
    kFlagErrorClamped = 1u << 3,
    kFlagRegularize = 1u << 4,
    kFlagPreserveFolds = 1u << 5,
    kFlagPartitionSpatial = 1u << 6,
    kFlagPartitionSort = 1u << 7,
    kFlagClusterSpatial = 1u << 8,
    kFlagOptimizeClusters = 1u << 9,
    kFlagVerifyLocks = 1u << 10, // clusterlod patch: locked boundary edges must survive simplification (retry strict / keep terminal)
    kFlagLockTerminal = 1u << 11, // clusterlod patch: vertices of terminal (stuck) groups stay locked at later depths
    kFlagDilateBorders = 1u << 12, // clodConfig::simplify_dilate_borders (move open borders outward to keep the area; foliage)
    kFlagDilateError = 1u << 13,   // clusterlod patch: the dilation offset is added to the group error
    kFlagUpperOverride = 1u << 14, // clusterlod patch: simplified levels use upperMax*/upper* clusterization
    kFlagUpperSpatial = 1u << 15,  //   ... with meshopt_buildMeshletsSpatial (fill weight) instead of Flex
};

struct HmoGroup // 24 B
{
    int depth;
    float center[3];
    float radius;
    float error; // FLT_MAX = terminal group (never simplified further)
};

struct HmoCluster // 48 B
{
    int group;   // group this cluster belongs to (its parent error = groups[group].error)
    int refined; // group whose simplification produced this cluster (-1 = original geometry)
    float center[3];
    float radius;
    float error; // clodCluster::bounds.error (culling bounds; not monotonic)
    unsigned vertexOffset, vertexCount;
    unsigned triangleOffset, triangleCount;
    int level; // depth of the group this cluster belongs to (0 = original geometry)
};

struct HmoResult
{
    std::vector<HmoGroup> groups;
    std::vector<HmoCluster> clusters;
    std::vector<unsigned> vertices;
    std::vector<float> positions; // 3 per vertex reference: position when the cluster was output
    std::vector<unsigned> triangles;
    clodPatchStats patch = {};
};

thread_local std::string g_LastError;
} // namespace

HMO_EXPORT int HMO_Version()
{
    return kWrapperVersion * 10000 + MESHOPTIMIZER_VERSION;
}

HMO_EXPORT int HMO_LastError(char* buffer, int size)
{
    if (buffer && size > 0)
    {
        strncpy_s(buffer, size, g_LastError.c_str(), _TRUNCATE);
    }
    return int(g_LastError.size());
}

HMO_EXPORT void* HMO_Build(const HmoSettings* s, const float* positions, int positionStride, const float* attributes, int attributeStride,
                           const float* attributeWeights, int attributeCount, unsigned protectMask, const unsigned* indices, int indexCount,
                           int vertexCount, const unsigned char* vertexLock)
{
    g_LastError.clear();
    if (!s || !positions || !indices || indexCount < 3 || indexCount % 3 != 0 || vertexCount <= 0)
    {
        g_LastError = "invalid arguments";
        return nullptr;
    }
    if (s->maxTriangles < 4 || s->maxTriangles > 256 || s->maxTriangles % 4 != 0 || s->maxVertices < 3 || s->maxVertices > 256)
    {
        g_LastError = "maxTriangles must be 4..256 and a multiple of 4, maxVertices 3..256";
        return nullptr;
    }
    if ((s->flags & kFlagUpperOverride) != 0 &&
        (s->upperMaxTriangles < 4 || s->upperMaxTriangles > 256 || s->upperMaxTriangles % 4 != 0 || s->upperMaxVertices < 3 ||
         s->upperMaxVertices > 256 || s->upperMinTriangles < 1 || s->upperMinTriangles > s->upperMaxTriangles))
    {
        g_LastError = "upper level limits: maxTriangles 4..256 (multiple of 4), maxVertices 3..256, 1 <= minTriangles <= maxTriangles";
        return nullptr;
    }
    for (int i = 0; i < indexCount; ++i)
        if (indices[i] >= unsigned(vertexCount))
        {
            g_LastError = "index out of range";
            return nullptr;
        }

    try
    {
        clodConfig config = clodDefaultConfig(size_t(s->maxTriangles));
        config.max_vertices = size_t(s->maxVertices);
        config.min_triangles = size_t(s->minTriangles > 0 ? s->minTriangles : s->maxTriangles / 3);
        config.max_triangles = size_t(s->maxTriangles);
        config.partition_size = size_t(s->partitionSize > 1 ? s->partitionSize : 16);
        config.partition_spatial = (s->flags & kFlagPartitionSpatial) != 0;
        config.partition_sort = (s->flags & kFlagPartitionSort) != 0;
        config.cluster_spatial = (s->flags & kFlagClusterSpatial) != 0;
        config.cluster_fill_weight = s->clusterFillWeight;
        config.cluster_split_factor = s->clusterSplitFactor;
        config.simplify_ratio = s->simplifyRatio;
        config.simplify_threshold = s->simplifyThreshold;
        config.simplify_error_merge_previous = s->errorMergePrevious;
        config.simplify_error_merge_additive = s->errorMergeAdditive;
        config.simplify_error_factor_sloppy = s->errorFactorSloppy;
        config.simplify_error_edge_limit = s->errorEdgeLimit;
        config.simplify_error_clamped = (s->flags & kFlagErrorClamped) != 0;
        config.simplify_permissive = (s->flags & kFlagPermissive) != 0;
        config.simplify_fallback_permissive = (s->flags & kFlagFallbackPermissive) != 0;
        config.simplify_fallback_sloppy = (s->flags & kFlagFallbackSloppy) != 0;
        config.simplify_regularize = (s->flags & kFlagRegularize) != 0;
        config.simplify_preserve_folds = (s->flags & kFlagPreserveFolds) != 0;
        config.simplify_dilate_borders = (s->flags & kFlagDilateBorders) != 0; // moves positions of the private copy below
        config.optimize_bounds = false;         // culling bounds are recomputed in C#
        config.optimize_clusters = (s->flags & kFlagOptimizeClusters) != 0;
        config.optimize_clusters_level = s->optimizeLevel;
        config.simplify_verify_locks = (s->flags & kFlagVerifyLocks) != 0;
        config.lock_terminal_borders = (s->flags & kFlagLockTerminal) != 0;
        config.dilate_borders_error = (s->flags & kFlagDilateError) != 0;
        config.upper_cluster_override = (s->flags & kFlagUpperOverride) != 0;
        if (config.upper_cluster_override)
        {
            config.upper_max_vertices = size_t(s->upperMaxVertices);
            config.upper_min_triangles = size_t(s->upperMinTriangles);
            config.upper_max_triangles = size_t(s->upperMaxTriangles);
            config.upper_cluster_spatial = (s->flags & kFlagUpperSpatial) != 0;
            config.upper_cluster_fill_weight = s->upperFillWeight;
            config.upper_cluster_split_factor = s->upperSplitFactor;
        }

        // private position copy: clodBuild mutates it when dilating borders (the caller's vertex array must stay unchanged)
        std::vector<float> pos(size_t(vertexCount) * 3);
        for (int v = 0; v < vertexCount; ++v)
            memcpy(&pos[size_t(v) * 3], reinterpret_cast<const char*>(positions) + size_t(v) * size_t(positionStride), sizeof(float) * 3);

        clodMesh mesh = {};
        mesh.indices = indices;
        mesh.index_count = size_t(indexCount);
        mesh.vertex_count = size_t(vertexCount);
        mesh.vertex_positions = pos.data();
        mesh.vertex_positions_stride = sizeof(float) * 3;
        mesh.vertex_attributes = attributes;
        mesh.vertex_attributes_stride = attributes ? size_t(attributeStride) : 0;
        mesh.attribute_weights = attributes ? attributeWeights : nullptr;
        mesh.attribute_count = attributes ? size_t(attributeCount) : 0;
        mesh.attribute_protect_mask = attributes ? protectMask : 0;
        mesh.vertex_lock = vertexLock;

        auto* result = new HmoResult();
        std::vector<unsigned> localVerts;
        std::vector<unsigned char> localTris;

        clodBuild(config, mesh, [&](clodGroup group, const clodCluster* clusters, size_t clusterCount) -> int {
            int groupId = int(result->groups.size());
            HmoGroup g = {};
            g.depth = group.depth;
            memcpy(g.center, group.simplified.center, sizeof(g.center));
            g.radius = group.simplified.radius;
            g.error = group.simplified.error;
            result->groups.push_back(g);

            for (size_t i = 0; i < clusterCount; ++i)
            {
                const clodCluster& c = clusters[i];
                localVerts.resize(c.index_count);
                localTris.resize(c.index_count);
                size_t unique = clodLocalIndices(localVerts.data(), localTris.data(), c.indices, c.index_count);

                HmoCluster out = {};
                out.group = groupId;
                out.refined = c.refined;
                out.level = group.depth;
                memcpy(out.center, c.bounds.center, sizeof(out.center));
                out.radius = c.bounds.radius;
                out.error = c.bounds.error;
                out.vertexOffset = unsigned(result->vertices.size());
                out.vertexCount = unsigned(unique);
                out.triangleOffset = unsigned(result->triangles.size());
                out.triangleCount = unsigned(c.index_count / 3);
                result->vertices.insert(result->vertices.end(), localVerts.begin(), localVerts.begin() + unique);
                for (size_t v = 0; v < unique; ++v) // positions now (dilation of later groups may move them afterwards)
                    result->positions.insert(result->positions.end(), &pos[size_t(localVerts[v]) * 3], &pos[size_t(localVerts[v]) * 3] + 3);
                for (size_t t = 0; t + 2 < c.index_count; t += 3)
                    result->triangles.push_back(unsigned(localTris[t]) | (unsigned(localTris[t + 1]) << 8) | (unsigned(localTris[t + 2]) << 16));
                result->clusters.push_back(out);
            }
            return groupId;
        });
        result->patch = clodGetPatchStats();
        return result;
    }
    catch (const std::exception& e)
    {
        g_LastError = std::string("exception: ") + e.what();
        return nullptr;
    }
    catch (...)
    {
        g_LastError = "unknown exception";
        return nullptr;
    }
}

HMO_EXPORT int HMO_GetInfo(void* handle, int* groups, int* clusters, int* vertexRefs, int* triangles)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r)
        return 0;
    if (groups) *groups = int(r->groups.size());
    if (clusters) *clusters = int(r->clusters.size());
    if (vertexRefs) *vertexRefs = int(r->vertices.size());
    if (triangles) *triangles = int(r->triangles.size());
    return 1;
}

HMO_EXPORT int HMO_CopyGroups(void* handle, HmoGroup* out, int capacity)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r || !out || capacity < int(r->groups.size()))
        return 0;
    memcpy(out, r->groups.data(), r->groups.size() * sizeof(HmoGroup));
    return int(r->groups.size());
}

HMO_EXPORT int HMO_CopyClusters(void* handle, HmoCluster* out, int capacity)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r || !out || capacity < int(r->clusters.size()))
        return 0;
    memcpy(out, r->clusters.data(), r->clusters.size() * sizeof(HmoCluster));
    return int(r->clusters.size());
}

HMO_EXPORT int HMO_CopyVertices(void* handle, unsigned* out, int capacity)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r || !out || capacity < int(r->vertices.size()))
        return 0;
    memcpy(out, r->vertices.data(), r->vertices.size() * sizeof(unsigned));
    return int(r->vertices.size());
}

HMO_EXPORT int HMO_CopyVertexPositions(void* handle, float* out, int capacity) // capacity in floats (3 per vertex reference)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r || !out || capacity < int(r->positions.size()))
        return 0;
    memcpy(out, r->positions.data(), r->positions.size() * sizeof(float));
    return int(r->positions.size());
}

HMO_EXPORT int HMO_CopyTriangles(void* handle, unsigned* out, int capacity)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r || !out || capacity < int(r->triangles.size()))
        return 0;
    memcpy(out, r->triangles.data(), r->triangles.size() * sizeof(unsigned));
    return int(r->triangles.size());
}

HMO_EXPORT int HMO_GetPatchStats(void* handle, int* verified, int* retried, int* lockedTerminal, int* dilated, int* dilateSkipped)
{
    auto* r = static_cast<HmoResult*>(handle);
    if (!r)
        return 0;
    if (verified) *verified = int(r->patch.verified_groups);
    if (retried) *retried = int(r->patch.retried_groups);
    if (lockedTerminal) *lockedTerminal = int(r->patch.locked_terminal_groups);
    if (dilated) *dilated = int(r->patch.dilated_groups);
    if (dilateSkipped) *dilateSkipped = int(r->patch.dilate_skipped_groups);
    return 1;
}

HMO_EXPORT void HMO_Free(void* handle)
{
    delete static_cast<HmoResult*>(handle);
}

static_assert(sizeof(HmoSettings) == 76, "HmoSettings layout");
static_assert(sizeof(HmoGroup) == 24, "HmoGroup layout");
static_assert(sizeof(HmoCluster) == 48, "HmoCluster layout");
