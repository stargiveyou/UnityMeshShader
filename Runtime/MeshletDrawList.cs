// 드로우 목록과 이벤트 묶음 (2026-12-25): 패스의 드로우 값을 이벤트 링의 칸에 바로 만들고, 플러그인 이벤트 하나로 넘긴다
//
// MeshletDrawParams 는 1,160 바이트다. 예전에는 관리 배열에 만든 뒤 (List → ToArray) 렌더 함수가 드로우마다 링 칸에 다시 옮기고 이벤트를 하나씩 넣었다
// → 드로우 2,000 개면 카메라마다 13 MB 의 GC 할당과 이벤트 2,000 개. 지금은 기록할 때 링 칸에 바로 쓰고, 렌더 함수는 대상 버퍼 같은 포인터만 채운다.
// 링 칸은 이 카메라의 이벤트가 실행된 뒤에만 다시 쓰이므로 (NativeEventRing) 기록할 때 잡아도 된다.
// 메인 스레드에서만 쓴다.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine.Rendering;

namespace HuskyLibs.Rendering.MeshShader
{
    /// <summary>
    /// 드로우 값들의 목록. 값은 비관리 메모리에 있고 참조로 고친다. 링 목록 (Rent) 은 그대로 플러그인에 넘기고, 작업용 목록 (scratch) 은 복사해 쓸
    /// 템플릿을 담는다 (자기 메모리를 계속 다시 쓴다).
    /// </summary>
    internal sealed unsafe class MeshletDrawList
    {
        const int k_ScratchChunk = 32;

        readonly bool m_Scratch;
        IntPtr[] m_Draws = new IntPtr[16];
        int m_Allocated; // 작업용: m_Draws 앞부분에 잡아 둔 칸 수

        public MeshletDrawList(bool scratch) { m_Scratch = scratch; }

        public int Count { get; private set; }

        public ref MeshletDrawParams this[int i] => ref *(MeshletDrawParams*)m_Draws[i];

        /// <summary>플러그인에 넘기는 포인터.</summary>
        public IntPtr Pointer(int i) => m_Draws[i];

        public void Clear() => Count = 0;

        /// <summary>새 드로우 (내용은 정해지지 않음 — 부르는 쪽이 전부 채운다).</summary>
        public ref MeshletDrawParams Add()
        {
            if (Count == m_Draws.Length)
                Array.Resize(ref m_Draws, 2 * m_Draws.Length);
            if (!m_Scratch)
                m_Draws[Count] = NativeEventRing.Allocate();
            else if (Count == m_Allocated)
                GrowScratch();
            return ref *(MeshletDrawParams*)m_Draws[Count++];
        }

        public ref MeshletDrawParams Add(in MeshletDrawParams source)
        {
            ref MeshletDrawParams p = ref Add();
            p = source;
            return ref p;
        }

        void GrowScratch()
        {
            // 해제하지 않는다 (도메인 리로드 때의 누수는 NativeEventRing 과 같이 의도한 것)
            IntPtr memory = Marshal.AllocHGlobal(k_ScratchChunk * sizeof(MeshletDrawParams));
            if (m_Draws.Length < m_Allocated + k_ScratchChunk)
                Array.Resize(ref m_Draws, m_Allocated + k_ScratchChunk);
            for (int i = 0; i < k_ScratchChunk; i++)
                m_Draws[m_Allocated++] = memory + i * sizeof(MeshletDrawParams);
        }

        // ---- 카메라마다 돌려 쓰는 링 목록 ----
        static readonly List<MeshletDrawList> s_Rented = new List<MeshletDrawList>();
        static int s_RentCount;

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera): 앞 카메라의 렌더 함수는 모두 끝났으므로 목록을 다시 쓴다.</summary>
        internal static void BeginCamera() => s_RentCount = 0;

