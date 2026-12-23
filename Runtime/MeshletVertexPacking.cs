// meshlet 정점 데이터 압축 (2026-12-23). MeshletAsset 은 그대로 두고 (float 정점, CPU 피킹 / 검증 / 재빌드용) GPU 에 올릴 때 압축한다
// → 기존 에셋을 다시 빌드할 필요가 없다. 푸는 쪽은 Source~/Shaders/MeshletRender.hlsl LoadVertex / MeshletVertexIndex.
//
// 정점 48 → 20 bytes (uint 5 개):
//   w0        px [0..20] | py 아래 11 비트 [21..31]
//   w1        py 위 10 비트 [0..9] | pz [10..30] | 탄젠트 부호 [31] (1 = tangent.w < 0)
//   w2        노멀 팔면체 x 14 | y 14 | u 비트 0..3 [28..31]
//   w3        탄젠트 팔면체 x 12 | y 12 | u 비트 4..11 [24..31]
//   w4        u 비트 12..21 [0..9] | v 22 비트 [10..31]
//   위치      = positionOrigin + 정수 × positionStep. step 은 2 의 거듭제곱, origin 은 step 의 배수 → 푼 값이 float 로 정확히 표현된다
//               (FMA 여부와 무관하게 비트 단위로 같다 → 색 / 모션 벡터 패스의 깊이 일치 유지, 같은 위치의 정점은 어느 meshlet / LOD 에서도 같은 값 → 크랙 없음).
//               한도: 에셋에서 가장 긴 축 L 에 대해 step ≤ 2L / (2^21 − 1), 오차 ≤ step / 2 (L = 10 m 이면 step 7.6 µm, 오차 3.8 µm)
//   UV        = uvOrigin + 정수 × uvStep (같은 방식, 22 비트). UV 범위가 1 이면 오차 ≤ 2^-22 (4K 텍스처에서 0.001 텍셀).
//               범위는 서브메시마다 따로 잰다 (TryGetDecodes): 줄기 UV 가 0..240 인 나무에서 UV 가 0..1 인 잎까지 정밀도를 잃지 않게.
//               위치 상수는 에셋 전체가 같다 (서브메시 경계의 정점도 같은 값으로 풀린다)
//               범위가 넓어 (256 초과) 오차가 4K 에서 1/8 텍셀을 넘을 에셋은 압축하지 않는다 (TryGetDecodes → 예전 48 bytes 로 올림)
//   노멀      14 비트 팔면체 (각도 오차 약 0.015° 이하), 탄젠트 12 비트 팔면체 (약 0.06° 이하). 0 벡터는 예약값 (모든 비트 1).
//               길이는 저장하지 않는다 (MS 가 변환 뒤 정규화한다). tangent.w 는 부호만 (MS 가 부호만 읽는다)
//
// meshlet 정점 번호 (t2) 4 → 2 bytes: meshlet 마다 가장 작은 정점 번호를 빼고 16 비트로. 한 meshlet 안의 번호 차이가 65,535 를 넘으면
//   그 meshlet 만 32 비트 (MeshletDescGpu.k_Index16 꺼짐). meshlet 헤더 (t1) 는 16 bytes 그대로 — 개수 두 개를 한 칸에 합치고 남은 칸에 기준 번호.
// 삼각형 (t3) 은 그대로 4 bytes (로컬 번호 8 비트 × 3): 3 bytes 로 줄이면 한 삼각형에 버퍼를 두 번 읽어야 한다.

