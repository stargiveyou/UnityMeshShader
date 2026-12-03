// Meshlet 색 패스 처리량 진단 (2026-12-02). HMS_SetPerfDiag(n) 으로 색 패스 PSO 의 셰이더를 바꿔 같은 세션에서 번갈아 잰다
// (Source~/Tests/msBottleneckDiag.cs). 그림이 달라지는 변형이 대부분이라 진단 전용 — 평소 렌더링에는 쓰이지 않는다.
//   1 PS 싸게      : MS 그대로 (MeshletVaryings + 번호, 2026-12-03 전에는 VertexOut 6 행), PS 는 입력을 전부 읽고 상수에 가까운 색 → PS 몫
//   2 위치만 (전체) : MS 가 정점을 전부 읽고 변환도 전부 하지만 출력은 SV_Position 만 (나머지는 위치에 무시할 만큼 섞음), PS 상수 → 출력 크기 몫
//   3 위치만 (최소) : 위치만 읽고 변환, 출력 SV_Position 만, PS 상수 → 정점 페치 + 노멀 / 탄젠트 계산 몫
//   4 빈 MS        : MS 그룹은 뜨지만 출력 0 (페이로드 / meshlet 헤더만 읽음) → 그룹 띄우기 고정 비용
//   5 AS 만        : AS + 컬링만, MS 그룹 없음 (MeshletRender.hlsl HMS_DIAG_AS_NO_MESH 로 컴파일한 AS)
//   6 삼각형 분류   : 색 패스 그대로 + 삼각형마다 하드웨어가 버릴 것을 세어 Stats[12..15] 에 (FLAG_STATS 일 때)
//                    12 프러스텀 밖, 13 래스터 컬링 (컬 모드 기준 뒷면 + 넓이 0), 14 픽셀 중심을 하나도 덮지 않음, 15 w ≤ 0 (판정 안 함)
//                    C.selectedMeshlet = 뷰포트 너비 | 높이 << 14 | 래스터 컬 모드 (0 없음, 1 앞면, 2 뒷면) << 28 (플러그인이 채움)
// 정점 출력 줄이기 (2026-12-03) 비교 — PS 는 모두 1 처럼 입력을 전부 읽고 거의 상수 색 (PS 몫은 거의 0 이라 MS 출력 차이만 남는다)
//   7 예전 출력     : 1.0.1 의 MS (정점 6 행: uv 한 행, meshlet / 인스턴스 번호 정점마다, 삼각형 속성 1 성분, 128 선언)
//   8 새 출력 128   : 지금 MSMeshlet (정점 4 행, 번호는 삼각형 속성) 을 128 선언으로 (64 선언 PSO 를 고를 드로우에서도)
//   9 번호 없음     : 8 에서 meshlet / 인스턴스 번호를 뺀 것 (HMS_NO_IDS 로 컴파일한 MSMeshlet 128 선언) — 번호를 삼각형 속성에 둔 비용
//  10 번호 강제     : 평소 셰이더 그대로, 번호 없는 PSO 를 고를 드로우에서도 번호를 내보내는 PSO (0 과 비교, PS 도 실제)
//   (1 은 지금 MS 를 드로우에 맞는 선언 (64 / 128) 그대로)
#include "MeshletRender.hlsl"

struct DiagPosOut
{
    float4 pos : SV_Position;
};

uint3 DiagTriangle(Meshlet ml, uint gtid)
{
    uint packed = MeshletTriangles[ml.triangleOffset + gtid];
    return uint3(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF);
}

// 2: 위치만 출력, 페치 / 변환은 MSMeshlet 과 같게 (결과를 위치에 1e-30 배로 섞어 컴파일러가 지우지 못하게)
[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSDiagPosFull(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                   in payload Payload p,
                   out vertices DiagPosOut verts[MAX_VERTS],
                   out indices uint3 tris[MAX_PRIMS])
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    SetMeshOutputCounts(ml.vertexCount, ml.triangleCount);
    if (gtid < ml.vertexCount)
    {
        Xform x = LoadXform(p.instance);
        Vertex v = Vertices[MeshletVertices[ml.vertexOffset + gtid]];
        float3 n = ToWorldNormal(x, v.normal);
        float len = length(n);
        float3 t = ToWorldDir(x, v.tangent.xyz);
        float tlen = length(t);
        float3 wp = ToWorld(x, v.position);
        float oddNegative = Determinant(x) < 0.0 ? -1.0 : 1.0;
        float keep = dot(len > 1e-8 ? n / len : float3(0, 1, 0), 1.0) + dot(tlen > 1e-8 ? t / tlen : float3(0, 0, 0), 1.0) +
                     v.tangent.w * oddNegative + dot(wp, 1.0) + v.uv.x + v.uv.y + float(m) + float(p.instance) + float(p.fade[gid]);
        DiagPosOut o;
        o.pos = RasterPosition(x, v.position);
        o.pos.x += keep * 1e-30;
        verts[gtid] = o;
    }
    if (gtid < ml.triangleCount)
        tris[gtid] = DiagTriangle(ml, gtid);
}

