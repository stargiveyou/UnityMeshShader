#ifndef HUSKYLIBS_MESHLET_LIT_PARALLAX_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_PARALLAX_INCLUDED

// Parallax Occlusion Mapping (2026-12-26, Meshlet Lit 의 _PARALLAX_OCCLUSION) — 한 소스를 셋이 같이 쓴다:
//   네이티브 URP Lit / G 버퍼 PS (MeshletUrpLit.hlsl), 네이티브 SSAO 프리패스 (MeshletRender.hlsl), Unity 셰이더 "HuskyWork/Meshlet Lit".
// 알파 클립의 구멍이 프리패스와 색 패스에서 어긋나지 않으려면 같은 UV 가 나와야 하므로, URP 라이브러리를 쓰지 않는 float 식으로 둔다.
//
// URP Lit 의 패럴랙스 (_PARALLAXMAP 만 켬, MeshletLitParallaxUV) 는 높이를 한 번 읽어 UV 를 옮긴다. 여기서는 시선을 따라 높이 맵과 만나는 곳을 찾는다
// → 튀어나온 곳이 뒤를 가리고, 비스듬히 봐도 깊이가 유지된다. 규칙은 Unity 의 POM (core PerPixelDisplacement.hlsl, Shader Graph 의 POM 노드) 과 같다:
// 높이 1 = 폴리곤 면, 0 = 가장 깊은 곳 (안쪽으로만 들어간다).
//
// include 하는 쪽이 정의:
float  MeshletParallaxHeight(float2 uv, float lod);   // 높이 맵 G
float2 MeshletParallaxMapSize();                      // 높이 맵 mip 0 의 크기 (텍셀)

#define MESHLET_PARALLAX_MAX_STEPS 64      // 머티리얼 _ParallaxSteps 의 상한 (MeshletLit.shader 의 Range, C# MeshletMaterialReader 와 같은 값)
#define MESHLET_PARALLAX_MIN_COS   0.1     // 시선과 면이 이보다 평행하면 UV 이동을 더 늘리지 않는다 (실루엣에서 무늬가 끝없이 밀리는 것을 막는다)

// 옮긴 UV 는 가려진 경계에서 끊긴다 → 이웃 픽셀과의 차이로 밉을 고르면 경계에 흐린 줄이 생긴다. 그래서 표면 텍스처는 옮기기 전 UV 의 그래디언트로 읽는다.
// 텍스처 샘플 함수 (MeshletSampleTex / SampleMaterialTexture / MeshletLitSample) 가 이 값을 본다. 켜지 않은 드로우는 예전과 같은 샘플이다.
static bool   s_MeshletUvGradient = false;
static float2 s_MeshletUvDdx = float2(0.0, 0.0);
static float2 s_MeshletUvDdy = float2(0.0, 0.0);

void MeshletSetUvGradient(float2 uvDdx, float2 uvDdy)
{
    s_MeshletUvGradient = true;
    s_MeshletUvDdx = uvDdx;
    s_MeshletUvDdy = uvDdy;
}

// 표면 → 카메라 방향을 탄젠트 공간으로 (core ParallaxMapping.hlsl GetViewDirectionTangentSpace 와 같은 식).
// normalWS / tangentWS = 보간한 값 그대로 (정규화 전), tangentWS.w = 바이탄젠트 부호. 탄젠트가 없는 메시 (0) 는 xy = 0 → 옮기지 않는다
float3 MeshletParallaxViewDirTS(float3 normalWS, float4 tangentWS, float3 viewDirWS)
{
    float3 bitangent = (tangentWS.w > 0.0 ? 1.0 : -1.0) * cross(normalWS, tangentWS.xyz);
    return float3(dot(tangentWS.xyz, viewDirWS), dot(bitangent, viewDirWS), dot(normalWS, viewDirWS)) / max(length(normalWS), 1e-6);
}

// 시선 위의 점 t (0 = 폴리곤 면, 1 = 가장 깊은 곳) 이 높이 맵보다 얼마나 아래에 있는가 (0 이상 = 표면에 닿았다)
float MeshletParallaxBelow(float2 uv, float2 ray, float t, float lod)
{
    return MeshletParallaxHeight(uv + ray * t, lod) - 1.0 + t;
}

// uv = 타일링을 적용한 UV, uvDdx / uvDdy = 그 그래디언트, depth = _Parallax (UV 단위 깊이 — 타일 한 장의 폭에 대한 비율), maxSteps = _ParallaxSteps.
// 걸음 수는 정하지 않아도 화면에 맞춰진다: 파인 깊이가 화면에서 차지하는 픽셀 수 (확대됐으면 텍셀 수) 만큼만 걷고, 1 픽셀이 안 되면 읽지 않는다.
float2 MeshletParallaxOcclusionUV(float2 uv, float2 uvDdx, float2 uvDdy, float3 viewDirTS, float depth, float maxSteps, float mipBias)
{
    // 뒷면에서 보면 (z < 0) 보는 쪽에서 안으로 들어간다
    float2 ray = viewDirTS.xy * (-depth / max(abs(viewDirTS.z), MESHLET_PARALLAX_MIN_COS));

    // UV 이동을 화면 픽셀로 (그래디언트의 역행렬)
    float area = abs(uvDdx.x * uvDdy.y - uvDdx.y * uvDdy.x);   // 픽셀 하나가 덮는 UV 넓이
    float pixels = length(float2(ray.x * uvDdy.y - ray.y * uvDdy.x, ray.y * uvDdx.x - ray.x * uvDdx.y)) / max(area, 1e-14);
    float fade = saturate(pixels * 2.0 - 1.0);

    [branch]
    if (fade > 0.0)
    {
        float2 size = MeshletParallaxMapSize();
        // 밉 = 픽셀 넓이로 (긴 축으로 고르면 비스듬한 면의 높이가 뭉개진다). 바이어스는 다른 텍스처와 같게
        float lod = max(0.5 * log2(max(area * size.x * size.y, 1e-14)) + mipBias, 0.0);
        float texels = length(ray * size) * exp2(-lod);
        float layer = 1.0 / clamp(min(pixels, texels), 1.0, clamp(maxSteps, 1.0, float(MESHLET_PARALLAX_MAX_STEPS)));

        // 같은 간격으로 내려가며 처음 표면 아래로 들어간 구간 [t0, t1] 을 찾는다. t = 1 (바닥) 에서는 늘 닿는다
        float t0 = 0.0, t1 = 0.0;
        float below1 = MeshletParallaxBelow(uv, ray, 0.0, lod);
        float below0 = below1;
        [loop]
        for (uint i = 0u; i <= uint(MESHLET_PARALLAX_MAX_STEPS) && below1 < 0.0; ++i)
        {
            t0 = t1;
            below0 = below1;
            t1 += layer;
            below1 = MeshletParallaxBelow(uv, ray, t1, lod);
        }
        // 구간 안을 할선법으로 두 번 좁힌다
        [unroll]
        for (uint k = 0u; k < 2u; ++k)
        {
            float t = t0 + (t1 - t0) * (below0 / min(below0 - below1, -1e-6));
            float below = MeshletParallaxBelow(uv, ray, t, lod);
            if (below < 0.0)
            {
                t0 = t;
                below0 = below;
            }
            else
            {
                t1 = t;
                below1 = below;
            }
        }
        uv += ray * ((t0 + (t1 - t0) * (below0 / min(below0 - below1, -1e-6))) * fade);
    }
    return uv;
}

#endif // HUSKYLIBS_MESHLET_LIT_PARALLAX_INCLUDED
