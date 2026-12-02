// UnityMeshShader PoC — D3D12 Amplification + Mesh + Pixel shader
//
// 큐브 그리드(gridX × gridY)를 정점 버퍼 없이 GPU 에서 생성한다.
//  - AS: 스레드 1개 = 큐브 1개. 프러스텀 컬링 후 보이는 큐브만 payload 로 압축해 DispatchMesh.
//  - MS: 그룹 1개 = 큐브 1개 (24 정점 / 12 삼각형, 면마다 평면 노멀).
//  - PS: 단순 램버트.
// 상수는 Root Constants(b0, 28 dword) 로 전달된다. 레이아웃은 C++/C# DrawParams 와 일치해야 한다.

struct Constants
{
    float4x4 viewProj;    // Unity GPU projection * view (column-major, mul(M, v))
    float3   gridOrigin;
    float    time;
    float    spacing;
    float    cubeSize;
    float    waveAmp;
    uint     gridX;
    uint     gridY;
    uint     cubeCount;
    uint     pad0;
    uint     pad1;
};
ConstantBuffer<Constants> C : register(b0);

#define AS_GROUP_SIZE 32

struct Payload
{
    uint cubeIndices[AS_GROUP_SIZE];
};

float3 CubeCenter(uint cube)
{
    uint ix = cube % C.gridX;
    uint iz = cube / C.gridX;
    float x = (float(ix) - (C.gridX - 1) * 0.5) * C.spacing;
    float z = (float(iz) - (C.gridY - 1) * 0.5) * C.spacing;
    float d = length(float2(x, z));
    float y = C.waveAmp * sin(C.time * 1.5 - d * 0.15);
    return C.gridOrigin + float3(x, y, z);
}

// 클립 공간 4개 측면 평면 (Gribb-Hartmann) + 카메라 뒤쪽 제외. 반지름 r 의 구가 걸치면 보이는 것으로 본다.
bool SphereVisible(float3 c, float r)
{
    float4 r0 = C.viewProj[0];
    float4 r1 = C.viewProj[1];
    float4 r3 = C.viewProj[3];
    float4 planes[4] = { r3 + r0, r3 - r0, r3 + r1, r3 - r1 };
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        float4 p = planes[i];
        float len = length(p.xyz);
        if (dot(p.xyz, c) + p.w < -r * len)
            return false;
    }
    float w = dot(r3.xyz, c) + r3.w; // 뷰 공간 깊이 (앞쪽이 양수)
    return w > -r * length(r3.xyz);
}

groupshared Payload s_Payload;

[numthreads(AS_GROUP_SIZE, 1, 1)]
void ASMain(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID)
{
    uint cube = gid * AS_GROUP_SIZE + gtid;
    bool visible = false;
    if (cube < C.cubeCount)
        visible = SphereVisible(CubeCenter(cube), C.cubeSize * 0.8661);

    // 웨이브 크기 >= 32 가정 (NVIDIA 32 / AMD 32·64). PoC 범위.
    if (visible)
        s_Payload.cubeIndices[WavePrefixCountBits(visible)] = cube;
    uint visibleCount = WaveActiveCountBits(visible);
    DispatchMesh(visibleCount, 1, 1, s_Payload);
}

struct VertexOut
{
    float4 pos    : SV_Position;
    float3 normal : NORMAL;
    float3 color  : COLOR0;
};

static const float3 kNormal[6] = { float3(1,0,0), float3(-1,0,0), float3(0,1,0), float3(0,-1,0), float3(0,0,1), float3(0,0,-1) };
static const float3 kU[6]      = { float3(0,0,1), float3(0,0,-1), float3(1,0,0), float3(1,0,0),  float3(-1,0,0), float3(1,0,0) };
static const float3 kV[6]      = { float3(0,1,0), float3(0,1,0),  float3(0,0,1), float3(0,0,-1), float3(0,1,0),  float3(0,1,0) };

float3 Palette(uint cube)
{
    float h = frac(float(cube % C.gridX) / C.gridX * 0.6 + float(cube / C.gridX) / C.gridY * 0.4);
    float3 k = float3(1.0, 2.0 / 3.0, 1.0 / 3.0);
    float3 rgb = saturate(abs(frac(h + k) * 6.0 - 3.0) - 1.0);
    return lerp(float3(0.9, 0.9, 0.9), rgb, 0.75);
}

[outputtopology("triangle")]
[numthreads(24, 1, 1)]
void MSMain(uint gtid : SV_GroupThreadID, uint gid : SV_GroupID,
            in payload Payload p,
            out vertices VertexOut verts[24],
            out indices uint3 tris[12])
{
    SetMeshOutputCounts(24, 12);

    uint cube = p.cubeIndices[gid];
    float3 center = CubeCenter(cube);

    uint face = gtid / 4;
    uint corner = gtid % 4;
    float2 st = float2((corner & 1) ? 1.0 : -1.0, (corner & 2) ? 1.0 : -1.0);
    float3 n = kNormal[face];
    float3 local = (n + kU[face] * st.x + kV[face] * st.y) * (C.cubeSize * 0.5);

    VertexOut o;
    o.pos = mul(C.viewProj, float4(center + local, 1.0));
    o.normal = n;
    o.color = Palette(cube);
    verts[gtid] = o;

    if (gtid < 12)
    {
        uint b = (gtid / 2) * 4;
        tris[gtid] = (gtid & 1) ? uint3(b + 1, b + 3, b + 2) : uint3(b + 0, b + 1, b + 2);
    }
}

float4 PSMain(VertexOut i) : SV_Target
{
    float3 L = normalize(float3(0.4, 0.8, 0.3));
    float ndl = saturate(dot(normalize(i.normal), L));
    return float4(i.color * (0.25 + 0.75 * ndl), 1.0);
}
