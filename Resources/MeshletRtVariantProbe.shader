// 레이트레이싱 그림자의 URP 수신자 (MeshletRayTracing.sceneReceivers) 용 셰이더 변형 탐침 (2026-11-30).
//
// URP 수신자는 URP 셰이더의 _MAIN_LIGHT_SHADOWS_SCREEN 변형에 기댄다. 플레이어 빌드에서 URP 는 그 변형을 지울 수 있고
// (빌드에 든 렌더러 어디에도 Screen Space Shadows 기능이 없을 때), 지워져도 오류 없이 다른 변형 (섀도맵) 으로 그린다.
// 이 셰이더는 URP 셰이더와 같은 조건으로 걸러지도록 같은 multi_compile 줄과 RenderPipeline 태그를 가진다
// (URP 의 키워드 필터는 이 태그가 붙은 셰이더에, 변형 스트리퍼는 이 키워드를 가진 모든 셰이더에 적용된다).
// MeshletRayTracing 이 전역 키워드를 SCREEN 만 켠 상태에서 1×1 타깃에 그려 읽는다: 1 = 변형이 빌드에 있음, 0 = 없음.
Shader "Hidden/HuskyWork/Meshlet RT Variant Probe"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Name "Probe"
            ZTest Always ZWrite Off Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN

            float4 Vert(uint id : SV_VertexID) : SV_Position
            {
                // 화면을 덮는 삼각형 하나
                return float4(float((id << 1) & 2) * 2.0 - 1.0, float(id & 2) * 2.0 - 1.0, 0.5, 1.0);
            }

            float4 Frag() : SV_Target
            {
            #if defined(_MAIN_LIGHT_SHADOWS_SCREEN)
                return 1.0;
            #else
                return 0.0;
            #endif
            }
            ENDHLSL
        }
    }
}
