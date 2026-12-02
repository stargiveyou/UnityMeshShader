// 인스턴싱 벤치마크용 BatchRendererGroup 렌더러 (2026-11-30, Source~/Tests/instancingBenchmark.cs 가 만든다).
// - 메시 하나 + 서브메시별 머티리얼. 머티리얼은 URP Lit 그대로 쓴다 (BRG 는 DOTS_INSTANCING_ON 변형을 쓴다, SRP Batcher 필요).
// - 인스턴스 데이터 = raw GraphicsBuffer: [0..64) 0, objectToWorld 3x4 × N, worldToObject 3x4 × N (Unity BRG 예제와 같은 배치).
// - 컬링 = Burst 잡 하나: 인스턴스 월드 바운딩 구 vs 컬링 평면. 그림자 뷰는 분할 (캐스케이드) 마다 따로 골라 splitVisibilityMask 로 그린다.
// - useMeshLod: Unity Mesh LOD (MeshLodUtility.GenerateMeshLods 로 만든 메시) 레벨을 인스턴스마다 골라 레벨별 드로우 (activeMeshLod).
//   선택식은 GPU Resident Drawer 의 InstanceCuller.ComputeMeshLODLevel (C++ CalculateMeshLod 와 같은 식) 을 옮겼다 (크로스페이드 없음).
// - targetCamera 의 뷰 (와 그 카메라의 그림자 뷰) 에만 그린다: lodParameters.cameraPosition 으로 구분 (Scene 뷰 등은 빈 결과).
// 패키지에는 들어가지 않는다 (make_package.py 는 Runtime / Editor / Resources / Shaders / Samples 만 담는다).
using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader.Benchmark
{
    public unsafe class BenchBrgRenderer : MonoBehaviour
    {
        public Mesh mesh;
        public Material[] materials;
        public Camera targetCamera;
        public ShadowCastingMode shadowCasting = ShadowCastingMode.Off;
        public bool receiveShadows;
        [Tooltip("메시에 Mesh LOD 가 있으면 인스턴스마다 레벨을 고른다 (QualitySettings.meshLodThreshold 사용).")]
        public bool useMeshLod;

        BatchRendererGroup m_Brg;
        GraphicsBuffer m_Data;
        BatchID m_Batch;
        BatchMeshID m_MeshId;
        NativeArray<BatchMaterialID> m_MatIds;
        NativeArray<float4> m_Spheres;   // 컬링: 월드 바운딩 구
        NativeArray<float4> m_LodBounds; // LOD: 월드 AABB 중심 + 지름² (GRD 와 같은 값)
        NativeArray<int> m_LodTriangles; // 레벨별 삼각형 수 (통계)
        int m_Count;
        Bounds m_Bounds;
        int* m_Stats; // [0] 카메라 뷰 보이는 인스턴스, [1] 그림자 뷰 (분할 합), [2] 컬링 호출 수, [3] 카메라 뷰 삼각형 수 (천 단위), [4..19] 카메라 뷰 레벨별 인스턴스

        public int instanceCount => m_Count;
        public int lastCameraVisible => m_Stats != null ? m_Stats[0] : 0;
        public int lastShadowVisible => m_Stats != null ? m_Stats[1] : 0;
        public int cullCalls => m_Stats != null ? m_Stats[2] : 0;
        /// <summary>마지막 카메라 뷰에서 그린 삼각형 수 (천 단위).</summary>
        public int lastCameraKiloTriangles => m_Stats != null ? m_Stats[3] : 0;
        public int LastCameraLevelCount(int level) => m_Stats != null && level >= 0 && level < 16 ? m_Stats[4 + level] : 0;
        public int lodCount => mesh != null ? Mathf.Max(1, mesh.lodCount) : 1;

        /// <summary>인스턴스 월드 행렬 + 메시 로컬 바운딩 구. 활성 상태면 BRG 를 다시 만든다.</summary>
        public void SetInstances(Matrix4x4[] matrices, Vector3 localCenter, float localRadius)
        {
            DestroyBrg();
            ReleaseData();
            m_Count = matrices.Length;
            m_Spheres = new NativeArray<float4>(m_Count, Allocator.Persistent);
            m_LodBounds = new NativeArray<float4>(m_Count, Allocator.Persistent);
            Bounds local = mesh.bounds;
            int floats = 16 + 24 * m_Count;
            var data = new NativeArray<float>(floats, Allocator.Temp, NativeArrayOptions.ClearMemory);
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            for (int i = 0; i < m_Count; i++)
            {
                Matrix4x4 m = matrices[i];
                Write3x4(data, 16 + 12 * i, m);
                Write3x4(data, 16 + 12 * m_Count + 12 * i, m.inverse);
                Vector3 c = m.MultiplyPoint3x4(localCenter);
                float s = Mathf.Max(((Vector3)m.GetColumn(0)).magnitude, Mathf.Max(((Vector3)m.GetColumn(1)).magnitude, ((Vector3)m.GetColumn(2)).magnitude));
                float r = localRadius * s;
                m_Spheres[i] = new float4(c.x, c.y, c.z, r);
                // 월드 AABB (GRD 의 worldAABB 와 같다: |M| * extents)
                Vector3 wc = m.MultiplyPoint3x4(local.center), e = local.extents;
                var we = new Vector3(
                    Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                    Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                    Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
                m_LodBounds[i] = new float4(wc.x, wc.y, wc.z, Mathf.Max(we.sqrMagnitude, 1e-5f) * 4f);
                min = Vector3.Min(min, c - Vector3.one * r);
                max = Vector3.Max(max, c + Vector3.one * r);
            }
            m_Bounds = new Bounds();
            m_Bounds.SetMinMax(min, max);
            m_Data = new GraphicsBuffer(GraphicsBuffer.Target.Raw, floats, 4);
            m_Data.SetData(data);
            data.Dispose();
            int levels = lodCount;
            m_LodTriangles = new NativeArray<int>(levels, Allocator.Persistent);
            for (int l = 0; l < levels; l++)
            {
                int tris = 0;
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                    tris += (int)(mesh.lodCount > 1 ? mesh.GetLod(sub, l).indexCount : mesh.GetIndexCount(sub)) / 3;
                m_LodTriangles[l] = tris;
            }
            if (isActiveAndEnabled)
                CreateBrg();
        }

        static void Write3x4(NativeArray<float> d, int o, Matrix4x4 m)
        {
            d[o + 0] = m.m00; d[o + 1] = m.m10; d[o + 2] = m.m20;
            d[o + 3] = m.m01; d[o + 4] = m.m11; d[o + 5] = m.m21;
            d[o + 6] = m.m02; d[o + 7] = m.m12; d[o + 8] = m.m22;
            d[o + 9] = m.m03; d[o + 10] = m.m13; d[o + 11] = m.m23;
        }

        void OnEnable()
        {
            if (m_Count > 0)
                CreateBrg();
        }

        void OnDisable() => DestroyBrg();

        void OnDestroy()
        {
            DestroyBrg();
            ReleaseData();
            if (m_Stats != null)
            {
                UnsafeUtility.Free(m_Stats, Allocator.Persistent);
                m_Stats = null;
            }
        }

        void CreateBrg()
        {
            if (m_Brg != null || mesh == null || materials == null || m_Data == null)
                return;
            if (m_Stats == null)
            {
                m_Stats = (int*)UnsafeUtility.Malloc(4 * 20, 4, Allocator.Persistent);
                UnsafeUtility.MemClear(m_Stats, 4 * 20);
            }
            m_Brg = new BatchRendererGroup(OnPerformCulling, IntPtr.Zero);
            m_Brg.SetGlobalBounds(m_Bounds);
            m_MeshId = m_Brg.RegisterMesh(mesh);
            m_MatIds = new NativeArray<BatchMaterialID>(materials.Length, Allocator.Persistent);
            for (int s = 0; s < materials.Length; s++)
                m_MatIds[s] = m_Brg.RegisterMaterial(materials[s]);
            var meta = new NativeArray<MetadataValue>(2, Allocator.Temp);
            meta[0] = new MetadataValue { NameID = Shader.PropertyToID("unity_ObjectToWorld"), Value = 0x80000000u | 64u };
            meta[1] = new MetadataValue { NameID = Shader.PropertyToID("unity_WorldToObject"), Value = 0x80000000u | (uint)(64 + 48 * m_Count) };
            m_Batch = m_Brg.AddBatch(meta, m_Data.bufferHandle);
            meta.Dispose();
        }

        void DestroyBrg()
        {
            if (m_Brg != null)
            {
                m_Brg.Dispose();
                m_Brg = null;
            }
            if (m_MatIds.IsCreated)
                m_MatIds.Dispose();
        }

        void ReleaseData()
        {
            m_Data?.Release();
            m_Data = null;
            if (m_Spheres.IsCreated) m_Spheres.Dispose();
            if (m_LodBounds.IsCreated) m_LodBounds.Dispose();
            if (m_LodTriangles.IsCreated) m_LodTriangles.Dispose();
            m_Count = 0;
        }

        JobHandle OnPerformCulling(BatchRendererGroup group, BatchCullingContext ctx, BatchCullingOutput output, IntPtr userContext)
        {
            if (targetCamera == null || m_Count == 0)
                return default;
            bool shadow = ctx.viewType == BatchCullingViewType.Light;
            if (ctx.viewType != BatchCullingViewType.Camera && !shadow)
                return default;
            if (shadow && shadowCasting == ShadowCastingMode.Off)
                return default;
            if (Vector3.Distance(ctx.lodParameters.cameraPosition, targetCamera.transform.position) > 0.01f)
                return default;
            bool lod = useMeshLod && mesh.lodCount > 1;
            var lp = ctx.lodParameters;
            // GRD: meshLodConstant = meshLodThreshold * (2 tan(fov/2)) / cameraPixelHeight (원근), sqr 로 쓴다
            float screenMetric = lp.isOrthographic ? 2f * lp.orthoSize : 2f * Mathf.Tan(Mathf.Deg2Rad * lp.fieldOfView * 0.5f);
            float lodConstant = QualitySettings.meshLodThreshold * screenMetric / Mathf.Max(1, lp.cameraPixelHeight);
            var curve = mesh.lodSelectionCurve;
            var job = new CullJob
            {
                spheres = m_Spheres,
                lodBounds = m_LodBounds,
                lodTriangles = m_LodTriangles,
                planes = ctx.cullingPlanes,
                splits = ctx.cullingSplits,
                materials = m_MatIds,
                batch = m_Batch,
                mesh = m_MeshId,
                shadow = shadow,
                lod = lod,
                lodCount = lod ? Mathf.Min(mesh.lodCount, 16) : 1,
                lodSlope = curve.lodSlope,
                lodBias = curve.lodBias,
                sqrLodConstant = lodConstant * lodConstant,
                ortho = lp.isOrthographic,
                cameraPosition = lp.cameraPosition,
                filter = new BatchFilterSettings
                {
                    renderingLayerMask = 1,
                    layer = (byte)gameObject.layer,
                    motionMode = MotionVectorGenerationMode.Camera,
                    shadowCastingMode = shadowCasting,
                    receiveShadows = receiveShadows,
                    staticShadowCaster = false,
                    allDepthSorted = false,
                },
                output = (BatchCullingOutputDrawCommands*)output.drawCommands.GetUnsafePtr(),
                stats = m_Stats,
            };
            return job.Schedule();
        }

        [BurstCompile(CompileSynchronously = true)]
        struct CullJob : IJob
        {
            [ReadOnly] public NativeArray<float4> spheres;
            [ReadOnly] public NativeArray<float4> lodBounds;
            [ReadOnly] public NativeArray<int> lodTriangles;
            [ReadOnly] public NativeArray<Plane> planes;
            [ReadOnly] public NativeArray<CullingSplit> splits;
            [ReadOnly] public NativeArray<BatchMaterialID> materials;
            public BatchID batch;
            public BatchMeshID mesh;
            public bool shadow, lod, ortho;
            public int lodCount;
            public float lodSlope, lodBias, sqrLodConstant;
            public float3 cameraPosition;
            public BatchFilterSettings filter;
            [NativeDisableUnsafePtrRestriction] public BatchCullingOutputDrawCommands* output;
            [NativeDisableUnsafePtrRestriction] public int* stats;

            int SelectLevel(int i)
            {
                // GRD InstanceCuller.ComputeMeshLODLevel (forceLod / lodSelectionBias = 0)
                float4 b = lodBounds[i];
                float camSqrHeight = ortho ? sqrLodConstant : math.lengthsq(b.xyz - cameraPosition) * sqrLodConstant;
                float pct = math.sqrt(camSqrHeight / b.w);
                float level = math.log2(pct) * lodSlope + lodBias;
                level = math.clamp(math.max(level, 0f), 0f, lodCount - 1);
                return (int)math.floor(level);
            }

            public void Execute()
            {
                int n = spheres.Length, splitCount = math.max(1, splits.Length), subCount = materials.Length;
                int levels = lod ? lodCount : 1;
                if (!shadow)
                    for (int l = 0; l < 16; l++) stats[4 + l] = 0;
                var visible = (int*)UnsafeUtility.Malloc(4L * n * splitCount, 4, Allocator.TempJob);
                var cmds = (BatchDrawCommand*)UnsafeUtility.Malloc(UnsafeUtility.SizeOf<BatchDrawCommand>() * subCount * splitCount * levels, UnsafeUtility.AlignOf<BatchDrawCommand>(), Allocator.TempJob);
                var scratch = lod ? new NativeArray<int>(n, Allocator.Temp, NativeArrayOptions.UninitializedMemory) : default;
                var levelOf = lod ? new NativeArray<byte>(n, Allocator.Temp, NativeArrayOptions.UninitializedMemory) : default;
                var levelCount = new NativeArray<int>(16, Allocator.Temp);
                int total = 0, cmdCount = 0;
                long cameraTris = 0;
                for (int sp = 0; sp < splitCount; sp++)
                {
                    int planeOffset = splits.Length > 0 ? splits[sp].cullingPlaneOffset : 0;
                    int planeCount = splits.Length > 0 ? splits[sp].cullingPlaneCount : planes.Length;
                    int start = total, found = 0;
                    for (int l = 0; l < 16; l++) levelCount[l] = 0;
                    for (int i = 0; i < n; i++)
                    {
                        float4 s = spheres[i];
                        bool inside = true;
                        for (int p = 0; p < planeCount; p++)
                        {
                            Plane pl = planes[planeOffset + p];
                            if (pl.normal.x * s.x + pl.normal.y * s.y + pl.normal.z * s.z + pl.distance < -s.w)
                            {
                                inside = false;
                                break;
                            }
                        }
                        if (!inside)
                            continue;
                        if (lod)
                        {
                            int level = SelectLevel(i);
                            levelOf[found] = (byte)level;
                            scratch[found] = i;
                            levelCount[level]++;
                        }
                        else
                        {
                            visible[start + found] = i;
                        }
                        found++;
                    }
                    total += found;
                    if (found == 0)
                        continue;
                    if (!lod)
                    {
                        for (int sub = 0; sub < subCount; sub++)
                            cmds[cmdCount++] = Command(start, found, sub, sp, 0);
                        if (!shadow) cameraTris = (long)found * lodTriangles[0];
                        continue;
                    }
                    // 레벨별로 모은다 (레벨 오름차순, 레벨 안은 원래 순서)
                    var cursor = new NativeArray<int>(16, Allocator.Temp);
                    int acc = start;
                    for (int l = 0; l < levels; l++) { cursor[l] = acc; acc += levelCount[l]; }
                    for (int k = 0; k < found; k++)
                        visible[cursor[levelOf[k]]++] = scratch[k];
                    acc = start;
                    for (int l = 0; l < levels; l++)
                    {
                        int count = levelCount[l];
                        if (count > 0)
                            for (int sub = 0; sub < subCount; sub++)
                                cmds[cmdCount++] = Command(acc, count, sub, sp, l);
                        acc += count;
                        if (!shadow)
                        {
                            cameraTris += (long)count * lodTriangles[l];
                            stats[4 + l] = count;
                        }
                    }
                    cursor.Dispose();
                }
                var ranges = (BatchDrawRange*)UnsafeUtility.Malloc(UnsafeUtility.SizeOf<BatchDrawRange>(), UnsafeUtility.AlignOf<BatchDrawRange>(), Allocator.TempJob);
                ranges[0] = new BatchDrawRange { drawCommandsBegin = 0, drawCommandsCount = (uint)cmdCount, filterSettings = filter };
                output->drawCommands = cmds;
                output->drawCommandCount = cmdCount;
                output->visibleInstances = visible;
                output->visibleInstanceCount = total;
                output->drawRanges = ranges;
                output->drawRangeCount = cmdCount > 0 ? 1 : 0;
                output->instanceSortingPositions = null;
                output->instanceSortingPositionFloatCount = 0;
                stats[shadow ? 1 : 0] = total;
                stats[2]++;
                if (!shadow)
                {
                    stats[3] = (int)(cameraTris / 1000);
                    if (!lod) stats[4] = total;
                }
                if (lod) { scratch.Dispose(); levelOf.Dispose(); }
                levelCount.Dispose();
            }

            BatchDrawCommand Command(int offset, int count, int sub, int split, int level) => new BatchDrawCommand
            {
                visibleOffset = (uint)offset,
                visibleCount = (uint)count,
                batchID = batch,
                materialID = materials[sub],
                meshID = mesh,
                submeshIndex = (ushort)sub,
                splitVisibilityMask = shadow ? (ushort)(1 << split) : (ushort)0xff,
                flags = BatchDrawCommandFlags.None,
                sortingPosition = 0,
                activeMeshLod = (ushort)level,
            };
        }
    }
}
