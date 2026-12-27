// Meshlet 데이터/상수 타입. GPU 레이아웃은 Source~/Shaders/MeshletRender.hlsl 과 일치해야 한다.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>
    /// 에셋 정점 (48 bytes). GPU 에는 기본으로 압축해서 올린다 (MeshletPackedVertex 20 bytes, MeshletVertexPacking) — 압축을 끄거나 압축할 수 없는
    /// 에셋은 이 배치 그대로 (HLSL HMS_FULL_VERTEX). tangent.w = 바이탄젠트 부호 (Unity Mesh.tangents 와 같음).
    /// 포맷 1 에셋(24 bytes, position/normal 만)은 uv/tangent 가 0 → MeshletAsset.hasMaterialAttributes 로 판별, Rebuild 필요.
    /// </summary>
    [Serializable, StructLayout(LayoutKind.Sequential)]
    public struct MeshletVertex
    {
        public Vector3 position;
        public Vector3 normal;
        public Vector4 tangent;
        public Vector2 uv;
    }

    /// <summary>meshlet 범위 (16 bytes, 에셋용 — GPU 헤더는 MeshletDescGpu). 오프셋은 meshletVertices / meshletTriangles 배열 기준.</summary>
    [Serializable, StructLayout(LayoutKind.Sequential)]
    public struct MeshletDesc
    {
        public uint vertexOffset;
        public uint vertexCount;
        public uint triangleOffset;
        public uint triangleCount;
    }

    /// <summary>
    /// meshlet 컬링 데이터 (48 bytes, object space). coneCutoff &gt;= 1 이면 콘 컬링 불가.
    /// submesh: 이 meshlet 이 속한 원본 서브메시 (GPU SubmeshId 뷰/피킹/검증용).
    /// </summary>
    [Serializable, StructLayout(LayoutKind.Sequential)]
    public struct MeshletBounds
    {
        public Vector3 center;
        public float radius;
        public Vector3 coneApex;
        public float coneCutoff;
        public Vector3 coneAxis;
        public uint submesh;
    }

    /// <summary>
    /// 원본 서브메시 하나의 meshlet 범위. 같은 서브메시의 meshlet 은 [meshletOffset, meshletOffset + meshletCount) 에 연속 배치되며
    /// 서브메시(머티리얼) 경계를 넘는 meshlet 은 없다. Triangles 가 아닌 토폴로지는 meshletCount = 0 (건너뜀).
    /// </summary>
    [Serializable]
    public struct MeshletSubmesh
    {
        public uint meshletOffset;
        /// <summary>원본(LOD 0) meshlet 수. LOD 에셋이면 [meshletOffset, +meshletCount) 가 원본 삼각형을 정확히 덮는 레벨 0 이다.</summary>
        public uint meshletCount;
        public uint triangleCount;
        public MeshTopology topology;
        /// <summary>
        /// LOD 에셋: 이 서브메시의 모든 LOD 레벨 meshlet 수 (레벨 0 이 앞, 레벨 오름차순, [meshletOffset, +lodMeshletCount) 연속).
        /// 0 = LOD 없음 (meshletCount 가 전부).
        /// </summary>
        public uint lodMeshletCount;

        public bool skipped => topology != MeshTopology.Triangles;
        /// <summary>모든 레벨을 포함한 meshlet 수 (LOD 없으면 meshletCount).</summary>
        public uint totalMeshletCount => lodMeshletCount > meshletCount ? lodMeshletCount : meshletCount;
    }

    /// <summary>
    /// meshlet 하나의 LOD 판정 데이터 (48 bytes, object space, 클러스터 DAG — Nanite 식).
    /// 그린다 ⇔ 투영(self) ≤ τ &lt; 투영(parent). 투영(b) = b.error / max(|b.center − 카메라| − b.radius, near) × (화면 높이 × P[1][1] / 2) 픽셀.
    /// self = 이 meshlet 을 만든 단순화의 오차 구 (원본 meshlet 은 error 0 → 항상 충분히 정밀),
    /// parent = 이 meshlet 이 속한 그룹을 단순화한 결과의 오차 구 (float.MaxValue = 더 거친 버전 없음).
    /// 빌더가 parent 구 ⊇ self 구, parent.error ≥ self.error (단조)를 보장 → 판정이 meshlet 마다 독립이어도 크랙 없는 컷이 된다.
    /// </summary>
    [Serializable, StructLayout(LayoutKind.Sequential)]
    public struct MeshletLod
    {
        public Vector3 selfCenter;
        public float selfRadius;
        public Vector3 parentCenter;
        public float parentRadius;
        public float selfError;
        public float parentError;
        /// <summary>이 meshlet 이 속한 그룹 (MeshletAsset.lodGroups 인덱스 — parent 쪽).</summary>
        public int group;
        /// <summary>이 meshlet 을 만든 그룹 (단순화 원본, -1 = 원본 meshlet).</summary>
        public int refined;
    }

    /// <summary>
    /// LOD 그룹 (32 bytes): 같은 레벨의 인접 meshlet 4~32 개 묶음. 그룹 삼각형을 경계를 잠근 채 단순화해 한 레벨 위 meshlet 을 만든다.
    /// center/radius/error = 단순화 결과의 오차 구 (error = float.MaxValue 면 더 단순화하지 못한 말단 그룹).
    /// 멤버 meshlet 은 [meshletOffset, +meshletCount) 에 연속.
    /// </summary>
    [Serializable, StructLayout(LayoutKind.Sequential)]
    public struct MeshletLodGroup
    {
        public Vector3 center;
        public float radius;
        public float error;
        public int depth;
        public uint meshletOffset;
        public uint meshletCount;

        public bool terminal => error >= float.MaxValue;
    }

    /// <summary>
    /// Meshlet LOD (클러스터 DAG) 빌드 설정. 빌드는 에디터 전용 네이티브 DLL (meshoptimizer clusterlod) 로 한다.
    /// 켜면 레벨 0 meshlet 도 meshoptimizer 클러스터라이저로 만든다 (coneWeight / spatialWeight / fallbackGap 무시).
    /// </summary>
    [Serializable]
    public sealed class MeshletLodSettings
    {
        [Tooltip("클러스터 LOD 계층 생성 (에디터 빌드 시 meshoptimizer DLL 사용)")]
        public bool enabled;

        [Tooltip("그룹 크기 목표 (meshlet 수). 그룹마다 삼각형을 합쳐 단순화한다. 실제 그룹은 최대 1/3 더 클 수 있음 (16 → 최대 21)")]
        [Range(4, 32)] public int groupSize = 16;

        [Tooltip("레벨마다 삼각형 목표 비율 (0.5 = 절반)")]
        [Range(0.2f, 0.8f)] public float simplifyRatio = 0.5f;

        [Tooltip("단순화 결과가 이 비율보다 크면 그 그룹은 '막힘' (말단) — 더 이상 레벨을 만들지 않는다")]
        [Range(0.5f, 0.98f)] public float stuckThreshold = 0.85f;

        [Tooltip("가장 거친 레벨 (-1 = 제한 없음). 예: 3 → 레벨 0 ~ 3 만 남기고 레벨 3 을 말단으로 — 더 멀어져도 레벨 3 을 그린다 " +
                 "(Unity LODGroup 의 마지막 LOD 처럼). 상위 레벨에서 형상이 크게 망가지는 에셋 (잎 카드 등) 용. 먼 거리 삼각형은 늘어난다 (2026-12-01)")]
        [Min(-1)] public int maxLevel = -1;

        [Tooltip("노멀 속성 가중치 (속성 인식 단순화). 0 = 위치만")]
        [Range(0f, 4f)] public float normalWeight = 0.5f;

        [Tooltip("UV 시임(같은 위치, 다른 UV) 정점을 보호 — 텍스처가 시임에서 찢어지지 않게")]
        public bool protectUvSeams = true;

        [Tooltip("다른 서브메시와 맞닿은 정점을 모든 레벨에서 고정 — 서브메시(머티리얼)는 따로 단순화되므로 끄면 그 경계에 틈이 생길 수 있다")]
        public bool lockSubmeshBorders = true;

        [Tooltip("관대(permissive) 단순화: 보호하지 않은 속성 불연속(노멀 하드 엣지 등)을 가로지르는 붕괴 허용 — 단순화가 잘 된다")]
        public bool permissive = true;

        [Tooltip("일반 단순화가 막히면 sloppy(정점 군집) 단순화로 재시도 — 잎 카드처럼 분리된 조각이 많을 때")]
        public bool sloppyFallback = true;

        [Tooltip("그룹 단순화 뒤 잠긴 경계 변(이웃 그룹과 맞닿은 변)이 그대로 남았는지 검사 — 아니면 일반 단순화로 다시, 그래도 아니면 그 그룹은 단순화하지 않음. " +
                 "permissive / sloppy 가 드물게 경계 삼각형을 뒤집거나 잠긴 정점을 없애 생기는 크랙을 막는다 (clusterlod 패치)")]
        public bool verifyLockedBoundaries = true;

        [Tooltip("더 단순화하지 못한(막힌) 그룹의 정점을 이후 레벨에서도 잠금 — 원본 clusterlod 는 막힌 그룹을 버려 다음 레벨에서 그 경계가 잠기지 않고, " +
                 "이웃이 경계를 단순화해 막힌 영역과의 사이에 크랙이 생긴다 (clusterlod 패치)")]
        public bool lockTerminalBorders = true;

        [Tooltip("sloppy 단순화 결과의 오차 배율 (외형 손상 보정)")]
        [Range(1f, 4f)] public float sloppyErrorFactor = 2f;

        [Tooltip("반대 방향 면 사이의 접힘선을 보존 (얇은 판/잎). 약간 느림")]
        public bool preserveFolds;

        [Tooltip("삼각형 밀도를 고르게 (변형 메시 권장, 삼각형 수 약간 증가)")]
        public bool regularize;

        [Tooltip("오차를 변 길이 × 이 값으로 제한 (서브픽셀 삼각형 제거 우선). 0 = 끔")]
        [Range(0f, 4f)] public float errorEdgeLimit;

        [Tooltip("면적 보존 (잎): 그룹을 단순화해 줄어든 열린 경계(잎 카드 가장자리) 면적만큼 남은 경계를 바깥으로 민다 (clusterlod dilate borders). " +
                 "멀리서 잎이 성겨지는 것을 줄인다. 위치가 바뀐 정점은 상위 레벨 전용 새 정점이 된다 (레벨 0 은 그대로).\n" +
                 "Auto = 잎 같은 서브메시만 (삼각형 절반 이상이 열린 변을 갖고, 연결 조각이 평균 16 삼각형 이하), All = 모든 서브메시, Off = 끔")]
        public MeshletLodAreaPreservation areaPreservation = MeshletLodAreaPreservation.Auto;

        [Tooltip("면적 보존으로 민 거리를 단순화 오차에 더한다 (자식 오차 + 이번 레벨 최대 이동량). 이동량은 레벨마다 쌓여 먼 레벨에서는 나무 크기만큼 " +
                 "커질 수 있어, 끄면 크게 부푼 삼각형이 1 px 오차 안인 것처럼 선택된다")]
        public bool areaPreservationError = true;

        [Tooltip("레벨 1 이상 (단순화한 레벨) meshlet 의 최대 정점 수. 0 = 레벨 0 과 같음 (기본).\n" +
                 "모든 레벨이 정점 64 이하면 플러그인이 출력 정점 64 선언 메시 셰이더를 쓴다 — 상위 레벨 meshlet 은 늘지만 (정점 ~60 개에 삼각형 35~45 개) " +
                 "meshlet 하나가 훨씬 싸서 LOD 장면이 빨라진다 (2026-12-03: 색 패스 −19 ~ −50 %, 모션 벡터 −14 ~ −40 %, 그림자 ~ −10 %. 화질 같음).\n" +
                 "128 이면 같은 삼각형을 더 적은 그룹으로 만들지만 드로우 전체가 128 선언 MS 를 쓴다 (2026-11-27 ~ 12-03 기본값, 64 선언이 생기기 전에는 숲 장면 32~45% 빠름)")]
        [Range(0, 128)] public int upperLevelMaxVertices;

        [Tooltip("레벨 1 이상 meshlet 의 최대 삼각형 수 (4 의 배수). 0 = 레벨 0 과 같음 (기본)")]
        [Range(0, 128)] public int upperLevelMaxTriangles;

        [Tooltip("레벨 1 이상을 meshopt_buildMeshletsSpatial (채움 가중치) 로 클러스터화 — 끄면 레벨 0 과 같은 Flex (공간 분할 우선)")]
        public bool upperLevelSpatialClusters;

        [Tooltip("upperLevelSpatialClusters 의 채움 가중치 (0 = 공간적으로 뭉친 것 우선, 1 = 한도까지 채우기 우선)")]
        [Range(0f, 1f)] public float upperLevelFillWeight = 0.5f;

        [Tooltip("레벨 1 이상 Flex 클러스터화의 분할 계수 (퍼진 클러스터를 나눔, 0 = 나누지 않음). 음수 = 레벨 0 과 같음 (2)")]
        [Range(-1f, 4f)] public float upperLevelSplitFactor = -1f;

        [Tooltip("레벨 1 이상 클러스터의 최소 삼각형 수 목표 (0 = 최대의 1/3)")]
        [Range(0, 128)] public int upperLevelMinTriangles;

        /// <summary>레벨 1 이상 클러스터화를 따로 하는가.</summary>
        public bool hasUpperLevelClusters => upperLevelMaxVertices > 0 || upperLevelMaxTriangles > 0 || upperLevelSpatialClusters ||
                                             upperLevelSplitFactor >= 0f || upperLevelMinTriangles > 0;

        public MeshletLodSettings Clone() => (MeshletLodSettings)MemberwiseClone();
    }

    /// <summary>MeshletLodSettings.areaPreservation (2026-11-27, 잎 면적 보존).</summary>
    public enum MeshletLodAreaPreservation
    {
        Off = 0,
        [InspectorName("Auto (잎 같은 서브메시)")] Auto = 1,
        All = 2,
    }

    [Serializable]
    public sealed class MeshletBuildSettings
    {
        [Tooltip("meshlet 당 최대 정점 수 (NVIDIA 권장 64, 셰이더 상한 128)")]
        [Range(3, 128)] public int maxVertices = 64;

        [Tooltip("meshlet 당 최대 삼각형 수 (NVIDIA 권장 124~126, 셰이더 상한 128)")]
        [Range(1, 128)] public int maxTriangles = 124;

        [Tooltip("삼각형 노멀이 meshlet 평균 노멀과 비슷한 것을 우선 (높을수록 노멀 콘이 좁아져 백페이스 컬링이 잘 됨)")]
        [Range(0f, 2f)] public float coneWeight = 0.25f;

        [Tooltip("meshlet 중심에 가까운 삼각형을 우선 (높을수록 바운딩 구가 작아져 프러스텀 컬링이 잘 됨)")]
        [Range(0f, 1f)] public float spatialWeight = 0.1f;

        [Tooltip("인덱스 인접 삼각형이 없을 때(정점 분리/분리된 조각) 공간상 가까운 삼각형으로 채우는 허용 거리. " +
                 "단위 = 평균 변 길이, 기준 = 현재 meshlet 반지름 + 이 값. 0 = 제한 없음 (채움률↑, 바운드/콘 커짐)")]
        [Range(0f, 16f)] public float fallbackGap = 2f;

        [Tooltip("클러스터 LOD 계층 (Nanite 식 DAG)")]
        public MeshletLodSettings lod = new MeshletLodSettings();

        public MeshletBuildSettings Clone()
        {
            var c = (MeshletBuildSettings)MemberwiseClone();
            c.lod = (lod ?? new MeshletLodSettings()).Clone();
            return c;
        }
    }

    public enum MeshletDebugMode
    {
        [InspectorName("Lit (Material)")] Lit = 0,
        MeshletId = 1,
        TriangleId = 2,
        Normal = 3,
        VertexFill = 4,
        TriangleFill = 5,
        ConeCullability = 6,
        SubmeshId = 7,
        InstanceId = 8,
        /// <summary>메인 라이트 그림자 감쇠만 (흰색 = 빛, 검정 = 그림자). URP MainLightShadow 와 같은 식 — 그림자 받기 확인용.</summary>
        [InspectorName("Main Light Shadow")] MainLightShadow = 9,
        /// <summary>Meshlet LOD 레벨 색 (L0 파랑, L1 초록, L2 노랑, L3 주황, L4 빨강, L5 보라, L6 하늘, L7 흰색). LOD 가 없거나 꺼져 있으면 모두 L0.</summary>
        [InspectorName("LOD Level")] LodLevel = 10,
    }

    /// <summary>AS/MS/CS 가 기록하는 GPU 통계 (RWStructuredBuffer&lt;uint&gt;[16], 2026-11-27 HiZ 로 8 → 16).</summary>
    public struct MeshletGpuStats
    {
        /// <summary>meshlet: 검사 (LOD 켬이면 컷에 든 것) / 프러스텀 / 콘 컬링 / 그림 / 삼각형 / 정점. HiZ 2 단계면 두 단계의 합.
        /// Deferred 카메라에서 서브메시를 G 버퍼와 Forward 로 나눠 그리면 G 버퍼에 그린 것만 센다 (투명 서브메시도 불투명이 있으면 세지 않는다).</summary>
        public uint tested, frustumCulled, coneCulled, drawn, triangles, vertices;
        /// <summary>GPU 인스턴싱: 컬링 검사한 인스턴스 / 최종적으로 컬링된 인스턴스 (거리 + 프러스텀 + HiZ, Off 모드는 0).</summary>
        public uint instancesTested, instancesCulled;
        /// <summary>HiZ (2026-11-27): 1차에서 이전 프레임 HiZ 에 가려져 보류된 인스턴스 / 그중 2차에서 이번 HiZ 로 다시 보여 그린 인스턴스.
        /// 최종 HiZ 컬링 = instancesOccluded − instancesRecovered.</summary>
        public uint instancesOccluded, instancesRecovered;
        /// <summary>HiZ 에 가려져 끝내 그리지 않은 meshlet (1차가 보류한 것 중 2차에서 다시 보인 것은 뺀다. 통째로 걸러진 인스턴스의 meshlet 은 세지 않는다).</summary>
        public uint meshletsOccluded;
        /// <summary>인스턴스 거리 컬링 (2026-12-01, MeshletRenderer.instanceCullDistance) 으로 버린 인스턴스 (instancesCulled 에 포함).</summary>
        public uint instancesDistanceCulled;
        public int frame;
        public bool valid;
    }

    /// <summary>
    /// GPU 인스턴싱 방식.
    /// Direct   = DispatchMesh(meshlet 그룹, 인스턴스 수, 1): 모든 인스턴스의 AS 그룹이 실행되고 AS 가 인스턴스 구 → meshlet 컬링.
    /// Indirect = 컴퓨트 셰이더(CSCullInstances)가 보이는 인스턴스만 압축 → GPU 가 쓴 인자로 ExecuteIndirect(DISPATCH_MESH).
    /// </summary>
    public enum MeshletInstancingMode
    {
        Off = 0,
        [InspectorName("Direct (DispatchMesh × instances)")] Direct = 1,
        [InspectorName("Indirect (GPU cull + ExecuteIndirect)")] Indirect = 2,
    }

    public enum MeshletInstanceSource
    {
        [Tooltip("격자 + 시드 기반 무작위 회전/스케일/흔들림")] Grid = 0,
        [Tooltip("instanceMatrices 목록 (SetInstances 로 지정)")] Matrices = 1,
    }

    /// <summary>
    /// 인스턴스 하나 (StructuredBuffer&lt;Instance&gt; t10, 112 bytes). 렌더러 로컬 공간 안의 3x4 변환 (행 3개).
    /// 최종 world = 렌더러 localToWorld × 이 변환 (셰이더에서 합성) → 렌더러를 움직여도 다시 올리지 않는다.
    /// maxScale = 3x3 열 길이 최댓값 (바운딩 구 반지름 스케일). prevRow* = 이전 프레임 변환 (모션 벡터용, 안 움직이면 row* 와 같음).
    /// flags = k_Hidden / k_Tinted, tintRG/tintBA = half4 틴트 (r | g &lt;&lt; 16, b | a &lt;&lt; 16) — 2026-11-26 7번 (예전 pad 자리).
    /// 버퍼는 플러그인 소유 (HMS_CreateInstanceBuffer) 이고 플러그인이 이 구조체를 채운다. C# 에서는 읽기(기즈모/테스트)에 쓴다.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletInstance
    {
        public Vector4 row0, row1, row2;
        public float maxScale;
        public uint flags;
        public uint tintRG, tintBA;
        public Vector4 prevRow0, prevRow1, prevRow2;

        /// <summary>flags: 숨김 (AS / 컬링 CS 가 건너뜀).</summary>
        public const uint k_Hidden = 1;
        /// <summary>flags: tintRG/tintBA 를 Lit 베이스 색에 곱한다.</summary>
        public const uint k_Tinted = 2;

        public bool hidden => (flags & k_Hidden) != 0;

        /// <summary>현재 변환 (행 3개 → 4x4).</summary>
        public Matrix4x4 matrix
        {
            get
            {
                var m = Matrix4x4.identity;
                m.SetRow(0, row0);
                m.SetRow(1, row1);
                m.SetRow(2, row2);
                return m;
            }
        }

        /// <summary>틴트 (선형, 없으면 흰색).</summary>
        public Color tint => (flags & k_Tinted) == 0 ? Color.white
            : new Color(Mathf.HalfToFloat((ushort)(tintRG & 0xFFFF)), Mathf.HalfToFloat((ushort)(tintRG >> 16)),
                        Mathf.HalfToFloat((ushort)(tintBA & 0xFFFF)), Mathf.HalfToFloat((ushort)(tintBA >> 16)));

        public static MeshletInstance From(in Matrix4x4 m) => From(m, m);

        public static MeshletInstance From(in Matrix4x4 m, in Matrix4x4 previous)
        {
            Vector3 c0 = m.GetColumn(0), c1 = m.GetColumn(1), c2 = m.GetColumn(2);
            return new MeshletInstance
            {
                row0 = m.GetRow(0),
                row1 = m.GetRow(1),
                row2 = m.GetRow(2),
                maxScale = Mathf.Sqrt(Mathf.Max(c0.sqrMagnitude, Mathf.Max(c1.sqrMagnitude, c2.sqrMagnitude))),
                prevRow0 = previous.GetRow(0),
                prevRow1 = previous.GetRow(1),
                prevRow2 = previous.GetRow(2),
            };
        }
    }

    /// <summary>
    /// 모션 벡터 패스. URP 모션 벡터 텍스처(TAA / DLSS 등 시간적 업스케일러 / 오브젝트 모션 블러가 읽음)의 meshlet 픽셀을
    /// 카메라 이동 + 렌더러/인스턴스 이동으로 덮어쓴다.
    /// Auto   = URP 가 이번 카메라에 모션 벡터를 그릴 때만 (TAA·시간적 업스케일러 사용 또는 오브젝트 모션 블러).
    /// Always = 항상 (모션 벡터를 요청해 URP 가 그리게 만든다 — 다른 커스텀 패스가 읽는 경우). Game 카메라만.
    /// </summary>
    /// <summary>
    /// Meshlet LOD 선택 (2026-11-26 M8-2). Off = 레벨 0 만 (LOD 데이터가 있어도). Auto = 클러스터 DAG 에서 화면 오차 ≤ τ 인 가장 거친 컷
    /// (meshlet 마다 AS 가 투영(self) ≤ τ &lt; 투영(parent) 판정). 에셋에 LOD 가 없으면 Off 와 같다.
    /// </summary>
    public enum MeshletLodMode
    {
        Off = 0,
        Auto = 1,
    }

    /// <summary>GPU LOD 데이터 (t16, 48 bytes, MeshletRender.hlsl MeshletLodData). MeshletLod 에서 그룹 인덱스 대신 레벨을 넣은 것.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletLodGpu
    {
        public Vector4 self;    // xyz 중심, w 반지름 (object space)
        public Vector4 parent;
        public float selfError;
        public float parentError;
        public uint level;
        public uint pad;
    }

    public enum MeshletMotionVectorMode
    {
        Auto = 0,
        Always = 1,
        Off = 2,
    }

    /// <summary>
    /// MeshletRenderer.screenSpaceAmbientOcclusion (2026-11-27): URP SSAO 에 meshlet 을 넣는가.
    /// Auto = 카메라의 렌더러에 SSAO 기능이 켜져 있으면 SSAO 앞 (AfterRenderingPrePasses) 에 meshlet 깊이 + 노멀을
    /// URP 의 _CameraDepthTexture / _CameraNormalsTexture 에 더한다 (지오메트리 패스 1번 추가). Off = 넣지 않음 (meshlet 은 SSAO 를 받지 않는다).
    /// </summary>
    public enum MeshletSsaoMode
    {
        Auto = 0,
        Off = 1,
    }

    /// <summary>
    /// MeshletRenderer.shadingPath (2026-12-24): 불투명 머티리얼을 어느 방식으로 셰이딩하는가. 투명 머티리얼은 늘 Forward.
    /// Auto = 카메라의 URP 렌더러가 Deferred / Deferred+ 면 G 버퍼에 그려 URP 의 Deferred 조명을 받고, 아니면 Forward. G 버퍼로 나타낼 수 없는 것
    /// (Unlit / 클리어코트 머티리얼의 서브메시, 디버그 뷰) 과 레이트레이싱 그림자를 받는 렌더러는 Deferred 카메라에서도 Forward.
    /// Forward = 늘 Forward. GBuffer = Auto 와 같지만 레이트레이싱 그림자를 포기하고 G 버퍼에 그린다 (섀도맵 그림자).
    /// </summary>
    public enum MeshletShadingPath
    {
        Auto = 0,
        Forward = 1,
        GBuffer = 2,
    }

    /// <summary>MeshletDrawParams.passKind (UnityMeshShader.cpp kPass*).</summary>
    public enum MeshletPassKind : uint
    {
        Color = 0,
        Motion = 1,
        Shadow = 2,
        /// <summary>SSAO 프리패스 (2026-11-27): URP 노멀 텍스처 + 깊이 (색 패스와 같은 컷 / 컬링 / 알파 클립).</summary>
        DepthNormals = 3,
        /// <summary>
        /// G 버퍼 (2026-12-23): 색 타깃 여러 개 + 깊이 + 스텐실 쓰기. 타깃은 MeshletGBufferParams 로 넘긴다 (MeshletDrawParams.colorBuffer1).
        /// 셰이더 = URP LitGBufferPass 와 같은 값을 쓰는 PS (URP Lit 머티리얼 / 커스텀 셰이더, urpFrame / urpPerDraw 필요) 또는 진단용 정해진 값
        /// (MeshletGBufferParams.k_FlagTestPattern). MeshletRenderer.shadingPath 가 고른다.
        /// </summary>
        GBuffer = 4,
    }

    /// <summary>G 버퍼 색 타깃 번호 (= 네이티브 PS 의 SV_Target 번호). URP 구성에 따라 번호가 바뀌지 않게 뜻을 고정하고, 없는 타깃은 비워 둔다.</summary>
    public enum MeshletGBufferTarget
    {
        /// <summary>알베도 + 머티리얼 플래그 (URP _GBuffer0).</summary>
        Albedo = 0,
        /// <summary>스페큘러 / 반사율 + AO (URP _GBuffer1).</summary>
        Specular = 1,
        /// <summary>월드 노멀 + 스무스니스 (URP _GBuffer2).</summary>
        Normal = 2,
        /// <summary>이미션 + GI (URP _GBuffer3, 카메라 색 타깃).</summary>
        Lighting = 3,
        /// <summary>깊이 (URP _GBuffer4, R32_SFloat).</summary>
        Depth = 4,
        /// <summary>렌더링 레이어 (R8 / R16 / R32 UInt). URP 가 Light Layers 등을 쓸 때만.</summary>
        RenderingLayers = 5,
        /// <summary>섀도 마스크. URP 는 렌더링 레이어가 없으면 5 번, 있으면 6 번에 두지만 여기서는 항상 6 번.</summary>
        ShadowMask = 6,
    }

    /// <summary>G 버퍼 타깃을 색 타깃으로 묶을 때의 뷰 (네이티브 kTargetView*). Unity 텍스처는 typeless 리소스일 수 있어 포맷만으로는 알 수 없다.</summary>
    public enum MeshletTargetView : uint
    {
        Default = 0,
        SRgb = 1,
        SNorm = 2,
        UInt = 3,
    }

    /// <summary>
    /// G 버퍼 패스의 타깃과 스텐실 (네이티브 GBufferParams, 64 bytes, 2026-12-23). NativeEventRing 에 쓰고 MeshletDrawParams.colorBuffer1 에 넣는다.
    /// 모든 타깃은 깊이 버퍼와 크기 / 샘플 수가 같아야 한다 (하나라도 다르면 플러그인이 그리지 않고 LastError 에 남긴다).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletGBufferParams
    {
        public const int k_TargetCount = 7;

        public IntPtr target0;          // 네이티브 렌더 버퍼 (RenderBuffer.GetNativeRenderBufferPtr), Zero = 없음. 번호 = MeshletGBufferTarget
        public IntPtr target1;
        public IntPtr target2;
        public IntPtr target3;
        public IntPtr target4;
        public IntPtr target5;
        public IntPtr target6;
        public uint viewKinds;          // 타깃마다 4 비트 MeshletTargetView
        public byte stencilRef;
        public byte stencilWriteMask;   // 0 = 스텐실을 쓰지 않음. 아니면 깊이 테스트를 통과한 픽셀에 stencilRef 를 이 비트만 쓴다
        public ushort flags;            // k_Flag*

        /// <summary>flags: 타깃마다 정해진 값을 쓰는 진단 셰이더 (Source~/Tests/gbufferTargetsTest.cs).</summary>
        public const ushort k_FlagTestPattern = 1;

        /// <summary>URP Lit 의 머티리얼 종류 스텐실 (URP StencilUsage.MaterialLit / MaterialMask) — Deferred 조명이 이 값으로 Lit 픽셀을 고른다.</summary>
        public const byte k_StencilMaterialLit = 0x20, k_StencilMaterialMask = 0x60;

        public void SetTarget(MeshletGBufferTarget target, IntPtr renderBuffer, MeshletTargetView view)
        {
            switch (target)
            {
                case MeshletGBufferTarget.Albedo: target0 = renderBuffer; break;
                case MeshletGBufferTarget.Specular: target1 = renderBuffer; break;
                case MeshletGBufferTarget.Normal: target2 = renderBuffer; break;
                case MeshletGBufferTarget.Lighting: target3 = renderBuffer; break;
                case MeshletGBufferTarget.Depth: target4 = renderBuffer; break;
                case MeshletGBufferTarget.RenderingLayers: target5 = renderBuffer; break;
                case MeshletGBufferTarget.ShadowMask: target6 = renderBuffer; break;
                default: throw new ArgumentOutOfRangeException(nameof(target));
            }
            int shift = 4 * (int)target;
            viewKinds = (viewKinds & ~(0xFu << shift)) | ((uint)view << shift);
        }
    }

    [Flags]
    public enum MeshletDrawFlags : uint
    {
        None = 0,
        FrustumCull = 0x01,
        ConeCull = 0x02,
        Wireframe = 0x04,
        Highlight = 0x08,
        Stats = 0x10,
        Instanced = 0x20,      // 변환을 인스턴스 버퍼에서
        Indirect = 0x40,       // AS 의 Y = 컬링 CS 가 만든 보이는 인스턴스 목록 인덱스
        InstanceStats = 0x80,  // Direct: 이 디스패치가 인스턴스 통계를 센다 (배치의 첫 서브메시)
    }

    /// <summary>
    /// b0 root constants (40 dword). MeshletRender.hlsl Constants 와 동일 순서. 디스패치(서브메시 × 배치)마다 바뀌는 값만 둔다.
    /// 서브메시마다 DispatchMesh 를 한 번씩 하므로 meshletOffset/meshletCount 는 그 서브메시의 범위.
    /// flags: bit0-7 MeshletDrawFlags, bit8-15 maxVertices, bit16-23 maxTriangles, bit24-31 debugMode.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletConstants
    {
        public Matrix4x4 viewProj;
        public Vector4 objectToWorld0, objectToWorld1, objectToWorld2;
        public uint meshletCount;
        public uint meshletOffset;
        public uint flags;
        public uint selectedMeshlet;
        public uint instanceOffset;   // 배치의 첫 인스턴스 (컬링 버퍼 목록 시작도 같은 값)
        public uint instanceCount;    // 배치의 인스턴스 수
        public uint cullBatch;        // 컬링 버퍼 카운터 인덱스 (< MeshletRenderer.k_MaxBatches)
        public uint passFlags;        // k_PassFlag* (MeshletRender.hlsl PASS_FLAG_*)
        public Vector4 assetSphere;   // 에셋 전체 바운딩 구 (object space)

        /// <summary>passFlags: 그림자 패스에서 빛 방향 기준 노멀 콘 컬링 (단면 캐스터만).</summary>
        public const uint k_PassFlagLightConeCull = 0x1;
        /// <summary>passFlags: SSAO 프리패스 — 선형 깊이가 drawData.shadowDepthBias (프리패스에서는 최대 깊이) 보다 먼 구를 컬링 (원근 카메라만).</summary>
        public const uint k_PassFlagMaxDepth = 0x2;
        /// <summary>passFlags: 그림자 패스의 점 / 스폿 라이트 슬라이스 — drawData.mainLightDir = 라이트 위치, 근평면 클램프 없음 (URP _CASTING_PUNCTUAL_LIGHT_SHADOW).</summary>
        public const uint k_PassFlagPunctualShadow = 0x4;

        public static uint PackFlags(MeshletDrawFlags flags, int maxVertices, int maxTriangles, MeshletDebugMode mode) =>
            (uint)flags
            | ((uint)Mathf.Clamp(maxVertices, 1, 255) << 8)
            | ((uint)Mathf.Clamp(maxTriangles, 1, 255) << 16)
            | ((uint)mode << 24);
    }

    /// <summary>MeshletDrawData.materialFlags (MeshletRender.hlsl MAT_*).</summary>
    [Flags]
    public enum MeshletMaterialFlags : uint
    {
        None = 0,
        BaseMap = 0x001,
        NormalMap = 0x002,
        MetallicMap = 0x004,
        OcclusionMap = 0x008,
        EmissionMap = 0x010,
        Emission = 0x020,
        AlphaClip = 0x040,
        DoubleSided = 0x080,
        Unlit = 0x100,           // 셰이더 이름에 "Unlit" → URP Lit PS 의 Unlit 분기 (2026-12-02, URP Unlit 과 같은 식)
        SmoothnessFromAlbedoAlpha = 0x200,
        FlipFacing = 0x400,
        ReversedZ = 0x800,   // 그림자 패스: 근평면 클램프 방향 (URP ApplyShadowClamping)
        SpecularSetup = 0x1000,  // URP Lit _SPECULAR_SETUP
        Detail = 0x2000,         // URP Lit _DETAIL_MULX2 / _DETAIL_SCALED
        DetailScaled = 0x4000,   // _DETAIL_SCALED
        UrpLitShader = 0x8000,   // 원본 셰이더가 URP Lit / Unlit · Meshlet Lit / Unlit (양면 뒷면 노멀을 뒤집지 않음)
        Parallax = 0x10000,      // URP Lit _PARALLAXMAP (_ParallaxMap = MeshletTextureSlot.Parallax, _Parallax = MeshletDrawData.parallax, 2026-12-02)
        // bit 17..23 = URP Lit 머티리얼 옵션 (2026-12-02 — 예전 텍스처 Clamp 비트 자리, MeshletLitDefines.hlsl MAT_*). 네이티브 PS 가 런타임 분기
        SpecularHighlightsOff = 0x20000,  // _SPECULARHIGHLIGHTS_OFF
        EnvironmentReflectionsOff = 0x40000, // _ENVIRONMENTREFLECTIONS_OFF
        ClearCoat = 0x80000,     // _CLEARCOAT (URP Complex Lit / Meshlet Lit)
        ClearCoatMap = 0x100000, // _CLEARCOATMAP (_ClearCoatMap = MeshletTextureSlot.ClearCoat)
        Transparent = 0x200000,  // 투명 서피스 (_SURFACE_TYPE_TRANSPARENT): 투명 패스에서 블렌드 (MeshletMaterialInfo.blendState)
        AlphaPremultiply = 0x400000, // _ALPHAPREMULTIPLY_ON (Preserve Specular)
        AlphaModulate = 0x800000,    // _ALPHAMODULATE_ON (Multiply 블렌드)
        // 0x1000000 = 알파 투 커버리지 (플러그인이 채움)
        NeedsTangent = NormalMap | Detail | Parallax, // 탄젠트 프레임을 쓰는 기능 (MeshletRender.hlsl MAT_NEEDS_TANGENT 와 같아야 한다, 2026-12-26)
        VertexColor = 0x2000000, // 정점 색 버퍼가 바인딩돼 있다 (렌더러가 채움 — 에셋에 정점 색 + 커스텀 셰이더가 사용, 2026-11-27)
        // bit 26..31 = 커스텀 셰이더 ID (MeshletShaderIds, MeshletMaterialInfo.ApplyTo 가 채움)
    }

    /// <summary>
    /// 머티리얼 텍스처 슬롯 (MeshletLitDefines.hlsl TEX_*: 0..4 → t5..t9, 5..7 → t13..t15, 8..11 → t19..t22).
    /// 2026-12-02: 8 → 12 칸. 9..11 은 커스텀 셰이더 (MESHLET_TEX9..11), 9 는 표준 Lit 의 클리어코트 맵도 (같은 날 클리어코트).
    /// </summary>
    public enum MeshletTextureSlot
    {
        Base = 0,
        Normal = 1,
        MetallicGloss = 2,   // 스페큘러 워크플로면 _SpecGlossMap
        Occlusion = 3,
        Emission = 4,
        DetailMask = 5,      // URP Lit 디테일 (2026-11-26)
        DetailAlbedo = 6,
        DetailNormal = 7,
        Parallax = 8,        // URP Lit _ParallaxMap (높이 G, 2026-12-02)
        Custom9 = 9,         // 커스텀 셰이더 / 표준 Lit 클리어코트 맵 (ClearCoat)
        ClearCoat = 9,       // URP Complex Lit _ClearCoatMap (MeshletLitDefines.hlsl TEX_CLEARCOAT, 2026-12-02)
        Custom10 = 10,
        Custom11 = 11,
    }

    public static class MeshletTextureSlots
    {
        /// <summary>머티리얼 텍스처 칸 수 (MeshletLitDefines.hlsl TEX_SLOT_COUNT, 플러그인 kMaterialTextureCount).</summary>
        public const int k_Count = 12;
    }

    /// <summary>
    /// b1 root CBV (704 bytes): 컬링 / 조명 / 머티리얼 / 그림자 바이어스 (240) + 모션 벡터 (176) + URP Lit (48) + LOD (48) + 커스텀 셰이더 파라미터 (128)
    /// + 인스턴스 거리 컬링 (16, 2026-12-01) + 머티리얼 확장 (16, 2026-12-02: 텍스처 Clamp 12 칸, 패럴랙스) + 정점 압축 상수 (32, 2026-12-23).
    /// MeshletRender.hlsl DrawData 와 동일 순서. 드로우마다 네이티브 업로드 링에 복사된다 (root constants 64 dword 한도를 피하기 위해 분리).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletDrawData
    {
        public Vector4 cullPlane0, cullPlane1, cullPlane2, cullPlane3;
        public Vector3 cullCameraPos;
        public float maxScale;
        public Vector3 cameraPos;
        public uint materialFlags;
        public Vector3 mainLightDir;   // 빛을 향하는 방향
        public float alphaCutoff;
        public Vector3 mainLightColor; // 선형, 강도 포함
        public float bumpScale;
        public Vector4 shR, shG, shB;  // 앰비언트 SH (xyz = L1, w = L0)
        public Vector4 baseColor;      // 선형
        public Vector4 baseMapST;
        public Vector3 emissionColor;  // 선형 HDR
        public float metallic;
        public float smoothness;
        public float occlusionStrength;
        public float shadowDepthBias;  // 그림자 패스: URP _ShadowBias.x (빛 방향, 월드 단위). SSAO 프리패스: 최대 선형 깊이 (k_PassFlagMaxDepth)
        public float shadowNormalBias; // 그림자 패스: URP _ShadowBias.y (노멀 방향, 월드 단위)
        // ---- 모션 벡터 패스 (색 패스에서는 쓰지 않음) ----
        public Matrix4x4 nonJitteredViewProj; // URP MotionVectorsPersistentData.viewProjection (GPU, 지터 없음)
        public Matrix4x4 prevViewProj;        // 이전 프레임의 위 값
        public Vector4 prevObjectToWorld0, prevObjectToWorld1, prevObjectToWorld2; // 이전 프레임 렌더러 localToWorld 행
        // ---- URP Lit 셰이딩 (2026-11-26, MeshletUrpLit.hlsl) ----
        public Vector4 specColor;             // _SpecColor (스페큘러 워크플로)
        public Vector4 detailAlbedoMapST;     // _DetailAlbedoMap_ST
        public float detailAlbedoMapScale;
        public float detailNormalMapScale;
        public uint fogMode;                  // 0 없음, 1 Linear, 2 Exp, 3 Exp2
        public uint urpFlags;                 // bit0-2 메인 라이트 캐스케이드 수 (0 = 그림자 받지 않음), bit3 = 이 카메라에 추가 라이트가 있다,
                                              // bit4 레이트레이싱 그림자, bit5-6 URP DBuffer 텍스처 수 (데칼, 0 = 없음), bit7 노출,
                                              // bit8-9 G 버퍼 패스 (그림자 받지 않음, 옥타헤드럴 노멀),
                                              // bit10 라이트를 렌더링 레이어로 거른다,
                                              // bit11 SSR 텍스처, bit12 머티리얼이 SSR 끔, bit13 프리패스가 스무스니스를 씀, bit14 Surface Cache GI 텍스처

        /// <summary>urpFlags: 이 카메라에 추가 라이트가 있다 (MeshletRender.hlsl MeshletHasAdditionalLights).</summary>
        public const uint k_UrpFlagAdditionalLights = 8;
        /// <summary>urpFlags: 메인 라이트 그림자를 섀도맵 대신 레이트레이싱 그림자 텍스처에서 읽는다 (MeshletUrpLit.hlsl URP_FLAG_RT_SHADOW).</summary>
        public const uint k_UrpFlagRtShadow = 16;
        /// <summary>urpFlags: bit 5-6 = 이 카메라 URP DBuffer 의 텍스처 수 (0 = 데칼 없음, 1..3 = _DBUFFER_MRT1..3 — MeshletUrpLit.hlsl MeshletDecalMrt, 2026-12-02).</summary>
        public const int k_UrpFlagDBufferShift = 5;
        /// <summary>urpFlags: 노출을 곱한다 — Use Exposure 가 켜져 있고 이 카메라의 노출 텍스처를 묶었다 (MeshletUrpLit.hlsl URP_FLAG_EXPOSURE, 2026-12-23).</summary>
        public const uint k_UrpFlagExposure = 128;
        /// <summary>urpFlags: G 버퍼 패스 — 그림자를 받지 않는 드로우 (URP _RECEIVE_SHADOWS_OFF 의 머티리얼 플래그, MeshletUrpLit.hlsl URP_FLAG_GBUFFER_SHADOWS_OFF).</summary>
        public const uint k_UrpFlagGBufferShadowsOff = 256;
        /// <summary>urpFlags: G 버퍼 패스 — 노멀을 옥타헤드럴로 쓴다 (렌더러의 Accurate G-buffer Normals, MeshletUrpLit.hlsl URP_FLAG_GBUFFER_NORMALS_OCT).</summary>
        public const uint k_UrpFlagGBufferNormalsOct = 512;
        /// <summary>urpFlags: 라이트를 렌더링 레이어로 거른다 — URP 에셋의 Rendering Layers 가 켜져 라이트의 마스크가 채워진 카메라 (URP _LIGHT_LAYERS 키워드, MeshletUrpLit.hlsl URP_FLAG_LIGHT_LAYERS, 2026-12-23).</summary>
        public const uint k_UrpFlagLightLayers = 1024;
        /// <summary>urpFlags: 이 카메라의 SSR 텍스처를 묶었다 (URP _SCREEN_SPACE_REFLECTION 키워드, MeshletUrpLit.hlsl URP_FLAG_REFLECTION, 2026-12-25).</summary>
        public const uint k_UrpFlagReflection = 2048;
        /// <summary>urpFlags: 머티리얼이 SSR 을 받지 않는다 (URP Lit _SCREENSPACEREFLECTIONS_OFF). 색 / G 버퍼 PS 는 SSR 을 읽지 않고, 프리패스는 스무스니스 0 을 쓴다.</summary>
        public const uint k_UrpFlagReflectionOff = 4096;
        /// <summary>urpFlags: 깊이-노멀 프리패스가 노멀 텍스처의 알파에 스무스니스를 쓴다 (SSR 이 켜진 카메라, URP _WRITE_SMOOTHNESS — MeshletRender.hlsl MeshletPrepassSmoothness).</summary>
        public const uint k_UrpFlagWriteSmoothness = 8192;
        /// <summary>urpFlags: 간접광을 Surface Cache GI 텍스처에서 읽는다 (Unity 7, URP _SCREEN_SPACE_IRRADIANCE 키워드, MeshletUrpLit.hlsl URP_FLAG_IRRADIANCE).</summary>
        public const uint k_UrpFlagIrradiance = 16384;
        // ---- Meshlet LOD (2026-11-26 M8-2). lodScale == 0 이고 강제 레벨이 없으면 LOD 선택 없음 ----
        public Vector3 lodCameraPos;          // LOD 기준 카메라 위치 (월드)
        public float lodScale;                // 화면 높이 × P[1][1] / 2 / τ(픽셀)
        public float lodNear;                 // 거리 하한 (카메라 near)
        public uint lodFlags;                 // k_LodFlag*
        // ---- M8-4 계층 컬링 (2026-11-27). k_LodFlagChunks 일 때: 서브메시 청크 범위 (MeshletGpuAsset.lodChunkOffset/Count).
        //      lodWorkBase / lodWorkCapacity 는 플러그인이 컬링 버퍼에 맞춰 채운다 (조건이 안 맞으면 플래그를 지우고 평평한 판정) ----
        public uint lodChunkOffset;
        public uint lodChunkCount;
        public uint lodWorkBase;
        public uint lodWorkCapacity;
        // ---- HiZ (2026-11-27): 플러그인이 채운다 (C# 은 0). x = 깊이 너비 | 높이 << 16, y = mip 수 | HIZ_* << 8 (예전 lodPad) ----
        public uint hizInfo0, hizInfo1;
        // ---- 커스텀 셰이더 파라미터 (2026-11-27, float4 × 8): 의미는 셰이더마다 (MeshletShaderDefinition.read ↔ Custom/<이름>.hlsl) ----
        public Vector4 shaderParam0, shaderParam1, shaderParam2, shaderParam3, shaderParam4, shaderParam5, shaderParam6, shaderParam7;
        // ---- 인스턴스 거리 컬링 (2026-12-01, MeshletRender.hlsl InstanceWithinCullDistance): 월드 단위, 0 = 끔.
        //      cullCameraPos 에서 인스턴스 바운딩 구의 가장 가까운 점까지가 이보다 멀면 버린다 (인스턴싱 렌더러만, 배칭 그룹은 0) ----
        public float instanceCullDistance;
        // ---- LOD 크로스페이드 (2026-12-01, MeshletRender.hlsl LodFadeK — 예전 distanceCullPad 자리): lodFadeScale = k_LodFadeLevels / 폭 (옥타브),
        //      0 = 끔. lodFadeMin = 2^-폭 (페이드 구간 아래 끝, τ 단위 — 청크 컬링). lodFadeDither = 디버그 고정 디더 (k + 1, 0 = 픽셀 디더) ----
        public float lodFadeScale;
        public float lodFadeMin;
        public uint lodFadeDither;
        // ---- 머티리얼 확장 (2026-12-02) ----
        public uint textureClampMask;         // bit i: 텍스처 슬롯 i (MeshletTextureSlot, 0..11) 를 Clamp 샘플러로 (렌더러가 텍스처 wrapMode 로 채움)
        public float parallax;                // URP Lit _Parallax (MeshletMaterialFlags.Parallax)
        public uint renderingLayers;          // SSAO / 데칼 프리패스 (2026-12-02), G 버퍼 패스: URP 렌더링 레이어 텍스처에 쓸 값 (렌더러 레이어 & _RenderingLayerMaxInt)
        public float mipBias;                 // 이 카메라의 URP _GlobalMipBias.x (2026-12-02, MeshletUrpLighting.GlobalMipBias) — 네이티브 SampleMaterialTexture 가 더한다
        // ---- 정점 압축 상수 (2026-12-23, k_DrawFlagPackedVertices 일 때 — MeshletVertexPacking, 위치는 에셋마다, UV 는 서브메시마다) ----
        public Vector3 positionOrigin;
        public float positionStep;
        public Vector2 uvOrigin;
        public float uvStep;
        public uint cullListBase;             // 플러그인이 채운다 (2026-12-25): Indirect 드로우의 보이는 인스턴스 목록이 시작하는 자리 (컬링 버퍼의 uint 번호)

        /// <summary>LOD 크로스페이드 디더 단계 수 (MeshletRender.hlsl LOD_FADE_LEVELS).</summary>
        public const int k_LodFadeLevels = 2048;

        /// <summary>materialFlags 안의 커스텀 셰이더 ID 위치 (MeshletRender.hlsl MAT_SHADER_ID_SHIFT). ID 는 1..63.</summary>
        public const int k_ShaderIdShift = 26;
        public const int k_MaxShaderId = 63;

        public const uint k_LodFlagForceLevel = 0x80000000u; // 레벨 (lodFlags & 0xFF) 고정 컷 (디버그)
        public const uint k_LodFlagOrtho = 0x40000000u;      // 정사영: 투영 오차 = error × lodScale
        public const uint k_LodFlagChunks = 0x20000000u;     // M8-4: Indirect 에서 LOD 청크 컬링 CS → 청크 작업 목록 디스패치
    }

    /// <summary>네이티브 MeshletDrawParams 와 바이트 단위로 동일 (1160 bytes, 2026-12-02 텍스처 12 칸 — 텍스처 슬롯 8..11 포인터 32,
    /// 같은 날 데칼 레이어 — 두 번째 색 타깃 포인터 8, 2026-12-23 정점 압축 — DrawData 672 → 704).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletDrawParams
    {
        public IntPtr colorBuffer;
        public IntPtr depthBuffer;
        public IntPtr vertices;
        public IntPtr meshlets;
        public IntPtr meshletVertices;
        public IntPtr meshletTriangles;
        public IntPtr bounds;
        public IntPtr shadowReceiver;   // 색 패스: MeshletShadowReceiver 블록 (NativeEventRing, 카메라마다 1개). Zero = 받지 않음
        public IntPtr baseMap;          // ID3D12Resource* (MeshletTextureSlot 순서)
        public IntPtr normalMap;
        public IntPtr metallicGlossMap;
        public IntPtr occlusionMap;
        public IntPtr emissionMap;
        public IntPtr detailMask;       // URP Lit 디테일 (t13..t15)
        public IntPtr detailAlbedoMap;
        public IntPtr detailNormalMap;
        public IntPtr instances;        // 인스턴스 버퍼 핸들 (k_DrawFlagInstanceHandle) 또는 ID3D12Resource*
        public IntPtr urpFrame;         // URP Lit 색 패스: 카메라 블록 (MeshletUrpLighting.WriteFrame, NativeEventRing)
        public IntPtr urpPerDraw;       // URP Lit 색 패스: UnityPerDraw 바이트 (렌더러 / 배칭 그룹마다)
        public uint colorSRGB;
        public uint reversedZ;
        public uint dispatchGroups;
        public uint textureSRGBMask;    // bit = MeshletTextureSlot
        public uint alphaTest;          // 1 = 알파 클립 PSO
        public uint rasterCull;         // 0 = 없음, 1 = SV_IsFrontFace 면 컬링, 2 = 그 반대 면 컬링 (단면 머티리얼, Lit 모드)
        public uint statsSlot;          // 플러그인 소유 통계 버퍼 슬롯 (0 = 더미, 통계 없음)
        public uint statsFlags;         // bit0 = 이 이벤트 전에 0 으로, bit1 = 이 이벤트 후 readback 복사
        public uint instancingMode;     // MeshletInstancingMode
        public uint instanceCount;      // 배치의 인스턴스 수 (Direct: DispatchMesh Y, Indirect: 컬링 CS 스레드 수)
        public uint cullHandle;         // Indirect: 플러그인 컬링 버퍼 핸들
        public uint cullFlags;          // bit0 = 배치의 첫 드로우 (인스턴스 컬링 CS 를 실행), bit 8..31 = 모아서 준비 번호 (MeshletPrepare, 0 = 드로우마다 컬링)
        public uint passKind;           // MeshletPassKind: 0 = 색, 1 = 모션 벡터 (URP 모션 벡터 텍스처에 깊이 테스트로), 2 = 그림자 (깊이만), 3 = SSAO 프리패스, 4 = G 버퍼
        public uint drawFlags;          // k_DrawFlagReceiveShadows
        public MeshletConstants constants;
        public MeshletDrawData drawData;
        public uint viewportX, viewportY;          // 뷰포트/시저 (픽셀, D3D 좌상단 원점). viewportWidth == 0 이면 타깃 전체
        public uint viewportWidth, viewportHeight; //   그림자 패스: 캐스케이드 타일
        public IntPtr lods;             // Meshlet LOD 버퍼 (GraphicsBuffer, MeshletLodGpu) — LOD 켬일 때만, 아니면 Zero (2026-11-26 M8-2)
        public IntPtr vertexColors;     // 정점 색 버퍼 (GraphicsBuffer, Color32) — MeshletMaterialFlags.VertexColor 일 때만, 아니면 Zero (2026-11-27)
        // ---- HiZ 오클루전 (2026-11-27, 색 / G 버퍼 / 모션 벡터 패스) ----
        public uint hizHandle;          // MeshShaderNative.CreateHiZ (카메라마다)
        public uint hizMode;            // k_HiZMode* | 보류 meshlet 목록 번호 << k_HiZListIdShift (Main / List)
        public uint hizSeq;             // 이번 프레임 HiZ 빌드 번호 (MeshletHiZEvent.seq). Main / List 는 목록의 프레임 구분에도
        /// <summary>
        /// 색 패스의 블렌드 / 깊이 쓰기 (2026-12-02 투명 머티리얼, 예전 hizPad 자리). 0 = 불투명 (One Zero, 깊이 씀).
        /// k_BlendState* 비트 + Unity BlendMode / BlendOp 값 (MeshletMaterialInfo.blendState — UnityMeshShader.cpp 가 PSO 블렌드로).
        /// 그림자 패스에서는 하드웨어 경사 바이어스 × k_ShadowSlopeUnit (0 = 기본 2.5, 2026-12-23 — 이 값을 모르는 예전 DLL 은 무시한다).
        /// </summary>
        public uint blendState;
        // ---- 텍스처 슬롯 8..11 (2026-12-02, t19..t22 — 앞쪽 필드 오프셋을 바꾸지 않으려고 끝에 붙임) ----
        public IntPtr parallaxMap;      // MeshletTextureSlot.Parallax (URP Lit _ParallaxMap)
        public IntPtr customMap9;       // 커스텀 셰이더 슬롯 9..11
        public IntPtr customMap10;
        public IntPtr customMap11;
        // ---- 두 번째 색 타깃 (2026-12-02): SSAO / 데칼 프리패스의 URP 렌더링 레이어 텍스처 (네이티브 렌더 버퍼, Zero = 없음) ----
        // G 버퍼 패스 (MeshletPassKind.GBuffer) 는 MeshletGBufferParams 블록의 포인터 (NativeEventRing) — 구조체 크기를 늘리지 않으려고 같은 칸을 쓴다
        public IntPtr colorBuffer1;

        /// <summary>hizMode: HiZ 없음.</summary>
        public const uint k_HiZModeNone = 0;
        /// <summary>hizMode: 색 패스 1차 — 이전 프레임 HiZ 에 가려진 인스턴스를 보류 (HiZ 가 아직 없으면 판정 없이 전부 그림).</summary>
        public const uint k_HiZModeMain = 1;
        /// <summary>hizMode: 색 패스 2차 — 보류 목록을 이번 프레임 HiZ (hizSeq) 로 다시 판정해 그린다.</summary>
        public const uint k_HiZModePost = 2;
        /// <summary>hizMode: 판정만 (모션 벡터 패스) — 이번 프레임 HiZ (hizSeq) 에 가려지면 버린다.</summary>
        public const uint k_HiZModeTest = 3;
        /// <summary>hizMode: 색 패스 2차 — 같은 번호의 1차 드로우가 보류한 meshlet 을 이번 프레임 HiZ (hizSeq) 로 다시 판정해 그린다 (2026-12-24, 모든 인스턴싱 모드).</summary>
        public const uint k_HiZModeList = 4;
        /// <summary>hizMode bit8-31: 보류 meshlet 목록 번호 (카메라 안에서 1 부터). Main 에 번호가 있으면 1차 AS 가 이전 프레임 HiZ 로 meshlet 도 판정한다.</summary>
        public const int k_HiZListIdShift = 8;

        /// <summary>drawFlags: 이 드로우는 그림자를 받는다 (색 패스, shadowReceiver 가 있을 때). 머티리얼/렌더러 설정.</summary>
        public const uint k_DrawFlagReceiveShadows = 1;
        /// <summary>drawFlags: instances = 플러그인 인스턴스 버퍼 핸들 (MeshShaderNative.CreateInstanceBuffer), ID3D12Resource* 가 아님.</summary>
        public const uint k_DrawFlagInstanceHandle = 2;
        /// <summary>drawFlags: 색 패스를 URP Lit PS 로 (URP 17.6 라이팅 코드, urpFrame / urpPerDraw 필요).</summary>
        public const uint k_DrawFlagUrpLit = 4;
        /// <summary>drawFlags: URP Lit 의 _SPECULAR_SETUP 변형.</summary>
        public const uint k_DrawFlagUrpSpecular = 8;
        /// <summary>drawFlags: 색 타깃이 SNorm (SSAO 프리패스의 URP _CameraNormalsTexture) — typeless 리소스면 SNORM 뷰로 쓴다.</summary>
        public const uint k_DrawFlagColorSNorm = 16;
        /// <summary>drawFlags: URP Lit 색 패스의 알파 클립 드로우 — 머티리얼의 AlphaToMask 가 켜져 있다 (MSAA 타깃이면 플러그인이 알파 투 커버리지 PSO 를 쓴다).</summary>
        public const uint k_DrawFlagAlphaToCoverage = 32;
        /// <summary>
        /// drawFlags: 디스패치하는 meshlet 이 모두 정점 64 이하 (MeshletGpuAsset.MaxMeshletVertices) — 플러그인이 MS 를
        /// 출력 정점 64 선언 PSO 로 고른다 (출력 메모리 절반, 2026-12-03 정점 출력 줄이기: 색 / 깊이-노멀, 같은 날 2 단계에서 그림자 / 모션 벡터도).
        /// 64 를 넘는 meshlet 은 그 PSO 에서 그려지지 않는다.
        /// </summary>
        public const uint k_DrawFlagSmallMeshlets = 64;
        /// <summary>
        /// drawFlags: PS 가 meshlet / 인스턴스 번호를 쓰지 않는다 (표준 셰이더의 Lit 색 패스 · SSAO 프리패스, 정점 색 / 하이라이트 없음) —
        /// 플러그인이 URP Lit / 깊이-노멀 PSO 를 번호 없는 MS 출력으로 고른다 (인스턴스 틴트를 쓴 적 없는 버퍼만, 2026-12-03 정점 출력 줄이기).
        /// </summary>
        public const uint k_DrawFlagNoIds = 128;
        /// <summary>
        /// drawFlags: vertices 가 압축 정점 (MeshletPackedVertex 20 B, MeshletGpuAsset.isPacked) — 플러그인이 압축을 푸는 MS 를 고른다.
        /// 없으면 48 B 정점을 읽는 MS (HMS_FULL_VERTEX, 2026-12-23).
        /// </summary>
        public const uint k_DrawFlagPackedVertices = 256;
        /// <summary>
        /// drawFlags: LOD 크로스페이드가 꺼진 드로우 — 알파 클립 PS 가 삼각형 속성 (페이드 정보) 을 읽지 않으므로 플러그인이 그 출력을 뺀 PSO 를 고른다
        /// (그림자 / 모션 벡터는 모든 셰이더, 색 / G 버퍼 / SSAO 프리패스는 k_DrawFlagNoIds 인 드로우, 2026-12-26).
        /// </summary>
        public const uint k_DrawFlagNoLodFade = 512;
        /// <summary>
        /// drawFlags: 머티리얼이 탄젠트를 쓰지 않는다 (표준 셰이더, <see cref="MeshletMaterialFlags.NeedsTangent"/> 없음) —
        /// 플러그인이 k_DrawFlagNoIds 인 색 / G 버퍼 / SSAO 프리패스 드로우를 탄젠트 출력이 없는 PSO 로 그린다 (2026-12-26).
        /// </summary>
        public const uint k_DrawFlagNoTangent = 1024;

        /// <summary>blendState bit0: 블렌드 켬 (투명). 나머지 비트는 MeshletMaterialInfo.PackBlendState.</summary>
        public const uint k_BlendStateEnable = 1;
        /// <summary>blendState bit1: 깊이 쓰기 끔 (URP 투명 = ZWrite Off).</summary>
        public const uint k_BlendStateNoDepthWrite = 2;

        /// <summary>그림자 패스 blendState 의 단위 (UnityMeshShader.cpp kShadowSlopeUnit).</summary>
        public const float k_ShadowSlopeUnit = 64f;

        public void SetTexture(MeshletTextureSlot slot, IntPtr resource)
        {
            switch (slot)
            {
                case MeshletTextureSlot.Base: baseMap = resource; break;
                case MeshletTextureSlot.Normal: normalMap = resource; break;
                case MeshletTextureSlot.MetallicGloss: metallicGlossMap = resource; break;
                case MeshletTextureSlot.Occlusion: occlusionMap = resource; break;
                case MeshletTextureSlot.Emission: emissionMap = resource; break;
                case MeshletTextureSlot.DetailMask: detailMask = resource; break;
                case MeshletTextureSlot.DetailAlbedo: detailAlbedoMap = resource; break;
                case MeshletTextureSlot.DetailNormal: detailNormalMap = resource; break;
                case MeshletTextureSlot.Parallax: parallaxMap = resource; break;
                case MeshletTextureSlot.Custom9: customMap9 = resource; break;
                case MeshletTextureSlot.Custom10: customMap10 = resource; break;
                case MeshletTextureSlot.Custom11: customMap11 = resource; break;
            }
        }
    }

    /// <summary>
    /// 그림자 받기 블록 (네이티브 ShadowReceiverParams 와 바이트 단위로 동일, 496 bytes). 헤더 16 B (섀도맵 렌더 버퍼) +
    /// b2 CBV 480 B (MeshletRender.hlsl ShadowReceiver). CBV 값은 URP MainLightShadowCasterPass.SetupMainLightShadowReceiverConstants 와 같다
    /// (MeshletShadows.TryGetReceiver). 색 패스의 드로우들이 같은 블록을 가리킨다.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletShadowReceiver
    {
        public IntPtr shadowMap;        // URP mainShadowsTexture 의 depthBuffer.GetNativeRenderBufferPtr() (렌더 함수에서 채움)
        public uint headerFlags, headerPad;
        // ---- b2 CBV ----
        public uint cascadeCount;       // 1 = _MAIN_LIGHT_SHADOWS, 2~4 = _MAIN_LIGHT_SHADOWS_CASCADE (0 은 플러그인이 "받지 않음" 에 씀)
        public uint receiverFlags;      // k_ReversedZ
        public uint receiverPad0, receiverPad1;
        public Matrix4x4 worldToShadow0, worldToShadow1, worldToShadow2, worldToShadow3, worldToShadow4; // _MainLightWorldToShadow[5]
        public Vector4 splitSphere0, splitSphere1, splitSphere2, splitSphere3; // _CascadeShadowSplitSpheres0..3
        public Vector4 splitSphereRadii;   // _CascadeShadowSplitSphereRadii (반지름²)
        public Vector4 shadowOffset0, shadowOffset1; // _MainLightShadowOffset0/1
        public Vector4 shadowParams;       // _MainLightShadowParams (강도, 소프트 품질, 페이드 scale, 페이드 bias)
        public Vector4 shadowmapSize;      // _MainLightShadowmapSize (1/w, 1/h, w, h)

        /// <summary>receiverFlags: 비교 GREATER_EQUAL (역Z). 아니면 LESS_EQUAL.</summary>
        public const uint k_ReversedZ = 1;

        public void SetWorldToShadow(int i, in Matrix4x4 m)
        {
            switch (i)
            {
                case 0: worldToShadow0 = m; break;
                case 1: worldToShadow1 = m; break;
                case 2: worldToShadow2 = m; break;
                case 3: worldToShadow3 = m; break;
                default: worldToShadow4 = m; break;
            }
        }

        public void SetSplitSphere(int i, in Vector4 s)
        {
            switch (i)
            {
                case 0: splitSphere0 = s; break;
                case 1: splitSphere1 = s; break;
                case 2: splitSphere2 = s; break;
                default: splitSphere3 = s; break;
            }
        }
    }

    /// <summary>플러그인 인스턴스 버퍼 이벤트 (네이티브 InstanceEventParams, 16 bytes). 패스가 드로우 앞에 Upload 를 넣는다.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletInstanceEvent
    {
        public uint op;      // k_OpUpload / k_OpRelease
        public int handle;
        public ulong seq;    // Upload: 이 번호까지의 대기 업로드 적용 (MeshShaderNative.FlushInstances 반환값)

        public const uint k_OpUpload = 1;
        public const uint k_OpRelease = 2;
    }

    /// <summary>HiZ 빌드 이벤트 (네이티브 HiZEventParams, 80 bytes, 2026-11-27). 카메라당 프레임마다 1개 (MeshletHiZ 빌드 패스).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletHiZEvent
    {
        public IntPtr depthBuffer;   // activeDepthTexture 의 depthBuffer.GetNativeRenderBufferPtr() (렌더 함수에서 채움)
        public int handle;           // MeshShaderNative.CreateHiZ
        public uint seq;             // 빌드 번호 (2차 / 판정만 드로우의 hizSeq 와 같아야 판정)
        public Matrix4x4 viewProj;   // 그 깊이를 그린 GPU viewProj (지터 포함) — 다음 프레임 1차 판정용
    }

    /// <summary>MeshShaderNative.FlushInstances 결과 (네이티브 InstanceBufferInfo, 48 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletInstanceBufferInfo
    {
        public uint count;       // 인스턴스 수 (슬롯 [0, count))
        public uint positive;    // 행렬식 양수 슬롯 수 (앞쪽)
        public uint visible;     // 숨기지 않은 인스턴스 수
        public uint capacity;    // 요청한 GPU 용량 (인스턴스)
        public ulong seq;        // 마지막으로 제출한 업로드 번호
        public Vector3 boundsMin; // 숨기지 않은 인스턴스의 에셋 구 AABB (인스턴스 공간 — 렌더러 로컬 / 배칭 그룹은 월드)
        public Vector3 boundsMax;
    }

    /// <summary>플러그인 인스턴스 버퍼 모드 (HMS_CreateInstanceBuffer).</summary>
    public enum MeshletInstanceBufferMode
    {
        /// <summary>사용자 인덱스 (플러그인이 행렬식 부호로 슬롯 정렬), 이전 변환 = "지난 프레임 마지막 값" 자동.</summary>
        Auto = 0,
        /// <summary>슬롯 = 인덱스, 순서와 이전 변환은 호출자가 준다 (배칭 그룹).</summary>
        Explicit = 1,
    }

    /// <summary>GPU 디버그 뷰와 동일한 색 (MeshletRender.hlsl HashColor / Heat). CPU 디버그 메시와 기즈모에 사용.</summary>
    public static class MeshletDebugColors
    {
        public static Color Hash(uint id)
        {
            uint h = unchecked(id * 2654435761u);
            h ^= h >> 16;
            float hue = (h & 0xFFFFu) / 65535f;
            float r = Mathf.Clamp01(Mathf.Abs(Frac(hue + 1f) * 6f - 3f) - 1f);
            float g = Mathf.Clamp01(Mathf.Abs(Frac(hue + 2f / 3f) * 6f - 3f) - 1f);
            float b = Mathf.Clamp01(Mathf.Abs(Frac(hue + 1f / 3f) * 6f - 3f) - 1f);
            return new Color(Mathf.Lerp(1f, r, 0.65f) * 0.9f, Mathf.Lerp(1f, g, 0.65f) * 0.9f, Mathf.Lerp(1f, b, 0.65f) * 0.9f, 1f);
        }

        /// <summary>서브메시 색 (meshlet 색과 겹치지 않도록 해시에 솔트를 섞음). MeshletRender.hlsl SubmeshColor 와 동일.</summary>
        public static Color Submesh(uint submesh) => Hash(submesh ^ 0x9E3779B9u);

        static readonly Color[] s_LodPalette =
        {
            new Color(0.25f, 0.55f, 1f), new Color(0.3f, 0.85f, 0.4f), new Color(1f, 0.85f, 0.2f), new Color(1f, 0.5f, 0.15f),
            new Color(0.95f, 0.25f, 0.25f), new Color(0.8f, 0.3f, 0.9f), new Color(0.4f, 0.9f, 0.9f), new Color(0.9f, 0.9f, 0.9f),
        };

        /// <summary>LOD 레벨 색 (MeshletRender.hlsl LodLevelColor 와 동일, 8색 반복).</summary>
        public static Color LodLevel(int level) => s_LodPalette[(level & 7)];

        public static Color Heat(float t)
        {
            t = Mathf.Clamp01(t);
            return new Color(
                Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 3f)),
                Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 2f)),
                Mathf.Clamp01(1.5f - Mathf.Abs(4f * t - 1f)), 1f);
        }

        static float Frac(float x) => x - Mathf.Floor(x);
    }

    /// <summary>
    /// IssuePluginEventAndData 용 비관리 메모리 (칸 하나 = 이벤트나 블록 하나). 렌더 스레드가 늦게 읽어도 유효하도록 쪽 단위로 돌려 쓴다:
    /// 가장 오래된 쪽은 거기에 쓴 카메라보다 뒤 카메라의 이벤트가 실행된 뒤에만 다시 쓰고, 아직이면 쪽을 늘린다.
    /// (2026-12-24 전에는 2,048 칸 고정이라, 카메라 하나가 그보다 많이 쓰면 렌더 스레드가 읽기 전의 값을 덮어 에디터가 죽었다.)
    /// 해제하지 않는 정적 할당이다 (도메인 리로드 시 의도적으로 누수). 메인 스레드에서만 부른다.
    /// </summary>
    public static class NativeEventRing
    {
        internal const int k_SlotSize = 1280; // MeshletDrawParams 1160 bytes (2026-11-27 커스텀 셰이더: 1024 → 1280, 2026-12-01 거리 컬링 +16, 2026-12-02 텍스처 12 칸 +48, 데칼 레이어 +8, 2026-12-23 정점 압축 +32)
        const int k_PageSlots = 256;
        const int k_MinPages = 8;   // 2,048 칸 (2.5 MB) 까지는 확인 없이 늘린다
        const int k_MaxPages = 256; // 65,536 칸 (80 MB). 이벤트가 실행되지 않는 채로 계속 기록될 때의 상한
        const ulong k_CameraMargin = 2; // 그래픽스 잡이 이벤트를 조금 다른 순서로 실행해도 되도록 두는 여유 (카메라 수)

        sealed class Page
        {
            public IntPtr memory;
            public readonly ulong[] cameras = new ulong[k_PageSlots]; // 칸마다 그 칸을 쓴 카메라 번호
        }

        static readonly List<Page> s_Pages = new List<Page>(); // 원형: s_Page 다음 쪽이 가장 오래됐다
        static int s_Page = -1;
        static int s_Slot = k_PageSlots; // s_Page 에서 다음에 쓸 칸
        static ulong s_Camera = 1;       // 지금 기록 중인 카메라 번호 (증가만 한다)
        static ulong s_ExecutedCamera;   // 이벤트가 실행된 것을 확인한 가장 뒤 카메라
        static bool s_LimitLogged;

        /// <summary>진단: 지금까지 나눠 준 칸 수.</summary>
        public static ulong allocated { get; private set; }

        /// <summary>진단: 잡아 둔 칸 수. 카메라가 쓰는 칸이 많으면 늘어난다.</summary>
        public static int capacity => s_Pages.Count * k_PageSlots;

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera): 이 뒤에 쓰는 칸은 다음 카메라의 것.</summary>
        internal static void BeginCamera() => s_Camera++;

        public static unsafe IntPtr Write<T>(in T value) where T : unmanaged
        {
            if (sizeof(T) > k_SlotSize)
                throw new InvalidOperationException($"NativeEventRing: {typeof(T).Name} ({sizeof(T)} B) 가 슬롯 ({k_SlotSize} B) 보다 큽니다.");
            IntPtr slot = Allocate();
            *(T*)slot = value;
            return slot;
        }

        /// <summary>빈 슬롯 하나 (k_SlotSize 바이트, 내용은 정해지지 않음). 드로우 목록 (MeshletDrawList) 과 바이트 블록 (UnityPerDraw / URP 카메라 블록) 이 직접 쓴다.</summary>
        public static IntPtr Allocate()
        {
            if (s_Slot >= k_PageSlots)
                NextPage();
            Page page = s_Pages[s_Page];
            page.cameras[s_Slot] = s_Camera;
            allocated++;
            return page.memory + k_SlotSize * s_Slot++;
        }

        static void NextPage()
        {
            int next = s_Pages.Count > 0 ? (s_Page + 1) % s_Pages.Count : 0;
            if (s_Pages.Count < k_MinPages || !Reusable(s_Pages[next]))
            {
                if (s_Pages.Count < k_MaxPages)
                {
                    next = s_Page + 1;
                    s_Pages.Insert(next, new Page { memory = Marshal.AllocHGlobal(k_SlotSize * k_PageSlots) });
                }
                else if (!s_LimitLogged)
                {
                    s_LimitLogged = true;
                    Debug.LogError($"[UnityMeshShader] 실행되지 않은 플러그인 이벤트가 {capacity} 칸을 넘었습니다. 가장 오래된 칸을 덮어씁니다.");
                }
            }
            s_Page = next;
            s_Slot = 0;
        }

        /// <summary>다 쓴 쪽을 렌더 스레드가 다 읽었는가 (마지막 칸이 그 쪽에서 가장 뒤 카메라의 것).</summary>
        static bool Reusable(Page page)
        {
            if (MeshShaderNative.TryGetLastEventData(out IntPtr last))
            {
                foreach (Page p in s_Pages)
                {
                    long offset = last.ToInt64() - p.memory.ToInt64();
                    if (offset < 0 || offset >= k_SlotSize * k_PageSlots)
                        continue;
                    s_ExecutedCamera = Math.Max(s_ExecutedCamera, p.cameras[offset / k_SlotSize]);
                    break;
                }
            }
            else if (s_Camera > k_CameraMargin) // 예전 DLL: 렌더 스레드가 카메라 2 개보다 더 늦지 않다고 본다
                s_ExecutedCamera = s_Camera - k_CameraMargin;
            return page.cameras[k_PageSlots - 1] + k_CameraMargin <= s_ExecutedCamera;
        }
    }
}
