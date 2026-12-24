#ifndef HUSKYLIBS_MESHLET_LIT_META_PASS_INCLUDED
#define HUSKYLIBS_MESHLET_LIT_META_PASS_INCLUDED

// "HuskyWork/Meshlet Lit" Meta 패스 (2026-12-25) - 간접광을 만드는 쪽 (Surface Cache GI, 라이트맵 굽기) 이 머티리얼의 알베도 / 이미션을 읽는다.
// 이 패스가 없는 머티리얼의 MeshRenderer 는 Surface Cache GI 에서 빠진다 (빛을 가리지도, 튕기지도 않는다).
//
// 식은 URP Lit 의 Meta 패스 (LitMetaPass.hlsl) 를 그대로 부른다: 버전마다 디퓨즈의 단위가 달라 (Unity 7 의 BRDFData 는 1/PI 를 곱해 둔 값) 옮겨 적지 않는다.
// 그 파일이 LitInput.hlsl 에서 가져오는 표면 함수만 같은 이름으로 준다.

#include "MeshletLitInput.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "MeshletLitShared.hlsl"

void InitializeStandardLitSurfaceData(float2 uv, out SurfaceData surfaceData)
{
    MeshletLitMaterial mat = MeshletLitGetMaterial();
    mat.flags &= ~MAT_ALPHA_TO_COVERAGE; // 텍스처에 굽는 패스라 MSAA 가 없다
    surfaceData = MeshletLitSurface(mat, uv, (mat.flags & MAT_ALPHA_CLIP) != 0);
}

#include "Packages/com.unity.render-pipelines.universal/Shaders/LitMetaPass.hlsl"

#endif // HUSKYLIBS_MESHLET_LIT_META_PASS_INCLUDED
