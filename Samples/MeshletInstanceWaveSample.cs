// 동적 인스턴스 예제 (2026-11-26 7번): Burst 잡이 매 프레임 인스턴스 행렬을 NativeArray 에 쓰고,
// MeshletRenderer.SetInstanceTransforms 가 그 배열을 그대로 플러그인에 넘긴다 (바뀐 범위만 GPU 로 — 버퍼 재생성 없음, 모션 벡터 자동).
//
// 사용: MeshletRenderer (에셋 지정) 가 있는 오브젝트에 붙이고 Play. 인스턴싱이 Off 면 Indirect 로 켠다.
//   grid x * y 인스턴스를 렌더러 로컬 공간의 격자에 놓고, 파도(높이) + 자전으로 움직인다.
//   colorize = 인스턴스마다 색 (SetInstanceColors, 한 번), hideEvery = n 번째마다 숨김 (SetInstancesVisible).
// 측정용 공개 값: lastJobMs (잡 예약 + 완료), lastSetMs (SetInstanceTransforms 호출).

using System.Diagnostics;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader.Samples
{
    [RequireComponent(typeof(MeshletRenderer))]
    [DisallowMultipleComponent]
    public sealed class MeshletInstanceWaveSample : MonoBehaviour
    {
        public Vector2Int grid = new Vector2Int(100, 100);
        [Tooltip("격자 간격 (렌더러 로컬 단위)")]
        public float spacing = 14f;
        [Tooltip("인스턴스 균등 스케일 (렌더러 로컬)")]
        public float instanceScale = 1f;
        public float amplitude = 2f;
        public float wavelength = 60f;
        public float speed = 1.5f;
        [Tooltip("자전 속도 (도/초, 인스턴스마다 조금씩 다름)")]
        public float spin = 20f;
        public bool colorize = true;
        [Tooltip("0 = 숨기지 않음, n = n 번째 인스턴스마다 숨김")]
        [Min(0)] public int hideEvery;

        public double lastJobMs { get; private set; }
        public double lastSetMs { get; private set; }
        public int instanceCount => m_Count;

        MeshletRenderer m_Renderer;
        NativeArray<float4x4> m_Matrices;
        int m_Count;
        readonly Stopwatch m_Watch = new Stopwatch();

        [BurstCompile]
        struct WaveJob : IJobParallelFor
        {
            public NativeArray<float4x4> output;
            public int width;
            public float spacing, scale, amplitude, k, time, speed, spin;

            public void Execute(int i)
            {
                int x = i % width, z = i / width;
                float2 p = new float2((x - (width - 1) * 0.5f) * spacing, (z - (output.Length / width - 1) * 0.5f) * spacing);
                float phase = math.length(p) * k - time * speed;
                float y = amplitude * math.sin(phase);
                float yaw = math.radians(time * spin * (0.5f + (i * 0.618034f) % 1f) + i * 37f);
                output[i] = float4x4.TRS(new float3(p.x, y, p.y), quaternion.RotateY(yaw), new float3(scale));
            }
        }

        void OnEnable()
        {
            m_Renderer = GetComponent<MeshletRenderer>();
            Rebuild();
        }

        void OnDisable()
        {
            if (m_Matrices.IsCreated)
                m_Matrices.Dispose();
            m_Count = 0;
        }

        void OnValidate()
        {
            grid = Vector2Int.Max(grid, Vector2Int.one);
            if (isActiveAndEnabled && m_Renderer != null && m_Count != grid.x * grid.y)
                Rebuild();
        }

        /// <summary>인스턴스 목록 전체를 새로 설정 (수가 바뀔 때). 이후 프레임은 부분 갱신.</summary>
        void Rebuild()
        {
            if (m_Matrices.IsCreated)
                m_Matrices.Dispose();
            m_Count = grid.x * grid.y;
            m_Matrices = new NativeArray<float4x4>(m_Count, Allocator.Persistent);
            if (m_Renderer.instancing == MeshletInstancingMode.Off)
                m_Renderer.instancing = MeshletInstancingMode.Indirect;
            Schedule(0f).Complete();
            m_Renderer.SetInstances(m_Matrices.Reinterpret<Matrix4x4>().ToArray(), false);
            if (colorize || hideEvery > 0)
            {
                var colors = new Color[m_Count];
                for (int i = 0; i < m_Count; i++)
                    colors[i] = colorize ? Color.HSVToRGB((i * 0.618034f) % 1f, 0.45f, 1f) : Color.white;
                m_Renderer.SetInstanceColors(0, colors);
                if (hideEvery > 0)
                    for (int i = hideEvery - 1; i < m_Count; i += hideEvery)
                        m_Renderer.SetInstanceVisible(i, false);
            }
        }

        JobHandle Schedule(float time) => new WaveJob
        {
            output = m_Matrices,
            width = grid.x,
            spacing = spacing,
            scale = instanceScale,
            amplitude = amplitude,
            k = 2f * math.PI / math.max(wavelength, 1e-3f),
            time = time,
            speed = speed,
            spin = spin,
        }.Schedule(m_Count, 256);

        void Update()
        {
            if (!m_Matrices.IsCreated || m_Renderer == null)
                return;
            m_Watch.Restart();
            Schedule(Time.time).Complete();
            lastJobMs = m_Watch.Elapsed.TotalMilliseconds;
            m_Watch.Restart();
            // float4x4 와 Matrix4x4 는 메모리 배치가 같다 (열 우선 16 float) → 복사 없이 넘긴다
            m_Renderer.SetInstanceTransforms(0, m_Matrices.Reinterpret<Matrix4x4>());
            lastSetMs = m_Watch.Elapsed.TotalMilliseconds;
        }
    }
}
