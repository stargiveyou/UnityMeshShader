// 화면에 보일 그림자만 캐스케이드에 그린다 (2026-12-27)
//
// 예전에는 캐스케이드마다 타일의 측면 4 평면으로만 캐스터를 골랐다. 그래서 카메라 뒤에 있어 그림자가 화면에 닿지 않는 물체도, 앞 캐스케이드가 그림자를
// 맡고 있는 가까운 물체도 뒤 캐스케이드마다 다시 그렸다.
//
// 캐스케이드 c 의 섀도맵을 읽는 픽셀은 카메라 절두체 안, 선형 깊이 [begin, end] 의 조각에만 있다.
//   begin : 앞 캐스케이드의 구가 절두체 단면을 통째로 덮는 깊이까지는 앞 캐스케이드를 읽는다 (URP 는 픽셀을 담은 첫 구를 고른다. 아닌 경우는 ReadsAnotherCascade). 캐스케이드 블렌딩이 켜져
//           있으면 구의 가장자리에서 다음 캐스케이드도 읽으므로 URP 가 주는 배율 (shadowCascadeBlendCullingFactor) 만큼 줄인 구로 본다.
//   end   : 그림자 거리와 이 캐스케이드 구의 가장 깊은 점 중 가까운 쪽 (그림자 거리 밖은 페이드로 그림자가 0 이다).
// 이 조각을 빛 쪽으로 끝없이 민 부피의 밖에 있는 캐스터는 어느 픽셀에도 그림자를 드리울 수 없다. 필터가 옆 텍셀을 읽고 바이어스가 위치를 옮기므로
// 부피를 그만큼 (FilterReach) 넓힌다. 화면의 그림자는 달라지지 않고 섀도맵에서 아무도 읽지 않는 자리만 빈다.
//
// 셰이더의 컬링 평면은 4 개뿐이라 (DrawData.cullPlanes) 부피의 평면과 타일의 평면 중 4 개를 고른다. 캐스터는 대개 땅 위에 퍼져 있으므로, 수평면으로 자른
// 단면이 가장 덜 커지게 하나씩 뺀다. 어느 4 개를 골라도 모두 맞는 평면이라 선택은 컬링하는 양에만 영향을 준다.
//
// 섀도맵을 화면 밖의 점이나 넓은 필터로 읽는 기능이 있으면 쓰지 않는다 (Unity 7 볼륨 안개는 섀도맵 전체를 밉으로 흐린다). 직접 만든 패스가 그렇게 읽으면
// MeshletShadows.receiverCulling 을 끈다.

