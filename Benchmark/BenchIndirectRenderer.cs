// 인스턴싱 벤치마크용 Graphics.DrawMeshInstancedIndirect 렌더러 (2026-11-30, Source~/Tests/instancingBenchmark.cs 가 만든다).
// - 머티리얼 = Hidden/HMSBench/IndirectLit (URP Lit 패스를 그대로 include 하고 procedural instancing setup 만 붙인 셰이더).
//   원본 URP Lit 머티리얼에서 CreateMaterial 로 속성 / 키워드를 복사해 만든다.
// - 인스턴스 데이터 = StructuredBuffer<float4> (인스턴스마다 6 개: objectToWorld 행 0..2, worldToObject 행 0..2).
// - gpuCulling 끔: 모든 인스턴스를 그린다 (Unity 는 드로우 전체 바운드만 컬링).
//   켬: targetCamera 의 beginCameraRendering 에서 컴퓨트로 바운딩 구 vs 프러스텀 6 평면 → Append 버퍼 → CopyCounterValue 로 args 인스턴스 수.
//   (그림자 뷰도 카메라 컬링 결과를 쓰므로 그림자를 켠 측정에서는 쓰지 않는다.)
// 패키지에는 들어가지 않는다.
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Benchmark
{
    public class BenchIndirectRenderer : MonoBehaviour
    {
        public const string ShaderName = "Hidden/HMSBench/IndirectLit";

        public Mesh mesh;
        public Material[] materials;
        public ComputeShader cullShader;
        public bool gpuCulling;
        public Camera targetCamera;
        public ShadowCastingMode shadowCasting = ShadowCastingMode.Off;
        public bool receiveShadows;

        GraphicsBuffer m_Data, m_Spheres, m_Visible, m_Args;
        CommandBuffer m_Cmd;
        int m_Count;
        Bounds m_Bounds;
        readonly Plane[] m_Planes = new Plane[6];
        readonly Vector4[] m_PlaneVectors = new Vector4[6];

        static readonly int k_InstanceData = Shader.PropertyToID("_HmsInstanceData");
        static readonly int k_Visible = Shader.PropertyToID("_HmsVisible");
        static readonly int k_UseVisible = Shader.PropertyToID("_HmsUseVisible");
        static readonly int k_Spheres = Shader.PropertyToID("_HmsSpheres");
        static readonly int k_VisibleOut = Shader.PropertyToID("_HmsVisibleOut");
        static readonly int k_Planes = Shader.PropertyToID("_HmsPlanes");
        static readonly int k_Count = Shader.PropertyToID("_HmsCount");

        public int instanceCount => m_Count;

        /// <summary>URP Lit 머티리얼 → 벤치 셰이더 머티리얼 (속성 / 키워드 / 큐 복사).</summary>
        public static Material CreateMaterial(Material source)
        {
            var m = new Material(Shader.Find(ShaderName)) { name = source.name + " (DMII)", hideFlags = HideFlags.DontSave };
            m.CopyPropertiesFromMaterial(source);
            m.shaderKeywords = source.shaderKeywords;
            m.renderQueue = source.renderQueue;
            return m;
        }

        public void SetInstances(Matrix4x4[] matrices, Vector3 localCenter, float localRadius)
        {
            Release();
            m_Count = matrices.Length;
            var data = new Vector4[m_Count * 6];
            var spheres = new Vector4[m_Count];
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            for (int i = 0; i < m_Count; i++)
            {
                Matrix4x4 m = matrices[i], inv = m.inverse;
                for (int r = 0; r < 3; r++)
                {
                    data[i * 6 + r] = m.GetRow(r);
                    data[i * 6 + 3 + r] = inv.GetRow(r);
                }
                Vector3 c = m.MultiplyPoint3x4(localCenter);
                float s = Mathf.Max(((Vector3)m.GetColumn(0)).magnitude, Mathf.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
                float rad = localRadius * s;
                spheres[i] = new Vector4(c.x, c.y, c.z, rad);
                min = Vector3.Min(min, c - Vector3.one * rad);
                max = Vector3.Max(max, c + Vector3.one * rad);
            }
            m_Bounds = new Bounds();
            m_Bounds.SetMinMax(min, max);
            m_Data = new GraphicsBuffer(GraphicsBuffer.Target.Structured, data.Length, 16);
            m_Data.SetData(data);
            m_Spheres = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_Count, 16);
            m_Spheres.SetData(spheres);
            m_Visible = new GraphicsBuffer(GraphicsBuffer.Target.Append, m_Count, 4);
            int subCount = mesh.subMeshCount;
            var args = new uint[subCount * 5];
            for (int s = 0; s < subCount; s++)
            {
                args[s * 5 + 0] = mesh.GetIndexCount(s);
                args[s * 5 + 1] = (uint)m_Count;
                args[s * 5 + 2] = mesh.GetIndexStart(s);
                args[s * 5 + 3] = mesh.GetBaseVertex(s);
                args[s * 5 + 4] = 0;
            }
            m_Args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, args.Length, 4);
            m_Args.SetData(args);
            foreach (var mat in materials)
            {
                mat.SetBuffer(k_InstanceData, m_Data);
                mat.SetBuffer(k_Visible, m_Visible);
                mat.SetFloat(k_UseVisible, gpuCulling ? 1f : 0f);
            }
        }

        void OnEnable() => RenderPipelineManager.beginCameraRendering += OnBeginCamera;

        void OnDisable() => RenderPipelineManager.beginCameraRendering -= OnBeginCamera;

        void OnDestroy() => Release();

        void Release()
        {
            m_Data?.Release(); m_Spheres?.Release(); m_Visible?.Release(); m_Args?.Release();
            m_Data = m_Spheres = m_Visible = m_Args = null;
            m_Cmd?.Release();
            m_Cmd = null;
            m_Count = 0;
        }

        void Update()
        {
            if (m_Count == 0 || mesh == null)
                return;
            for (int s = 0; s < materials.Length && s < mesh.subMeshCount; s++)
                Graphics.DrawMeshInstancedIndirect(mesh, s, materials[s], m_Bounds, m_Args, s * 20, null, shadowCasting, receiveShadows,
                    gameObject.layer, targetCamera, LightProbeUsage.BlendProbes);
        }

        void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            if (!gpuCulling || m_Count == 0 || camera != targetCamera || cullShader == null)
                return;
            GeometryUtility.CalculateFrustumPlanes(camera, m_Planes);
            for (int i = 0; i < 6; i++)
                m_PlaneVectors[i] = new Vector4(m_Planes[i].normal.x, m_Planes[i].normal.y, m_Planes[i].normal.z, m_Planes[i].distance);
            m_Cmd ??= new CommandBuffer { name = "HMSBench DMII Cull" };
            m_Cmd.Clear();
            int kernel = 0;
            m_Cmd.SetBufferCounterValue(m_Visible, 0);
            m_Cmd.SetComputeVectorArrayParam(cullShader, k_Planes, m_PlaneVectors);
            m_Cmd.SetComputeIntParam(cullShader, k_Count, m_Count);
            m_Cmd.SetComputeBufferParam(cullShader, kernel, k_Spheres, m_Spheres);
            m_Cmd.SetComputeBufferParam(cullShader, kernel, k_VisibleOut, m_Visible);
            m_Cmd.DispatchCompute(cullShader, kernel, (m_Count + 63) / 64, 1, 1);
            for (int s = 0; s < materials.Length && s < mesh.subMeshCount; s++)
                m_Cmd.CopyCounterValue(m_Visible, m_Args, (uint)(s * 20 + 4));
            context.ExecuteCommandBuffer(m_Cmd);
        }
    }
}
