// Meshlet 레이트레이싱 가속 구조 인스턴스의 머티리얼 셰이더 (2026-11-28, MeshletRayTracing.cs).
// Unity 가속 구조에 지오메트리 인스턴스를 넣으려면 머티리얼이 필요하고, AddInstancesIndirect 는 GPU 인스턴싱이 켜진 머티리얼을 요구한다.
// 그림자 레이는 인라인 레이트레이싱 (RayQuery) 이라 이 셰이더가 실행되는 일은 없다. 화면에 그려지지도 않는다.
Shader "Hidden/HuskyWork/Meshlet RayTracing"
{
    SubShader
    {
        Pass
        {
            ColorMask 0
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            float4 Vert(Attributes input) : SV_POSITION
            {
                UNITY_SETUP_INSTANCE_ID(input);
                return UnityObjectToClipPos(input.positionOS);
            }

            float4 Frag() : SV_Target
            {
                return 0;
            }
            ENDHLSL
        }
    }
}
