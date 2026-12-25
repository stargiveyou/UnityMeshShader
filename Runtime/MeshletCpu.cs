// CPU 시간 구간 (2026-12-25): Unity 프로파일러에 "Meshlet.*" 마커로 보이고, 스크립팅 정의 HMS_CPU_TIMING 이 있으면 누적 시간도 센다 (Source~/Tests/cpuPerf.cs).
// 정의가 없으면 큰 구간의 마커만 남고 (개발 빌드가 아닌 플레이어에서는 그것도 비용이 없다), 렌더러마다 여러 번 지나는 세부 구간은 아무 일도 하지 않는다.
// 메인 스레드에서만 쓴다.

using System;
using Unity.Profiling;

namespace HuskyLibs.Rendering.MeshShader
{
    public static class MeshletCpu
    {
        public sealed class Section
        {
            public readonly string name;
            readonly ProfilerMarker m_Marker;
            readonly bool m_Active; // 세부 구간은 HMS_CPU_TIMING 이 있을 때만
#if HMS_CPU_TIMING
            public long ticks;
            public int calls;
            long m_Start;
#endif

            internal Section(string name, bool detail = false)
            {
                this.name = name;
#if HMS_CPU_TIMING
                m_Active = true;
#else
                m_Active = !detail;
#endif
                m_Marker = new ProfilerMarker(ProfilerCategory.Render, "Meshlet." + name);
            }

            internal void Begin()
            {
                if (!m_Active)
                    return;
                m_Marker.Begin();
#if HMS_CPU_TIMING
                m_Start = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            }

            internal void End()
            {
                if (!m_Active)
                    return;
#if HMS_CPU_TIMING
                ticks += System.Diagnostics.Stopwatch.GetTimestamp() - m_Start;
                calls++;
#endif
                m_Marker.End();
            }

            internal Scope Auto()
            {
                Begin();
                return new Scope(this);
            }
        }

        internal readonly struct Scope : IDisposable
        {
            readonly Section m_Section;
            public Scope(Section section) { m_Section = section; }
            public void Dispose() => m_Section.End();
        }

        // 카메라 시작 (beginCameraRendering)
        internal static readonly Section BeginCamera = new Section("BeginCamera");
        internal static readonly Section Regroup = new Section("Regroup");
        internal static readonly Section RendererBegin = new Section("RendererBegin", true);
        // RenderGraph 기록
        internal static readonly Section RecordColor = new Section("RecordColor");
        internal static readonly Section RecordGBuffer = new Section("RecordGBuffer");
        internal static readonly Section RecordShadow = new Section("RecordShadow");
        internal static readonly Section RecordOther = new Section("RecordOther");
        internal static readonly Section BuildDraws = new Section("BuildDraws", true);
        internal static readonly Section DrawData = new Section("DrawData", true);
        internal static readonly Section MipBias = new Section("MipBias", true);
        internal static readonly Section Material = new Section("Material", true);
        internal static readonly Section Textures = new Section("Textures", true);
        internal static readonly Section Expand = new Section("Expand", true);
        internal static readonly Section Split = new Section("Split", true);
        internal static readonly Section Shadows = new Section("Shadows", true);
        internal static readonly Section PerDraw = new Section("PerDraw", true);
        internal static readonly Section AddPass = new Section("AddPass", true);
        internal static readonly Section Prepare = new Section("Prepare", true);
        // 렌더 함수 (커맨드 버퍼에 이벤트 넣기)
        internal static readonly Section Issue = new Section("Issue");
        internal static readonly Section IssuePrepare = new Section("IssuePrepare", true);

        public static readonly Section[] all =
        {
            BeginCamera, Regroup, RendererBegin, RecordColor, RecordGBuffer, RecordShadow, RecordOther, BuildDraws, DrawData, MipBias, Material, Textures, Expand,
            Split, Shadows, PerDraw, AddPass, Prepare, Issue, IssuePrepare,
        };
    }
}
