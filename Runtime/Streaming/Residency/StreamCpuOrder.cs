// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed class StreamCpuOrder : IDisposable
    {
        internal readonly struct Slice
        {
            internal readonly NativeArray<float3> Centers;
            internal readonly int Start;
            internal readonly int Count;
            internal readonly uint PhysicalStart;

            internal Slice(NativeArray<float3> centers, int start, int count, uint physicalStart)
            {
                if (start < 0 || count <= 0 || (long)start + count > centers.Length ||
                    (ulong)physicalStart + (uint)count - 1 > uint.MaxValue)
                    throw new ArgumentException("Invalid stream sort slice.");
                Centers = centers;
                Start = start;
                Count = count;
                PhysicalStart = physicalStart;
            }
        }

        readonly Vector3[] m_compactCenters;
        readonly uint[] m_physicalIds;
        readonly GsplatCpuHybridSort m_sort;
        NativeArray<uint> m_order;

        internal static long WorkspaceBytes(int capacity) => checked(32L * capacity + 4L * GsplatCpuHybridSort.BucketCount);

        internal StreamCpuOrder(int capacity)
        {
            m_compactCenters = new Vector3[capacity];
            m_physicalIds = new uint[capacity];
            m_sort = new GsplatCpuHybridSort(m_compactCenters, capacity);
            m_order = new NativeArray<uint>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
        }

        // Slices arrive in logical point order, independent of pool allocation and worker completion order.
        internal int Sort(IReadOnlyList<Slice> slices, Matrix4x4 localToView, CancellationToken ct)
        {
            int count = 0;
            for (int s = 0; s < slices.Count; ++s)
            {
                var slice = slices[s];
                ct.ThrowIfCancellationRequested();
                if (slice.Count > m_compactCenters.Length - count)
                    throw new InvalidOperationException("Stream cut exceeds the sort capacity.");

                for (int i = 0; i < slice.Count; ++i, ++count)
                {
                    float3 point = slice.Centers[slice.Start + i];
                    m_compactCenters[count] = new Vector3(point.x, point.y, point.z);
                    m_physicalIds[count] = slice.PhysicalStart + (uint)i;
                }
            }

            // Zero puts all depth keys into the exact, stable radix suffix of the shared sorter.
            m_sort.Sort(null, count, 0, localToView, ct);
            for (int i = 0; i < count; ++i)
                m_order[i] = m_physicalIds[m_sort.Result[i]];
            return count;
        }

        internal NativeArray<uint> Order(int count) => m_order.GetSubArray(0, count);

        public void Dispose()
        {
            if (m_order.IsCreated)
                m_order.Dispose();
        }
    }
}
