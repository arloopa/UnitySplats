// SPDX-License-Identifier: MIT

using System;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;
#endif

namespace Gsplat.Streaming
{
    /// <summary>Exact CPU order submitted to the optional page-lifetime native Web worker pool.</summary>
    internal sealed class WebNativeStreamOrder
#if UNITY_WEBGL && !UNITY_EDITOR
        : IDisposable
#endif
    {
        const int SpanBytes = 16;

        // A member of N positive points touches at most 2+floor(N/P) spans after splitting at page
        // boundaries. There is at most one member per required leaf; every span has at least one point.
        internal static int SpanCapacity(int points, int pageSize, int requiredLeaves)
        {
            if (points <= 0 || pageSize <= 0 || requiredLeaves <= 0)
                throw new ArgumentOutOfRangeException(nameof(points), "A native stream workspace needs positive points, page size and required coverage.");
            return checked((int)Math.Min(points, 2L * requiredLeaves + points / pageSize));
        }

        // Exact context size comes from the compiled C ABI, including fixed histograms, not a
        // desktop pointer width guess. Native owns two keys and two ID runs; no managed C-size
        // output, flat center mirror, or cooperative workspace lives alongside these allocations.
        internal static long WorkspaceBytes(int points, int pageSize, int requiredLeaves, int nativeContextBytes)
        {
            if (nativeContextBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(nativeContextBytes));
            return checked((long)nativeContextBytes + 16L * points +
                SpanBytes * (long)SpanCapacity(points, pageSize, requiredLeaves));
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        const int StreamApiVersion = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct PagedSpan
        {
            internal IntPtr Centers;
            internal uint PhysicalStart, Count, End;
        }

        [DllImport("__Internal")] static extern int GsplatWebStreamSort_ApiVersion();
        [DllImport("__Internal")] static extern int GsplatWebStreamSort_ContextBytes();
        [DllImport("__Internal")] static extern int GsplatWebStreamSort_SpanBytes();
        [DllImport("__Internal")] static extern IntPtr GsplatWebSort_Create(uint capacity);
        [DllImport("__Internal")] static extern GsplatWebNativeSort.SortStatus GsplatWebSort_Status(IntPtr context);
        [DllImport("__Internal")] static extern IntPtr GsplatWebSort_Output(IntPtr context);
        [DllImport("__Internal")] static extern int GsplatWebStreamSort_TryStart(IntPtr context, IntPtr spans,
            uint spanCount, uint count, float m20, float m21, float m22, float m23);
        [DllImport("__Internal")] static extern void GsplatWebStreamSort_Cancel(IntPtr context);
        [DllImport("__Internal")] static extern int GsplatWebStreamSort_TryDestroy(IntPtr context);

        static bool CapabilityFailure(Exception ex) => ex is DllNotFoundException or EntryPointNotFoundException or
            NotSupportedException or OutOfMemoryException or OverflowException;

        internal static bool TryResolve(out int workers, out int contextBytes, out string reason)
        {
            workers = contextBytes = 0;
            reason = null;
            if (!GsplatWebNativeSort.Requested)
            {
                reason = "Enable Native Web Sort is off for this WebGPU session.";
                return false;
            }
            try
            {
                if (GsplatWebStreamSort_ApiVersion() != StreamApiVersion)
                    throw new NotSupportedException("Native streamed sort ABI mismatch.");
                int context = GsplatWebStreamSort_ContextBytes();
                if (context == 0)
                {
                    reason = "This Web Player was built without native C/C++ workers.";
                    return false;
                }
                if (context < 0 || GsplatWebStreamSort_SpanBytes() != SpanBytes ||
                    UnsafeUtility.SizeOf<PagedSpan>() != SpanBytes || UnsafeUtility.SizeOf<float3>() != 12)
                    throw new NotSupportedException("Native streamed span/center layout does not match the Web Player.");
                workers = GsplatWebNativeSort.EnsureWorkers(out reason);
                if (workers == 0)
                    return false;
                contextBytes = context;
                return true;
            }
            catch (Exception ex) when (CapabilityFailure(ex))
            {
                reason = ex.Message;
                return false;
            }
        }

        internal static bool TryCreate(int points, int pageSize, int requiredLeaves,
            out WebNativeStreamOrder order, out string reason)
        {
            order = null;
            reason = null;
            try
            {
                order = new WebNativeStreamOrder(points, SpanCapacity(points, pageSize, requiredLeaves));
                return true;
            }
            catch (Exception ex) when (CapabilityFailure(ex))
            {
                reason = ex.Message;
                return false;
            }
        }

        IntPtr m_context;
        readonly int m_capacity;
        NativeArray<PagedSpan> m_spans;
#if ENABLE_UNITY_COLLECTIONS_CHECKS
        AtomicSafetyHandle m_orderSafety;
        bool m_orderSafetyCreated;
#endif
        int m_spanCount, m_count, m_orderCount;
        bool m_enqueued;
        Matrix4x4 m_depth;
        CancellationToken m_cancel;
        TaskCompletionSource<int> m_pending;
        Task<int> m_completed;

        WebNativeStreamOrder(int capacity, int spanCapacity)
        {
            m_capacity = capacity;
            try
            {
                m_spans = new NativeArray<PagedSpan>(spanCapacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_context = GsplatWebSort_Create((uint)capacity);
                if (m_context == IntPtr.Zero)
                    throw new OutOfMemoryException("The charged native streamed order workspace could not be allocated.");
#if ENABLE_UNITY_COLLECTIONS_CHECKS
                m_orderSafety = AtomicSafetyHandle.Create();
                m_orderSafetyCreated = true;
#endif
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void ResetInputs()
        {
            if (m_pending != null || m_context == IntPtr.Zero)
                throw new InvalidOperationException("Cannot rewrite streamed descriptors while native work owns them.");
            m_completed = null;
            m_spanCount = m_count = m_orderCount = 0;
        }

        internal unsafe void AddSpan(NativeArray<float3> centers, int start, int count, uint physicalStart)
        {
            if (m_pending != null || m_completed != null || !centers.IsCreated || start < 0 || count <= 0 || count > centers.Length - start ||
                m_spanCount >= m_spans.Length || count > m_capacity - m_count ||
                physicalStart > uint.MaxValue - ((uint)count - 1))
                throw new InvalidOperationException("A streamed native span exceeds its borrowed page or charged layout.");

            // Resident centers are already native, stable allocations. Their existing SortWork key
            // borrow must remain held until the worker publishes a terminal state; do not copy them.
            var first = (float3*)centers.GetUnsafeReadOnlyPtr() + start;
            m_count += count;
            m_spans[m_spanCount++] = new PagedSpan
            {
                Centers = (IntPtr)first, PhysicalStart = physicalStart, Count = (uint)count, End = (uint)m_count
            };
        }

        internal Task<int> Begin(Matrix4x4 localToView, CancellationToken cancel)
        {
            if (m_pending != null || m_completed != null || m_context == IntPtr.Zero || m_count == 0)
                throw new InvalidOperationException("Native streamed order requires a prepared nonempty cut and an idle workspace.");
            if (cancel.IsCancellationRequested)
                return Task.FromCanceled<int>(cancel);
            m_cancel = cancel;
            m_depth = localToView;
            // Unity polls this signal; it never dispatches a managed Web background task.
            m_pending = new TaskCompletionSource<int>();
            var completion = m_pending.Task;
            Advance();
            return completion;
        }

        internal unsafe void Advance()
        {
            if (m_pending == null)
                return;
            if (m_cancel.IsCancellationRequested)
            {
                if (!m_enqueued)
                {
                    Complete().TrySetCanceled(m_cancel);
                    return;
                }
                // Cancellation is only a request while particles are still being read. Complete the
                // task only after the native queue or last worker acknowledges it, never at the signal.
                GsplatWebStreamSort_Cancel(m_context);
            }
            else if (!m_enqueued)
            {
                int result = GsplatWebStreamSort_TryStart(m_context, (IntPtr)m_spans.GetUnsafeReadOnlyPtr(),
                    (uint)m_spanCount, (uint)m_count, m_depth.m20, m_depth.m21, m_depth.m22, m_depth.m23);
                if (result == 0)
                    return; // Busy shared queue lock: retry the same descriptors next tick, not a second job.
                if (result != 1)
                {
                    Complete().TrySetException(new InvalidOperationException("Native streamed order rejected its span layout."));
                    return;
                }
                m_enqueued = true;
            }

            var status = GsplatWebSort_Status(m_context);
            switch (status)
            {
                case GsplatWebNativeSort.SortStatus.Queued:
                case GsplatWebNativeSort.SortStatus.Running:
                    return;
                case GsplatWebNativeSort.SortStatus.Complete:
                    if (!m_cancel.IsCancellationRequested)
                    {
                        m_completed = m_pending.Task;
                        m_orderCount = m_count;
                        Complete().TrySetResult(m_count);
                        return;
                    }
                    break;
                case GsplatWebNativeSort.SortStatus.Cancelled:
                    break;
                default:
                    Complete().TrySetException(new InvalidOperationException($"Native streamed order finished with {status}."));
                    return;
            }

            var completion = Complete();
            if (m_cancel.IsCancellationRequested)
                completion.TrySetCanceled(m_cancel);
            else
                completion.TrySetException(new InvalidOperationException("Native streamed order was canceled without a session request."));
        }

        TaskCompletionSource<int> Complete()
        {
            var result = m_pending;
            m_pending = null;
            m_enqueued = false;
            return result;
        }

        // A matching length is not a completion credential. Bind the immutable span table
        // and native output to the same successful task, even across order-ring retries.
        internal bool OwnsResult(Task<int> job, int count) =>
            m_context != IntPtr.Zero && job != null && ReferenceEquals(job, m_completed) &&
            job.Status == TaskStatus.RanToCompletion && !m_cancel.IsCancellationRequested &&
            count > 0 && count == m_orderCount && count == job.Result;

        internal int SpanCount => m_spanCount;

        internal (uint Start, uint Count, uint End) Range(int index)
        {
            var span = m_spans[index];
            return (span.PhysicalStart, span.Count, span.End);
        }

        internal unsafe NativeArray<uint> Order(int count)
        {
            if (m_pending != null || count <= 0 || count != m_orderCount || m_context == IntPtr.Zero)
                throw new InvalidOperationException("There is no complete native streamed order to publish.");
            IntPtr output = GsplatWebSort_Output(m_context);
            if (output == IntPtr.Zero)
                throw new InvalidOperationException("The native streamed order output is unavailable.");
            // Not an owning allocation. The only consumer copies it into the retired order ring via
            // SetData. A ring wait holds the same finished job, so another sort cannot overwrite it.
            var order = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<uint>((void*)output, count, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref order, m_orderSafety);
#endif
            return order;
        }

        public void Dispose()
        {
            if (m_pending != null || (m_context != IntPtr.Zero && GsplatWebStreamSort_TryDestroy(m_context) == 0))
                throw new InvalidOperationException("Poll the native streamed worker to completion before disposing its borrow.");
            m_context = IntPtr.Zero;
            m_completed = null;
            if (m_spans.IsCreated)
                m_spans.Dispose();
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            if (m_orderSafetyCreated)
            {
                AtomicSafetyHandle.Release(m_orderSafety);
                m_orderSafetyCreated = false;
            }
#endif
        }
#endif
    }
}
