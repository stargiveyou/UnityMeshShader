// 삼각형 단위 컬링 시제품 (진단 전용, 2026-12-24). HMS_SetPerfDiag 14 / 15 가 색 패스 MS 를 이것으로 바꾼다. 평소 렌더링에는 쓰이지 않는다.
//   HMS_TRI_CULL=1 (14): 버릴 삼각형에 SV_CullPrimitive. 정점과 삼각형 출력 수는 그대로
//   HMS_TRI_CULL=2 (15): 남는 삼각형과 그 정점만 앞으로 모아 출력 (SetMeshOutputCounts 도 줄인 수)
// PS 와 출력 구성 (MAX_VERTS 64 / 128, HMS_NO_IDS, HMS_LEAN) 은 평소 PSO 와 같다 → 0 과 그림이 같아야 하고 시간을 바로 비교할 수 있다.
// 버리는 삼각형: 래스터라이저가 어차피 버리는 것만 — 컬 모드 기준 뒷면, 경계 상자가 픽셀 중심을 품지 않음, 화면 옆 / 위아래 밖.
// 래스터라이저의 고정소수점 스냅 (1/256 픽셀) 만큼 여유를 두고, w ≤ 0 인 정점이 있거나 아주 큰 삼각형은 판정하지 않는다.
// C.selectedMeshlet = 뷰포트 너비 | 높이 << 14 | 래스터 컬 모드 << 28 | MSAA << 30 (플러그인이 채움. MSAA 면 픽셀 중심 판정을 건너뛴다)
#include "MeshletRender.hlsl"

struct CullPrimitiveOut
{
#if !defined(HMS_LEAN)
    PrimitiveOut attributes;
#endif
#if HMS_TRI_CULL == 1
    bool cull : SV_CullPrimitive;
#endif
};
#if HMS_TRI_CULL == 1 || !defined(HMS_LEAN)
#define TRI_CULL_PRIMS 1
#endif

#define TRI_CULL_SNAP (1.0 / 256.0)

groupshared float3 s_CullVertex[MAX_VERTS]; // xy = 픽셀 좌표 (y 아래로), z = w > 0
#if HMS_TRI_CULL == 2
groupshared uint s_TriMask[4];
groupshared uint s_VertMask[4];

uint MaskPrefix0(uint4 mask, uint i) // i 앞의 켜진 비트 수
{
    int4 bits = clamp(int(i) - int4(0, 32, 64, 96), 0, 32); // 단어마다 앞에서부터 셀 비트 수
    uint4 low = min(uint4(bits), 1u) * (0xFFFFFFFFu >> (uint4(32 - bits) & 31u));
    uint4 n = countbits(mask & low);
    return n.x + n.y + n.z + n.w;
}
#endif

bool TriangleCulled(uint3 tri)
{
    float3 a = s_CullVertex[tri.x], b = s_CullVertex[tri.y], c = s_CullVertex[tri.z];
    if (a.z * b.z * c.z == 0.0)
        return false;
    float2 bmin = min(a.xy, min(b.xy, c.xy)), bmax = max(a.xy, max(b.xy, c.xy));
    float2 extent = bmax - bmin;
    if (max(extent.x, extent.y) > 16384.0)
        return false;
    float2 viewport = float2(C.selectedMeshlet & 0x3FFFu, (C.selectedMeshlet >> 14) & 0x3FFFu);
    bool outside = any(bmax < -1.0) || any(bmin > viewport + 1.0);
    // 넓이 > 0 = 화면에서 시계 방향 = D3D 앞면 (FrontCounterClockwise = FALSE)
    float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
    float margin = (extent.x + extent.y) * (2.0 * TRI_CULL_SNAP);
    uint cullMode = (C.selectedMeshlet >> 28) & 0x3u;
    bool faceCulled = (cullMode == 1 && area > margin) || (cullMode == 2 && area < -margin);
    bool singleSample = (C.selectedMeshlet >> 30) == 0u;
    bool noSample = singleSample && any(floor(bmax - 0.5 + TRI_CULL_SNAP) < ceil(bmin - 0.5 - TRI_CULL_SNAP));
    return outside || faceCulled || noSample;
}

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSTriCull(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
               in payload Payload p,
               out vertices MeshletVaryings verts[MAX_VERTS],
               out indices uint3 tris[MAX_PRIMS]
#if defined(TRI_CULL_PRIMS)
               , out primitives CullPrimitiveOut prims[MAX_PRIMS]
#endif
               )
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    uint2 counts = MeshletOutputCounts(ml);
#if HMS_TRI_CULL == 1
    SetMeshOutputCounts(counts.x, counts.y);
