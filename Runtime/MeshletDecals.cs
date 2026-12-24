// URP DBuffer 데칼을 meshlet 에 (2026-12-02)
//
// URP 데칼 (Decal 렌더러 기능, DBuffer 기법) 은 이렇게 돈다:
//   깊이-노멀 프리패스 (불투명 물체 → 깊이 / _CameraNormalsTexture / 데칼 레이어면 _CameraRenderingLayersTexture)
//   → AfterRenderingPrePasses + 1: 데칼 투영기가 깊이 텍스처로 위치를 복원해 DBuffer (_DBufferTexture0..2: 베이스 색 / 노멀 / MAOS) 에 그린다
//      (데칼 레이어면 렌더링 레이어 텍스처의 픽셀 레이어와 투영기 레이어가 겹칠 때만)
//   → 불투명 패스의 Lit 셰이더가 _DBUFFER_MRT1/2/3 키워드로 자기 픽셀의 DBuffer 를 읽어 표면 값에 섞는다 (DBuffer.hlsl ApplyDecalToSurfaceData).
// meshlet 은 프리패스에 없어 (색 패스 = AfterRenderingOpaques) 투영기가 meshlet 픽셀에서 뒤쪽 물체 깊이를 보고, 색 패스도 DBuffer 를 읽지 않았다.
// 해결:
//   1) 깊이 프리패스 — SSAO 프리패스 (MeshletRenderer.MeshletDepthNormalsPass, MeshletSsao.cs) 를 데칼에도 쓴다: meshlet 깊이 / 노멀이 URP
//      깊이 / 노멀 텍스처에 들어가 투영기가 meshlet 표면에 데칼을 그린다. 데칼 레이어면 렌더러 레이어도 URP 렌더링 레이어 텍스처에 (MRT).
//   2) 색 패스 — URP Lit PS 가 URP DBuffer 텍스처를 읽어 URP 와 같은 식으로 섞는다 (MeshletLitShared.hlsl MeshletLitApplyDecals).
// 프리패스 깊이 제한: 이 카메라에 보이는 데칼 상자의 가장 먼 꼭짓점 깊이보다 먼 meshlet 은 어떤 데칼 상자 안에도 없고, 그 픽셀의 깊이 텍스처 값
//   (뒤쪽 물체) 도 더 멀어 데칼이 그려지지 않는다 → 프리패스에서 빼도 결과가 같다. 보이는 데칼이 없으면 데칼 때문에 프리패스를 넣지 않는다.
// Deferred 카메라 (2026-12-24): DBuffer 기법은 위와 같다 (G 버퍼 PS 가 DBuffer 를 읽는다). G 버퍼 기법은 URP G 버퍼 패스 뒤에 투영기가 G 버퍼를 직접
//   고치므로, G 버퍼에 그린 meshlet (MeshletGBuffer.cs) 은 프리패스 없이 그대로 받고 Forward 로 그린 meshlet 은 받지 않는다.
// 지원하지 않음: 포워드 (+) 렌더러의 스크린 스페이스 기법. 메시 데칼 (DBufferMesh 패스 MeshRenderer) 은 확인하지 않았다.

