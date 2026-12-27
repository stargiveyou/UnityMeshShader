// 렌더러 간 배칭 (2026-11-26, Docs/CG-DEV-Study/Meshlet/dev-plan-3-5-7-8.md 5번)
//
// 지금까지는 MeshletRenderer 마다 색 / 모션 벡터 / 그림자 패스를 따로 넣었다 (렌더러 1,000개 = 패스 수천 개, 이벤트 수천 개).
// 배처는 beginCameraRendering 을 혼자 구독하고, 그리는 설정이 같은 렌더러들을 "그룹"으로 묶어 그룹마다 한 번만 그린다.
//  - 그룹 키 (Key): 에셋(+버전), 머티리얼 목록, 서브메시 표시, 디버그 뷰, 와이어/프러스텀/콘 컬링/통계, Scene 뷰 표시, 패스 이벤트,
//    셰이딩 경로 (Forward / G 버퍼), 모션 벡터, 깊이 텍스처 갱신, 그림자 드리우기/받기/프록시, 레이어. 키가 같으면 드로우 빌더의 결과가 변환만 빼고 같다.
//  - 대상: batching 켬 + GPU 인스턴싱 Off + Highlight / Freeze Culling 꺼짐 (렌더러 단위 디버그 기능). 같은 키가 2개 이상일 때만 묶는다
//    (혼자면 예전과 똑같이 그린다 — 기존 결과 바이트 동일 유지).
//  - 그리기: 그룹의 첫 멤버(리더)가 그룹 전체를 그린다. 그룹 인스턴스 버퍼 = 멤버마다 월드 행렬 1개 (현재 + 이전 = 모션 벡터),
//    렌더러 변환은 단위 행렬. 행렬식 양수 멤버가 앞, 음수(거울상)가 뒤 — 기존 인스턴싱 배치 분할을 그대로 쓴다.
//    Indirect (컬링 CS + ExecuteIndirect) 를 쓸 수 있으면 Indirect, 아니면 Direct. 그림자 패스 / 그림자 받기 / 프록시 캐스터 / 모션 벡터도
//    리더의 기존 경로가 그룹 소스(MeshletRenderer.DrawSource)로 처리한다.
//  - 갱신: 카메라마다 멤버 변환 이력(UpdateTransformHistory, 단독 렌더러와 같은 규칙)을 갱신한다. 그룹 인스턴스 버퍼는 플러그인 소유
//    동적 버퍼 (Explicit 모드, 2026-11-26 7번): 멤버 구성 / 순서가 바뀌면 전체를 쓰고, 아니면 현재·이전 행렬이 바뀐 멤버 슬롯만 쓴다
//    → 카메라마다 Flush 가 바뀐 범위만 업로드 링으로 올린다 (예전: 멤버 하나만 움직여도 GraphicsBuffer 재생성 + 전체 업로드).
//  - 통계: 리더의 통계 슬롯이 그룹 전체 합. 멤버들도 같은 값을 보여 준다.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletBatcher
    {
        /// <summary>전역 스위치. 끄면 모든 렌더러가 혼자 그린다 (비교 / 디버그용, 기본 켬).</summary>
        public static bool enabled = true;

        static readonly List<MeshletRenderer> s_Renderers = new List<MeshletRenderer>();
        static readonly Dictionary<Key, Group> s_Groups = new Dictionary<Key, Group>();
        static readonly List<Group> s_GroupList = new List<Group>();
        static int s_NextOrder;
        static bool s_Subscribed;

        /// <summary>등록된 렌더러 수 (활성 MeshletRenderer).</summary>
        public static int rendererCount => s_Renderers.Count;
        /// <summary>등록된 렌더러 (활성 MeshletRenderer, 등록 순서). MeshletRayTracing 이 가속 구조를 맞출 때 훑는다.</summary>
        internal static IReadOnlyList<MeshletRenderer> renderers => s_Renderers;

        /// <summary>지금 묶여 그려지는 그룹 수 (멤버 2개 이상).</summary>
        public static int activeGroupCount
        {
            get
            {
                int n = 0;
                foreach (var g in s_GroupList)
                    if (g.active) n++;
                return n;
            }
        }

        /// <summary>그룹으로 묶여 그려지는 렌더러 수.</summary>
        public static int batchedRendererCount
        {
            get
            {
                int n = 0;
                foreach (var g in s_GroupList)
                    if (g.active) n += g.members.Count;
                return n;
            }
        }

        internal static void Register(MeshletRenderer r)
        {
            if (r == null || s_Renderers.Contains(r))
                return;
            r.m_BatchOrder = s_NextOrder++;
            s_Renderers.Add(r);
            if (!s_Subscribed)
            {
                RenderPipelineManager.beginCameraRendering += OnBeginCamera;
                s_Subscribed = true;
            }
        }

        internal static void Unregister(MeshletRenderer r)
        {
            if (r == null)
                return;
            s_Renderers.Remove(r);
            r.m_BatchGroup = null;
            r.m_BatchKey = null;
            if (s_Renderers.Count == 0)
            {
                foreach (var g in s_GroupList)
                    g.Dispose();
                s_GroupList.Clear();
                s_Groups.Clear();
                MeshletCameraCache.ReleaseAll();
                MeshletPasses.ReleaseAll();
                MeshletHiZ.ReleaseAll();
                MeshletRayTracing.ReleaseAll();
                if (s_Subscribed)
                {
                    RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
                    s_Subscribed = false;
                }
            }
        }

        static readonly Plane[] s_CameraPlanes = new Plane[6];

        // 투명 머티리얼 렌더러 (2026-12-02): 이번 카메라의 투명 패스 후보. 모든 렌더러의 BeginCamera 뒤에 뒤에서 앞으로 정렬해 넣는다
        // (URP 는 같은 이벤트의 패스를 넣은 순서대로 실행 — 안정 정렬). 투명 렌더러는 배칭하지 않으므로 렌더러 단위
        struct TransparentEntry
        {
            public MeshletRenderer renderer;
            public ScriptableRenderer target;
            public float key;     // 클수록 먼저 (멀다)
            public int order;     // 같은 거리면 등록 순서
        }
        static readonly List<TransparentEntry> s_Transparent = new List<TransparentEntry>();

        /// <summary>렌더러 BeginCamera: 이 카메라에서 투명 패스를 그린다 (정렬 키 = TransparentSortKey).</summary>
        internal static void AddTransparent(MeshletRenderer r, ScriptableRenderer target, float sortKey)
        {
            s_Transparent.Add(new TransparentEntry { renderer = r, target = target, key = sortKey, order = s_Transparent.Count });
        }

        /// <summary>
        /// 투명 정렬 키 (Unity TransparencySortMode.Default 와 같은 기준): 원근 = 카메라 위치에서 바운드 중심까지 거리 제곱,
        /// 정사영 = 카메라 앞 방향 깊이. 큰 것 (먼 것) 부터 그린다.
        /// </summary>
        internal static float TransparentSortKey(Camera camera, Vector3 center)
        {
            Vector3 d = center - camera.transform.position;
            return camera.orthographic ? Vector3.Dot(d, camera.transform.forward) : d.sqrMagnitude;
        }

        /// <summary>
        /// 지금 카메라 (beginCameraRendering) 의 프러스텀 6 평면 (원 / 근평면 포함) 안인가. 렌더러는 바운드가 밖이면 색 / 모션 벡터 패스를
        /// 넣지 않는다 (2026-11-27 — GPU 인스턴스 컬링은 측면 4 평면만 보므로 원평면 너머 인스턴스도 그렸다).
        /// </summary>
        internal static bool InCameraFrustum(Bounds worldBounds) => GeometryUtility.TestPlanesAABB(s_CameraPlanes, worldBounds);

        static void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            using var cpu = MeshletCpu.BeginCamera.Auto();
            NativeEventRing.BeginCamera();
            MeshletCameraCache.BeginCamera();
            MeshletDrawList.BeginCamera();
            MeshletEvents.BeginCamera();
            MeshletPrepare.BeginCamera();
            MeshletPasses.BeginCamera();
            MeshletUrpReflection.CheckOnce(); // URP 내부 멤버가 없어진 버전이면 콘솔에 한 번 알린다 (2026-12-23)
            Regroup();
            GeometryUtility.CalculateFrustumPlanes(camera, s_CameraPlanes);
            MeshletGBuffer.BeginCamera(camera); // Deferred 카메라인가 (2026-12-24) — 렌더러 BeginCamera 가 셰이딩 경로를 정할 때 쓴다
            // 레이트레이싱 그림자의 URP 수신자 (2026-11-30): 키워드를 되돌리는 패스를 스냅샷 / 색 패스보다 먼저 넣는다
            MeshletRayTracing.BeginCamera(camera);
            MeshletHiZ.BeginCamera(camera); // HiZ 오클루전 (2026-11-27): 이번 카메라의 빌드 번호 — 렌더러 BeginCamera 가 참여
            if (s_Renderers.Count > 0)
            {
                MeshletDecals.BeginCamera(camera); // DBuffer 데칼 (2026-12-02): 보이는 데칼 깊이 — 렌더러 BeginCamera 가 프리패스 판단에 쓴다
                MeshletUrpFeatures.BeginCamera(camera); // SSR / Screen Space Shadows / Surface Cache GI (2026-12-25): 프리패스 / 모션 벡터 판단
#if UNITY_7000_0_OR_NEWER
                for (int i = 0; i < s_Renderers.Count; i++) // 화면 밖의 렌더러도 간접광을 가리고 튕긴다
                    if (s_Renderers[i] != null)
                        s_Renderers[i].SyncSurfaceCacheProxy(MeshletUrpFeatures.surfaceCacheActive);
#endif
            }
            // URP Lit 셰이딩 (2026-11-26): 카메라당 URP 전역 값 스냅샷을 모든 meshlet 색 패스보다 먼저 (가장 이른 passEvent 에 먼저 넣는다)
            bool urp = false;
            var urpEvent = RenderPassEvent.AfterRendering;
            for (int i = 0; i < s_Renderers.Count; i++)
            {
                var r = s_Renderers[i];
                if (r != null && r.WantsUrpLighting(camera, out var e))
                {
                    urp = true;
                    if (e < urpEvent) urpEvent = e;
                }
            }
            if (urp)
                MeshletUrpLighting.EnqueueSnapshot(camera, urpEvent);
            // 혼자 그리는 렌더러 (등록 순서) → 그룹 (리더가 그룹 전체)
            for (int i = 0; i < s_Renderers.Count; i++)
            {
                var r = s_Renderers[i];
                if (r != null && r.m_BatchGroup == null)
                    r.BeginCamera(context, camera, null);
            }
            for (int i = 0; i < s_GroupList.Count; i++)
                s_GroupList[i].BeginCamera(context, camera);
            // 투명 패스: 뒤에서 앞으로 (렌더러 단위 — 한 렌더러 안의 서브메시 / 인스턴스 순서는 그대로)
            if (s_Transparent.Count > 0)
            {
                s_Transparent.Sort((a, b) => a.key != b.key ? b.key.CompareTo(a.key) : a.order.CompareTo(b.order));
                foreach (var t in s_Transparent)
                    if (t.renderer != null)
                        t.renderer.EnqueueTransparentPass(t.target);
                s_Transparent.Clear();
            }
            MeshletPasses.Flush(); // 종류와 이벤트가 같은 패스는 하나로 합쳐 넣는다 (2026-12-27)
            // 모든 1차 색 패스 뒤 (같은 이벤트): HiZ 빌드 → 참여 렌더러의 2차 패스
            MeshletHiZ.EndCamera(camera);
            // MSAA 카메라: 불투명 meshlet 을 다 그린 뒤 색의 해상 사본을 새로 (2026-12-25)
            MeshletMsaaResolve.EndCamera(camera);
            // Deferred: G 버퍼에 그린 meshlet 의 깊이를 조명이 읽는 _CameraDepthTexture 로 (HiZ 2차 뒤, 같은 이벤트)
            MeshletGBuffer.EndCamera(camera);
            // 모든 SSAO 프리패스 뒤 (같은 이벤트): 깊이 프라이밍이면 카메라 깊이 첨부 → _CameraDepthTexture 다시 복사
            MeshletSsao.EndCamera(camera);
            // 레이트레이싱 그림자 (2026-11-28): 받는 렌더러가 있으면 가속 구조를 맞추고, 프리패스 / 깊이 복사 뒤 (같은 이벤트) 에 그림자 패스
            MeshletRayTracing.EndCamera(camera);
        }

        /// <summary>렌더러를 키로 다시 나눈다 (카메라마다 — 설정 변경을 바로 반영. 키는 설정이 바뀐 렌더러만 다시 만든다).</summary>
        static void Regroup()
        {
            using var cpu = MeshletCpu.Regroup.Auto();
            foreach (var g in s_GroupList)
                g.next.Clear();
            for (int i = s_Renderers.Count - 1; i >= 0; i--)
            {
                var r = s_Renderers[i];
                if (r == null)
                {
                    s_Renderers.RemoveAt(i);
                    continue;
                }
                r.m_BatchGroup = null;
                r.m_ActiveGroup = null;
            }
            for (int i = 0; i < s_Renderers.Count; i++)
            {
                var r = s_Renderers[i];
                if (!enabled || !r.batchEligible)
                {
                    r.m_AloneStatus = !enabled ? "혼자 그림 (배처 전역 스위치 꺼짐)"
                        : !r.batching ? "혼자 그림 (batching 꺼짐)"
                        : r.instancing != MeshletInstancingMode.Off ? "혼자 그림 (GPU 인스턴싱 사용 중)"
                        : r.highlightSelected || r.freezeCulling ? "혼자 그림 (Highlight / Freeze Culling 사용 중)"
                        : r.HasTransparentMaterial() ? "혼자 그림 (투명 머티리얼 — 렌더러 단위로 정렬)"
                        : "혼자 그림";
                    continue;
                }
                if (r.m_BatchKey == null || !r.m_BatchKey.Matches(r))
                    r.m_BatchKey = Key.From(r);
                if (!s_Groups.TryGetValue(r.m_BatchKey, out var g))
                {
                    g = new Group(r.m_BatchKey);
                    s_Groups.Add(g.key, g);
                    s_GroupList.Add(g);
                }
                g.next.Add(r);
            }
            for (int i = s_GroupList.Count - 1; i >= 0; i--)
            {
                var g = s_GroupList[i];
                g.Commit();
                if (g.members.Count == 0)
                {
                    g.Dispose();
                    s_Groups.Remove(g.key);
                    s_GroupList.RemoveAt(i);
                }
                else if (!g.active)
                {
                    g.ReleaseGpu(); // 혼자 남으면 단독으로 그린다
                    g.members[0].m_AloneStatus = "혼자 그림 (같은 설정의 렌더러 없음)";
                }
            }
        }

        // ------------------------------------------------------------------
        // 그룹 키
        // ------------------------------------------------------------------

        /// <summary>드로우 빌더 결과에 영향을 주는 렌더러 설정 (변환 제외). 같으면 한 그룹.</summary>
        public sealed class Key : IEquatable<Key>
        {
            readonly MeshletAsset m_Asset;
            readonly int m_AssetVersion;
            readonly Material[] m_Materials;
            readonly bool[] m_SubmeshVisible;
            readonly MeshletDebugMode m_DebugMode;
            readonly int m_Bools; // 비트: wireframe, frustum, cone, (비움), sceneView, depthRefresh, receive, proxy, occlusion (HiZ), SSAO 프리패스, 레이트레이싱
            readonly RenderPassEvent m_PassEvent;
            readonly MeshletShadingPath m_ShadingPath;
            readonly MeshletMotionVectorMode m_MotionVectors;
            readonly ShadowCastingMode m_ShadowCasting;
            readonly int m_Layer;
            readonly MeshletLodMode m_LodMode;   // Meshlet LOD (2026-11-26 M8-2)
            readonly float m_LodPixelError;
            readonly int m_LodForceLevel;
            readonly bool m_LodCrossFade;    // LOD 크로스페이드 (2026-12-01)
            readonly float m_LodCrossFadeWidth;
            readonly uint m_RenderingLayers;     // 렌더링 레이어 (2026-11-27 — 그룹이 UnityPerDraw / 그림자 레이어 테스트를 공유)
            readonly int m_Hash;

            Key(MeshletRenderer r)
            {
                m_Asset = r.asset;
                m_AssetVersion = r.asset.version;
                m_Materials = r.materials != null ? r.materials.ToArray() : Array.Empty<Material>();
                int n = r.asset.submeshCount;
                m_SubmeshVisible = new bool[n];
                for (int s = 0; s < n; s++)
                    m_SubmeshVisible[s] = r.IsSubmeshVisible(s);
                m_DebugMode = r.debugMode;
                m_Bools = PackBools(r);
                m_PassEvent = r.passEvent;
                m_ShadingPath = r.shadingPath;
                m_MotionVectors = r.motionVectors;
                m_ShadowCasting = r.shadowCasting;
                m_Layer = r.gameObject.layer;
                m_LodMode = r.lodMode;
                m_LodPixelError = r.lodPixelError;
                m_LodForceLevel = r.lodForceLevel;
                m_LodCrossFade = r.lodCrossFade;
                m_LodCrossFadeWidth = r.lodCrossFadeWidth;
                m_RenderingLayers = (uint)r.renderingLayerMask;

                var h = new HashCode();
                h.Add(m_Asset);
                h.Add(m_AssetVersion);
                foreach (var m in m_Materials) h.Add(m);
                foreach (var v in m_SubmeshVisible) h.Add(v);
                h.Add(m_DebugMode);
                h.Add(m_Bools);
                h.Add(m_PassEvent);
                h.Add(m_ShadingPath);
                h.Add(m_MotionVectors);
                h.Add(m_ShadowCasting);
                h.Add(m_Layer);
                h.Add(m_LodMode);
                h.Add(m_LodPixelError);
                h.Add(m_LodForceLevel);
                h.Add(m_LodCrossFade);
                h.Add(m_LodCrossFadeWidth);
                h.Add(m_RenderingLayers);
                m_Hash = h.ToHashCode();
            }

            public static Key From(MeshletRenderer r) => new Key(r);

            static int PackBools(MeshletRenderer r) =>
                (r.wireframe ? 1 : 0) | (r.frustumCulling ? 2 : 0) | (r.coneCulling ? 4 : 0) |
                (r.renderInSceneView ? 16 : 0) | (r.refreshDepthTexture ? 32 : 0) | (r.receiveShadows ? 64 : 0) | (r.shadowProxyCaster ? 128 : 0) |
                (r.occlusionCulling ? 256 : 0) | (r.screenSpaceAmbientOcclusion == MeshletSsaoMode.Auto ? 512 : 0) | (r.rayTracing ? 1024 : 0);

            /// <summary>렌더러의 지금 설정이 이 키와 같은가 (할당 없이 비교).</summary>
            public bool Matches(MeshletRenderer r)
            {
                if (r.asset != m_Asset || r.asset == null || r.asset.version != m_AssetVersion) return false;
                if (r.debugMode != m_DebugMode || PackBools(r) != m_Bools || r.passEvent != m_PassEvent || r.shadingPath != m_ShadingPath) return false;
                if (r.motionVectors != m_MotionVectors || r.shadowCasting != m_ShadowCasting || r.gameObject.layer != m_Layer) return false;
                if (r.lodMode != m_LodMode || r.lodPixelError != m_LodPixelError || r.lodForceLevel != m_LodForceLevel) return false;
                if (r.lodCrossFade != m_LodCrossFade || r.lodCrossFadeWidth != m_LodCrossFadeWidth) return false;
                if ((uint)r.renderingLayerMask != m_RenderingLayers) return false;
                int mc = r.materials != null ? r.materials.Count : 0;
                if (mc != m_Materials.Length) return false;
                for (int i = 0; i < mc; i++)
                    if (!ReferenceEquals(r.materials[i], m_Materials[i])) return false;
                if (r.asset.submeshCount != m_SubmeshVisible.Length) return false;
                for (int s = 0; s < m_SubmeshVisible.Length; s++)
                    if (r.IsSubmeshVisible(s) != m_SubmeshVisible[s]) return false;
                return true;
            }

            public bool Equals(Key o)
            {
                if (ReferenceEquals(this, o)) return true;
                if (o == null || o.m_Hash != m_Hash) return false;
                if (o.m_Asset != m_Asset || o.m_AssetVersion != m_AssetVersion || o.m_DebugMode != m_DebugMode || o.m_Bools != m_Bools ||
                    o.m_PassEvent != m_PassEvent || o.m_ShadingPath != m_ShadingPath || o.m_MotionVectors != m_MotionVectors || o.m_ShadowCasting != m_ShadowCasting || o.m_Layer != m_Layer ||
                    o.m_LodMode != m_LodMode || o.m_LodPixelError != m_LodPixelError || o.m_LodForceLevel != m_LodForceLevel || o.m_RenderingLayers != m_RenderingLayers ||
                    o.m_LodCrossFade != m_LodCrossFade || o.m_LodCrossFadeWidth != m_LodCrossFadeWidth)
                    return false;
                if (o.m_Materials.Length != m_Materials.Length || o.m_SubmeshVisible.Length != m_SubmeshVisible.Length) return false;
                for (int i = 0; i < m_Materials.Length; i++)
                    if (!ReferenceEquals(o.m_Materials[i], m_Materials[i])) return false;
                for (int i = 0; i < m_SubmeshVisible.Length; i++)
                    if (o.m_SubmeshVisible[i] != m_SubmeshVisible[i]) return false;
                return true;
            }

            public override bool Equals(object obj) => obj is Key k && Equals(k);
            public override int GetHashCode() => m_Hash;
        }

        // ------------------------------------------------------------------
        // 그룹
        // ------------------------------------------------------------------

        /// <summary>같은 키의 렌더러 묶음. 멤버 2개 이상이면 리더(첫 멤버)가 그룹 인스턴스 버퍼로 전체를 그린다.</summary>
        public sealed class Group
        {
            public readonly Key key;
            internal readonly List<MeshletRenderer> members = new List<MeshletRenderer>();
            internal readonly List<MeshletRenderer> next = new List<MeshletRenderer>();
            public bool active => members.Count >= 2;
            public int memberCount => members.Count;
            public MeshletRenderer leader => members.Count > 0 ? members[0] : null;
            /// <summary>그룹 인스턴스 버퍼 전체를 쓴 횟수 (멤버 구성 / 순서 변경, 진단용).</summary>
            public int rebuildCount { get; private set; }
            /// <summary>바뀐 멤버 슬롯만 쓴 횟수 (멤버가 움직이면 카메라마다 는다, 진단용).</summary>
            public int partialUpdateCount { get; private set; }
            /// <summary>부분 갱신으로 쓴 슬롯 수 누적 (진단용).</summary>
            public long partialSlotCount { get; private set; }

            int m_Handle; // 플러그인 동적 인스턴스 버퍼 (Explicit)
            ulong m_Seq;
            MeshletInstanceBufferInfo m_Info;
            int m_Count, m_Positive;
            int m_CullHandle, m_CullCapacity, m_CullWorkCapacity;
            MeshletRenderer[] m_BufRenderers = Array.Empty<MeshletRenderer>();
            Matrix4x4[] m_BufCur = Array.Empty<Matrix4x4>(), m_BufPrev = Array.Empty<Matrix4x4>();
            Bounds m_WorldBounds;
            bool m_MembershipChanged = true, m_AssetFailed;
            readonly List<MeshletRenderer> m_Order = new List<MeshletRenderer>(), m_Mirrored = new List<MeshletRenderer>();

            internal MeshletRenderer.DrawSource source;
            internal bool hasInstances => m_Handle != 0 && m_Count > 0;
            /// <summary>이번 카메라에서 현재 변환과 이전 변환이 다른 멤버가 있다 (모션 벡터가 0 이 아니다).</summary>
            internal bool anyMemberMoving { get; private set; }
            /// <summary>통계를 켠 멤버가 있다 → 리더가 그룹 전체를 센다. collectStats 는 그림에 영향이 없어 그룹 키에 넣지 않는다 (2026-12-24).</summary>
            internal bool anyMemberCollectsStats { get; private set; }

            internal Group(Key key) { this.key = key; }

            /// <summary>Regroup 결과(next)를 확정. 멤버 구성이 바뀌었으면 다음 버퍼 갱신에서 다시 만든다.</summary>
            internal void Commit()
            {
                bool same = next.Count == members.Count;
                for (int i = 0; same && i < next.Count; i++)
                    same = ReferenceEquals(next[i], members[i]);
                if (!same)
                {
                    members.Clear();
                    members.AddRange(next);
                    m_MembershipChanged = true;
                }
                if (active)
                    foreach (var m in members)
                        m.m_BatchGroup = this;
            }

            internal void BeginCamera(ScriptableRenderContext context, Camera camera)
            {
                if (!active)
                    return;
                var lead = members[0];
                // 멤버 이동 이력 (모션 벡터의 이전 행렬): 단독 렌더러와 같은 규칙 (카메라마다 현재, 프레임이 바뀌면 이전 ← 마지막 현재)
                bool moving = false, stats = false;
                foreach (var m in members)
                {
                    stats |= m.collectStats;
                    m.UpdateTransformHistoryForBatch();
                    moving = moving || m.currentLocalToWorld != m.previousLocalToWorld;
                }
                anyMemberMoving = moving;
                anyMemberCollectsStats = stats;
                m_AssetFailed = !lead.PrepareAsset();
                if (m_AssetFailed)
                    return;
                UpdateBuffer(lead.assetSphere, lead.gpuAsset);
                lead.BeginCamera(context, camera, this);

                // 통계 (멤버는 그리지 않으므로 리더 = 그룹 전체 합을 보여 준다)
                var leaderStats = lead.batchLeaderStats;
                for (int i = 1; i < members.Count; i++)
                    members[i].SetBatchFollowerStats(leaderStats);
            }

            /// <summary>멤버의 batchStatus (읽을 때 만든다).</summary>
            internal string StatusOf(MeshletRenderer r)
            {
                if (!ReferenceEquals(r, leader))
                    return $"그룹 멤버: 리더 '{leader.name}' 가 렌더러 {members.Count}개를 한 번에 그림";
                if (m_AssetFailed)
                    return "그룹 리더: 에셋 준비 실패";
                string mode = source.mode == MeshletInstancingMode.Indirect ? "Indirect" : "Direct";
                return $"그룹 리더: 렌더러 {members.Count}개 ({mode}, 버퍼 전체 쓰기 {rebuildCount}회 · 부분 갱신 {partialUpdateCount}회)";
            }

            /// <summary>
            /// 그룹 인스턴스 버퍼 갱신: 멤버 / 순서가 바뀌면 전체 쓰기, 아니면 현재·이전 행렬이 바뀐 슬롯만 (연속 구간씩) 쓴다.
            /// 그다음 Flush (바뀐 범위 → 대기 업로드, 월드 바운드). 패스들이 드로우 앞에 업로드 이벤트를 넣는다.
            /// </summary>
            void UpdateBuffer(Vector4 sphere, MeshletGpuAsset gpu)
            {
                // 순서: 행렬식 양수 먼저 (멤버 순서), 음수(거울상) 뒤 — 배치 분할과 하드웨어 컬링 방향이 배치 단위로 같도록
                m_Order.Clear();
                m_Mirrored.Clear();
                foreach (var m in members)
                    (m.currentLocalToWorld.determinant < 0f ? m_Mirrored : m_Order).Add(m);
                int positive = m_Order.Count;
                m_Order.AddRange(m_Mirrored);
                int n = m_Order.Count;

                if (m_Handle == 0)
                {
                    m_Handle = MeshShaderNative.CreateInstanceBuffer(MeshletInstanceBufferMode.Explicit);
                    m_MembershipChanged = true;
                    if (m_Handle == 0)
                    {
                        source = default;
                        return;
                    }
                }
                bool full = m_MembershipChanged || n != m_BufRenderers.Length || positive != m_Positive;
                for (int k = 0; !full && k < n; k++)
                    full = !ReferenceEquals(m_Order[k], m_BufRenderers[k]);
                if (full)
                {
                    if (m_BufRenderers.Length != n)
                    {
                        m_BufRenderers = new MeshletRenderer[n];
                        m_BufCur = new Matrix4x4[n];
                        m_BufPrev = new Matrix4x4[n];
                    }
                    for (int k = 0; k < n; k++)
                    {
                        var m = m_Order[k];
                        m_BufRenderers[k] = m;
                        m_BufCur[k] = m.currentLocalToWorld;
                        m_BufPrev[k] = m.previousLocalToWorld;
                    }
                    MeshShaderNative.WriteInstances(m_Handle, 0, m_BufCur, m_BufPrev, n, positive);
                    m_Count = n;
                    m_Positive = positive;
                    m_MembershipChanged = false;
                    rebuildCount++;
                }
                else
                {
                    // 바뀐 슬롯의 연속 구간마다 한 번씩
                    int runStart = -1, written = 0;
                    for (int k = 0; k <= n; k++)
                    {
                        bool changed = false;
                        if (k < n)
                        {
                            var m = m_Order[k];
                            Matrix4x4 cur = m.currentLocalToWorld, prev = m.previousLocalToWorld;
                            changed = cur != m_BufCur[k] || prev != m_BufPrev[k];
                            if (changed)
                            {
                                m_BufCur[k] = cur;
                                m_BufPrev[k] = prev;
                            }
                        }
                        if (changed && runStart < 0)
                            runStart = k;
                        else if (!changed && runStart >= 0)
                        {
                            int len = k - runStart;
                            MeshShaderNative.WriteInstances(m_Handle, runStart, m_BufCur.AsSpan(runStart, len), m_BufPrev.AsSpan(runStart, len), n, positive);
                            written += len;
                            runStart = -1;
                        }
                    }
                    if (written > 0)
                    {
                        partialUpdateCount++;
                        partialSlotCount += written;
                    }
                }

                long seq = MeshShaderNative.FlushInstances(m_Handle, Time.frameCount, sphere, out m_Info);
                if (seq < 0)
                {
                    // 플러그인이 버퍼를 모름 (장치 재생성 등) → 다음 카메라에서 새로 만든다
                    m_Handle = 0;
                    m_MembershipChanged = true;
                    source = default;
                    return;
                }
                m_Seq = (ulong)seq;
                m_WorldBounds = new Bounds();
                m_WorldBounds.SetMinMax(m_Info.boundsMin, m_Info.boundsMax);
                int work = MeshletRenderer.LodChunkWorkCapacity(gpu, n); // M8-4 LOD 청크 작업 영역
                if (MeshShaderNative.supportsIndirect && (m_CullCapacity != n || m_CullWorkCapacity != work))
                {
                    MeshShaderNative.ReleaseCullBuffer(m_CullHandle);
                    m_CullHandle = MeshShaderNative.CreateCullBuffer(n, work);
                    m_CullCapacity = m_CullHandle > 0 ? n : 0;
                    m_CullWorkCapacity = m_CullHandle > 0 ? work : 0;
                }
                source = new MeshletRenderer.DrawSource
                {
                    mode = m_CullHandle > 0 ? MeshletInstancingMode.Indirect : MeshletInstancingMode.Direct,
                    instanceHandle = m_Handle,
                    instanceSeq = m_Seq,
                    instanceCount = m_Count,
                    positiveCount = m_Positive,
                    cullHandle = m_CullHandle,
                    localToWorld = Matrix4x4.identity,
                    prevLocalToWorld = Matrix4x4.identity,
                    maxScale = 1f,
                };
            }

            internal bool TryGetWorldBounds(out Bounds bounds)
            {
                bounds = m_WorldBounds;
                return hasInstances && m_Info.visible > 0;
            }

            /// <summary>GPU 버퍼 해제 (그룹이 혼자 남거나 없어질 때). 다시 활성이 되면 새로 만든다.</summary>
            internal void ReleaseGpu()
            {
                MeshShaderNative.ReleaseInstanceBuffer(m_Handle);
                m_Handle = 0;
                m_Seq = 0;
                m_Info = default;
                m_Count = m_Positive = 0;
                MeshShaderNative.ReleaseCullBuffer(m_CullHandle);
                m_CullHandle = 0;
                m_CullCapacity = 0;
                m_CullWorkCapacity = 0;
                m_BufRenderers = Array.Empty<MeshletRenderer>();
                m_MembershipChanged = true;
                source = default;
            }

            internal void Dispose()
            {
                ReleaseGpu();
                foreach (var m in members)
                    if (m != null && m.m_BatchGroup == this)
                        m.m_BatchGroup = null;
                members.Clear();
                next.Clear();
            }
        }
    }
}
