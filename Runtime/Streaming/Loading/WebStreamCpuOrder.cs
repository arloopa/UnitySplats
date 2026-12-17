// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;

namespace Gsplat.Streaming
{
    /// <summary>Stable integer-key radix order progressed explicitly by the Web player's Unity loop.</summary>
    internal sealed class WebStreamCpuOrder : IDisposable
    {
        enum Stage { Gather, Count, Scatter, Output }

        uint[] m_keys, m_nextKeys, m_ids, m_nextIds;
        readonly int[] m_counts = new int[256];
        NativeArray<uint> m_order;
        IReadOnlyList<StreamCpuOrder.Slice> m_slices;
        Matrix4x4 m_view;
        CancellationToken m_cancel;
        TaskCompletionSource<int> m_pending;
        Stage m_stage;
        StreamCpuOrder.Slice m_currentSlice;
        int m_cursor, m_count, m_slice, m_inSlice, m_shift;

        // Four managed uint arrays, one native uint output and the single 256-entry histogram.
        internal static long WorkspaceBytes(int capacity) => checked(20L * capacity + 4L * 256);

        internal WebStreamCpuOrder(int capacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            m_keys = new uint[capacity];
            m_nextKeys = new uint[capacity];
            m_ids = new uint[capacity];
            m_nextIds = new uint[capacity];
            m_order = new NativeArray<uint>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        internal Task<int> Begin(IReadOnlyList<StreamCpuOrder.Slice> slices, Matrix4x4 localToView, CancellationToken cancel)
        {
            if (m_pending != null)
                throw new InvalidOperationException("The Web CPU order workspace is already borrowed.");
            long total = 0;
            for (int i = 0; i < slices.Count; ++i)
                total = checked(total + slices[i].Count);
            if (total > m_keys.Length)
                throw new InvalidOperationException("The Web cut exceeds the sort capacity.");
            if (cancel.IsCancellationRequested)
                return Task.FromCanceled<int>(cancel);
            if (total == 0)
                return Task.FromResult(0);
            m_cancel = cancel;
            m_slices = slices;
            m_view = localToView;
            m_count = (int)total;
            m_cursor = m_slice = m_inSlice = m_shift = 0;
            m_stage = Stage.Gather;
            // This task is only a completion signal polled on the Unity thread; no async thread dispatch.
            m_pending = new TaskCompletionSource<int>();
            return m_pending.Task;
        }

        internal void Advance(int maximumOperations)
        {
            if (m_pending == null)
                return;
            if (m_cancel.IsCancellationRequested)
            {
                var canceled = Complete();
                canceled.TrySetCanceled(m_cancel);
                return;
            }

            // A browser may not have threads. Bound the point work done per PlayerLoop tick instead of
            // blocking until the whole buffer is ordered. All four passes count/scatter forward to
            // preserve source order for exactly equal depth keys, like the threaded exact radix path.
            int remaining = Math.Max(0, maximumOperations);
            while (remaining-- > 0 && m_pending != null)
            {
                switch (m_stage)
                {
                    case Stage.Gather:
                    {
                        if (m_inSlice == 0) m_currentSlice = m_slices[m_slice];
                        var slice = m_currentSlice;
                        var p = slice.Centers[slice.Start + m_inSlice];
                        m_keys[m_cursor] = GsplatCpuDepth.ViewDepthKey(new Vector3(p.x, p.y, p.z), m_view);
                        m_ids[m_cursor] = slice.PhysicalStart + (uint)m_inSlice;
                        if (++m_inSlice == slice.Count)
                        {
                            ++m_slice;
                            m_inSlice = 0;
                        }
                        if (++m_cursor == m_count)
                            StartHistogram();
                        break;
                    }
                    case Stage.Count:
                        ++m_counts[(m_keys[m_cursor] >> m_shift) & 255u];
                        if (++m_cursor == m_count)
                        {
                            int sum = 0;
                            for (int i = 0; i < m_counts.Length; ++i)
                            {
                                int prefix = sum;
                                sum += m_counts[i];
                                m_counts[i] = prefix;
                            }
                            m_cursor = 0;
                            m_stage = Stage.Scatter;
                        }
                        break;
                    case Stage.Scatter:
                    {
                        uint key = m_keys[m_cursor];
                        int at = m_counts[(key >> m_shift) & 255u]++;
                        m_nextKeys[at] = key;
                        m_nextIds[at] = m_ids[m_cursor];
                        if (++m_cursor == m_count)
                        {
                            (m_keys, m_nextKeys) = (m_nextKeys, m_keys);
                            (m_ids, m_nextIds) = (m_nextIds, m_ids);
                            m_shift += 8;
                            if (m_shift == 32)
                            {
                                m_cursor = 0;
                                m_stage = Stage.Output;
                            }
                            else
                                StartHistogram();
                        }
                        break;
                    }
                    case Stage.Output:
                        m_order[m_cursor] = m_ids[m_cursor];
                        if (++m_cursor == m_count)
                        {
                            int count = m_count;
                            Complete().TrySetResult(count);
                        }
                        break;
                }
            }
        }

        internal NativeArray<uint> Order(int count) => m_order.GetSubArray(0, count);

        TaskCompletionSource<int> Complete()
        {
            var completed = m_pending;
            m_pending = null;
            m_currentSlice = default;
            m_slices = null;
            return completed;
        }

        void StartHistogram()
        {
            Array.Clear(m_counts, 0, m_counts.Length);
            m_cursor = 0;
            m_stage = Stage.Count;
        }

        public void Dispose()
        {
            if (m_pending != null)
                Complete().TrySetCanceled();
            if (m_order.IsCreated)
                m_order.Dispose();
        }
    }
}