using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletDecals
    {
        /// <summary>전역 스위치 (기본 켬). 끄면 meshlet 이 데칼을 받지 않는다 (프리패스 / 색 패스 모두) — 비교 / 진단용.</summary>
        public static bool enabled = true;

        /// <summary>
        /// 프리패스 깊이 제한 (기본 켬): 보이는 데칼 상자보다 먼 meshlet 은 데칼 때문에 프리패스에 넣지 않는다 (결과 같음). 비교 / 진단용.
        /// </summary>
        public static bool limitDepth = true;

        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo s_RendererFeatures = typeof(ScriptableRenderer).GetField("m_RendererFeatures", k_Any);
        static MethodInfo s_GetTechnique;            // DecalRendererFeature.GetTechnique(ScriptableRenderer) (internal)
        static PropertyInfo s_RequiresDecalLayers;   // DecalRendererFeature.requiresDecalLayers (internal)

        /// <summary>
        /// 이 렌더러에 켜진 URP 데칼 기능이 DBuffer 기법인가 (렌더러 기능 목록 / 기법은 URP 내부라 리플렉션 — 못 읽으면 false).
        /// decalLayers = 데칼 레이어 (투영기가 렌더링 레이어 텍스처를 본다 → 프리패스가 렌더러 레이어를 써야 한다).
        /// </summary>
        public static bool IsDBufferActive(ScriptableRenderer renderer, out bool decalLayers, out string reason)
        {
            decalLayers = false;
            if (renderer is not UniversalRenderer)
            {
                reason = "UniversalRenderer 가 아님";
                return false;
            }
            if (s_RendererFeatures?.GetValue(renderer) is not List<ScriptableRendererFeature> features)
            {
                reason = "렌더러 기능 목록을 읽을 수 없음 (URP 버전)";
                return false;
            }
            foreach (var f in features)
            {
                if (f == null || !f.isActive || f is not DecalRendererFeature)
                    continue;
                try
                {
                    s_GetTechnique ??= typeof(DecalRendererFeature).GetMethod("GetTechnique", k_Any, null, new[] { typeof(ScriptableRenderer) }, null);
                    s_RequiresDecalLayers ??= typeof(DecalRendererFeature).GetProperty("requiresDecalLayers", k_Any);
                    object technique = s_GetTechnique?.Invoke(f, new object[] { renderer });
                    if (technique == null)
                    {
                        reason = "데칼 기법을 읽을 수 없음 (URP 버전)";
                        return false;
                    }
                    if (technique.ToString() != "DBuffer")
                    {
                        reason = technique.ToString() == "GBuffer" ? "데칼 기법이 GBuffer (G 버퍼에 그린 meshlet 만 받음)" : $"데칼 기법이 {technique} (지원 안 함)";
                        return false;
                    }
                    decalLayers = s_RequiresDecalLayers?.GetValue(f) is bool b && b;
                }
                catch (System.Exception e)
                {
                    reason = "데칼 기능을 읽을 수 없음: " + e.GetType().Name;
                    return false;
                }
                reason = decalLayers ? "DBuffer (데칼 레이어)" : "DBuffer";
                return true;
            }
            reason = "렌더러에 데칼 기능이 없거나 꺼짐";
            return false;
        }

        // ---- 카메라마다 (MeshletBatcher.OnBeginCamera 가 렌더러들보다 먼저): 보이는 데칼의 최대 깊이 ----
        static Camera s_Camera;
        static bool s_Active;
        static bool s_DecalLayers;
        static float s_MaxDepth;
        static int s_VisibleCount;
        static string s_Reason = string.Empty;
        static readonly Plane[] s_Planes = new Plane[6];

        /// <summary>beginCameraRendering (렌더러 BeginCamera 전): 이 카메라의 DBuffer 데칼 상태와 보이는 데칼 상자의 최대 선형 깊이.</summary>
        internal static void BeginCamera(Camera camera)
        {
            s_Camera = camera;
            s_Active = false;
            s_DecalLayers = false;
            s_MaxDepth = 0f;
            s_VisibleCount = 0;
            if (!enabled)
            {
                s_Reason = "Off (전역 스위치 MeshletDecals.enabled)";
                return;
            }
            var data = camera.GetUniversalAdditionalCameraData();
            if (data == null || data.scriptableRenderer == null)
            {
                s_Reason = "URP 카메라 데이터 없음";
                return;
            }
            if (!IsDBufferActive(data.scriptableRenderer, out s_DecalLayers, out s_Reason))
                return;
            GeometryUtility.CalculateFrustumPlanes(camera, s_Planes);
            Vector3 cameraPos = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            float maxDepth = 0f;
            int visible = 0;
            // FindObjectsByType 는 HideFlags.DontSave 오브젝트를 빼므로 (URP 는 그런 투영기도 그린다) 전체에서 찾고 씬에 있는 켜진 것만
            var projectors = Resources.FindObjectsOfTypeAll<DecalProjector>();
            foreach (var d in projectors)
            {
                if (d == null || !d.isActiveAndEnabled || d.material == null || !d.gameObject.scene.IsValid())
                    continue;
                if ((camera.cullingMask & (1 << d.gameObject.layer)) == 0)
                    continue;
                Bounds box = DecalWorldBounds(d, cameraPos, forward, out float farDepth);
                // URP 는 투영기의 drawDistance 너머 데칼을 그리지 않는다 (렌더러 기능의 maxDrawDistance 도 — 여기서는 보수적으로 투영기 값만)
                if (Vector3.Distance(cameraPos, box.center) - box.extents.magnitude > d.drawDistance)
                    continue;
                if (!GeometryUtility.TestPlanesAABB(s_Planes, box))
                    continue;
                visible++;
                maxDepth = Mathf.Max(maxDepth, farDepth);
            }
            s_VisibleCount = visible;
            s_MaxDepth = maxDepth;
            s_Active = visible > 0;
            s_Reason = visible > 0 ? $"{s_Reason}, 보이는 데칼 {visible}개 (깊이 ≤ {maxDepth:0.#} m)" : $"{s_Reason}, 보이는 데칼 없음";
        }

        /// <summary>투영기 상자 (URP DecalProjector: pivot 중심, size, 회전, 스케일 모드) 의 월드 AABB 와 카메라 앞 방향 최대 깊이.</summary>
        static Bounds DecalWorldBounds(DecalProjector d, Vector3 cameraPos, Vector3 forward, out float farDepth)
        {
            Transform t = d.transform;
            Vector3 scale = d.scaleMode == DecalScaleMode.InheritFromHierarchy ? t.lossyScale : Vector3.one;
            Matrix4x4 m = Matrix4x4.TRS(t.position, t.rotation, scale);
            Vector3 half = d.size * 0.5f;
            Vector3 c = d.pivot;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
            farDepth = float.MinValue;
            for (int x = -1; x <= 1; x += 2)
            for (int y = -1; y <= 1; y += 2)
            for (int z = -1; z <= 1; z += 2)
            {
                Vector3 p = m.MultiplyPoint3x4(c + Vector3.Scale(half, new Vector3(x, y, z)));
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                farDepth = Mathf.Max(farDepth, Vector3.Dot(forward, p - cameraPos));
            }
            var b = new Bounds();
            b.SetMinMax(min, max);
            return b;
        }

        /// <summary>
        /// 렌더러 BeginCamera: 이 카메라에서 데칼 때문에 깊이 프리패스가 필요한가 (DBuffer 기법 + 보이는 데칼).
        /// maxDepth = 프리패스가 그릴 최대 선형 깊이 (보이는 데칼 상자의 가장 먼 꼭짓점, 제한 없음 = 무한대).
        /// </summary>
        internal static bool WantsPrepass(Camera camera, out float maxDepth, out string reason)
        {
            maxDepth = float.PositiveInfinity;
            if (camera != s_Camera)
            {
                reason = "카메라 상태 없음";
                return false;
            }
            reason = s_Reason;
            if (!s_Active)
                return false;
            if (limitDepth && !camera.orthographic)
                maxDepth = s_MaxDepth + 0.5f; // half 정밀도 / 구 판정 여유
            return true;
        }

        /// <summary>이 카메라의 DBuffer 기능이 데칼 레이어를 쓰는가 (BeginCamera 기준).</summary>
        internal static bool decalLayers => s_DecalLayers;

        /// <summary>원근 카메라의 선형 깊이로 보아 바운드가 전부 maxDepth 보다 먼가 (렌더러 단위 CPU 생략).</summary>
        internal static bool BeyondDepth(Camera camera, Bounds worldBounds, float maxDepth)
        {
            if (float.IsInfinity(maxDepth) || camera.orthographic)
                return false;
            float depth = Vector3.Dot(camera.transform.forward, worldBounds.center - camera.transform.position);
            return depth - worldBounds.extents.magnitude > maxDepth;
        }

        /// <summary>
        /// 색 패스 기록 (RecordRenderGraph): URP DBuffer 패스가 이번 카메라에 만든 텍스처 (0..2) — 개수 = _DBUFFER_MRT1..3 (0 = 데칼 없음).
        /// 앞에서부터 연속으로 유효한 것만 센다 (URP 는 Albedo / +Normal / +MAOS 순으로 만든다).
        /// </summary>
        internal static int GetDBuffer(UniversalResourceData resourceData, TextureHandle[] handles)
        {
            for (int i = 0; i < handles.Length; i++)
                handles[i] = TextureHandle.nullHandle;
            if (!enabled)
                return 0;
            TextureHandle[] dbuffer = resourceData.dBuffer;
            if (dbuffer == null)
                return 0;
            int count = 0;
            for (int i = 0; i < dbuffer.Length && i < handles.Length; i++)
            {
                if (!dbuffer[i].IsValid())
                    break;
                handles[i] = dbuffer[i];
                count++;
            }
            return count;
        }

        /// <summary>
        /// URP 렌더링 레이어 텍스처에 쓸 값의 마스크 (URP _RenderingLayerMaxInt — RenderingLayerUtils: 정의된 레이어 수를 담는 바이트 수, 최소 8 비트).
        /// </summary>
        internal static uint renderingLayerMaxInt
        {
            get
            {
                int count = RenderingLayerMask.GetRenderingLayerCount();
                int bits = Mathf.Clamp((count + 7) / 8, 1, 4) * 8;
                return bits >= 32 ? uint.MaxValue : (1u << bits) - 1u;
            }
        }
    }
}