        /// <summary>이 카메라를 다 그릴 때까지 쓸 빈 링 목록.</summary>
        internal static MeshletDrawList Rent()
        {
            if (s_RentCount == s_Rented.Count)
                s_Rented.Add(new MeshletDrawList(false));
            MeshletDrawList list = s_Rented[s_RentCount++];
            list.Clear();
            return list;
        }
    }

    /// <summary>
    /// 플러그인 이벤트 하나로 넘기는 일의 묶음 (네이티브 EventBlock 의 연결 리스트, 블록 하나 = 링 칸 하나): 인스턴스 업로드 / 모아서 준비 / 그리기를 넣은 순서대로
    /// 실행한다. 렌더 함수 안에서 Add 한 뒤 Issue 한 번. 이벤트가 적을수록 Unity 가 이벤트마다 하는 상태 정리와 플러그인의 상태 요청이 준다.
    /// </summary>
    internal unsafe struct MeshletEventList
    {
        /// <summary>네이티브 EventBlock 의 머리 (뒤에 8 바이트 항목이 이어진다).</summary>
        struct Block
        {
            public IntPtr next;
            public uint count;
            public uint kind;
        }

        const uint k_Draw = 0, k_Prepare = 1, k_Upload = 2; // UnityMeshShader.cpp EventBlockKind. 항목: 드로우 포인터 / 드로우 포인터 / (핸들, 업로드 번호) 쌍
        const int k_MaxItems = (NativeEventRing.k_SlotSize - 16) / 8;

        IntPtr m_First;
        Block* m_Last;

        ulong* Reserve(uint kind, uint items)
        {
            if (m_Last == null || m_Last->kind != kind || m_Last->count + items > k_MaxItems)
            {
                IntPtr slot = NativeEventRing.Allocate();
                Block* block = (Block*)slot;
                *block = new Block { kind = kind };
                if (m_Last != null)
                    m_Last->next = slot;
                else
                    m_First = slot;
                m_Last = block;
            }
            ulong* item = (ulong*)(m_Last + 1) + m_Last->count;
            m_Last->count += items;
            return item;
        }

        public void AddDraws(MeshletDrawList draws)
        {
            for (int i = 0; i < draws.Count; i++)
                *Reserve(k_Draw, 1) = (ulong)draws.Pointer(i).ToInt64();
        }

        public void AddPrepare(IntPtr draw) => *Reserve(k_Prepare, 1) = (ulong)draw.ToInt64();

        public void AddUpload(int handle, ulong seq)
        {
            ulong* item = Reserve(k_Upload, 2);
            item[0] = (uint)handle;
            item[1] = seq;
        }

        public void Issue(CommandBuffer cmd)
        {
            if (m_Last == null)
                return;
            cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.listEventId, m_First);
            this = default; // 넘긴 블록은 더 고치지 않는다
        }
    }

    /// <summary>렌더 함수에서 드로우를 플러그인에 넘기는 방법.</summary>
    public static class MeshletEvents
    {
        /// <summary>전역 스위치 (기본 켬): 패스의 드로우를 이벤트 하나로 넘긴다. 끄면 드로우마다 이벤트 하나 (비교 / 진단용, 예전 DLL 은 늘 이렇게).</summary>
        public static bool lists = true;

        internal static bool useLists => lists && MeshShaderNative.supportsEventLists;

        // 이번 카메라에서 이미 넣은 업로드 (핸들 → 번호). 같은 버퍼를 그리는 뒤 패스는 다시 넣지 않는다
        static readonly Dictionary<int, ulong> s_Uploaded = new Dictionary<int, ulong>();

        /// <summary>카메라 시작 (MeshletBatcher.OnBeginCamera).</summary>
        internal static void BeginCamera() => s_Uploaded.Clear();

        /// <summary>드로우 앞의 인스턴스 업로드. 묶음을 쓰면 list 에 더하고, 아니면 바로 이벤트를 넣는다.</summary>
        internal static void Upload(CommandBuffer cmd, ref MeshletEventList list, in MeshletRenderer.InstanceUpload upload)
        {
            if (upload.handle <= 0 || upload.seq == 0 || (s_Uploaded.TryGetValue(upload.handle, out ulong seq) && seq >= upload.seq))
                return;
            s_Uploaded[upload.handle] = upload.seq;
            if (useLists)
                list.AddUpload(upload.handle, upload.seq);
            else
                MeshShaderNative.IssueInstanceUpload(cmd, upload.handle, upload.seq);
        }

        /// <summary>목록의 드로우를 차례로 그린다 (값은 모두 채워져 있다).</summary>
        internal static void Draw(CommandBuffer cmd, ref MeshletEventList list, MeshletDrawList draws)
        {
            if (useLists)
            {
                list.AddDraws(draws);
                return;
            }
            for (int i = 0; i < draws.Count; i++)
                cmd.IssuePluginEventAndData(MeshShaderNative.eventFunc, MeshShaderNative.meshletEventId, draws.Pointer(i));
        }
    }
}
