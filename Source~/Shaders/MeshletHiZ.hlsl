// UnityMeshShader — HiZ 빌드 (2026-11-27, HiZ 오클루전 컬링). 플러그인 이벤트 kEventHiZ 가 mip 마다 한 번씩 디스패치한다.
//
// 카메라 깊이 (역Z) → R32_FLOAT mip 피라미드. 텍셀 = 블록의 가장 먼 깊이 (역Z 최솟값) → "이 블록 어디든 이보다 더 멀면 가려짐".
//   mip0 크기 = ceil(W / 2) × ceil(H / 2), mip L 크기 = max(1, mip0 >> L) (D3D12 mip 크기 규칙). 픽셀 p 는 mip L 텍셀
//   min(p >> (L + 1), 크기 − 1) — 홀수 크기 mip 의 남는 마지막 줄은 다음 mip 의 마지막 텍셀에 합친다 (3 줄 최솟값) → 빠지는 픽셀 없음.
//   mip0 텍셀 (x, y) = 깊이 픽셀 (2x..2x+1, 2y..2y+1) 의 최솟값 (W / H 가 홀수면 마지막 텍셀은 1 줄).
//   MSAA 깊이 (HIZ_MSAA) 는 픽셀의 모든 샘플 중 최솟값.
//   (2026-11-27 처음에는 mip0 을 2 의 거듭제곱으로 채웠다 — 1080p 에서 1024 × 1024 → 지금 960 × 540)
// 바인딩 (플러그인 HiZ 루트 시그니처): b0 root constants 8 DW, t0 깊이 SRV, u0 이전 mip (mip 0 에선 null UAV), u1 이번 mip.
// MeshletRender.hlsl HiZOccluded 가 이 규약으로 읽는다.

struct HiZConstants
{
    uint2 srcSize;   // mip 0: 깊이 크기 (픽셀), 그 외: 이전 mip 크기
    uint2 dstSize;   // 이번 mip 크기
    uint  samples;   // MSAA 샘플 수 (HIZ_MSAA)
    uint3 pad;
};
ConstantBuffer<HiZConstants> K : register(b0);

#ifdef HIZ_MSAA
Texture2DMS<float> Depth : register(t0);
#else
Texture2D<float>   Depth : register(t0);
#endif
RWTexture2D<float> Src : register(u0);
RWTexture2D<float> Dst : register(u1);

float LoadDepth(uint2 p)
{
    p = min(p, K.srcSize - 1); // 홀수 크기: 마지막 텍셀은 마지막 픽셀만 (같은 픽셀을 다시 읽음)
#ifdef HIZ_MSAA
    float d = 1.0;
    for (uint s = 0; s < K.samples; ++s)
        d = min(d, Depth.Load(int2(p), s));
    return d;
#else
    return Depth.Load(int3(p, 0));
#endif
}

[numthreads(8, 8, 1)]
void CSHiZDepth(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= K.dstSize.x || id.y >= K.dstSize.y)
        return;
    uint2 p = id.xy * 2;
    Dst[id.xy] = min(min(LoadDepth(p), LoadDepth(p + uint2(1, 0))), min(LoadDepth(p + uint2(0, 1)), LoadDepth(p + uint2(1, 1))));
}

[numthreads(8, 8, 1)]
void CSHiZReduce(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= K.dstSize.x || id.y >= K.dstSize.y)
        return;
    uint2 p = id.xy * 2;
    uint2 q = min(p + 1, K.srcSize - 1);
    float d = min(min(Src[p], Src[uint2(q.x, p.y)]), min(Src[uint2(p.x, q.y)], Src[q]));
    // 이전 mip 크기가 홀수 (> 1) 면 이번 mip 의 마지막 텍셀이 남는 마지막 줄 (p + 2) 까지 맡는다
    bool xTail = id.x == K.dstSize.x - 1 && p.x + 2 == K.srcSize.x - 1;
    bool yTail = id.y == K.dstSize.y - 1 && p.y + 2 == K.srcSize.y - 1;
    if (xTail)
        d = min(d, min(Src[uint2(p.x + 2, p.y)], Src[uint2(p.x + 2, q.y)]));
    if (yTail)
        d = min(d, min(Src[uint2(p.x, p.y + 2)], Src[uint2(q.x, p.y + 2)]));
    if (xTail && yTail)
        d = min(d, Src[p + 2]);
    Dst[id.xy] = d;
}
