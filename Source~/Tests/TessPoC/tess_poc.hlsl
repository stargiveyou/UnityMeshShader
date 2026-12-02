// TessPoC (2026-11-27): meshlet 을 Amplification / Mesh Shader 안에서 직접 쪼개는 프로그래머블 테셀레이션 실험.
// 같은 표면 / 같은 변위 / 같은 변별 계수 함수를 세 가지 방법으로 그려 비교한다:
//   ASTess + MSTess : AS 가 meshlet 을 컬링하고 계수 N (2 의 거듭제곱) 을 정한 뒤 "조각 (chunk)" 단위로 MS 그룹을 낸다.
//                     MS 그룹 1 개 = meshlet 의 원본 삼각형 T(N) 개, 스레드 128 개가 정점 / 삼각형을 2 개씩 병렬로 만든다 (출력 한도 256 / 256).
//   VSTess + HSTess + DSTess : 하드웨어 테셀레이터 (기준)
//   ASStatic + MSStatic : 미리 쪼개 변위까지 구운 meshlet (빌드 시점 테셀레이션, 기준)
// 틈 방지: 변 계수는 "그 변만의 함수" (끝점 위치를 사전순으로 정렬해 계산) → 변을 공유하는 삼각형 / meshlet 이 같은 값을 얻고,
//          meshlet 격자 N 위의 변 정점을 그 변의 계수 격자로 스냅한다 (같은 끝점 순서로 보간하므로 비트까지 같다).

#define AS_GROUP    32
#define MS_THREADS  128
#define MAX_OUT     256

#define FLAG_SNAP   1u   // 변 정점을 변 계수 격자로 스냅 (끄면 계수가 다른 이웃 사이에 틈)
#define FLAG_CULL   2u   // 프러스텀 컬링 (AS: meshlet 단위, HS: 패치 단위)
#define FLAG_COLOR  4u   // 계수별 색
#define FLAG_NODISP 8u   // 변위 끔 (보간만)

struct Vertex { float3 pos; float3 nrm; float4 tangent; float2 uv; };        // 48 B (에셋 그대로)
struct SVertex { float3 pos; float3 nrm; };                                  // 24 B (미리 쪼갠 기준 메시)
struct Meshlet { uint vertexOffset; uint vertexCount; uint triangleOffset; uint triangleCount; };
struct MeshletExt { float3 center; float radius; float maxEdge; float3 pad; }; // 32 B
struct Instance { float4 r0; float4 r1; float4 r2; };                        // object → world 3x4

cbuffer Frame : register(b0)
{
    row_major float4x4 g_ViewProj;
    float4 g_Frustum[4];
    float3 g_CameraPos;   float g_ProjScale;     // 화면 높이 / 2 / tan(fov / 2)
    float  g_TargetPx;    uint  g_MaxFactor;     uint g_UniformFactor;   uint g_MeshletCount;   // UniformFactor 0 = 적응형
    float  g_Amplitude;   float g_Frequency;     uint g_Flags;           uint g_Pad0;
    float3 g_LightDir;    float g_Near;
};

StructuredBuffer<Vertex>     Vertices         : register(t0);
StructuredBuffer<Meshlet>    Meshlets         : register(t1);
StructuredBuffer<uint>       MeshletVertices  : register(t2);
StructuredBuffer<uint>       MeshletTriangles : register(t3);
StructuredBuffer<MeshletExt> MeshletExts      : register(t4);
StructuredBuffer<Instance>   Instances        : register(t5);
StructuredBuffer<SVertex>    SVertices        : register(t6);

float3 ToWorld(Instance I, float3 p)
{
    float4 q = float4(p, 1.0);
    return float3(dot(I.r0, q), dot(I.r1, q), dot(I.r2, q));
}

// 위치만의 함수인 절차적 높이 (같은 위치 → 같은 값 → 이음매에서 안 벌어진다)
float Height(float3 p)
{
    float3 q = p * g_Frequency;
    float h = 0.55 * sin(q.x + 1.3 * sin(q.z * 0.7)) * cos(q.y * 1.1)
            + 0.30 * sin(2.3 * q.y + q.x) * sin(2.1 * q.z)
            + 0.15 * sin(4.7 * q.x) * sin(4.3 * q.y) * sin(4.9 * q.z);
    return g_Amplitude * h;
}

bool CanonLess(float3 a, float3 b)
{
    if (a.x != b.x) return a.x < b.x;
    if (a.y != b.y) return a.y < b.y;
    return a.z < b.z;
}

