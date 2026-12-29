// UnityMeshShader 네이티브 플러그인 P/Invoke (소스: 모듈 폴더의 Source~ — Unity 가 무시하는 폴더, build.bat 으로 빌드)
// DLL 이름은 build.bat 이 생성하는 MeshShaderNativeName.Dll 을 따른다 (에디터가 DLL 을 잠그므로 재빌드마다 이름이 바뀔 수 있음).

using System;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>네이티브 DrawParams 와 바이트 단위로 동일 (128 bytes). viewProj 부터 28 dword 가 root constants.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MeshShaderDrawParams
    {
        public IntPtr colorBuffer;   // RenderBuffer.GetNativeRenderBufferPtr()
        public IntPtr depthBuffer;
        public Matrix4x4 viewProj;   // column-major 메모리 = HLSL column_major float4x4
        public Vector3 gridOrigin;
        public float time;
        public float spacing;
        public float cubeSize;
        public float waveAmp;
        public uint gridX;
        public uint gridY;
        public uint cubeCount;
        public uint colorSRGB;
        public uint reversedZ;
    }

    public static class MeshShaderNative
    {
        const string k_Dll = MeshShaderNativeName.Dll;

        [DllImport(k_Dll)] static extern IntPtr HMS_GetRenderEventAndDataFunc();
        [DllImport(k_Dll)] static extern int HMS_GetDrawEventId();
        [DllImport(k_Dll)] static extern int HMS_GetMeshletEventId();
        [DllImport(k_Dll)] static extern int HMS_IsReady();
        [DllImport(k_Dll)] static extern int HMS_GetMeshShaderTier();
        [DllImport(k_Dll)] static extern ulong HMS_GetDrawCount();
        [DllImport(k_Dll)] static extern ulong HMS_GetMeshletDrawCount();
        [DllImport(k_Dll)] static extern ulong HMS_GetFailCount();
        [DllImport(k_Dll)] static extern int HMS_GetDrawParamsSize();
        [DllImport(k_Dll)] static extern int HMS_GetMeshletDrawParamsSize();
        [DllImport(k_Dll)] static extern int HMS_GetInfo(StringBuilder buffer, int size);
        [DllImport(k_Dll)] static extern int HMS_GetLastError(StringBuilder buffer, int size);
        [DllImport(k_Dll)] static extern int HMS_DebugInfoQueue(int unmute, int maxMessages, StringBuilder buffer, int size);
        [DllImport(k_Dll)] static extern int HMS_DebugInfoQueue2(int mode, StringBuilder buffer, int size);
        [DllImport(k_Dll)] static extern int HMS_AllocStatsSlot();
        [DllImport(k_Dll)] static extern void HMS_FreeStatsSlot(int slot);
        [DllImport(k_Dll)] static extern int HMS_ReadStats(int slot, [Out] uint[] values, out ulong fence);
        [DllImport(k_Dll)] static extern int HMS_SupportsIndirect();
        [DllImport(k_Dll)] static extern int HMS_GetShadowReceiverSize();
        [DllImport(k_Dll)] static extern int HMS_GetUrpSnapshotSize();
        [DllImport(k_Dll)] static extern int HMS_GetUrpPerDrawSize();
        [DllImport(k_Dll)] static extern int HMS_GetUrpFrameSize();
        [DllImport(k_Dll)] static extern uint HMS_SetDebugFlags(uint flags);
        [DllImport(k_Dll)] static extern IntPtr HMS_GetLastEventData();
        [DllImport(k_Dll)] static extern int HMS_SetBindingLayout(int layout);

        /// <summary>진단: meshlet 바인딩 레이아웃 전환 (다음 드로우부터). 반환 = 루트 시그니처 DWORD 수, 범위 밖 / 예전 DLL 이면 -1.</summary>
        public static int SetBindingLayout(int layout)
        {
            if (!s_Loaded)
                return -1;
            try { return HMS_SetBindingLayout(layout); }
            catch (EntryPointNotFoundException) { return -1; }
        }

        /// <summary>진단 플래그 (플러그인 kDbg*, 다음 드로우부터). 반환 = 이전 값. 예전 DLL 이면 아무것도 하지 않고 0.</summary>
        public static uint SetDebugFlags(uint flags)
        {
            if (!s_Loaded)
                return 0;
            try { return HMS_SetDebugFlags(flags); }
            catch (EntryPointNotFoundException) { return 0; }
        }

        /// <summary>진단 플래그: 플러그인 이벤트의 CPU 시간을 센다 (TryGetCpuTimes). 그리는 방식은 바꾸지 않는다.</summary>
        public const uint k_DebugCpuTiming = 32;

        /// <summary>TryGetCpuTimes 의 구간 이름 (UnityMeshShader.cpp CpuPhase 의 순서).</summary>
        public static readonly string[] cpuPhaseNames = { "Events", "DrawLookup", "DrawPipeline", "DrawTable", "DrawStates", "DrawRecord", "DrawNotify", "Prepare", "Wait" };

        [DllImport(k_Dll)] static extern int HMS_GetCpuTimes([Out] ulong[] ns, [Out] ulong[] calls, int count);

        /// <summary>진단: 렌더 스레드에서 플러그인 이벤트가 쓴 CPU 시간의 누적 (ns) 과 횟수. k_DebugCpuTiming 이 켜진 동안만 센다. 예전 DLL 이면 false.</summary>
        public static bool TryGetCpuTimes(out ulong[] ns, out ulong[] calls)
        {
            ns = new ulong[cpuPhaseNames.Length];
            calls = new ulong[cpuPhaseNames.Length];
            if (!s_Loaded)
                return false;
            try { return HMS_GetCpuTimes(ns, calls, ns.Length) > 0; }
            catch (EntryPointNotFoundException) { return false; }
        }

        [DllImport(k_Dll)] static extern IntPtr HMS_GetShaderName(int id);

        /// <summary>
        /// 로드한 DLL 에 컴파일된 커스텀 셰이더의 이름 (ID 1..63, 없으면 null). 셰이더 표가 없는 예전 DLL 이거나 아직 로드하지 않았으면 false.
        /// </summary>
        public static bool TryGetShaderName(int id, out string name)
        {
            name = null;
            if (!s_Loaded)
                return false;
            try
            {
                name = Marshal.PtrToStringAnsi(HMS_GetShaderName(id));
                return true;
            }
            catch (EntryPointNotFoundException) { return false; }
        }

        static bool s_NoLastEventData;

        /// <summary>렌더 스레드가 마지막으로 실행한 이벤트의 데이터 포인터 (NativeEventRing 이 읽힌 칸을 아는 데 쓴다). 예전 DLL 이면 false.</summary>
        internal static bool TryGetLastEventData(out IntPtr data)
        {
            data = IntPtr.Zero;
            if (!s_Loaded || s_NoLastEventData)
                return false;
            try
            {
                data = HMS_GetLastEventData();
                return true;
            }
            catch (EntryPointNotFoundException)
            {
                s_NoLastEventData = true;
                return false;
            }
        }

        /// <summary>
        /// URP Lit PS (2026-11-26) 를 쓸 수 있는가: DLL 의 URP 레이아웃(스냅샷 / UnityPerDraw / 카메라 블록 크기)이 C# 생성 파일
        /// (MeshletUrpLayout.cs, 같은 build.bat 이 만듦)과 같아야 한다.
        /// </summary>
        public static bool UrpLayoutMatches(out string reason)
        {
            reason = string.Empty;
            if (!s_Loaded)
            {
                reason = "플러그인 미로드";
                return false;
            }
            try
            {
                int snapshot = HMS_GetUrpSnapshotSize(), perDraw = HMS_GetUrpPerDrawSize(), frame = HMS_GetUrpFrameSize();
                if (snapshot == MeshletUrpLayout.SnapshotSize && perDraw == MeshletUrpLayout.UnityPerDrawSize && frame == MeshletUrpLighting.frameSize)
                    return true;
                reason = $"URP 레이아웃 불일치 (DLL snapshot {snapshot} / perDraw {perDraw} / frame {frame}, C# {MeshletUrpLayout.SnapshotSize} / " +
                         $"{MeshletUrpLayout.UnityPerDrawSize} / {MeshletUrpLighting.frameSize}) — build.bat 으로 DLL 과 C# 을 같이 다시 만드세요";
            }
            catch (EntryPointNotFoundException)
            {
                reason = "예전 DLL (URP Lit export 없음)";
            }
            return false;
        }

        static int s_ShadowReceiveSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL / 크기 불일치)

        /// <summary>
        /// 그림자 받기 (M3-2) 를 지원하는 DLL 인가. 예전 DLL (export 없음) 이면 false — 그때는 받지 않고 그린다
        /// (MeshletDrawParams 크기는 같아 그리기 자체는 동작).
        /// </summary>
        public static bool supportsShadowReceive
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_ShadowReceiveSupport == 0)
                {
                    try
                    {
                        s_ShadowReceiveSupport = HMS_GetShadowReceiverSize() == Marshal.SizeOf<MeshletShadowReceiver>() ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_ShadowReceiveSupport = -1;
                    }
                }
                return s_ShadowReceiveSupport > 0;
            }
        }
        // ---- HiZ 오클루전 컬링 (2026-11-27) ----
        [DllImport(k_Dll)] static extern int HMS_GetHiZEventId();
        [DllImport(k_Dll)] static extern int HMS_SupportsHiZ();
        [DllImport(k_Dll)] static extern int HMS_SupportsHiZMeshlets();
        [DllImport(k_Dll)] static extern int HMS_GetStatsCount();
        [DllImport(k_Dll)] static extern int HMS_CreateHiZ();
        [DllImport(k_Dll)] static extern void HMS_ReleaseHiZ(int handle);
        [DllImport(k_Dll)] static extern int HMS_GetHiZInfo(int handle, [Out] uint[] values);

        static int s_HiZSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL / 파이프라인 실패)
        static int s_HiZMeshletSupport; // 위와 같음 (HMS_SupportsHiZMeshlets, 2026-12-24)
        static int s_HiZEventId;

        /// <summary>
        /// HiZ 오클루전 컬링을 쓸 수 있는가 (DLL export + HiZ PSO + Indirect + 역Z). 예전 DLL 이면 false — 그때는 HiZ 없이 그린다.
        /// </summary>
        public static bool supportsHiZ
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_HiZSupport == 0)
                {
                    try
                    {
                        s_HiZEventId = HMS_GetHiZEventId();
                        s_HiZSupport = HMS_SupportsHiZ() != 0 && SystemInfo.usesReversedZBuffer ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_HiZSupport = -1;
                    }
                }
                return s_HiZSupport > 0;
            }
        }

        public static int hizEventId => s_HiZEventId;

        // ---- 모아서 준비 (2026-12-25, MeshletPrepare) ----
        [DllImport(k_Dll)] static extern int HMS_GetPrepareEventId();
        [DllImport(k_Dll)] static extern int HMS_SupportsPrepare();
        [DllImport(k_Dll)] static extern void HMS_GetPrepareInfo(out ulong prepared, out ulong consumed, out uint buffers, out ulong bytes);
        static int s_PrepareSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL / 파이프라인 실패)
        static int s_PrepareEventId;

        /// <summary>Indirect 드로우를 패스 앞에서 한꺼번에 컬링할 수 있는가. 예전 DLL 이면 false (드로우마다 컬링).</summary>
        public static bool supportsPrepare
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_PrepareSupport == 0)
                {
                    try
                    {
                        s_PrepareEventId = HMS_GetPrepareEventId();
                        s_PrepareSupport = HMS_SupportsPrepare() != 0 ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_PrepareSupport = -1;
                    }
                }
                return s_PrepareSupport > 0;
            }
        }

        internal static int prepareEventId => s_PrepareEventId;

        // ---- 이벤트 묶음 (2026-12-25, MeshletEventList) ----
        [DllImport(k_Dll)] static extern int HMS_GetListEventId();
        static int s_EventListSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL)
        static int s_ListEventId;

        /// <summary>패스의 드로우를 이벤트 하나로 넘길 수 있는가. 예전 DLL 이면 false (드로우마다 이벤트 하나).</summary>
        public static bool supportsEventLists
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_EventListSupport == 0)
                {
                    try
                    {
                        s_ListEventId = HMS_GetListEventId();
                        s_EventListSupport = 1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_EventListSupport = -1;
                    }
                }
                return s_EventListSupport > 0;
            }
        }

        internal static int listEventId => s_ListEventId;

        /// <summary>진단: 모아서 준비한 드로우 수 / 그 결과로 그린 드로우 수 (누적), 지금 잡아 둔 버퍼 수 / 바이트. 예전 DLL 이면 false.</summary>
        public static bool TryGetPrepareInfo(out ulong prepared, out ulong consumed, out uint buffers, out ulong bytes)
        {
            prepared = consumed = bytes = 0;
            buffers = 0;
            if (!supportsPrepare)
                return false;
            HMS_GetPrepareInfo(out prepared, out consumed, out buffers, out bytes);
            return true;
        }

        // ---- 추가 라이트 (점 / 스폿) 그림자 드리우기 (2026-11-27) ----
        [DllImport(k_Dll)] static extern int HMS_SupportsPunctualShadows();
        static int s_PunctualShadowSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL)

        /// <summary>점 / 스폿 라이트 그림자 슬라이스를 그릴 수 있는가 (PASS_FLAG_PUNCTUAL_SHADOW). 예전 DLL 이면 false.</summary>
        public static bool supportsPunctualShadows
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_PunctualShadowSupport == 0)
                {
                    try
                    {
                        s_PunctualShadowSupport = HMS_SupportsPunctualShadows() != 0 ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_PunctualShadowSupport = -1;
                    }
                }
                return s_PunctualShadowSupport > 0;
            }
        }

        // ---- SSAO 프리패스 (2026-11-27) ----
        [DllImport(k_Dll)] static extern int HMS_SupportsDepthNormals();
        static int s_DepthNormalsSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL)

        /// <summary>SSAO 프리패스 (MeshletPassKind.DepthNormals) 를 그릴 수 있는가. 예전 DLL 이면 false — 그때는 프리패스를 넣지 않는다.</summary>
        public static bool supportsDepthNormals
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_DepthNormalsSupport == 0)
                {
                    try
                    {
                        s_DepthNormalsSupport = HMS_SupportsDepthNormals() != 0 ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_DepthNormalsSupport = -1;
                    }
                }
                return s_DepthNormalsSupport > 0;
            }
        }

        // ---- G 버퍼 패스 (2026-12-23) ----
        [DllImport(k_Dll)] static extern int HMS_GetGBufferParamsSize();
        static int s_GBufferSupport; // 0 = 모름, 1 = 지원, -1 = 미지원 (예전 DLL / 크기 불일치)

        /// <summary>
        /// G 버퍼 패스 (MeshletPassKind.GBuffer: 색 타깃 최대 7 개 + 스텐실 쓰기) 를 그릴 수 있는가. 예전 DLL 이면 false.
        /// 머티리얼 G 버퍼 셰이더가 있는지는 supportsUrpGBuffer.
        /// </summary>
        public static bool supportsGBufferTargets
        {
            get
            {
                if (!s_Loaded)
                    return false;
                if (s_GBufferSupport == 0)
                {
                    try
                    {
                        s_GBufferSupport = HMS_GetGBufferParamsSize() == Marshal.SizeOf<MeshletGBufferParams>() ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_GBufferSupport = -1;
                    }
                }
                return s_GBufferSupport > 0;
            }
        }

        [DllImport(k_Dll)] static extern int HMS_HasUrpGBuffer();
        static int s_UrpGBufferSupport; // 0 = 모름, 1 = 지원, -1 = 미지원

        /// <summary>G 버퍼 패스를 URP Lit 머티리얼 셰이더 (URP LitGBufferPass 와 같은 값) 로 그릴 수 있는가. 예전 DLL 이면 false.</summary>
        public static bool supportsUrpGBuffer
        {
            get
            {
                if (!supportsGBufferTargets)
                    return false;
                if (s_UrpGBufferSupport == 0)
                {
                    try
                    {
                        s_UrpGBufferSupport = HMS_HasUrpGBuffer() != 0 ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_UrpGBufferSupport = -1;
                    }
                }
                return s_UrpGBufferSupport > 0;
            }
        }

        /// <summary>
        /// 1차 패스의 meshlet 단위 HiZ 판정 (보류 meshlet 목록) 과 Direct / 인스턴싱 끔 드로우의 HiZ 를 쓸 수 있는가. 예전 DLL 이면 false — 인스턴스 단위로만 거른다.
        /// </summary>
        public static bool supportsHiZMeshlets
        {
            get
            {
                if (!supportsHiZ)
                    return false;
                if (s_HiZMeshletSupport == 0)
                {
                    try
                    {
                        s_HiZMeshletSupport = HMS_SupportsHiZMeshlets() != 0 ? 1 : -1;
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_HiZMeshletSupport = -1;
                    }
                }
                return s_HiZMeshletSupport > 0;
            }
        }

        /// <summary>카메라 HiZ 핸들 (텍스처는 첫 빌드 이벤트가 만든다). 0 = 실패.</summary>
        public static int CreateHiZ() => supportsHiZ ? HMS_CreateHiZ() : 0;

        /// <summary>해제 (텍스처는 프레임 펜스가 지난 뒤 실제로 해제).</summary>
        public static void ReleaseHiZ(int handle)
        {
            if (s_Loaded && handle > 0 && s_HiZSupport > 0) HMS_ReleaseHiZ(handle);
        }

        /// <summary>진단: (유효, 깊이 너비, 높이, mip 수, 마지막 빌드 번호, 빌드 횟수). 핸들이 없으면 false.</summary>
        public static bool TryGetHiZInfo(int handle, out uint[] info)
        {
            info = new uint[6];
            return s_Loaded && s_HiZSupport > 0 && handle > 0 && HMS_GetHiZInfo(handle, info) != 0;
        }

        /// <summary>통계 uint 개수 (DLL 이 슬롯마다 복사하는 크기). HiZ 이전 DLL = 8.</summary>
        public const int k_StatsCount = 16;
        static int s_StatsCount;
        static int statsCount
        {
            get
            {
                if (s_StatsCount == 0)
                {
                    try { s_StatsCount = HMS_GetStatsCount(); }
                    catch (EntryPointNotFoundException) { s_StatsCount = 8; }
                }
                return s_StatsCount;
            }
        }

        [DllImport(k_Dll)] static extern int HMS_CreateCullBuffer(uint capacity);
        [DllImport(k_Dll)] static extern int HMS_CreateCullBuffer2(uint capacity, uint workCapacity);
        [DllImport(k_Dll)] static extern void HMS_ReleaseCullBuffer(int handle);

        // ---- 동적 인스턴스 버퍼 (플러그인 소유, 2026-11-26 7번) ----
        [DllImport(k_Dll)] static extern int HMS_GetInstanceEventId();
        [DllImport(k_Dll)] static extern int HMS_CreateInstanceBuffer(int mode);
        [DllImport(k_Dll)] static extern void HMS_ReleaseInstanceBuffer(int handle);
        [DllImport(k_Dll)] static extern int HMS_SetInstancesFull(int handle, ref Matrix4x4 matrices, uint count, int frame, int keepMotion);
        [DllImport(k_Dll)] static extern int HMS_SetInstanceTransforms(int handle, uint start, uint count, ref Matrix4x4 matrices, int frame, int teleport);
        [DllImport(k_Dll)] static extern int HMS_WriteInstances(int handle, uint start, uint count, ref Matrix4x4 cur, ref Matrix4x4 prev, uint total, uint positive);
        [DllImport(k_Dll)] static extern int HMS_SetInstanceTints(int handle, uint start, uint count, ref Vector4 rgba);
        [DllImport(k_Dll)] static extern int HMS_SetInstanceHidden(int handle, uint start, uint count, int hidden);
        [DllImport(k_Dll)] static extern long HMS_FlushInstances(int handle, int frame, ref Vector4 sphere, out MeshletInstanceBufferInfo info);
        [DllImport(k_Dll)] static extern int HMS_ReadInstances(int handle, uint slotStart, uint count, ref MeshletInstance output);
        [DllImport(k_Dll)] static extern void HMS_GetInstanceUploadStats(out ulong bytes, out ulong uploads);

        static int s_InstanceEventId;
        static CommandBuffer s_ReleaseCmd;
        static Matrix4x4 s_DummyMatrix;
        static Vector4 s_DummyVector;
        static MeshletInstance s_DummyInstance;

        static ref Matrix4x4 First(ReadOnlySpan<Matrix4x4> span) =>
            ref (span.Length > 0 ? ref MemoryMarshal.GetReference(span) : ref s_DummyMatrix);

        public static int instanceEventId => s_InstanceEventId;

        /// <summary>
        /// 플러그인 소유 인스턴스 버퍼 (GPU DEFAULT 버퍼 + 메인 스레드 미러). 0 = 실패. GPU 버퍼는 첫 업로드 때 렌더 스레드가 만든다.
        /// 매 프레임 바뀌는 데이터를 Unity GraphicsBuffer 재생성 없이 바뀐 범위만 올린다 (업로드 링 → CopyBufferRegion).
        /// </summary>
        public static int CreateInstanceBuffer(MeshletInstanceBufferMode mode) => s_Loaded ? HMS_CreateInstanceBuffer((int)mode) : 0;

        /// <summary>
        /// 해제: 미러를 지우고, GPU 버퍼는 렌더 스레드 순서로 보내는 Release 이벤트가 (그 전에 기록된 드로우가 다 쓴 뒤) 프레임 펜스 후 해제한다.
        /// </summary>
        public static void ReleaseInstanceBuffer(int handle)
        {
            if (!s_Loaded || handle <= 0)
                return;
            HMS_ReleaseInstanceBuffer(handle);
            s_ReleaseCmd ??= new CommandBuffer { name = "UnityMeshShader Release Instances" };
            s_ReleaseCmd.Clear();
            IssueInstanceEvent(s_ReleaseCmd, new MeshletInstanceEvent { op = MeshletInstanceEvent.k_OpRelease, handle = handle });
            Graphics.ExecuteCommandBuffer(s_ReleaseCmd);
            s_ReleaseCmd.Clear();
        }

        /// <summary>패스의 드로우 앞에: 이 번호까지의 대기 업로드를 GPU 버퍼에 복사 (같은 카메라의 다른 패스가 먼저 했으면 아무 일도 안 함).</summary>
        public static void IssueInstanceUpload(CommandBuffer cmd, int handle, ulong seq)
        {
            if (handle > 0 && seq > 0)
                IssueInstanceEvent(cmd, new MeshletInstanceEvent { op = MeshletInstanceEvent.k_OpUpload, handle = handle, seq = seq });
        }

        static void IssueInstanceEvent(CommandBuffer cmd, in MeshletInstanceEvent e) =>
            cmd.IssuePluginEventAndData(s_EventFunc, s_InstanceEventId, NativeEventRing.Write(e));

        /// <summary>Auto: 전체 설정 (사용자 인덱스 순 로컬 행렬). keepMotion 이고 수가 같으면 인스턴스별 모션 벡터. 반환 = 성공</summary>
        public static bool SetInstancesFull(int handle, ReadOnlySpan<Matrix4x4> matrices, int frame, bool keepMotion) =>
            s_Loaded && HMS_SetInstancesFull(handle, ref First(matrices), (uint)matrices.Length, frame, keepMotion ? 1 : 0) >= 0;

        /// <summary>Auto: 부분 갱신 [start, start + matrices.Length). teleport = 모션 없음 (이전 변환도 이 값).</summary>
        public static bool SetInstanceTransforms(int handle, int start, ReadOnlySpan<Matrix4x4> matrices, int frame, bool teleport) =>
            s_Loaded && start >= 0 && HMS_SetInstanceTransforms(handle, (uint)start, (uint)matrices.Length, ref First(matrices), frame, teleport ? 1 : 0) >= 0;

        /// <summary>Explicit: 슬롯 [start, start + cur.Length) 에 현재/이전 행렬. total = 전체 슬롯 수, positive = 앞쪽 행렬식 양수 슬롯 수.</summary>
        public static bool WriteInstances(int handle, int start, ReadOnlySpan<Matrix4x4> cur, ReadOnlySpan<Matrix4x4> prev, int total, int positive)
        {
            if (!s_Loaded || start < 0 || cur.Length != prev.Length)
                return false;
            return HMS_WriteInstances(handle, (uint)start, (uint)cur.Length, ref First(cur), ref First(prev), (uint)total, (uint)positive) >= 0;
        }

        /// <summary>틴트 (선형 RGBA). (1,1,1,1) = 틴트 없음.</summary>
        public static bool SetInstanceTints(int handle, int start, ReadOnlySpan<Vector4> rgba)
        {
            if (!s_Loaded || start < 0)
                return false;
            ref Vector4 first = ref (rgba.Length > 0 ? ref MemoryMarshal.GetReference(rgba) : ref s_DummyVector);
            return HMS_SetInstanceTints(handle, (uint)start, (uint)rgba.Length, ref first) >= 0;
        }

        public static bool SetInstanceHidden(int handle, int start, int count, bool hidden) =>
            s_Loaded && start >= 0 && count >= 0 && HMS_SetInstanceHidden(handle, (uint)start, (uint)count, hidden ? 1 : 0) >= 0;

        /// <summary>
        /// 카메라마다: 바뀐 범위를 대기 업로드로 넘기고 버퍼 정보(수 / 바운드 / 업로드 번호)를 돌려준다. sphere = 에셋 바운딩 구.
        /// 반환 = 업로드 번호 (0 = 아직 없음), -1 = 없는 핸들 (플러그인 장치가 다시 만들어짐 등 → 버퍼를 새로 만든다).
        /// </summary>
        public static long FlushInstances(int handle, int frame, Vector4 sphere, out MeshletInstanceBufferInfo info)
        {
            info = default;
            return s_Loaded ? HMS_FlushInstances(handle, frame, ref sphere, out info) : -1;
        }

        /// <summary>미러의 슬롯 [slotStart, slotStart + output.Length) 를 읽는다 (기즈모 / 테스트). 반환 = 읽은 수.</summary>
        public static int ReadInstances(int handle, int slotStart, Span<MeshletInstance> output)
        {
            if (!s_Loaded || slotStart < 0)
                return 0;
            ref MeshletInstance first = ref (output.Length > 0 ? ref MemoryMarshal.GetReference(output) : ref s_DummyInstance);
            return Math.Max(0, HMS_ReadInstances(handle, (uint)slotStart, (uint)output.Length, ref first));
        }

        /// <summary>진단: 렌더 스레드가 실제로 복사한 인스턴스 업로드 누적 (바이트, 횟수).</summary>
        public static (ulong bytes, ulong uploads) instanceUploadStats
        {
            get
            {
                if (!s_Loaded) return (0, 0);
                HMS_GetInstanceUploadStats(out ulong bytes, out ulong uploads);
                return (bytes, uploads);
            }
        }

        /// <summary>GPU 인스턴싱 Indirect (컬링 CS + ExecuteIndirect(DISPATCH_MESH)) 를 쓸 수 있는가.</summary>
        public static bool supportsIndirect => s_Loaded && HMS_SupportsIndirect() != 0;

        /// <summary>
        /// 인스턴스 컬링 버퍼 (플러그인 소유, 인스턴스 capacity 개). 0 = 실패. GPU 가 쓰는 버퍼라 Unity GraphicsBuffer 를
        /// 쓰지 않는다 (통계 버퍼와 같은 이유). 해제는 플러그인이 프레임 펜스가 지난 뒤에 실제로 한다.
        /// </summary>
        public static int CreateCullBuffer(int capacity) => s_Loaded && capacity > 0 ? HMS_CreateCullBuffer((uint)capacity) : 0;

        /// <summary>LOD 청크 작업 항목의 최대 개수 (DispatchMesh 그룹 한도 2^22).</summary>
        public const int k_MaxLodWork = 1 << 22;

        /// <summary>
        /// 컬링 버퍼 + M8-4 LOD 청크 작업 영역 (workCapacity 항목 × 8 B, 0 = 없음 → 청크 모드 안 씀). 2026-11-27.
        /// workCapacity = 인스턴스 수 × 서브메시 최대 청크 수 (≤ k_MaxLodWork).
        /// </summary>
        public static int CreateCullBuffer(int capacity, int workCapacity)
        {
            if (!s_Loaded || capacity <= 0)
                return 0;
            workCapacity = Mathf.Clamp(workCapacity, 0, k_MaxLodWork);
            try
            {
                return HMS_CreateCullBuffer2((uint)capacity, (uint)workCapacity);
            }
            catch (EntryPointNotFoundException)
            {
                return HMS_CreateCullBuffer((uint)capacity);
            }
        }

        public static void ReleaseCullBuffer(int handle)
        {
            if (s_Loaded && handle > 0) HMS_ReleaseCullBuffer(handle);
        }

        /// <summary>
        /// 플러그인 소유 통계 버퍼의 슬롯 할당 (0 = 실패/통계 없음). Unity GraphicsBuffer 를 쓰지 않는 이유:
        /// Unity 가 같은 커맨드 버퍼에서 그 버퍼를 함께 다루면(SetBufferData/AsyncReadback) 버퍼 생성 직후 첫 드로우에서
        /// 에디터가 크래시했다 (2026-11-25).
        /// </summary>
        public static int AllocStatsSlot() => s_Loaded ? HMS_AllocStatsSlot() : 0;

        public static void FreeStatsSlot(int slot)
        {
            if (s_Loaded && slot > 0) HMS_FreeStatsSlot(slot);
        }

        /// <summary>GPU 가 끝낸(프레임 펜스가 지난) 최신 통계 (uint[k_StatsCount] 이상). 아직 없으면 false.</summary>
        public static bool TryReadStats(int slot, uint[] values, out ulong fence)
        {
            fence = 0;
            // DLL 이 쓰는 개수보다 작은 배열이면 넘친다 → 거부
            return s_Loaded && slot > 0 && values != null && values.Length >= statsCount && HMS_ReadStats(slot, values, out fence) != 0;
        }

        [DllImport(k_Dll)] static extern int HMS_GetThreadStats(StringBuilder buffer, int size);
        [DllImport(k_Dll)] static extern void HMS_ResetThreadStats();

        /// <summary>진단: 플러그인 이벤트가 실행된 스레드, 동시 실행 수, 같은 커맨드 리스트 동시 사용 횟수.</summary>
        public static string ThreadStats
        {
            get
            {
                if (!s_Loaded) return "plugin not loaded";
                var sb = new StringBuilder(8 * 1024);
                HMS_GetThreadStats(sb, sb.Capacity);
                return sb.ToString();
            }
        }

        public static void ResetThreadStats()
        {
            if (s_Loaded) HMS_ResetThreadStats();
        }

        /// <summary>
        /// 진단 v2 (디버그 레이어 필요). mode: 1 = 저장 필터 출력, 2 = 빈 필터 push(전부 저장), 4 = pop,
        /// 8 = 저장 메시지 비우기, 16 = 메시지 ID 별 집계.
        /// </summary>
        public static string DebugInfoQueue2(int mode)
        {
            if (!s_Loaded)
                return "plugin not loaded";
            var sb = new StringBuilder(256 * 1024);
            HMS_DebugInfoQueue2(mode, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>
        /// 진단: D3D12 디버그 레이어 InfoQueue 상태 + 최근 메시지 (에디터를 -force-d3d12-debug 로 실행했을 때만).
        /// unmute = true 면 디버거 출력(OutputDebugString) 음소거를 해제한다.
        /// </summary>
        public static string DebugInfoQueue(bool unmute, int maxMessages = 40)
        {
            if (!s_Loaded)
                return "plugin not loaded";
            var sb = new StringBuilder(64 * 1024);
            int stored = HMS_DebugInfoQueue(unmute ? 1 : 0, maxMessages, sb, sb.Capacity);
            return $"stored={stored}\n{sb}";
        }

        static bool s_Loaded, s_LoadFailed;
        static string s_LoadError = string.Empty;
        static IntPtr s_EventFunc;
        static int s_EventId, s_MeshletEventId;

        public static string dllName => k_Dll;

        /// <summary>D3D12 + DLL 로드 + 메시 셰이더 Tier1 이상 + 구조체 레이아웃 일치일 때 true.</summary>
        public static bool TryInitialize(out string reason)
        {
            reason = string.Empty;
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D12)
            {
                reason = $"그래픽 API 가 D3D12 가 아님 ({SystemInfo.graphicsDeviceType})";
                return false;
            }
            if (s_LoadFailed)
            {
                reason = s_LoadError;
                return false;
            }
            if (!s_Loaded)
            {
                try
                {
                    s_EventFunc = HMS_GetRenderEventAndDataFunc();
                    s_EventId = HMS_GetDrawEventId();
                    s_MeshletEventId = HMS_GetMeshletEventId();
                    string mismatch = CheckSize("DrawParams", HMS_GetDrawParamsSize(), Marshal.SizeOf<MeshShaderDrawParams>())
                                      ?? CheckSize("MeshletDrawParams", HMS_GetMeshletDrawParamsSize(), Marshal.SizeOf<MeshletDrawParams>());
                    if (mismatch != null)
                    {
                        s_LoadFailed = true;
                        s_LoadError = reason = mismatch;
                        return false;
                    }
                    // 통계 슬롯 export 확인: 구조체 크기가 같아도 예전 DLL 은 통계를 Unity 버퍼로 다룬다 (첫 드로우 크래시 원인).
                    // 에디터가 예전 DLL 을 잠근 채 C# 만 새로 컴파일된 경우 → 그리지 않고 재시작 안내.
                    try
                    {
                        HMS_FreeStatsSlot(0); // 슬롯 0 = 더미, 아무 일도 안 함
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_LoadFailed = true;
                        s_LoadError = reason = $"{k_Dll} 이 예전 버전 (통계 슬롯 API 없음) — 에디터를 닫고 플러그인을 다시 빌드한 뒤 재시작하세요";
                        return false;
                    }
                    // 동적 인스턴스 버퍼 export 확인 (인스턴싱 / 배칭이 플러그인 버퍼만 쓴다, 2026-11-26 7번)
                    try
                    {
                        s_InstanceEventId = HMS_GetInstanceEventId();
                    }
                    catch (EntryPointNotFoundException)
                    {
                        s_LoadFailed = true;
                        s_LoadError = reason = $"{k_Dll} 이 예전 버전 (동적 인스턴스 버퍼 API 없음) — 플러그인을 다시 빌드하세요";
                        return false;
                    }
                    s_Loaded = true;
                }
                catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
                {
                    s_LoadFailed = true;
                    s_LoadError = reason = $"{k_Dll}: {e.Message}";
                    return false;
                }
            }
            if (HMS_IsReady() == 0)
            {
                reason = $"플러그인 준비 안 됨: {Info} / {LastError}";
                return false;
            }
            return true;
        }

        static string CheckSize(string name, int native, int managed) =>
            native == managed ? null : $"{name} 크기 불일치 (native {native}, C# {managed}) — DLL 과 C# 버전이 다름";

        public static IntPtr eventFunc => s_EventFunc;
        public static int eventId => s_EventId;
        public static int meshletEventId => s_MeshletEventId;
        public static bool isLoaded => s_Loaded;
        public static int meshShaderTier => s_Loaded ? HMS_GetMeshShaderTier() : -1;
        public static ulong drawCount => s_Loaded ? HMS_GetDrawCount() : 0;
        public static ulong meshletDrawCount => s_Loaded ? HMS_GetMeshletDrawCount() : 0;
        public static ulong failCount => s_Loaded ? HMS_GetFailCount() : 0;

        public static string Info
        {
            get
            {
                if (!s_Loaded && s_LoadFailed) return s_LoadError;
                var sb = new StringBuilder(512);
                HMS_GetInfo(sb, sb.Capacity);
                return sb.ToString();
            }
        }

        public static string LastError
        {
            get
            {
                if (!s_Loaded) return s_LoadError;
                var sb = new StringBuilder(512);
                HMS_GetLastError(sb, sb.Capacity);
                return sb.ToString();
            }
        }
    }
}