// 3: 위치만 읽고 위치만 출력
[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSDiagPosMin(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                  in payload Payload p,
                  out vertices DiagPosOut verts[MAX_VERTS],
                  out indices uint3 tris[MAX_PRIMS])
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    SetMeshOutputCounts(ml.vertexCount, ml.triangleCount);
    if (gtid < ml.vertexCount)
    {
        Xform x = LoadXform(p.instance);
        float3 position = Vertices[MeshletVertices[ml.vertexOffset + gtid]].position;
        DiagPosOut o;
        o.pos = RasterPosition(x, position);
        verts[gtid] = o;
    }
    if (gtid < ml.triangleCount)
        tris[gtid] = DiagTriangle(ml, gtid);
}

// 4: 그룹만 띄우고 출력 0 (meshlet 정점 수는 128 이하라 조건은 항상 거짓 — 읽기를 지우지 못하게)
[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSDiagEmpty(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                 in payload Payload p,
                 out vertices DiagPosOut verts[MAX_VERTS],
                 out indices uint3 tris[MAX_PRIMS])
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    uint nv = ml.vertexCount > 4096u ? 3u : 0u;
    uint nt = nv > 0 ? 1u : 0u;
    SetMeshOutputCounts(nv, nt);
    if (gtid < nv)
    {
        DiagPosOut o;
        o.pos = float4(0, 0, 0, 1);
        verts[gtid] = o;
    }
    if (gtid < nt)
        tris[gtid] = uint3(0, 1, 2);
}

// 6: MSMeshlet 과 같은 출력 + 삼각형 분류 통계
groupshared float4 s_DiagClip[MAX_VERTS];
groupshared uint s_DiagCount[4];

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSDiagTriStats(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                    in payload Payload p,
                    out vertices MeshletVaryings verts[MAX_VERTS],
                    out indices uint3 tris[MAX_PRIMS],
                    out primitives PrimitiveOut prims[MAX_PRIMS])
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    SetMeshOutputCounts(ml.vertexCount, ml.triangleCount);
    if (gtid < 4)
        s_DiagCount[gtid] = 0;

    if (gtid < ml.vertexCount)
    {
        MeshletVaryings o = MeshletVertexVaryings(LoadXform(p.instance), Vertices[MeshletVertices[ml.vertexOffset + gtid]]);
        verts[gtid] = o;
        s_DiagClip[gtid] = o.pos;
    }
    GroupMemoryBarrierWithGroupSync();

    if (gtid < ml.triangleCount)
    {
        uint3 tri = DiagTriangle(ml, gtid);
        tris[gtid] = tri;
        prims[gtid] = MeshletPrimitive(gtid, p.fade[gid], m, p.instance);

        float4 a = s_DiagClip[tri.x], b = s_DiagClip[tri.y], c = s_DiagClip[tri.z];
        bool outside = (a.x < -a.w && b.x < -b.w && c.x < -c.w) || (a.x > a.w && b.x > b.w && c.x > c.w) ||
                       (a.y < -a.w && b.y < -b.w && c.y < -c.w) || (a.y > a.w && b.y > b.w && c.y > c.w) ||
                       (a.z < 0.0 && b.z < 0.0 && c.z < 0.0) || (a.z > a.w && b.z > b.w && c.z > c.w);
        uint bucket = 4; // 4 = 살아남음 (세지 않음)
        if (outside)
            bucket = 0;
        else if (a.w <= 0.0 || b.w <= 0.0 || c.w <= 0.0)
            bucket = 3;
        else
        {
            float2 vp = float2(C.selectedMeshlet & 0x3FFFu, (C.selectedMeshlet >> 14) & 0x3FFFu);
            uint cullMode = (C.selectedMeshlet >> 28) & 0x3u;
            // 렌더 타깃 픽셀 좌표 (y 아래로). 넓이 > 0 = 화면에서 시계 방향 = D3D 앞면 (FrontCounterClockwise = FALSE)
            float2 pa = float2(a.x / a.w * 0.5 + 0.5, 0.5 - a.y / a.w * 0.5) * vp;
            float2 pb = float2(b.x / b.w * 0.5 + 0.5, 0.5 - b.y / b.w * 0.5) * vp;
            float2 pc = float2(c.x / c.w * 0.5 + 0.5, 0.5 - c.y / c.w * 0.5) * vp;
            float area = (pb.x - pa.x) * (pc.y - pa.y) - (pc.x - pa.x) * (pb.y - pa.y);
            bool rasterCulled = area == 0.0 || (cullMode == 1 && area > 0.0) || (cullMode == 2 && area < 0.0);
            // 경계 상자가 픽셀 중심 (k + 0.5) 을 하나도 품지 않으면 샘플 0 (보수적 — 상자가 품어도 삼각형은 안 덮을 수 있다)
            float2 bmin = min(pa, min(pb, pc)), bmax = max(pa, max(pb, pc));
            bool noSample = any(floor(bmax - 0.5) < ceil(bmin - 0.5));
            if (rasterCulled)
                bucket = 1;
            else if (noSample)
                bucket = 2;
        }
        if (bucket < 4)
            InterlockedAdd(s_DiagCount[bucket], 1);
    }
    GroupMemoryBarrierWithGroupSync();

    if (gtid < 4 && (C.flags & FLAG_STATS) != 0 && s_DiagCount[gtid] > 0)
        InterlockedAdd(Stats[12 + gtid], s_DiagCount[gtid]);
    if (gtid == 0 && (C.flags & FLAG_STATS) != 0)
    {
        InterlockedAdd(Stats[4], ml.triangleCount);
        InterlockedAdd(Stats[5], ml.vertexCount);
    }
}