uint Pow2Ceil(float x, uint maxFactor)
{
    uint f = 1;
    while ((float)f < x && f < maxFactor) f <<= 1;
    return f;
}

// 변 계수: 화면에서 변 길이가 TargetPx 를 넘지 않게 하는 2 의 거듭제곱. 끝점 순서와 무관 (사전순 정렬 후 계산).
uint EdgeFactor(Instance I, float3 a, float3 b)
{
    if (g_UniformFactor != 0) return g_UniformFactor;
    if (CanonLess(b, a)) { float3 t = a; a = b; b = t; }
    precise float3 wa = ToWorld(I, a);
    precise float3 wb = ToWorld(I, b);
    precise float len = distance(wa, wb);
    precise float3 mid = (wa + wb) * 0.5;
    precise float d = max(distance(mid, g_CameraPos), g_Near);
    precise float x = len * g_ProjScale / (d * g_TargetPx);
    return Pow2Ceil(x, g_MaxFactor);
}

struct VOut
{
    float4 pos : SV_Position;
    float3 wpos : WPOS;
    nointerpolation uint tag : TAG;
};

VOut Finish(Instance I, float3 pos, float3 nrm, uint tag)
{
    precise float3 n = normalize(nrm);
    precise float3 p = (g_Flags & FLAG_NODISP) != 0 ? pos : pos + n * Height(pos);
    precise float3 wp = ToWorld(I, p);
    VOut o;
    o.pos = mul(float4(wp, 1.0), g_ViewProj);
    o.wpos = wp;
    o.tag = tag;
    return o;
}

bool SphereVisible(float3 c, float r)
{
    for (uint i = 0; i < 4; i++)
        if (dot(g_Frustum[i].xyz, c) + g_Frustum[i].w < -r) return false;
    return true;
}

// ---------------------------------------------------------------------------
// AS / MS 테셀레이션
// ---------------------------------------------------------------------------
struct TessPayload
{
    uint instance;
    uint count;                  // 보이는 meshlet 수
    uint meshletN[AS_GROUP];     // meshlet | log2(N) << 24
    uint chunkEnd[AS_GROUP];     // 조각 수 누적 (이 meshlet 의 마지막 조각 다음)
};

// MS 그룹 하나가 맡는 원본 삼각형 수: 정점 (N+1)(N+2)/2 개, 삼각형 N² 개씩 → 256 / 256 안에 들어가는 만큼
uint TrisPerChunk(uint N)
{
    uint vpt = (N + 1) * (N + 2) / 2;
    return max(1u, min((uint)MAX_OUT / (N * N), (uint)MAX_OUT / vpt));
}

groupshared TessPayload s_Tess;
groupshared uint s_Chunks[AS_GROUP];
groupshared uint s_Count;
groupshared uint s_Total;