using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>압축한 GPU 정점 (StructuredBuffer&lt;PackedVertex&gt;, 20 bytes). 비트 배치는 이 파일 맨 위.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletPackedVertex
    {
        public uint w0, w1, w2, w3, w4;
    }

    /// <summary>GPU meshlet 헤더 (t1, 16 bytes, MeshletRender.hlsl MeshletHeader). 압축을 꺼도 이 배치다 (정점 번호만 32 비트).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshletDescGpu
    {
        /// <summary>t2 안의 시작 위치 (16 비트 단위). 32 비트 번호 meshlet 은 항상 짝수.</summary>
        public uint vertexOffset;
        public uint triangleOffset;
        /// <summary>정점 수 (bit 0..7) | 삼각형 수 (bit 8..15) | k_Index16.</summary>
        public uint counts;
        /// <summary>16 비트 번호에 더할 기준 정점 번호 (32 비트면 0).</summary>
        public uint vertexBase;

        public const uint k_Index16 = 0x10000;
    }

    /// <summary>정점 압축을 푸는 상수 (서브메시마다 — 위치는 에셋 안에서 같다, 드로우의 MeshletDrawData 끝 32 bytes).</summary>
    public struct MeshletVertexDecode
    {
        public Vector3 positionOrigin;
        public float positionStep;
        public Vector2 uvOrigin;
        public float uvStep;
    }

    public static class MeshletVertexPacking
    {
        /// <summary>
        /// 전역 스위치 (기본 켬). 끄면 예전 48 bytes 정점 + 32 비트 번호로 올린다 (비교 / 진단용 — 실행 중에 바꾸면 다음 프레임에 다시 올린다).
        /// </summary>
        public static bool enabled = true;

        public const int k_PositionMax = (1 << 21) - 1;
        public const int k_UvMax = (1 << 22) - 1;
        // 팔면체 격자: 짝수 칸 (축 방향이 정확히 표현되게) + 모든 비트 1 = 0 벡터
        public const int k_NormalMax = 16382, k_NormalZero = 16383;
        public const int k_TangentMax = 4094, k_TangentZero = 4095;
        /// <summary>UV 간격이 이보다 크면 압축하지 않는다 (오차 = 절반 = 4K 텍스처의 1/8 텍셀).</summary>
        public const float k_MaxUvStep = 1f / 16384f;

        /// <summary>정점 전체 범위의 압축 상수. false = 유한하지 않은 값이 있거나 위치 범위가 너무 넓다.</summary>
        static bool TryGetBounds(MeshletVertex[] vertices, out MeshletVertexDecode decode, out double uvStep)
        {
            decode = default;
            uvStep = 0.0;
            Vector3 pMin = vertices[0].position, pMax = pMin;
            Vector2 tMin = vertices[0].uv, tMax = tMin;
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 p = vertices[i].position;
                Vector2 t = vertices[i].uv;
                if (!IsFinite(p.x) || !IsFinite(p.y) || !IsFinite(p.z) || !IsFinite(t.x) || !IsFinite(t.y))
                    return false;
                pMin = Vector3.Min(pMin, p);
                pMax = Vector3.Max(pMax, p);
                tMin = Vector2.Min(tMin, t);
                tMax = Vector2.Max(tMax, t);
            }
            double pStep = Math.Max(Step(pMin.x, pMax.x, k_PositionMax), Math.Max(Step(pMin.y, pMax.y, k_PositionMax), Step(pMin.z, pMax.z, k_PositionMax)));
            if (pStep > 1e30)
                return false;
            decode.positionStep = (float)pStep;
            decode.positionOrigin = new Vector3(Origin(pMin.x, pStep), Origin(pMin.y, pStep), Origin(pMin.z, pStep));
            uvStep = SetUv(ref decode, tMin, tMax);
            return true;
        }

        /// <summary>
        /// 서브메시마다의 압축 상수: 위치는 에셋 전체가 같고 UV 만 서브메시 범위로. owner[v] = 정점 v 를 쓰는 서브메시.
        /// 여러 서브메시가 함께 쓰는 정점이 있으면 UV 도 에셋 전체 범위로 둔다. false = 압축하지 않는다.
        /// </summary>
        public static bool TryGetDecodes(MeshletVertex[] vertices, MeshletDesc[] meshlets, uint[] meshletVertices, MeshletSubmesh[] submeshes,
            out MeshletVertexDecode[] decodes, out int[] owner)
        {
            decodes = Array.Empty<MeshletVertexDecode>();
            owner = Array.Empty<int>();
            if (vertices == null || vertices.Length == 0)
                return false;
            var used = new int[vertices.Length];
            var uvMin = new Vector2[submeshes.Length];
            var uvMax = new Vector2[submeshes.Length];
            bool shared = false;
            for (int s = 0; s < submeshes.Length; s++)
            {
                uvMin[s] = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
                uvMax[s] = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
                uint end = submeshes[s].meshletOffset + submeshes[s].totalMeshletCount;
                for (uint m = submeshes[s].meshletOffset; m < end; m++)
                    for (uint i = 0; i < meshlets[m].vertexCount; i++)
                    {
                        uint v = meshletVertices[meshlets[m].vertexOffset + i];
                        shared |= used[v] != 0 && used[v] != s + 1;
                        used[v] = s + 1;
                        uvMin[s] = Vector2.Min(uvMin[s], vertices[v].uv);
                        uvMax[s] = Vector2.Max(uvMax[s], vertices[v].uv);
                    }
            }
            if (!TryGetBounds(vertices, out MeshletVertexDecode whole, out double wholeUvStep))
                return false;
            var result = new MeshletVertexDecode[Math.Max(1, submeshes.Length)];
            for (int s = 0; s < result.Length; s++)
            {
                result[s] = whole;
                double step = wholeUvStep;
                if (!shared && s < submeshes.Length && uvMin[s].x <= uvMax[s].x)
                    step = SetUv(ref result[s], uvMin[s], uvMax[s]);
                if (step > k_MaxUvStep)
                    return false;
            }
            for (int v = 0; v < used.Length; v++)
                used[v] = Math.Max(0, used[v] - 1);
            decodes = result;
            owner = used;
            return true;
        }

        static double SetUv(ref MeshletVertexDecode decode, Vector2 min, Vector2 max)
        {
            double step = Math.Max(Step(min.x, max.x, k_UvMax), Step(min.y, max.y, k_UvMax));
            decode.uvStep = (float)step;
            decode.uvOrigin = new Vector2(Origin(min.x, step), Origin(min.y, step));
            return step;
        }

        /// <summary>
        /// [min, max] 를 0..levels 정수로 덮는 가장 작은 2 의 거듭제곱 간격. origin (min 을 간격의 배수로 내린 값) 에서 세므로 한 칸 여유를 둔다.
        /// 원점에서 먼 값도 간격의 배수가 float 로 정확하도록 |값| / 2^23 보다 작아지지 않는다.
        /// </summary>
        static double Step(float min, float max, int levels)
        {
            double extent = (double)max - min;
            double abs = Math.Max(Math.Abs((double)min), Math.Abs((double)max));
            double need = Math.Max(Math.Max(extent / (levels - 1), abs / (1 << 23)), 1e-30);
            return Math.Pow(2.0, Math.Ceiling(Math.Log(need, 2.0)));
        }

        static float Origin(float min, double step) => (float)(Math.Floor(min / step) * step);

        static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        static uint Quantize(float value, float origin, double step, int max)
        {
            double q = Math.Floor(((double)value - origin) / step + 0.5);
            return q <= 0.0 ? 0u : q >= max ? (uint)max : (uint)q;
        }

        public static MeshletPackedVertex Pack(in MeshletVertex v, in MeshletVertexDecode d)
        {
            uint px = Quantize(v.position.x, d.positionOrigin.x, d.positionStep, k_PositionMax);
            uint py = Quantize(v.position.y, d.positionOrigin.y, d.positionStep, k_PositionMax);
            uint pz = Quantize(v.position.z, d.positionOrigin.z, d.positionStep, k_PositionMax);
            uint tu = Quantize(v.uv.x, d.uvOrigin.x, d.uvStep, k_UvMax);
            uint tv = Quantize(v.uv.y, d.uvOrigin.y, d.uvStep, k_UvMax);
            EncodeOctahedral(v.normal, k_NormalMax, k_NormalZero, out uint nx, out uint ny);
            EncodeOctahedral(new Vector3(v.tangent.x, v.tangent.y, v.tangent.z), k_TangentMax, k_TangentZero, out uint gx, out uint gy);
            return new MeshletPackedVertex
            {
                w0 = px | (py << 21),
                w1 = (py >> 11) | (pz << 10) | (v.tangent.w < 0f ? 0x80000000u : 0u),
                w2 = nx | (ny << 14) | (tu << 28),
                w3 = gx | (gy << 12) | (tu >> 4 << 24),
                w4 = (tu >> 12) | (tv << 10),
            };
        }

        /// <summary>HLSL LoadVertex 와 같은 식. 노멀 / 탄젠트는 정규화하지 않은 방향 (셰이더와 같음). 검증 / 가속 구조 위치용.</summary>
        public static MeshletVertex Unpack(in MeshletPackedVertex p, in MeshletVertexDecode d)
        {
            Vector3 t = DecodeOctahedral(p.w3 & 0xFFFu, (p.w3 >> 12) & 0xFFFu, k_TangentMax, k_TangentZero);
            return new MeshletVertex
            {
                position = UnpackPosition(p, d),
                normal = DecodeOctahedral(p.w2 & 0x3FFFu, (p.w2 >> 14) & 0x3FFFu, k_NormalMax, k_NormalZero),
                tangent = new Vector4(t.x, t.y, t.z, (p.w1 & 0x80000000u) != 0 ? -1f : 1f),
                uv = new Vector2(d.uvOrigin.x + ((p.w2 >> 28) | (p.w3 >> 24 << 4) | ((p.w4 & 0x3FFu) << 12)) * d.uvStep, d.uvOrigin.y + (p.w4 >> 10) * d.uvStep),
            };
        }

        public static Vector3 UnpackPosition(in MeshletPackedVertex p, in MeshletVertexDecode d) => new Vector3(
            d.positionOrigin.x + (p.w0 & 0x1FFFFFu) * d.positionStep,
            d.positionOrigin.y + ((p.w0 >> 21) | ((p.w1 & 0x3FFu) << 11)) * d.positionStep,
            d.positionOrigin.z + ((p.w1 >> 10) & 0x1FFFFFu) * d.positionStep);

        static void EncodeOctahedral(Vector3 n, int max, int zero, out uint x, out uint y)
        {
            double l1 = Math.Abs((double)n.x) + Math.Abs((double)n.y) + Math.Abs((double)n.z);
            if (!(l1 > 1e-12) || double.IsInfinity(l1)) // 0 벡터 / NaN
            {
                x = y = (uint)zero;
                return;
            }
            double ex = n.x / l1, ey = n.y / l1;
            if (n.z < 0f)
            {
                double fx = (1.0 - Math.Abs(ey)) * (ex >= 0.0 ? 1.0 : -1.0);
                double fy = (1.0 - Math.Abs(ex)) * (ey >= 0.0 ? 1.0 : -1.0);
                ex = fx;
                ey = fy;
            }
            x = (uint)Math.Min(max, Math.Max(0.0, Math.Floor((ex * 0.5 + 0.5) * max + 0.5)));
            y = (uint)Math.Min(max, Math.Max(0.0, Math.Floor((ey * 0.5 + 0.5) * max + 0.5)));
        }

        static Vector3 DecodeOctahedral(uint x, uint y, int max, int zero)
        {
            if (x == zero)
                return Vector3.zero;
            float ex = x * (2f / max) - 1f, ey = y * (2f / max) - 1f;
            float z = 1f - Math.Abs(ex) - Math.Abs(ey);
            float t = Math.Max(-z, 0f);
            return new Vector3(ex + (ex >= 0f ? -t : t), ey + (ey >= 0f ? -t : t), z);
        }

        public static MeshletPackedVertex[] PackVertices(MeshletVertex[] vertices, MeshletVertexDecode[] decodes, int[] owner)
        {
            var packed = new MeshletPackedVertex[vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
                packed[i] = Pack(vertices[i], decodes[owner[i]]);
            return packed;
        }

        /// <summary>
        /// meshlet 헤더 + 정점 번호를 GPU 배치로. compress = false 면 번호를 모두 32 비트로 둔다 (값은 원본과 같음).
        /// 번호는 meshlet 순서대로 새로 쓴다 (원본 배열에서 여러 meshlet 이 같은 구간을 가리켜도 된다).
        /// </summary>
        public static MeshletDescGpu[] PackMeshlets(MeshletDesc[] meshlets, uint[] meshletVertices, bool compress, out uint[] indices)
        {
            var headers = new MeshletDescGpu[meshlets.Length];
            long total = 0; // 16 비트 단위
            for (int m = 0; m < meshlets.Length; m++)
            {
                MeshletDesc d = meshlets[m];
                uint min = uint.MaxValue, max = 0;
                for (uint i = 0; i < d.vertexCount; i++)
                {
                    uint v = meshletVertices[d.vertexOffset + i];
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                }
                bool narrow = compress && d.vertexCount > 0 && max - min <= 0xFFFFu;
                if (!narrow)
                    total += total & 1;
                headers[m] = new MeshletDescGpu
                {
                    vertexOffset = checked((uint)total),
                    triangleOffset = d.triangleOffset,
                    counts = d.vertexCount | (d.triangleCount << 8) | (narrow ? MeshletDescGpu.k_Index16 : 0u),
                    vertexBase = narrow ? min : 0u,
                };
                total += narrow ? d.vertexCount : 2L * d.vertexCount;
            }
            indices = new uint[(total + 1) / 2];
            for (int m = 0; m < meshlets.Length; m++)
            {
                MeshletDesc d = meshlets[m];
                MeshletDescGpu h = headers[m];
                bool narrow = (h.counts & MeshletDescGpu.k_Index16) != 0;
                for (uint i = 0; i < d.vertexCount; i++)
                {
                    uint v = meshletVertices[d.vertexOffset + i];
                    if (narrow)
                    {
                        uint at = h.vertexOffset + i;
                        indices[at >> 1] |= (v - h.vertexBase) << (int)((at & 1) * 16);
                    }
                    else
                        indices[(h.vertexOffset >> 1) + i] = v;
                }
            }
            return headers;
        }
    }
}