using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace HuskyLibs.Rendering.MeshShader
{
    internal static class MeshletShadowCulling
    {
        const int k_Kept = 4;                 // DrawData.cullPlanes
        const int k_MaxPlanes = 12 + 6 + 4;   // 빛과 나란한 옆면 (가로, 세로, 절두체 모서리 4 방향 × 양쪽) + 조각의 면 + 타일
        const float k_ViewMargin = 1.01f;     // 화면을 이만큼 넓게 본다 (TAA 지터)
        const float k_FootprintTexels = 1.5f; // 바이리니어 필터와 캐스터 래스터화가 닿는 거리
        const float k_MaxKernelTexels = 3.5f; // URP 소프트 섀도 High 의 커널 반지름

        // ---- 카메라. 위치는 모두 카메라 기준 (월드 축) 이다: 원점에서 먼 씬에서도 정밀도가 남는다 ----
        // 절두체 모서리 i 의 선형 깊이 d 인 점 = s_Base[i] + s_Dir[i] * d. 순서: 왼쪽 아래, 오른쪽 아래, 오른쪽 위, 왼쪽 위
        static readonly Vector3[] s_Base = new Vector3[4], s_Dir = new Vector3[4];
        static readonly Vector2[] s_Power = new Vector2[8];
        static Vector3 s_Origin, s_Right, s_Up, s_Forward;
        static bool s_Orthographic;
        static float s_Near;

        // ---- 캐스케이드 하나를 계산하는 동안의 꼭짓점과 평면 (xyz·p + w >= 0 이 안쪽) ----
        static readonly Vector3[] s_Corners = new Vector3[8];
        static readonly Vector4[] s_Planes = new Vector4[k_MaxPlanes];
        static int s_PlaneCount;

        // ---- 수평 단면의 다각형. 변 i = 꼭짓점 i → i + 1, s_Edge[i] = 그 변을 만든 직선 번호 (k_MaxPlanes 부터는 처음 사각형의 변) ----
        static Vector2[] s_Vertex = new Vector2[k_MaxPlanes + 4], s_NextVertex = new Vector2[k_MaxPlanes + 4];
        static int[] s_Edge = new int[k_MaxPlanes + 4], s_NextEdge = new int[k_MaxPlanes + 4];
        static readonly Vector3[] s_Lines = new Vector3[k_MaxPlanes + 4];
        static readonly float[] s_Distance = new float[k_MaxPlanes + 4];
        static readonly int[] s_Selected = new int[k_Kept];

        /// <summary>
        /// TryGetCascades 가 채운 캐스케이드의 plane0..3 을 바꾼다. 쓸 수 없으면 그대로 두고 (타일의 측면 평면) 이유를 돌려준다. null = 바꿨다.
        /// </summary>
        internal static string Apply(UniversalCameraData cameraData, UniversalLightData lightData, UniversalShadowData shadowData,
            MeshletShadowCascade[] cascades, int count, Vector3 lightDirection)
        {
            using var cpu = MeshletCpu.Shadows.Auto();
            if (!MeshletShadows.receiverCulling)
                return "MeshletShadows.receiverCulling 꺼짐";
            if (MeshletUrpFeatures.BlursShadowMap(cameraData.camera))
                return "볼륨 안개가 섀도맵 전체를 흐려서 읽음";
            if (!SetCamera(cameraData.GetProjectionMatrix(), cameraData.GetViewMatrix().inverse, MeshletUrpFeatures.HasScreenSpaceShadows(cameraData.camera)))
                return "카메라 투영이 일반적인 원근 / 직교가 아님";
            int lightIndex = lightData.mainLightIndex;
            if (!ReadFilter(shadowData, lightIndex, lightData.visibleLights[lightIndex].light, out Filter filter))
                return "이 URP 버전의 섀도 필터 크기를 알 수 없음";

            Vector3 light = lightDirection.normalized;
            float distance = cameraData.maxShadowDistance * 1.001f;
            if (ReadsAnotherCascade(cascades, count, distance))
                return "캐스케이드 구가 차례로 포개지지 않아 다른 캐스케이드를 읽는 픽셀이 있음";
            for (int c = 0; c < count; c++)
            {
                ref MeshletShadowCascade cascade = ref cascades[c];
                if (!ReceiverRange(cascades, c, count, distance, out float begin, out float end))
                {
                    // 이 캐스케이드를 읽는 픽셀이 없다: 모두 밖인 평면
                    cascade.plane0 = cascade.plane1 = cascade.plane2 = cascade.plane3 = new Vector4(0f, 0f, 0f, -1e30f);
                    continue;
                }
                BuildPlanes(cascade, begin, end, light, FilterReach(filter, cascade.slice));
                Select(s_Forward.y * 0.5f * distance, 4f * distance);
                cascade.plane0 = WorldPlane(s_Selected[0]);
                cascade.plane1 = WorldPlane(s_Selected[1]);
                cascade.plane2 = WorldPlane(s_Selected[2]);
                cascade.plane3 = WorldPlane(s_Selected[3]);
            }
            return null;
        }

        static Vector4 WorldPlane(int i)
        {
            Vector4 p = s_Planes[i];
            p.w -= Vector3.Dot(p, s_Origin);
            return p;
        }

        // ------------------------------------------------------------------
        // 그림자를 받는 조각
        // ------------------------------------------------------------------

        /// <summary>
        /// 카메라 절두체의 네 모서리. projection 은 GL 규약 (UniversalCameraData.GetProjectionMatrix). 일반적인 원근 / 직교 투영이 아니면 false.
        /// alsoCentered = 렌즈 시프트를 뺀 절두체까지 함께 감싼다: URP 의 Screen Space Shadows 는 시프트를 빼고 계산한 역행렬 (RenderingUtils.ComputeInverseViewProjectionMatrix) 로
        /// 위치를 되살려서, 픽셀이 깊이만 같고 옆으로 옮겨진 점의 그림자를 읽는다. 화면 밖일 수도 있다.
        /// </summary>
        internal static bool SetCamera(in Matrix4x4 projection, in Matrix4x4 cameraToWorld, bool alsoCentered)
        {
            Matrix4x4 p = projection;
            s_Right = cameraToWorld.GetColumn(0);
            s_Up = cameraToWorld.GetColumn(1);
            s_Forward = -(Vector3)cameraToWorld.GetColumn(2);
            s_Origin = cameraToWorld.GetColumn(3);
            s_Orthographic = Same(p.m32, 0f) && Same(p.m33, 1f);
            if (!Same(p.m30, 0f) || !Same(p.m31, 0f) || !Same(p.m01, 0f) || !Same(p.m10, 0f) || Same(p.m00, 0f) || Same(p.m11, 0f))
                return false;
            if (s_Orthographic ? !Same(p.m02, 0f) || !Same(p.m12, 0f) || Same(p.m22, 0f)
                               : !Same(p.m32, -1f) || !Same(p.m33, 0f) || !Same(p.m03, 0f) || !Same(p.m13, 0f))
                return false;
            if (alsoCentered && (!Same(p.m20, 0f) || !Same(p.m21, 0f)))
                return false; // 비스듬한 근평면이면 되살린 위치의 깊이까지 달라진다
            // 뷰 행렬에 배율이나 기울임이 있으면 선형 깊이가 월드 거리가 아니다
            if (!Unit(s_Right) || !Unit(s_Up) || !Unit(s_Forward) || !Right(s_Right, s_Up) || !Right(s_Up, s_Forward) || !Right(s_Forward, s_Right))
                return false;

            // 원근의 근평면은 쓰지 않는다 (0). 비스듬한 근평면 (평면 반사) 도 여기에 든다
            s_Near = s_Orthographic ? (1f + p.m23) / p.m22 : 0f;
            float shiftX = s_Orthographic ? -p.m03 : p.m02, shiftY = s_Orthographic ? -p.m13 : p.m12;
            for (int i = 0; i < 4; i++)
            {
                Vector3 offset = s_Right * (Edge(i == 1 || i == 2, shiftX) / p.m00) + s_Up * (Edge(i >= 2, shiftY) / p.m11);
                s_Base[i] = s_Orthographic ? offset : Vector3.zero;
                s_Dir[i] = s_Orthographic ? s_Forward : offset + s_Forward;
            }
            return true;

            float Edge(bool high, float shift) => high ? k_ViewMargin + (alsoCentered ? Mathf.Max(shift, 0f) : shift) : -k_ViewMargin + (alsoCentered ? Mathf.Min(shift, 0f) : shift);
            static bool Same(float a, float b) => Mathf.Abs(a - b) < 1e-5f;
            static bool Unit(Vector3 v) => Mathf.Abs(v.sqrMagnitude - 1f) < 1e-3f;
            static bool Right(Vector3 a, Vector3 b) => Mathf.Abs(Vector3.Dot(a, b)) < 1e-3f;
        }

        /// <summary>캐스케이드 c 를 읽는 픽셀의 선형 깊이. 없으면 false.</summary>
        internal static bool ReceiverRange(MeshletShadowCascade[] cascades, int c, int count, float distance, out float begin, out float end)
        {
            begin = s_Near;
            end = distance;
            if (count > 1) // 캐스케이드가 하나면 URP 는 구를 보지 않는다
            {
                for (int i = 0; i < c; i++)
                {
                    ShadowSplitData split = cascades[i].slice.splitData;
                    Vector4 sphere = split.cullingSphere;
                    float radius = sphere.w * Mathf.Clamp01(split.shadowCascadeBlendCullingFactor) * 0.999f;
                    if (CoveredRange((Vector3)sphere - s_Origin, radius, out float from, out float to) && from <= begin)
                        begin = Mathf.Max(begin, to);
                }
                Vector4 own = cascades[c].slice.splitData.cullingSphere;
                end = Mathf.Min(end, Vector3.Dot((Vector3)own - s_Origin, s_Forward) + own.w * 1.001f);
            }
            return begin < end;
        }

        /// <summary>
        /// URP 의 ComputeCascadeIndex 는 구가 차례로 포개질 때만 픽셀을 담은 첫 구를 고른다. 구 k + 1 의 안이고 k 의 밖인데 그 앞의 구 j 의 안인 픽셀은 다른 번호를 얻는다:
        /// 구 1 과 3 에만 들면 4 - 3 - 1 = 0, 구 0 과 2 에만 들면 4 - 4 - 2 = -2 (행렬 배열의 밖). 렌즈 시프트처럼 절두체가 비대칭이면 화면에 그런 픽셀이 있을 수 있고,
        /// 어느 텍셀을 읽을지 여기서 정할 수 없으므로 컬링을 쓰지 않는다.
        /// </summary>
        /// <remarks>
        /// 점과 구의 거듭제곱 (거리² - 반지름²) 이 구 k 에서는 0 이상이고 구 j 와 구 k + 1 에서는 그보다 작은 점이 절두체에 있는지 본다. 두 거듭제곱의 차이는 위치에 선형이므로
        /// 두 차이가 모두 음수인 곳은 볼록 다면체이고, 구 k 의 거듭제곱은 볼록 함수라 그 다면체의 꼭짓점에서 가장 크다. 꼭짓점은 절두체 꼭짓점 둘을 잇는 선분이나 셋이 이루는
        /// 삼각형 위에 있다. 구 j 의 안이라는 조건은 뺐으므로 넉넉한 쪽이다.
        /// </remarks>
        internal static bool ReadsAnotherCascade(MeshletShadowCascade[] cascades, int count, float distance)
        {
            int corners = s_Orthographic ? 8 : 5; // 원근의 가까운 쪽은 카메라 한 점
            for (int i = 0; i < corners; i++)
                s_Corners[i] = i < 4 ? s_Base[i] + s_Dir[i] * distance : s_Base[i - 4] + s_Dir[i - 4] * s_Near;
            for (int k = 1; k < count - 1; k++)
                for (int j = 0; j < k; j++)
                    if (Meets(cascades[j].slice.splitData.cullingSphere, cascades[k].slice.splitData.cullingSphere, cascades[k + 1].slice.splitData.cullingSphere, corners))
                        return true;
            return false;

            static bool Meets(Vector4 before, Vector4 sphere, Vector4 after, int corners)
            {
                for (int i = 0; i < corners; i++)
                {
                    float power = Power(s_Corners[i], sphere);
                    s_Power[i] = new Vector2(Power(s_Corners[i], before) - power, Power(s_Corners[i], after) - power);
                }
                bool any = false;
                for (int a = 0; a < corners; a++)
                    for (int b = a; b < corners; b++)
                    {
                        float from = 0f, to = 1f;
                        if (!Negative(s_Power[a].x, s_Power[b].x, ref from, ref to) || !Negative(s_Power[a].y, s_Power[b].y, ref from, ref to))
                            continue;
                        any = true;
                        Vector3 edge = s_Corners[b] - s_Corners[a];
                        if (Power(s_Corners[a] + edge * from, sphere) >= 0f || Power(s_Corners[a] + edge * to, sphere) >= 0f)
                            return true;
                    }
                if (!any)
                    return false; // 볼록 껍질이 음의 사분면과 만나면 두 꼭짓점을 잇는 어떤 선분도 만난다
                for (int a = 0; a < corners; a++)
                    for (int b = a + 1; b < corners; b++)
                        for (int c = b + 1; c < corners; c++)
                        {
                            // 두 차이가 모두 0 인 점: A + (B - A) u + (C - A) v
                            Vector2 o = s_Power[a], x = s_Power[b] - o, y = s_Power[c] - o;
                            float det = x.x * y.y - x.y * y.x, u = o.y * y.x - o.x * y.y, v = o.x * x.y - o.y * x.x;
                            if (det < 0f)
                                (det, u, v) = (-det, -u, -v);
                            if (det <= 0f || u < 0f || v < 0f || u + v > det)
                                continue;
                            if (Power(s_Corners[a] + (s_Corners[b] - s_Corners[a]) * (u / det) + (s_Corners[c] - s_Corners[a]) * (v / det), sphere) >= 0f)
                                return true;
                        }
                return false;
            }

            static float Power(Vector3 p, Vector4 sphere) => (p - ((Vector3)sphere - s_Origin)).sqrMagnitude - sphere.w * sphere.w;

            // a + (b - a) t < 0 인 t 만 [from, to] 에 남긴다
            static bool Negative(float a, float b, ref float from, ref float to)
            {
                if (a >= 0f && b >= 0f)
                    return false;
                if (a >= 0f)
                    from = Mathf.Max(from, a / (a - b));
                else if (b >= 0f)
                    to = Mathf.Min(to, a / (a - b));
                return from < to || (from == to && a < 0f && b < 0f);
            }
        }

        /// <summary>절두체의 단면이 구 안에 통째로 드는 깊이 구간 (네 모서리가 모두 안이면 단면 전체가 안이다).</summary>
        static bool CoveredRange(Vector3 center, float radius, out float from, out float to)
        {
            from = float.NegativeInfinity;
            to = float.PositiveInfinity;
            for (int i = 0; i < 4; i++)
            {
                Vector3 offset = s_Base[i] - center;
                float a = s_Dir[i].sqrMagnitude, b = Vector3.Dot(offset, s_Dir[i]), d = b * b - a * (offset.sqrMagnitude - radius * radius);
                if (d <= 0f)
                    return false;
                d = Mathf.Sqrt(d);
                from = Mathf.Max(from, (-b - d) / a);
                to = Mathf.Min(to, (-b + d) / a);
            }
            return from < to;
        }

        // ------------------------------------------------------------------
        // 필터가 닿는 거리
        // ------------------------------------------------------------------
        const BindingFlags k_Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        // 새 URP 에만 있는 값 (모두 internal). 없는 버전에서는 그 기능도 없다
        static readonly FieldInfo s_KernelPercent = typeof(UniversalShadowData).GetField("softShadowKernelRadiusPercent", k_Any);
        static readonly Func<UniversalAdditionalLightData, float> s_MaxPenumbra = LightValue("softShadowMaxPenumbraSize");
        static readonly Func<UniversalAdditionalLightData, float> s_MinFilterTexels = LightValue("softShadowMinFilterSizeTexels");

        static Func<UniversalAdditionalLightData, float> LightValue(string name)
        {
            MethodInfo getter = typeof(UniversalAdditionalLightData).GetProperty(name, k_Any)?.GetGetMethod(true);
            return getter != null && getter.ReturnType == typeof(float)
                ? (Func<UniversalAdditionalLightData, float>)Delegate.CreateDelegate(typeof(Func<UniversalAdditionalLightData, float>), getter) : null;
        }

        /// <summary>섀도 필터의 크기를 정하는 값을 모두 읽을 수 있는가 (MeshletUrpReflection 점검). 아니면 컬링을 쓰지 않는다.</summary>
        internal static bool canReadFilter =>
#if UNITY_7000_0_OR_NEWER
            s_KernelPercent != null && MeshletShadows.canReadMainLightPCSS && s_MaxPenumbra != null && s_MinFilterTexels != null;
#else
            !MeshletShadows.canReadMainLightPCSS || (s_MaxPenumbra != null && s_MinFilterTexels != null);
#endif

        struct Filter
        {
            public float kernelPercent;                 // 타일 크기의 % (0 = 품질마다 정해진 커널)
            public float bias;                          // 깊이 + 노멀 바이어스 (커널 반지름이 1 일 때의 텍셀)
            public float penumbra, penumbraTexels;      // PCSS 반그림자의 최대 (월드) / 최소 (텍셀) 반지름
        }

        static bool ReadFilter(UniversalShadowData shadowData, int lightIndex, Light light, out Filter filter)
        {
            filter = default;
            if (!canReadFilter || shadowData.bias == null || lightIndex >= shadowData.bias.Count)
                return false;
            if (s_KernelPercent != null)
                filter.kernelPercent = s_KernelPercent.GetValue(shadowData) is float percent ? percent : 0f;
            Vector4 bias = shadowData.bias[lightIndex];
            filter.bias = Mathf.Abs(bias.x) + Mathf.Abs(bias.y);
            if (MeshletShadows.mainLightPCSS)
            {
                filter.penumbra = 0.56f; // UniversalAdditionalLightData 의 기본값 (Custom 이 아닌 품질은 라이트의 값 대신 이것을 쓴다)
                filter.penumbraTexels = 1.5f;
                if (light != null && light.TryGetComponent(out UniversalAdditionalLightData data))
                {
                    filter.penumbra = Mathf.Max(filter.penumbra, s_MaxPenumbra(data));
                    filter.penumbraTexels = Mathf.Max(filter.penumbraTexels, s_MinFilterTexels(data));
                }
            }
            return true;
        }

        /// <summary>픽셀의 그림자가 읽는 텍셀과, 바이어스로 옮겨진 위치가 원래 위치에서 가장 멀리 떨어진 거리 (월드).</summary>
        static float FilterReach(in Filter filter, in ShadowSliceData slice)
        {
            float texel = 2f / (Mathf.Abs(slice.projectionMatrix.m00) * slice.resolution);
            float kernel = Mathf.Max(k_MaxKernelTexels, filter.kernelPercent * 0.01f * slice.resolution);
            // 커널은 정사각형이므로 대각선까지, 바이어스는 URP 처럼 커널 반지름에 비례
            float reach = (1.4143f * (kernel + k_FootprintTexels) + filter.bias * kernel) * texel;
            return reach + Mathf.Max(filter.penumbra, filter.penumbraTexels * texel);
        }

        // ------------------------------------------------------------------
        // 평면
        // ------------------------------------------------------------------

        /// <summary>조각 [begin, end] 을 빛 쪽으로 민 부피를 감싸는 평면 (margin 만큼 넓힘) + 타일의 측면 평면.</summary>
        internal static void BuildPlanes(in MeshletShadowCascade cascade, float begin, float end, Vector3 light, float margin)
        {
            s_PlaneCount = 0;
            for (int i = 0; i < 4; i++)
            {
                s_Corners[i] = s_Base[i] + s_Dir[i] * begin;
                s_Corners[i + 4] = s_Base[i] + s_Dir[i] * end;
            }
            // 옆면: 조각의 모서리와 빛을 함께 지나는 평면. 윤곽이 아닌 모서리의 것은 부피에 꼭짓점만 닿는다 (맞는 평면이지만 아래에서 빠진다)
            AddSides(s_Right, light, margin);
            AddSides(s_Up, light, margin);
            for (int i = 0; i < (s_Orthographic ? 1 : 4); i++)
                AddSides(s_Dir[i].normalized, light, margin);
            // 조각의 면 중 안쪽이 빛 쪽인 것
            AddFace(s_Forward, 0, light, margin);
            AddFace(s_Forward, 4, light, margin);
            for (int i = 0; i < 4; i++)
                AddFace(Vector3.Cross((i & 1) == 0 ? s_Right : s_Up, s_Dir[i]).normalized, i, light, margin);
            // 타일 밖은 래스터화되지 않는다 → 넓힐 필요가 없다
            AddTile(cascade.plane0);
            AddTile(cascade.plane1);
            AddTile(cascade.plane2);
            AddTile(cascade.plane3);
        }

        static void AddSides(Vector3 edge, Vector3 light, float margin)
        {
            Vector3 n = Vector3.Cross(edge, light);
            float length = n.magnitude;
            if (length < 0.01f)
                return; // 모서리가 빛과 나란하다: 면이 없다
            n /= length;
            n = (n - light * Vector3.Dot(n, light)).normalized;
            AddSupport(n, margin);
            AddSupport(-n, margin);
        }

        /// <summary>corner 를 지나는 면. 안쪽을 보게 돌리고, 부피가 그 면 너머로 뻗지 않을 때만 (안쪽이 빛 쪽) 넣는다.</summary>
        static void AddFace(Vector3 n, int corner, Vector3 light, float margin)
        {
            Vector3 center = Vector3.zero;
            for (int i = 0; i < 8; i++)
                center += s_Corners[i];
            if (Vector3.Dot(n, center * 0.125f - s_Corners[corner]) < 0f)
                n = -n;
            if (Vector3.Dot(n, light) >= 0f)
                AddSupport(n, margin);
        }

        /// <summary>안쪽 노멀이 n 이고 조각에 닿는 평면. 꼭짓점 8 개로 거리를 정하므로 조각은 언제나 안쪽이다.</summary>
        static void AddSupport(Vector3 n, float margin)
        {
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < 8; i++)
                nearest = Mathf.Min(nearest, Vector3.Dot(n, s_Corners[i]));
            s_Planes[s_PlaneCount++] = new Vector4(n.x, n.y, n.z, margin - nearest);
        }

        static void AddTile(Vector4 plane)
        {
            plane.w += Vector3.Dot(plane, s_Origin);
            s_Planes[s_PlaneCount++] = plane;
        }

        /// <summary>
        /// 높이 ground (카메라 기준) 의 수평면에서 모든 평면의 교집합에 가장 가까운 4 개를 s_Selected 에 고른다. 교집합이 비면 비게 만드는 평면들을 고른다.
        /// size = 처음 사각형의 반 변. 땅의 높이는 모르므로 화면 가운데의 땅이 있을 만한 높이를 쓴다 (어긋나도 컬링이 조금 줄 뿐이다).
        /// </summary>
        internal static void Select(float ground, float size)
        {
            int n = 4;
            s_Vertex[0] = new Vector2(-size, -size);
            s_Vertex[1] = new Vector2(size, -size);
            s_Vertex[2] = new Vector2(size, size);
            s_Vertex[3] = new Vector2(-size, size);
            s_Lines[k_MaxPlanes] = new Vector3(0f, 1f, size);
            s_Lines[k_MaxPlanes + 1] = new Vector3(-1f, 0f, size);
            s_Lines[k_MaxPlanes + 2] = new Vector3(0f, -1f, size);
            s_Lines[k_MaxPlanes + 3] = new Vector3(1f, 0f, size);
            for (int i = 0; i < 4; i++)
                s_Edge[i] = k_MaxPlanes + i;

            int selected = 0;
            for (int p = 0; p < s_PlaneCount; p++)
            {
                Vector4 plane = s_Planes[p];
                float length = Mathf.Sqrt(plane.x * plane.x + plane.z * plane.z);
                if (length < 1e-4f)
                    continue; // 거의 수평인 평면은 단면을 자르지 않는다
                Vector3 line = s_Lines[p] = new Vector3(plane.x, plane.z, plane.y * ground + plane.w) / length;
                int far = 0;
                for (int i = 0; i < n; i++)
                {
                    s_Distance[i] = line.x * s_Vertex[i].x + line.y * s_Vertex[i].y + line.z;
                    if (s_Distance[i] > s_Distance[far])
                        far = i;
                }
                if (s_Distance[far] < 0f)
                {
                    // 비었다: 이 평면과, 이 평면에 가장 가까운 꼭짓점의 두 변이면 충분하다
                    s_Selected[selected++] = p;
                    int before = s_Edge[(far + n - 1) % n], after = s_Edge[far];
                    if (before < k_MaxPlanes)
                        s_Selected[selected++] = before;
                    if (after < k_MaxPlanes)
                        s_Selected[selected++] = after;
                    FillSelection(selected);
                    return;
                }
                n = Clip(p, n);
            }

            while (CountPlanes(n) > k_Kept && RemoveEdge(n))
                n--;
            for (int i = 0; i < n && selected < k_Kept; i++)
                if (s_Edge[i] < k_MaxPlanes)
                    s_Selected[selected++] = s_Edge[i];
            FillSelection(selected);
        }

        /// <summary>남는 자리는 아직 고르지 않은 평면으로 (땅에서 떨어진 캐스터에 쓸모가 있다).</summary>
        static void FillSelection(int selected)
        {
            for (int p = 0; p < s_PlaneCount && selected < k_Kept; p++)
                if (Array.IndexOf(s_Selected, p, 0, selected) < 0)
                    s_Selected[selected++] = p;
        }

        static int CountPlanes(int n)
        {
            int count = 0;
            for (int i = 0; i < n; i++)
                if (s_Edge[i] < k_MaxPlanes)
                    count++;
            return count;
        }

        /// <summary>다각형을 직선 p 의 안쪽만 남긴다 (s_Distance = 꼭짓점의 부호 있는 거리). 새 꼭짓점 수를 돌려준다.</summary>
        static int Clip(int p, int n)
        {
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                float a = s_Distance[i], b = s_Distance[next];
                if (a >= 0f)
                {
                    Emit(s_Vertex[i], s_Edge[i]);
                    if (b < 0f)
                        Emit(Vector2.LerpUnclamped(s_Vertex[i], s_Vertex[next], a / (a - b)), p);
                }
                else if (b >= 0f)
                    Emit(Vector2.LerpUnclamped(s_Vertex[i], s_Vertex[next], a / (a - b)), s_Edge[i]);
            }
            (s_Vertex, s_NextVertex) = (s_NextVertex, s_Vertex);
            (s_Edge, s_NextEdge) = (s_NextEdge, s_Edge);
            return count;

            void Emit(Vector2 vertex, int edge)
            {
                s_NextVertex[count] = vertex;
                s_NextEdge[count++] = edge;
            }
        }

        /// <summary>평면 하나를 빼고 양옆 변을 늘려 잇는다. 넓이가 가장 적게 느는 것을 고른다. 뺄 수 있는 것이 없으면 (양옆이 나란함) false.</summary>
        static bool RemoveEdge(int n)
        {
            int best = -1;
            float bestArea = float.PositiveInfinity;
            Vector2 bestVertex = default;
            for (int i = 0; i < n; i++)
            {
                if (s_Edge[i] >= k_MaxPlanes)
                    continue;
                Vector3 before = s_Lines[s_Edge[(i + n - 1) % n]], after = s_Lines[s_Edge[(i + 1) % n]];
                float det = before.x * after.y - before.y * after.x;
                if (det <= 1e-5f)
                    continue;
                var vertex = new Vector2((before.y * after.z - after.y * before.z) / det, (after.x * before.z - before.x * after.z) / det);
                Vector2 a = s_Vertex[(i + 1) % n] - s_Vertex[i], b = vertex - s_Vertex[i];
                float area = Mathf.Abs(a.x * b.y - a.y * b.x);
                if (area < bestArea)
                {
                    bestArea = area;
                    best = i;
                    bestVertex = vertex;
                }
            }
            if (best < 0)
                return false;
            s_Vertex[(best + 1) % n] = bestVertex;
            for (int i = best; i < n - 1; i++)
            {
                s_Vertex[i] = s_Vertex[i + 1];
                s_Edge[i] = s_Edge[i + 1];
            }
            return true;
        }
    }
}
