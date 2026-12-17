// SPDX-License-Identifier: MIT

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace Gsplat
{
    // A source span is logical, but the output payload is an absolute page-pool element ID.
    // The explicit fourth word keeps the C# and HLSL StructuredBuffer stride identical.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct GsplatStreamGpuSpan
    {
        internal readonly uint Destination, PhysicalStart, Count, Padding;

        internal GsplatStreamGpuSpan(int destination, uint physicalStart, int count)
        {
            Destination = checked((uint)destination);
            PhysicalStart = physicalStart;
            Count = checked((uint)count);
            Padding = 0;
        }
    }

    /// <summary>Uses the ordinary wave radix on one stream's committed physical IDs, without a CPU readback.</summary>
    internal sealed class GsplatStreamGpuOrder : IDisposable
    {
        internal const int OrderCaches = 2; // Primary Game and last auxiliary view; both hold C physical IDs.
        internal const int DescriptorBatch = 256;
        internal const int DescriptorStride = 16;

        static readonly int SpanBuffer = Shader.PropertyToID("_StreamOrderSpans");
        static readonly int Centers = Shader.PropertyToID("_StreamOrderCenters");
        static readonly int Keys = Shader.PropertyToID("_StreamOrderKeys");
        static readonly int Payload = Shader.PropertyToID("_StreamOrderPayload");
        static readonly int DepthAxis = Shader.PropertyToID("_StreamOrderDepthAxis");

        readonly GsplatSortPass m_radix;
        readonly ComputeShader m_seed;
        readonly int m_kernel;
        readonly int m_capacity;
        readonly GraphicsBuffer[] m_orders = new GraphicsBuffer[OrderCaches];
        readonly Cache[] m_caches = new Cache[OrderCaches];
        GraphicsBuffer m_spans, m_keys;
        GsplatSortPass.SupportResources m_scratch;

        struct Cache
        {
            internal long WriteVersion, Cut;
            internal Vector3 Axis;
            internal bool Valid;
            internal long Sorts, Hits;
        }

        internal readonly struct WriteTicket
        {
            internal readonly long Version, Cut;
            internal readonly Vector3 Axis;
            internal readonly bool Dispatched;

            internal WriteTicket(long version, long cut, Vector3 axis, bool dispatched)
            {
                Version = version; Cut = cut; Axis = axis; Dispatched = dispatched;
            }
        }

        internal static bool TryResolve(out GsplatSortPass radix, out ComputeShader seed, out string reason)
        {
            // Instance initializes the same serialized stock compute shader and capability probe that the
            // ordinary sorter uses. Unity Editor is not a backend: inspect the actual selected device.
            _ = GsplatSettings.Instance;
            radix = GsplatSorter.Instance.StreamWaveSortPass;
            seed = null;
            if (radix == null)
            {
                reason = $"The ordinary wave radix is not available on {SystemInfo.graphicsDeviceType}.";
                return false;
            }
            seed = Resources.Load<ComputeShader>("GsplatStreamOrder");
            if (!seed || !seed.HasKernel("SeedStreamOrder") || !seed.IsSupported(seed.FindKernel("SeedStreamOrder")))
            {
                reason = "The stream seed compute kernel is unavailable on this graphics backend.";
                return false;
            }
            reason = null;
            return true;
        }

        internal static long WorkspaceBytes(int count) =>
            checked(4L * count + GsplatSortPass.SupportResources.WorkspaceBytes((uint)count) +
                DescriptorBatch * DescriptorStride);

        internal static long OutputBytes(int count) => checked(4L * OrderCaches * count);

        // A member crosses at most one additional boundary beyond its length/P. Published cuts do not
        // overlap source intervals and have at most one member per required leaf. Budget the immutable
        // descriptors of the live cut, its bounded retired cuts and one candidate, plus the upload packet.
        internal static long CpuDescriptorsBytes(int points, int pageSize, int leaves, int retainedCuts)
        {
            long spans = Math.Min(points, 2L * leaves + points / pageSize);
            return checked((retainedCuts + 1L) * DescriptorStride * spans + DescriptorBatch * DescriptorStride);
        }

        internal GsplatStreamGpuOrder(GsplatSortPass radix, ComputeShader seed, int count)
        {
            m_radix = radix;
            m_seed = seed;
            m_kernel = seed.FindKernel("SeedStreamOrder");
            m_capacity = count;
            ScratchBytes = WorkspaceBytes(count);
            try
            {
                for (int i = 0; i < m_orders.Length; ++i)
                    m_orders[i] = GsplatStreamRendererImpl.NewOrderBuffer(count, $"Gsplat Stream GPU Order {i}");
                m_keys = GsplatStreamRendererImpl.NewBuffer(count, 4, "Gsplat Stream GPU Keys");
                m_spans = GsplatStreamRendererImpl.NewBuffer(DescriptorBatch, DescriptorStride, "Gsplat Stream GPU Spans");
                m_scratch = GsplatSortPass.SupportResources.Load((uint)count);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal long ScratchBytes { get; }

        internal GraphicsBuffer Output(int view) => m_orders[view];

        internal GraphicsBuffer KeysBuffer => m_keys;
        internal GraphicsBuffer SpanBufferHandle => m_spans;
        internal GsplatSortPass.SupportResources Scratch => m_scratch;

        internal (long Sorts, long Hits, long Cut, Vector3 Axis) Counters(int view)
        {
            var c = m_caches[view];
            return (c.Sorts, c.Hits, c.Valid ? c.Cut : 0, c.Axis);
        }

        internal WriteTicket Record(CommandBuffer cmd, GraphicsBuffer centers, GsplatStreamGpuSpan[] spans,
            int count, long cut, Matrix4x4 localToView, int view)
        {
            if (count <= 0 || count > m_capacity || spans == null || spans.Length == 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            ref var cache = ref m_caches[view];
            var axis = new Vector3(localToView.m20, localToView.m21, localToView.m22);
            if (cache.Valid && cache.Cut == cut && cache.Axis.Equals(axis))
                return new WriteTicket(cache.WriteVersion, cut, axis, false);

            cache.Valid = false;
            long version = ++cache.WriteVersion;
            cmd.SetComputeVectorParam(m_seed, DepthAxis, new Vector4(axis.x, axis.y, axis.z, 0));
            cmd.SetComputeBufferParam(m_seed, m_kernel, SpanBuffer, m_spans);
            cmd.SetComputeBufferParam(m_seed, m_kernel, Centers, centers);
            cmd.SetComputeBufferParam(m_seed, m_kernel, Keys, m_keys);
            cmd.SetComputeBufferParam(m_seed, m_kernel, Payload, m_orders[view]);
            for (int start = 0; start < spans.Length; start += DescriptorBatch)
            {
                int countInBatch = Math.Min(DescriptorBatch, spans.Length - start);
                // Record the upload inline, before this dispatch, on the same graphics queue.
                // A direct SetData would overwrite the shared descriptor packet before an older
                // camera/pass had used it. The cut spans are immutable and retain logical tie order.
                cmd.SetBufferData(m_spans, spans, start, 0, countInBatch);
                cmd.DispatchCompute(m_seed, m_kernel, countInBatch, 1, 1);
            }
            m_radix.Dispatch(cmd, new GsplatSortPass.Args
            {
                Count = (uint)count, InputKeys = m_keys, InputValues = m_orders[view], Resources = m_scratch
            });
            return new WriteTicket(version, cut, axis, true);
        }

        internal void ConfirmSubmitted(int view, WriteTicket ticket)
        {
            // A submitted compute+draw establishes queued order, not a GPU retirement fence. Queue
            // order suffices for the same buffers' next read; lifetime is handled by the draw snapshot.
            // A late camera callback must not certify an order that another capture has overwritten.
            ref var cache = ref m_caches[view];
            if (ticket.Dispatched) ++cache.Sorts;
            else ++cache.Hits;
            if (cache.WriteVersion != ticket.Version)
                return;
            cache.Cut = ticket.Cut;
            cache.Axis = ticket.Axis;
            cache.Valid = true;
        }

        public void Dispose()
        {
            foreach (var order in m_orders)
                order?.Dispose();
            m_keys?.Dispose();
            m_spans?.Dispose();
            m_scratch.Dispose();
        }
    }
}
