// 인스턴싱 벤치마크 (2026-11-30): DrawMeshInstancedIndirect procedural instancing setup.
// 인스턴스마다 float4 6 개 = objectToWorld 행 0..2, worldToObject 행 0..2. _HmsUseVisible 이면 GPU 컬링 결과 (원본 인덱스) 를 거친다.
#ifndef HMS_BENCH_INSTANCING_INCLUDED
#define HMS_BENCH_INSTANCING_INCLUDED

#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED)
StructuredBuffer<float4> _HmsInstanceData;
StructuredBuffer<uint> _HmsVisible;
float _HmsUseVisible;
#endif

void HmsBenchSetup()
{
#if defined(UNITY_PROCEDURAL_INSTANCING_ENABLED)
    uint id = unity_InstanceID;
    if (_HmsUseVisible > 0.5)
        id = _HmsVisible[id];
    uint b = id * 6;
    unity_ObjectToWorld = float4x4(_HmsInstanceData[b], _HmsInstanceData[b + 1], _HmsInstanceData[b + 2], float4(0, 0, 0, 1));
    unity_WorldToObject = float4x4(_HmsInstanceData[b + 3], _HmsInstanceData[b + 4], _HmsInstanceData[b + 5], float4(0, 0, 0, 1));
#endif
}

#endif
