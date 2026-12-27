// 렌더러의 상태 줄 (2026-12-25): 카메라마다 값만 담아 두고, 문장은 읽을 때 (인스펙터, 테스트) 만든다
//
// 예전에는 카메라와 패스마다 문장을 만들어 렌더러 수만큼 문자열을 할당했다. 문장은 그대로다.

using System;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>앞말 + 이유 + 뒷말 — 카메라 + 덧붙임. 이유가 없으면 빈 문자열.</summary>
    internal struct MeshletTextStatus
    {
        public string head, reason, tail, camera, note;

        public override string ToString() => reason == null ? string.Empty
            : camera == null ? head + reason + tail + note : $"{head}{reason}{tail} — {camera}{note}";
    }

    /// <summary>그림자 드리우기: 그린 캐스케이드 / 추가 라이트 슬라이스 수 또는 건너뛴 이유.</summary>
    internal struct MeshletShadowStatus
    {
        public string camera;
        public string skipped;                          // 메인 라이트를 건너뛴 이유 (없으면 null)
        public int cascades, cascadeCount, draws, width, height;
        public int slices, sliceCount, sliceWidth, sliceHeight; // 추가 라이트 (0 = 없음)

        public override string ToString()
        {
            if (camera == null)
                return string.Empty;
            string text = skipped != null ? "건너뜀: " + skipped
                : cascades == 0 ? $"캐스케이드 0/{cascadeCount}: 그림자가 화면에 닿지 않거나 (섀도 거리 밖 포함) 라이트의 그림자 레이어와 겹치지 않음 (드로우 없음)"
                : $"캐스케이드 {cascades}/{cascadeCount} × 드로우 {draws} (아틀라스 {width}×{height})";
            if (slices > 0)
                text += $" + 추가 라이트 슬라이스 {slices}/{sliceCount} (아틀라스 {sliceWidth}×{sliceHeight})";
            return $"{text} — {camera}";
        }
    }

    /// <summary>그림자 받기: 캐스케이드 수와 소프트 품질 또는 받지 않은 이유.</summary>
    internal struct MeshletReceiveStatus
    {
        public const string k_Deferred = "URP 의 Deferred 조명이 계산";

        public string camera;
        public string reason;       // 받지 않은 이유 / 고정 문장 (받으면 null)
        public bool notReceived;    // reason 앞에 "받지 않음: "
        public string deferred;     // G 버퍼와 나눠 그림: G 버퍼 쪽 문장 (아니면 null)
        public uint cascades;
        public float quality, strength;
        public int width, height;

        public override string ToString()
        {
            if (camera == null)
                return string.Empty;
            string text = reason == null ? $"캐스케이드 {cascades}, 소프트 품질 {quality:0}, 강도 {strength:0.##} (아틀라스 {width}×{height})"
                : notReceived ? "받지 않음: " + reason : reason;
            return deferred != null ? $"{deferred} / Forward 서브메시: {text} — {camera}" : $"{text} — {camera}";
        }
    }

    /// <summary>데칼: 깊이 프리패스 (렌더러 BeginCamera) + 색 / G 버퍼 패스가 읽은 DBuffer.</summary>
    internal struct MeshletDecalStatus
    {
        public enum Pass { Color, Split, GBuffer }

        /// <summary>프리패스 부분. 렌더러 BeginCamera 가 정하고 패스가 나머지와 함께 담는다.</summary>
        public struct Prepass
        {
            public string reason;
            public bool enqueued;
            public float beyondDepth;   // > 0: 렌더러가 보이는 데칼보다 멀다

            public override string ToString() => reason == null ? string.Empty
                : beyondDepth > 0f ? $"프리패스 넣지 않음: 렌더러가 보이는 데칼보다 멀다 (깊이 > {beyondDepth:0.#} m)"
                : (enqueued ? "프리패스: " : "프리패스 없음: ") + reason;
        }

        public string camera;
        public Prepass prepass;
        public Pass pass;
        public bool noUrpDraws, transparent;
        public int dbufferCount;

        public override string ToString()
        {
            if (camera == null)
                return string.Empty;
            string head = pass == Pass.GBuffer ? " / G 버퍼 패스: " : pass == Pass.Split ? " / G 버퍼 패스와 색 패스: " : " / 색 패스: ";
            string text = noUrpDraws ? "URP Lit 드로우 없음" : transparent ? "투명 (URP 처럼 데칼 없음)"
                : dbufferCount > 0 ? $"DBuffer {dbufferCount}장 읽음" : "DBuffer 없음";
            return $"{prepass}{head}{text} — {camera}";
        }
    }

    /// <summary>깊이 / 노멀 프리패스: 쓴 텍스처 또는 넣지 않은 이유.</summary>
    internal struct MeshletPrepassStatus
    {
        public enum Kind { Text, BeyondFalloff, BeyondShadows, ForOthers, Drawn }

        public string camera;
        public Kind kind;
        public string text;         // 이유 / 쓴 텍스처
        public string features;     // 프리패스를 넣게 한 URP 화면 공간 기능
        public float maxDepth;      // 무한대 = 제한 없음
        public bool renderingLayers, decals, smoothness;

        public override string ToString()
        {
            if (camera == null)
                return string.Empty;
            switch (kind)
            {
                case Kind.BeyondFalloff: return $"넣지 않음: 렌더러가 SSAO Falloff 너머 (깊이 > {maxDepth:0.#} m) — {camera}";
                case Kind.BeyondShadows: return $"넣지 않음: 렌더러가 그림자 거리 너머 (깊이 > {maxDepth:0.#} m) ({features}) — {camera}";
                case Kind.ForOthers: return $"{text} (프리패스는 {features}용으로 넣음) — {camera}";
                case Kind.Drawn:
                    return text + (renderingLayers ? " + 렌더링 레이어" : "") + (float.IsInfinity(maxDepth) ? "" : $", 깊이 ≤ {maxDepth:0.#} m") +
                           (decals ? " (데칼 포함)" : "") + (smoothness ? " + 스무스니스" : "") +
                           (string.IsNullOrEmpty(features) ? "" : $" ({features})") + " — " + camera;
                default: return $"{text} — {camera}";
            }
        }
    }

    /// <summary>불투명 서브메시를 그린 방식: Forward 와 그 이유 / G 버퍼.</summary>
    internal struct MeshletShadingStatus
    {
        public string camera;
        public string forward;      // Forward 인 이유 (G 버퍼면 null)
        public int targets;         // G 버퍼 타깃 수 (0 = 카메라에 G 버퍼가 없어 그리지 않음)
        public bool octNormals, hiz, split;

        public override string ToString()
        {
            if (camera == null)
                return string.Empty;
            string text = forward != null ? "Forward: " + forward
                : targets == 0 ? "그리지 않음: 카메라에 G 버퍼가 없음"
                : $"G 버퍼: 타깃 {targets}장{(octNormals ? ", 옥타헤드럴 노멀" : "")}{(hiz ? ", HiZ 2 단계" : "")}" +
                  (split ? ", Unlit / 클리어코트 서브메시는 Forward (통계 제외)" : "");
            return $"{text} — {camera}";
        }
    }
}