// 상수 색 (입력 없음)
float4 PSDiagConst() : SV_Target
{
    return float4(0.5, 0.5, 0.5, 1.0);
}

// 1, 8: 색 PS 와 같은 입력을 전부 읽고 거의 상수 색
float4 DiagCheapColor(float s)
{
    return float4(0.4 + 0.1 * frac(s * 1e-3).xxx, 1.0);
}

float4 PSDiagCheap(MeshletVaryings a, PrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    VertexOut v = UnpackVaryings(a, prim);
    float s = dot(v.normal, 1.0) + dot(v.tangent, 1.0) + dot(v.worldPos, 1.0) + v.uv.x + v.uv.y +
              float(v.meshlet ^ v.instance ^ prim.triIndex) + dot(bary, 1.0) + (isFrontFace ? 1.0 : 0.0);
    return DiagCheapColor(s);
}

// 7: 예전 (1.0.1) 정점 출력 그대로
struct LegacyVertexOut
{
    float4 pos : SV_Position;
    float3 normal : NORMAL;
    float4 tangent : TANGENT;
    float3 worldPos : WORLDPOS;
    float2 uv : TEXCOORD0;
    nointerpolation uint meshlet : MESHLET_ID;
    nointerpolation uint instance : INSTANCE_ID;
};

struct LegacyPrimitiveOut
{
    uint triIndex : TRIANGLE_ID;
};

[outputtopology("triangle")]
[numthreads(MS_GROUP_SIZE, 1, 1)]
void MSDiagLegacy(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
                  in payload Payload p,
                  out vertices LegacyVertexOut verts[MAX_VERTS],
                  out indices uint3 tris[MAX_PRIMS],
                  out primitives LegacyPrimitiveOut prims[MAX_PRIMS])
{
    uint m = p.meshlets[gid];
    Meshlet ml = Meshlets[m];
    SetMeshOutputCounts(ml.vertexCount, ml.triangleCount);
    if (gtid < ml.vertexCount)
    {
        Xform x = LoadXform(p.instance);
        Vertex v = Vertices[MeshletVertices[ml.vertexOffset + gtid]];
        float3 n = ToWorldNormal(x, v.normal);
        float len = length(n);
        float3 t = ToWorldDir(x, v.tangent.xyz);
        float tlen = length(t);
        float3 wp = ToWorld(x, v.position);
        float oddNegative = Determinant(x) < 0.0 ? -1.0 : 1.0;

        LegacyVertexOut o;
        o.pos = RasterPosition(x, v.position);
        o.normal = len > 1e-8 ? n / len : float3(0, 1, 0);
        o.tangent = float4(tlen > 1e-8 ? t / tlen : float3(0, 0, 0), (v.tangent.w < 0.0 ? -1.0 : 1.0) * oddNegative);
        o.worldPos = wp;
        o.uv = v.uv;
        o.meshlet = m;
        o.instance = p.instance;
        verts[gtid] = o;
    }
    if (gtid < ml.triangleCount)
    {
        tris[gtid] = DiagTriangle(ml, gtid);
        LegacyPrimitiveOut po;
        po.triIndex = gtid | (p.fade[gid] << 8);
        prims[gtid] = po;
    }
    if (gtid == 0 && (C.flags & FLAG_STATS) != 0)
    {
        InterlockedAdd(Stats[4], ml.triangleCount);
        InterlockedAdd(Stats[5], ml.vertexCount);
    }
}

float4 PSDiagCheapLegacy(LegacyVertexOut v, LegacyPrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    float s = dot(v.normal, 1.0) + dot(v.tangent, 1.0) + dot(v.worldPos, 1.0) + v.uv.x + v.uv.y +
              float(v.meshlet ^ v.instance ^ prim.triIndex) + dot(bary, 1.0) + (isFrontFace ? 1.0 : 0.0);
    return DiagCheapColor(s);
}

// 9: 새 정점 출력, 번호 없음 (MS = HMS_NO_IDS 로 컴파일한 MSMeshlet — 삼각형 속성 = 삼각형 번호만)
struct NoIdsPrimitiveOut
{
    uint triIndex : TRIANGLE_ID;
};

float4 PSDiagCheapNoIds(MeshletVaryings a, NoIdsPrimitiveOut prim, float3 bary : SV_Barycentrics, bool isFrontFace : SV_IsFrontFace) : SV_Target
{
    float s = dot(a.normalU, 1.0) + dot(a.tangent, 1.0) + dot(a.worldPosV, 1.0) + float(prim.triIndex) + dot(bary, 1.0) + (isFrontFace ? 1.0 : 0.0);
    return DiagCheapColor(s);
}