#else
    if (gtid < 4)
    {
        s_TriMask[gtid] = 0;
        s_VertMask[gtid] = 0;
    }
#endif

    MeshletVaryings v = (MeshletVaryings)0;
    if (gtid < counts.x)
    {
        Xform x = LoadXform(p.instance);
#if HMS_TRI_CULL == 1
        v = MeshletVertexVaryings(x, Vertices[MeshletVertices[ml.vertexOffset + gtid]]);
        verts[gtid] = v;
#else
        v.pos = RasterPosition(x, Vertices[MeshletVertices[ml.vertexOffset + gtid]].position);
#endif
        float2 viewport = float2(C.selectedMeshlet & 0x3FFFu, (C.selectedMeshlet >> 14) & 0x3FFFu);
        bool valid = v.pos.w > 0.0;
        float2 ndc = valid ? v.pos.xy / v.pos.w : 0.0;
        s_CullVertex[gtid] = float3(float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5) * viewport, valid ? 1.0 : 0.0);
    }
    GroupMemoryBarrierWithGroupSync();

    uint3 tri = 0;
    bool culled = true;
    if (gtid < counts.y)
    {
        tri = MeshletTriangle(ml, gtid);
        culled = TriangleCulled(tri);
#if HMS_TRI_CULL == 1
        tris[gtid] = tri;
        CullPrimitiveOut po;
#if !defined(HMS_LEAN)
        po.attributes = MeshletPrimitive(gtid, p.fade[gid], m, p.instance);
#endif
        po.cull = culled;
        prims[gtid] = po;
#else
        if (!culled)
        {
            InterlockedOr(s_TriMask[gtid >> 5], 1u << (gtid & 31u));
            InterlockedOr(s_VertMask[tri.x >> 5], 1u << (tri.x & 31u));
            InterlockedOr(s_VertMask[tri.y >> 5], 1u << (tri.y & 31u));
            InterlockedOr(s_VertMask[tri.z >> 5], 1u << (tri.z & 31u));
        }
#endif
    }

#if HMS_TRI_CULL == 2
    GroupMemoryBarrierWithGroupSync();
    uint4 triMask = uint4(s_TriMask[0], s_TriMask[1], s_TriMask[2], s_TriMask[3]);
    uint4 vertMask = uint4(s_VertMask[0], s_VertMask[1], s_VertMask[2], s_VertMask[3]);
    counts = uint2(dot(countbits(vertMask), 1u), dot(countbits(triMask), 1u));
    SetMeshOutputCounts(counts.x, counts.y);
    if ((vertMask[gtid >> 5] >> (gtid & 31u)) & 1u)
        verts[MaskPrefix0(vertMask, gtid)] = MeshletVertexVaryings(LoadXform(p.instance), Vertices[MeshletVertices[ml.vertexOffset + gtid]]);
    if (!culled)
    {
        uint slot = MaskPrefix0(triMask, gtid);
        tris[slot] = uint3(MaskPrefix0(vertMask, tri.x), MaskPrefix0(vertMask, tri.y), MaskPrefix0(vertMask, tri.z));
#if defined(TRI_CULL_PRIMS)
        CullPrimitiveOut po;
        po.attributes = MeshletPrimitive(gtid, p.fade[gid], m, p.instance); // 삼각형 번호는 원래 번호
        prims[slot] = po;
#endif
    }
#endif

    // 통계: 14 는 원래 수, 15 는 줄인 출력 수
    if (gtid == 0 && (C.flags & FLAG_STATS) != 0)
    {
        InterlockedAdd(Stats[4], counts.y);
        InterlockedAdd(Stats[5], counts.x);
    }
}