[numthreads(AS_GROUP, 1, 1)]
void ASTess(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    if (gtid == 0) s_Count = 0;
    GroupMemoryBarrierWithGroupSync();

    uint m = gid.x * AS_GROUP + gtid;
    uint instance = gid.y;
    if (m < g_MeshletCount)
    {
        Instance I = Instances[instance];
        MeshletExt e = MeshletExts[m];
        float3 c = ToWorld(I, e.center);
        if ((g_Flags & FLAG_CULL) == 0 || SphereVisible(c, e.radius + abs(g_Amplitude)))
        {
            uint N = g_UniformFactor;
            if (N == 0)
            {
                // meshlet 격자: 가장 긴 변 / 가장 가까운 거리로 잡은 상한 (모든 변 계수 이상)
                float d = max(distance(c, g_CameraPos) - e.radius, g_Near);
                N = Pow2Ceil(e.maxEdge * 1.001 * g_ProjScale / (d * g_TargetPx), g_MaxFactor);
            }
            uint T = TrisPerChunk(N);
            uint slot;
            InterlockedAdd(s_Count, 1, slot);
            s_Tess.meshletN[slot] = m | (firstbithigh(N) << 24);
            s_Chunks[slot] = (Meshlets[m].triangleCount + T - 1) / T;
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (gtid == 0)
    {
        uint total = 0;
        for (uint i = 0; i < s_Count; i++)
        {
            total += s_Chunks[i];
            s_Tess.chunkEnd[i] = total;
        }
        s_Tess.instance = instance;
        s_Tess.count = s_Count;
        s_Total = total;
    }
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(s_Total, 1, 1, s_Tess);
}

// 변 위의 점: 끝점을 사전순으로 놓고 그 변의 계수 격자로 스냅 → 이 변을 공유하는 모든 삼각형이 같은 식으로 같은 값을 계산
void EdgePoint(Instance I, Vertex P, Vertex Q, uint i, uint N, out float3 pos, out float3 nrm)
{
    if (CanonLess(Q.pos, P.pos)) { Vertex t = P; P = Q; Q = t; i = N - i; }
    if ((g_Flags & FLAG_SNAP) != 0)
    {
        uint F = min(EdgeFactor(I, P.pos, Q.pos), N);
        uint s = N / F;
        i = ((i + s / 2) / s) * s;
    }
    precise float t = (float)i / (float)N;
    precise float3 p = P.pos * (1.0 - t) + Q.pos * t;
    precise float3 n = P.nrm * (1.0 - t) + Q.nrm * t;
    pos = p;
    nrm = n;
}

VOut TessVertex(Instance I, Meshlet ml, uint tri, uint k, uint N, uint tag)
{
    // k → (행 r, 열 c): 꼭짓점 A 에서 시작하는 삼각 격자, r 행에 정점 r + 1 개
    uint r = (uint)((sqrt(8.0 * (float)k + 1.0) - 1.0) * 0.5);
    while ((r + 1) * (r + 2) / 2 <= k) r++;
    while (r * (r + 1) / 2 > k) r--;
    uint c = k - r * (r + 1) / 2;
    uint3 w = uint3(N - r, r - c, c);   // A, B, C 가중치 (합 N)

    uint packed = MeshletTriangles[ml.triangleOffset + tri];
    Vertex A = Vertices[MeshletVertices[ml.vertexOffset + (packed & 0xFF)]];
    Vertex B = Vertices[MeshletVertices[ml.vertexOffset + ((packed >> 8) & 0xFF)]];
    Vertex C = Vertices[MeshletVertices[ml.vertexOffset + ((packed >> 16) & 0xFF)]];

    float3 pos, nrm;
    if (w.x == N) { pos = A.pos; nrm = A.nrm; }
    else if (w.y == N) { pos = B.pos; nrm = B.nrm; }
    else if (w.z == N) { pos = C.pos; nrm = C.nrm; }
    else if (w.z == 0) EdgePoint(I, A, B, w.y, N, pos, nrm);
    else if (w.y == 0) EdgePoint(I, A, C, w.z, N, pos, nrm);
    else if (w.x == 0) EdgePoint(I, B, C, w.z, N, pos, nrm);
    else
    {
        precise float inv = 1.0 / (float)N;
        precise float3 p = (A.pos * ((float)w.x * inv) + B.pos * ((float)w.y * inv)) + C.pos * ((float)w.z * inv);
        precise float3 n = (A.nrm * ((float)w.x * inv) + B.nrm * ((float)w.y * inv)) + C.nrm * ((float)w.z * inv);
        pos = p;
        nrm = n;
    }
    return Finish(I, pos, nrm, tag);
}

uint3 TessTriangle(uint q, uint N, uint baseVertex)
{
    // q → (행 r, 그 행의 c 번째 삼각형): r 행에 삼각형 2r + 1 개
    uint r = (uint)sqrt((float)q);
    while ((r + 1) * (r + 1) <= q) r++;
    while (r * r > q) r--;
    uint c = q - r * r;
    uint row0 = baseVertex + r * (r + 1) / 2;
    uint row1 = baseVertex + (r + 1) * (r + 2) / 2;
    uint k = c >> 1;
    return (c & 1) == 0 ? uint3(row0 + k, row1 + k, row1 + k + 1) : uint3(row0 + k, row1 + k + 1, row0 + k + 1);
}

[outputtopology("triangle")]
[numthreads(MS_THREADS, 1, 1)]
void MSTess(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID, in payload TessPayload p,
            out vertices VOut verts[MAX_OUT], out indices uint3 tris[MAX_OUT])
{
    uint s = 0;
    while (s + 1 < p.count && gid.x >= p.chunkEnd[s]) s++;
    uint chunk = gid.x - (s > 0 ? p.chunkEnd[s - 1] : 0);
    uint m = p.meshletN[s] & 0xFFFFFF;
    uint N = 1u << (p.meshletN[s] >> 24);
    Meshlet ml = Meshlets[m];
    uint T = TrisPerChunk(N);
    uint first = chunk * T;
    uint count = min(T, ml.triangleCount - first);
    uint vpt = (N + 1) * (N + 2) / 2;
    uint ppt = N * N;
    SetMeshOutputCounts(count * vpt, count * ppt);

    Instance I = Instances[p.instance];
    uint tag = (m << 8) | N;
    for (uint it = 0; it < MAX_OUT / MS_THREADS; it++)
    {
        uint i = gtid + it * MS_THREADS;
        if (i < count * vpt)
            verts[i] = TessVertex(I, ml, first + i / vpt, i % vpt, N, tag);
        if (i < count * ppt)
            tris[i] = TessTriangle(i % ppt, N, (i / ppt) * vpt);
    }
}

// ---------------------------------------------------------------------------
// 하드웨어 테셀레이션 (기준): 같은 변 계수 함수, 같은 변위
// ---------------------------------------------------------------------------
struct ControlPoint
{
    float3 pos : POSITION;
    float3 nrm : NORMAL;
    uint instance : INSTANCE;
};

ControlPoint VSTess(float3 pos : POSITION, float3 nrm : NORMAL, uint instance : SV_InstanceID)
{
    ControlPoint o;
    o.pos = pos;
    o.nrm = nrm;
    o.instance = instance;
    return o;
}

struct PatchConstants
{
    float edges[3] : SV_TessFactor;
    float inside : SV_InsideTessFactor;
    uint factor : FACTOR;
};

PatchConstants HSConstants(InputPatch<ControlPoint, 3> p)
{
    Instance I = Instances[p[0].instance];
    PatchConstants o;
    // SV_TessFactor[i] = 정점 i 의 맞은편 변
    uint e0 = EdgeFactor(I, p[1].pos, p[2].pos);
    uint e1 = EdgeFactor(I, p[2].pos, p[0].pos);
    uint e2 = EdgeFactor(I, p[0].pos, p[1].pos);
    uint inside = max(e0, max(e1, e2));
    if ((g_Flags & FLAG_CULL) != 0)
    {
        float3 a = ToWorld(I, p[0].pos), b = ToWorld(I, p[1].pos), c = ToWorld(I, p[2].pos);
        float3 center = (a + b + c) / 3.0;
        float radius = max(distance(center, a), max(distance(center, b), distance(center, c))) + abs(g_Amplitude);
        if (!SphereVisible(center, radius)) { e0 = 0; e1 = 0; e2 = 0; inside = 0; }
    }
    o.edges[0] = e0; o.edges[1] = e1; o.edges[2] = e2;
    o.inside = inside;
    o.factor = inside;
    return o;
}

[domain("tri")]
[partitioning("integer")]
[outputtopology("triangle_cw")]
[outputcontrolpoints(3)]
[patchconstantfunc("HSConstants")]
ControlPoint HSTess(InputPatch<ControlPoint, 3> p, uint i : SV_OutputControlPointID)
{
    return p[i];
}

[domain("tri")]
VOut DSTess(PatchConstants pc, float3 bary : SV_DomainLocation, const OutputPatch<ControlPoint, 3> p)
{
    Instance I = Instances[p[0].instance];
    precise float3 pos = (p[0].pos * bary.x + p[1].pos * bary.y) + p[2].pos * bary.z;
    precise float3 nrm = (p[0].nrm * bary.x + p[1].nrm * bary.y) + p[2].nrm * bary.z;
    return Finish(I, pos, nrm, pc.factor);
}

// ---------------------------------------------------------------------------
// 미리 쪼갠 meshlet (기준): 변위는 CPU 에서 구워 둠
// ---------------------------------------------------------------------------
struct StaticPayload
{
    uint instance;
    uint meshlets[AS_GROUP];
};

groupshared StaticPayload s_Static;
groupshared uint s_StaticCount;

[numthreads(AS_GROUP, 1, 1)]
void ASStatic(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    if (gtid == 0) s_StaticCount = 0;
    GroupMemoryBarrierWithGroupSync();
    uint m = gid.x * AS_GROUP + gtid;
    if (m < g_MeshletCount)
    {
        Instance I = Instances[gid.y];
        MeshletExt e = MeshletExts[m];
        if ((g_Flags & FLAG_CULL) == 0 || SphereVisible(ToWorld(I, e.center), e.radius))
        {
            uint slot;
            InterlockedAdd(s_StaticCount, 1, slot);
            s_Static.meshlets[slot] = m;
        }
    }
    if (gtid == 0) s_Static.instance = gid.y;
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(s_StaticCount, 1, 1, s_Static);
}

[outputtopology("triangle")]
[numthreads(MS_THREADS, 1, 1)]
void MSStatic(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID, in payload StaticPayload p,
              out vertices VOut verts[64], out indices uint3 tris[124])
{
    uint m = p.meshlets[gid.x];
    Meshlet ml = Meshlets[m];
    SetMeshOutputCounts(ml.vertexCount, ml.triangleCount);
    if (gtid < ml.vertexCount)
    {
        SVertex v = SVertices[MeshletVertices[ml.vertexOffset + gtid]];
        float3 wp = ToWorld(Instances[p.instance], v.pos);
        VOut o;
        o.pos = mul(float4(wp, 1.0), g_ViewProj);
        o.wpos = wp;
        o.tag = (m << 8) | 1;
        verts[gtid] = o;
    }
    if (gtid < ml.triangleCount)
    {
        uint packed = MeshletTriangles[ml.triangleOffset + gtid];
        tris[gtid] = uint3(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF);
    }
}

// ---------------------------------------------------------------------------
float4 PSMain(VOut i) : SV_Target
{
    float3 n = normalize(cross(ddx(i.wpos), ddy(i.wpos)));
    if (dot(n, g_CameraPos - i.wpos) < 0.0) n = -n;
    float light = 0.25 + 0.75 * saturate(dot(n, g_LightDir));
    float3 base = float3(0.62, 0.62, 0.62);
    if ((g_Flags & FLAG_COLOR) != 0)
    {
        uint N = i.tag & 0xFF;
        base = N >= 16 ? float3(0.90, 0.30, 0.25) : N >= 8 ? float3(0.92, 0.62, 0.22) : N >= 4 ? float3(0.85, 0.85, 0.30)
             : N >= 2 ? float3(0.35, 0.75, 0.40) : float3(0.30, 0.55, 0.85);
    }
    return float4(base * light, 1.0);
}

// ---------------------------------------------------------------------------
// AS / MS 테셀레이션 v2 — 스레드 그룹을 삼각형 단위 병렬 계산에 쓴다
//   AS 그룹 1 개 = meshlet 1 개, 스레드 1 개 = 원본 삼각형 1 개:
//     삼각형마다 컬링 + 변 계수 3 개 + 안쪽 계수 (= 최댓값) 를 병렬로 구하고, 계수별 (1 / 2 / 4 / 8 / 16) 로 모아 정렬된 목록을 페이로드에 싣는다.
//   MS 그룹 1 개 = 같은 계수의 삼각형 T(N) 개:
//     1 단계: 스레드 1 개 = 삼각형 1 개 — 정점 3 개를 한 번만 읽어 groupshared 에 둔다.
//     2 단계: 스레드 1 개 = 출력 정점 / 삼각형 2 개 — 무게중심 좌표와 인덱스는 미리 만든 패턴 표 (TessTables) 에서 읽는다 (나눗셈 / 제곱근 없음).
// ---------------------------------------------------------------------------
#define TRI_THREADS 128
#define BINS 5
#define MAX_CHUNK_TRIS 85

StructuredBuffer<uint> TessTables : register(t7);   // [bin][256] 정점 표 (tri | wB << 8 | wC << 13), 이어서 [bin][256] 삼각형 표 (i0 | i1 << 8 | i2 << 16)

struct Tess2Payload
{
    uint instance;
    uint meshlet;
    uint binStart[BINS + 1];   // 정렬된 삼각형 목록에서 각 계수 구간의 시작
    uint binEnd[BINS];         // 조각 수 누적
    uint tris[62];             // 16 비트 x 124: 삼각형 (7) | log2 변 계수 BC (3) | CA (3) | AB (3)
};

groupshared Tess2Payload s_T2;
groupshared uint s_BinCount[BINS];
groupshared uint s_BinCursor[BINS];
groupshared uint s_T2Total;
groupshared uint s_T2Visible;
groupshared uint s_Sorted[TRI_THREADS];   // 계수별로 정렬된 삼각형 항목 (페이로드에는 16 비트씩 묶어 싣는다)

[numthreads(TRI_THREADS, 1, 1)]
void ASTess2(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint m = gid.x;
    Instance I = Instances[gid.y];
    Meshlet ml = Meshlets[m];
    if (gtid < BINS) { s_BinCount[gtid] = 0; s_BinCursor[gtid] = 0; }
    if (gtid == 0)
    {
        MeshletExt e = MeshletExts[m];
        s_T2Visible = ((g_Flags & FLAG_CULL) == 0 || SphereVisible(ToWorld(I, e.center), e.radius + abs(g_Amplitude))) ? 1 : 0;
    }
    GroupMemoryBarrierWithGroupSync();

    uint bin = BINS;      // BINS = 버림
    uint packedEntry = 0;
    if (s_T2Visible != 0 && gtid < ml.triangleCount)
    {
        uint packed = MeshletTriangles[ml.triangleOffset + gtid];
        float3 a = Vertices[MeshletVertices[ml.vertexOffset + (packed & 0xFF)]].pos;
        float3 b = Vertices[MeshletVertices[ml.vertexOffset + ((packed >> 8) & 0xFF)]].pos;
        float3 c = Vertices[MeshletVertices[ml.vertexOffset + ((packed >> 16) & 0xFF)]].pos;
        bool visible = true;
        if ((g_Flags & FLAG_CULL) != 0)
        {
            float3 wa = ToWorld(I, a), wb = ToWorld(I, b), wc = ToWorld(I, c);
            float3 center = (wa + wb + wc) / 3.0;
            float radius = max(distance(center, wa), max(distance(center, wb), distance(center, wc))) + abs(g_Amplitude);
            visible = SphereVisible(center, radius);
        }
        if (visible)
        {
            uint e0 = firstbithigh(EdgeFactor(I, b, c));
            uint e1 = firstbithigh(EdgeFactor(I, c, a));
            uint e2 = firstbithigh(EdgeFactor(I, a, b));
            bin = max(e0, max(e1, e2));
            packedEntry = gtid | (e0 << 7) | (e1 << 10) | (e2 << 13);
            InterlockedAdd(s_BinCount[bin], 1);
        }
    }
    GroupMemoryBarrierWithGroupSync();

    if (gtid == 0)
    {
        uint start = 0, chunks = 0;
        for (uint b = 0; b < BINS; b++)
        {
            s_T2.binStart[b] = start;
            start += s_BinCount[b];
#ifdef TESS_V3
            // v3 조각 규칙: 삼각형 21 / 10 / 4 / 1 개, 계수 16 은 삼각형당 조각 4 개
            uint T3 = b == 0 ? 21u : b == 1 ? 10u : b == 2 ? 4u : 1u;
            chunks += b == 4 ? s_BinCount[b] * 4 : (s_BinCount[b] + T3 - 1) / T3;
#else
            uint T = TrisPerChunk(1u << b);
            chunks += (s_BinCount[b] + T - 1) / T;
#endif
            s_T2.binEnd[b] = chunks;
        }
        s_T2.binStart[BINS] = start;
        s_T2.instance = gid.y;
        s_T2.meshlet = m;
        s_T2Total = chunks;
    }
    GroupMemoryBarrierWithGroupSync();

    if (bin < BINS)
    {
        uint rank;
        InterlockedAdd(s_BinCursor[bin], 1, rank);
        s_Sorted[s_T2.binStart[bin] + rank] = packedEntry;
    }
    GroupMemoryBarrierWithGroupSync();

    // 페이로드에 직접 InterlockedOr 로 묶어 쓰면 MS 에서 0 으로 읽혔다 (2026-11-27, NVIDIA 610.88) → groupshared 에 모은 뒤 스레드별로 묶는다
    if (gtid < 62)
    {
        uint n = s_T2.binStart[BINS];
        uint lo = gtid * 2 < n ? s_Sorted[gtid * 2] : 0;
        uint hi = gtid * 2 + 1 < n ? s_Sorted[gtid * 2 + 1] : 0;
        s_T2.tris[gtid] = lo | (hi << 16);
    }
    GroupMemoryBarrierWithGroupSync();
    DispatchMesh(s_T2Total, 1, 1, s_T2);
}

groupshared float3 s_TriPos[MAX_CHUNK_TRIS * 3];
groupshared float3 s_TriNrm[MAX_CHUNK_TRIS * 3];
groupshared uint s_TriEdges[MAX_CHUNK_TRIS];

void EdgePoint2(float3 pp, float3 pn, float3 qp, float3 qn, uint i, uint N, uint F, out float3 pos, out float3 nrm)
{
    if (CanonLess(qp, pp)) { float3 t = pp; pp = qp; qp = t; t = pn; pn = qn; qn = t; i = N - i; }
    if ((g_Flags & FLAG_SNAP) != 0)
    {
        uint s = N / min(F, N);
        i = ((i + s / 2) / s) * s;
    }
    precise float t = (float)i / (float)N;
    precise float3 p = pp * (1.0 - t) + qp * t;
    precise float3 n = pn * (1.0 - t) + qn * t;
    pos = p;
    nrm = n;
}

[outputtopology("triangle")]
[numthreads(MS_THREADS, 1, 1)]
void MSTess2(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID, in payload Tess2Payload p,
             out vertices VOut verts[MAX_OUT], out indices uint3 tris[MAX_OUT])
{
    uint bin = 0;
    while (bin + 1 < BINS && gid.x >= p.binEnd[bin]) bin++;
    uint chunk = gid.x - (bin > 0 ? p.binEnd[bin - 1] : 0);
    uint N = 1u << bin;
    uint T = TrisPerChunk(N);
    uint first = p.binStart[bin] + chunk * T;
    uint count = min(T, p.binStart[bin + 1] - first);
    uint vpt = (N + 1) * (N + 2) / 2;
    uint ppt = N * N;
    uint vertexCount = count * vpt, primCount = count * ppt;
    SetMeshOutputCounts(vertexCount, primCount);

    Meshlet ml = Meshlets[p.meshlet];
    if (gtid < count)
    {
        uint slot = first + gtid;
        uint entry = (p.tris[slot >> 1] >> (16 * (slot & 1))) & 0xFFFF;
        uint packed = MeshletTriangles[ml.triangleOffset + (entry & 0x7F)];
        for (uint k = 0; k < 3; k++)
        {
            Vertex v = Vertices[MeshletVertices[ml.vertexOffset + ((packed >> (8 * k)) & 0xFF)]];
            s_TriPos[gtid * 3 + k] = v.pos;
            s_TriNrm[gtid * 3 + k] = v.nrm;
        }
        s_TriEdges[gtid] = entry >> 7;
    }
    GroupMemoryBarrierWithGroupSync();

    Instance I = Instances[p.instance];
    uint tag = (p.meshlet << 8) | N;
    for (uint it = 0; it < MAX_OUT / MS_THREADS; it++)
    {
        uint i = gtid + it * MS_THREADS;
        if (i < vertexCount)
        {
            uint e = TessTables[bin * 256 + i];
            uint t = e & 0xFF, wB = (e >> 8) & 0x1F, wC = (e >> 13) & 0x1F, wA = N - wB - wC;
            float3 ap = s_TriPos[t * 3], bp = s_TriPos[t * 3 + 1], cp = s_TriPos[t * 3 + 2];
            float3 an = s_TriNrm[t * 3], bn = s_TriNrm[t * 3 + 1], cn = s_TriNrm[t * 3 + 2];
            uint edges = s_TriEdges[t];
            float3 pos, nrm;
            if (wA == N) { pos = ap; nrm = an; }
            else if (wB == N) { pos = bp; nrm = bn; }
            else if (wC == N) { pos = cp; nrm = cn; }
            else if (wC == 0) EdgePoint2(ap, an, bp, bn, wB, N, 1u << ((edges >> 6) & 7), pos, nrm);
            else if (wB == 0) EdgePoint2(ap, an, cp, cn, wC, N, 1u << ((edges >> 3) & 7), pos, nrm);
            else if (wA == 0) EdgePoint2(bp, bn, cp, cn, wC, N, 1u << (edges & 7), pos, nrm);
            else
            {
                precise float inv = 1.0 / (float)N;
                precise float3 q = (ap * ((float)wA * inv) + bp * ((float)wB * inv)) + cp * ((float)wC * inv);
                precise float3 n = (an * ((float)wA * inv) + bn * ((float)wB * inv)) + cn * ((float)wC * inv);
                pos = q;
                nrm = n;
            }
            verts[i] = Finish(I, pos, nrm, tag);
        }
        if (i < primCount)
        {
            uint e = TessTables[(BINS + bin) * 256 + i];
            tris[i] = uint3(e & 0xFF, (e >> 8) & 0xFF, (e >> 16) & 0xFF);
        }
    }
}

// ---------------------------------------------------------------------------
// AS / MS 테셀레이션 v3 — v2 의 AS (삼각형 단위 병렬 분류) + 작은 MS 출력 (정점 64 / 삼각형 64 이하, 스레드 64, 한 번에 처리)
//   계수 1 / 2 / 4 / 8: 조각 하나에 삼각형 21 / 10 / 4 / 1 개.  계수 16: 삼각형 하나를 계수 8 짜리 부분 삼각형 4 개 (꼭짓점 쪽 3 + 가운데 1) 로 나눠 조각 4 개.
//   groupshared / 배리어 없이 스레드마다 필요한 정점만 읽는다 (꼭짓점 1 개, 변 2 개, 안쪽 3 개).
// ---------------------------------------------------------------------------
#define V3_MAX 64

uint TrisPerChunk3(uint bin)
{
    return bin == 0 ? 21u : bin == 1 ? 10u : bin == 2 ? 4u : 1u;
}

[outputtopology("triangle")]
[numthreads(V3_MAX, 1, 1)]
void MSTess3(uint gtid : SV_GroupThreadID, uint3 gid : SV_GroupID, in payload Tess2Payload p,
             out vertices VOut verts[V3_MAX], out indices uint3 tris[V3_MAX])
{
    uint bin = 0;
    while (bin + 1 < BINS && gid.x >= p.binEnd[bin]) bin++;
    uint chunk = gid.x - (bin > 0 ? p.binEnd[bin - 1] : 0);
    uint N = 1u << bin;
    uint first, count, sub = 0, pbin = bin;
    if (bin == 4)
    {
        first = p.binStart[bin] + (chunk >> 2);
        count = 1;
        sub = chunk & 3;
        pbin = 3;
    }
    else
    {
        uint T = TrisPerChunk3(bin);
        first = p.binStart[bin] + chunk * T;
        count = min(T, p.binStart[bin + 1] - first);
    }
    uint G = 1u << pbin;                       // 이 조각의 격자
    uint vpt = (G + 1) * (G + 2) / 2;
    uint ppt = G * G;
    uint vertexCount = count * vpt, primCount = count * ppt;
    SetMeshOutputCounts(vertexCount, primCount);

    if (gtid < vertexCount)
    {
        uint e = TessTables[pbin * 256 + gtid];
        uint t = e & 0xFF;
        uint3 w = uint3(0, (e >> 8) & 0x1F, (e >> 13) & 0x1F);
        w.x = G - w.y - w.z;
        if (bin == 4)
            w = sub == 0 ? w + uint3(8, 0, 0) : sub == 1 ? w + uint3(0, 8, 0) : sub == 2 ? w + uint3(0, 0, 8) : uint3(8, 8, 8) - w;

        uint slot = first + t;
        uint entry = (p.tris[slot >> 1] >> (16 * (slot & 1))) & 0xFFFF;
        uint edges = entry >> 7;
        Meshlet ml = Meshlets[p.meshlet];
        uint packed = MeshletTriangles[ml.triangleOffset + (entry & 0x7F)];
        uint ia = MeshletVertices[ml.vertexOffset + (packed & 0xFF)];
        uint ib = MeshletVertices[ml.vertexOffset + ((packed >> 8) & 0xFF)];
        uint ic = MeshletVertices[ml.vertexOffset + ((packed >> 16) & 0xFF)];

        float3 pos, nrm;
        if (w.x == N) { Vertex v = Vertices[ia]; pos = v.pos; nrm = v.nrm; }
        else if (w.y == N) { Vertex v = Vertices[ib]; pos = v.pos; nrm = v.nrm; }
        else if (w.z == N) { Vertex v = Vertices[ic]; pos = v.pos; nrm = v.nrm; }
        else if (w.z == 0) { Vertex P = Vertices[ia], Q = Vertices[ib]; EdgePoint2(P.pos, P.nrm, Q.pos, Q.nrm, w.y, N, 1u << ((edges >> 6) & 7), pos, nrm); }
        else if (w.y == 0) { Vertex P = Vertices[ia], Q = Vertices[ic]; EdgePoint2(P.pos, P.nrm, Q.pos, Q.nrm, w.z, N, 1u << ((edges >> 3) & 7), pos, nrm); }
        else if (w.x == 0) { Vertex P = Vertices[ib], Q = Vertices[ic]; EdgePoint2(P.pos, P.nrm, Q.pos, Q.nrm, w.z, N, 1u << (edges & 7), pos, nrm); }
        else
        {
            Vertex A = Vertices[ia], B = Vertices[ib], C = Vertices[ic];
            precise float inv = 1.0 / (float)N;
            precise float3 q = (A.pos * ((float)w.x * inv) + B.pos * ((float)w.y * inv)) + C.pos * ((float)w.z * inv);
            precise float3 n = (A.nrm * ((float)w.x * inv) + B.nrm * ((float)w.y * inv)) + C.nrm * ((float)w.z * inv);
            pos = q;
            nrm = n;
        }
        verts[gtid] = Finish(Instances[p.instance], pos, nrm, (p.meshlet << 8) | N);
    }
    if (gtid < primCount)
    {
        uint e = TessTables[(BINS + pbin) * 256 + gtid];
        tris[gtid] = uint3(e & 0xFF, (e >> 8) & 0xFF, (e >> 16) & 0xFF);
    }
}
