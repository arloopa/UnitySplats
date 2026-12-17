// Copyright (c) 2026
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Gsplat.Streaming;
using Unity.Collections;
using Unity.Mathematics;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif
using UnityEngine;
using UnityEngine.Rendering;
#if GSPLAT_ENABLE_URP && UNITY_6000_0_OR_NEWER
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Gsplat
{
    /// <summary>Owns the fixed buffer pool, immutable stream cuts and orders, and GPU-safe retirement.</summary>
    internal sealed class GsplatStreamRendererImpl : IDisposable
    {
        internal enum PublishResult { Published, WaitForOrder, InvalidMapping, Stopped }

        internal sealed class Snapshot
        {
            public readonly GsplatStreamRendererImpl Owner;
            public readonly int Count;
            public Bounds Bounds { get; private set; }
            public Matrix4x4 LocalToWorld { get; private set; }
            public readonly int LayerMask;
            public readonly int[] Slots;
            public readonly GraphicsBuffer OrderBuffer;
            internal readonly GsplatStreamGpuSpan[] GpuSpans;
            internal readonly long GpuCut;
            public int PendingGraphReferences;
            public bool Submitted { get; private set; }
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            internal long TraceSequence;
            internal int FirstDrawFrame = -1;
#endif
            GraphicsFence m_latestFence;

            WebGpuStreamReadback m_readback;
            bool m_useReadback;

            public bool CanRetire => PendingGraphReferences == 0 && (!Submitted ||
                (m_useReadback ? m_readback?.Status == WebGpuStreamReadback.State.Completed : m_latestFence.passed));

            // CPU order may span many placements. A captured graph keeps its own matrix by value;
            // updating the next draw must not transfer slot ownership or restart fence retirement.
            internal void SetCpuPlacement(Bounds bounds, Matrix4x4 localToWorld)
            {
                Bounds = bounds;
                LocalToWorld = localToWorld;
            }

            internal void MarkContextSubmitted(bool drew)
            {
                m_useReadback = true;
                Submitted = true;
                if (drew)
                    Owner.RecordDraw(this);
            }

            internal void BeginReadbackRetirement()
            {
                if (PendingGraphReferences != 0 || !Submitted || !m_useReadback)
                    return;
                // This is a queue milestone, not a read of the point data for sorting. The current
                // snapshot may still be drawn, so only invoke this after it stops accepting borrows.
                m_readback ??= new WebGpuStreamReadback();
                if (m_readback.Status == WebGpuStreamReadback.State.NotRequested)
                    m_readback.Begin(OrderBuffer);
                if (m_readback.Status == WebGpuStreamReadback.State.Failed)
                    Owner.MarkRetirementFailure(m_readback.Failure ?? "The graphics queue retirement readback did not complete.");
            }

            public void SetSubmissionFence(GraphicsFence fence, bool drew = true)
            {
                m_latestFence = fence;
                Submitted = true;
                // GPU scratch can be submitted even when the raster pass did not finish. That
                // still protects the buffers, but only a real draw makes this event monotonic.
                if (drew)
                    Owner.RecordDraw(this);
            }

            public Snapshot(GsplatStreamRendererImpl owner, int count,
                Bounds bounds, Matrix4x4 localToWorld, int layerMask, int[] slots,
                GraphicsBuffer orderBuffer, GsplatStreamGpuSpan[] gpuSpans = null, long gpuCut = 0)
            {
                Owner = owner;
                Count = count;
                Bounds = bounds;
                LocalToWorld = localToWorld;
                LayerMask = layerMask;
                Slots = slots;
                OrderBuffer = orderBuffer;
                GpuSpans = gpuSpans;
                GpuCut = gpuCut;
            }
        }

        sealed class Slot
        {
            public bool Acquired;
            public bool Uploaded;
            public bool ReleaseRequested;
            public int ValidCount;
            public ulong Generation;
        }

        const int k_orderBufferRingSize = 3;
        internal const int MaxGpuRetainedCuts = 3;
        readonly GraphicsBuffer m_centers;
        readonly GraphicsBuffer m_core;
        readonly GraphicsBuffer m_sh1;
        readonly GraphicsBuffer m_sh2;
        readonly GraphicsBuffer m_sh3;
        readonly GraphicsBuffer[] m_orders;
        readonly GsplatStreamGpuOrder m_gpuOrder;
        readonly Slot[] m_slots;
        readonly bool[] m_usedSlots;
        readonly List<Snapshot> m_retainedSnapshots = new();
        readonly Material m_material;
        readonly GameObject m_layerOwner;
        readonly StreamSessionDomain m_domain;
        bool m_gamma = true;
        float m_brightness = 1f;
        // Source degree controls the pool and shader variant for the entire session.
        readonly int m_shDegree;
        int m_drawDegree;
        float m_scaleFactor = 1f;
        readonly bool m_antialiased;
        readonly int m_slotCapacity;
        readonly int m_pageCapacity;
        Snapshot m_currentSnapshot;
        Snapshot m_pendingGpuSnapshot;
        long m_nextGpuCut;
        int m_gpuPrimaryCamera;
        internal Action<Snapshot> GpuCutSubmitted;
        bool m_acceptingDraws = true;
        bool m_viewAvailable = true;
        bool m_firstDrawSubmitted;

        void RecordDraw(Snapshot snapshot)
        {
            m_firstDrawSubmitted = true;
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            if (snapshot.FirstDrawFrame >= 0) return;
            snapshot.FirstDrawFrame = Time.frameCount;
            // A delayed graph may draw an older snapshot. Never attribute it to the latest cut.
            if (snapshot.TraceSequence > 0)
            {
                ref var entry = ref Submissions[snapshot.TraceSequence % Submissions.Length];
                if (entry.Sequence == snapshot.TraceSequence) entry.DrawFrame = snapshot.FirstDrawFrame;
            }
#endif
        }

#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
        internal readonly (long Sequence, long Target, long View, int CommitFrame, int DrawFrame, int Covered)[]
            Submissions = new (long, long, long, int, int, int)[64];

        internal void TraceCommit(long sequence, long target, long view, int covered)
        {
            // GPU confirmation can arrive after the graph submitted the draw. Copy the existing
            // frame in that case, without retaining a reference to the snapshot in diagnostics.
            if (m_currentSnapshot == null) return;
            m_currentSnapshot.TraceSequence = sequence;
            Submissions[sequence % Submissions.Length] =
                (sequence, target, view, Time.frameCount, m_currentSnapshot.FirstDrawFrame, covered);
        }
#endif
        bool m_disposed;

        static readonly int k_centers = Shader.PropertyToID("_StreamedCenterBuffer");
        static readonly int k_core = Shader.PropertyToID("_StreamedCoreBuffer");
        static readonly int k_sh1 = Shader.PropertyToID("_PackedSH1Buffer");
        static readonly int k_sh2 = Shader.PropertyToID("_PackedSH2Buffer");
        static readonly int k_sh3 = Shader.PropertyToID("_PackedSH3Buffer");
        static readonly int k_order = Shader.PropertyToID("_OrderBuffer");
        static readonly int k_count = Shader.PropertyToID("_SplatCount");
        static readonly int k_instanceSize = Shader.PropertyToID("_SplatInstanceSize");
        static readonly int k_shDegree = Shader.PropertyToID("_SHDegree");
        static readonly int k_antialiased = Shader.PropertyToID("_Antialiased");
        static readonly int k_gammaToLinear = Shader.PropertyToID("_GammaToLinear");
        static readonly int k_brightness = Shader.PropertyToID("_Brightness");
        static readonly int k_scaleFactor = Shader.PropertyToID("_ScaleFactor");
        static readonly int k_matrixM = Shader.PropertyToID("_MATRIX_M");

        /// <summary>Creates a fixed-capacity stream buffer pool and its stream-only material.</summary>
        public GsplatStreamRendererImpl(int pageCapacity, int slotCapacity, int shDegree,
            bool antialiased, Shader shader, Material sourceMaterial = null, GameObject layerOwner = null,
            GsplatSortPass gpuRadix = null, ComputeShader gpuSeed = null, int gpuSortPoints = 0,
            StreamSessionDomain domain = StreamSessionDomain.Play)
        {
            if (pageCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(pageCapacity));
            if (slotCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(slotCapacity));
            if (shDegree < 0 || shDegree > 3)
                throw new ArgumentOutOfRangeException(nameof(shDegree));
            if (!shader && !sourceMaterial)
                throw new ArgumentNullException(nameof(shader));

            long pointCapacity = (long)pageCapacity * slotCapacity;
            if (pointCapacity > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(slotCapacity), "The physical ID domain exceeds signed draw indexing.");

            ValidateLayout(pageCapacity, slotCapacity, shDegree);
            ValidateBackend(shDegree, true);

            m_pageCapacity = pageCapacity;
            m_slotCapacity = slotCapacity;
            m_layerOwner = layerOwner;
            m_domain = domain;
            m_shDegree = m_drawDegree = shDegree;
            m_antialiased = antialiased;
            m_slots = new Slot[slotCapacity];
            m_usedSlots = new bool[slotCapacity];
            for (int i = 0; i < m_slots.Length; ++i)
                m_slots[i] = new Slot();

            int total = checked(pageCapacity * slotCapacity);
            if (gpuRadix != null && (!gpuSeed || gpuSortPoints <= 0 || gpuSortPoints > total))
                throw new ArgumentException("Invalid stream GPU order layout.");
            m_orders = gpuRadix == null ? new GraphicsBuffer[k_orderBufferRingSize] : Array.Empty<GraphicsBuffer>();
            try
            {
                m_centers = NewBuffer(total, 12, "Gsplat Stream Centers");
                m_core = NewBuffer(total, 12, "Gsplat Stream Core");
                m_sh1 = shDegree >= 1 ? NewBuffer(total, 8, "Gsplat Stream SH1") : null;
                m_sh2 = shDegree >= 2 ? NewBuffer(total, 16, "Gsplat Stream SH2") : null;
                m_sh3 = shDegree >= 3 ? NewBuffer(total, 16, "Gsplat Stream SH3") : null;
                for (int i = 0; i < m_orders.Length; ++i)
                    m_orders[i] = NewOrderBuffer(total, $"Gsplat Stream Order {i}");

                if (gpuRadix != null)
                    m_gpuOrder = new GsplatStreamGpuOrder(gpuRadix, gpuSeed, gpuSortPoints);
                m_material = sourceMaterial ? new Material(sourceMaterial) : new Material(shader);
                m_material.name = "Gsplat Stream Material";
                m_material.enableInstancing = true;
                m_material.EnableKeyword("SPARK");
                m_material.DisableKeyword("UNCOMPRESSED");
                m_material.EnableKeyword("GSPLAT_VERTEX_BUFFERS");
                m_material.DisableKeyword("GSPLAT_VERTEX_TEXTURES");
                m_material.EnableKeyword("GSPLAT_ORDER_BUFFER");
                m_material.EnableKeyword("GSPLAT_STREAMED_BUFFER");
                m_material.DisableKeyword("SH_BANDS_0");
                m_material.DisableKeyword("SH_BANDS_1");
                m_material.DisableKeyword("SH_BANDS_2");
                m_material.DisableKeyword("SH_BANDS_3");
                m_material.DisableKeyword("SH_BANDS_4");
                m_material.EnableKeyword(shDegree switch
                {
                    0 => "SH_BANDS_0",
                    1 => "SH_BANDS_1",
                    2 => "SH_BANDS_2",
                    _ => "SH_BANDS_3"
                });
                m_material.SetInt(k_shDegree, shDegree);
                m_material.SetInt(k_antialiased, antialiased ? 1 : 0);
                m_material.SetInt(k_gammaToLinear, QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
                m_material.SetFloat(k_brightness, 1f);
                m_material.SetFloat(k_scaleFactor, 1f);
                GsplatStreamRenderRegistry.Register(this);
            }
            catch
            {
                DisposeBuffers();
                throw;
            }
        }

        /// <summary>Checks the active graphics device before streaming reads or allocations begin.</summary>
        public static void ValidateBackend(int shDegree, bool orderedBuffer = true)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            GsplatWebGpuStreamBackend.Validate(shDegree, orderedBuffer);
#else
            string reason = NativeBackendUnsupportedReason(SystemInfo.graphicsDeviceType, shDegree, orderedBuffer,
                SystemInfo.supportsComputeShaders,
                SystemInfo.graphicsShaderLevel, SystemInfo.supportsInstancing, SystemInfo.maxComputeBufferInputsVertex,
                SystemInfo.maxGraphicsBufferSize, SystemInfo.supportsGraphicsFence, SystemInfo.supportsAsyncCompute,
                SystemInfo.supportsAsyncGPUReadback);
            if (reason != null)
                throw new NotSupportedException($"{reason} Active graphics API: {SystemInfo.graphicsDeviceType}.");
#endif
        }

        internal static string NativeBackendUnsupportedReason(GraphicsDeviceType device, int shDegree, bool orderedBuffer,
            bool computeShaders, int shaderLevel, bool instancing, int vertexBindings, long maxBufferBytes, bool graphicsFence,
            bool asyncCompute, bool asyncReadback)
        {
            if ((uint)shDegree > 3)
                throw new ArgumentOutOfRangeException(nameof(shDegree));
            // Match the explicitly supported native compiler backends in the stream variant
            // stripper. Capability checks are only a preflight on these APIs; they cannot promote
            // an unadapted API or change the selected sorter while a session is drawing.
            if (device is not (GraphicsDeviceType.Direct3D11 or GraphicsDeviceType.Direct3D12 or
                GraphicsDeviceType.Vulkan or GraphicsDeviceType.Metal))
                return "Native streamed splats are enabled only on Direct3D 11, Direct3D 12, Vulkan, and Metal.";
            if (!computeShaders || shaderLevel < 45 || !instancing)
                return "Native streamed splats require compute shaders, shader model 4.5, and instancing.";
            int required = VertexBindingCount(shDegree, orderedBuffer);
            if (vertexBindings < required)
                return $"Streamed SH{shDegree} needs {required} vertex structured-buffer bindings; this device exposes {vertexBindings}.";
            if (maxBufferBytes <= 0)
                return "The device did not expose a usable graphics-buffer allocation limit for streamed splats.";
            if (NeedsReadbackRetirement(graphicsFence, asyncCompute) && !asyncReadback)
                return "Stream buffer retirement requires a CPU-pollable graphics fence or asynchronous GPU readback.";
            return null;
        }

        static bool NeedsReadbackRetirement(bool graphicsFence, bool asyncCompute) => !graphicsFence || !asyncCompute;

        // Streamed draw binds separate center/core planes, one packed plane per band and the
        // explicit order. The largest single binding is float3/uint3 until SH2 adds a uint4.
        internal static int VertexBindingCount(int shDegree, bool orderedBuffer) => 2 + shDegree + (orderedBuffer ? 1 : 0);
        internal static int LargestPlaneStride(int shDegree) => shDegree >= 2 ? 16 : 12;

        /// <summary>Checks fixed-pool indexing and per-plane element counts before creating GPU buffers.</summary>
        public static void ValidateLayout(int pageCapacity, int slotCapacity, int shDegree)
        {
            if (pageCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(pageCapacity));
            if (slotCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(slotCapacity));
            if (shDegree < 0 || shDegree > 3) throw new ArgumentOutOfRangeException(nameof(shDegree));
            long totalElements = checked((long)pageCapacity * slotCapacity);
            if (totalElements > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(slotCapacity), "Buffer element count exceeds GraphicsBuffer's signed element indexing.");
            long largestPlane = totalElements * LargestPlaneStride(shDegree);
            long deviceLimit = SystemInfo.maxGraphicsBufferSize;
#if UNITY_WEBGL && !UNITY_EDITOR
            deviceLimit = GsplatWebGpuStreamBackend.GetStoragePlaneLimit(deviceLimit);
#endif
            if (largestPlane > deviceLimit)
                throw new NotSupportedException($"Streamed splats need a {largestPlane}-byte buffer, exceeding the device limit of {deviceLimit} bytes.");
        }

        /// <summary>Returns physical attribute bytes plus three physical-capacity GPU order buffers for CPU sorting.</summary>
        public static long GetGpuBytes(int pageCapacity, int slotCapacity, int shDegree)
        {
            if (pageCapacity <= 0 || slotCapacity <= 0 || shDegree < 0 || shDegree > 3)
                throw new ArgumentOutOfRangeException();

            long points = checked((long)pageCapacity * slotCapacity);
            long stride = SogStreamRawPagePacker.PointStride(shDegree) + k_orderBufferRingSize * sizeof(uint);
            return checked(points * stride);
        }

        /// <summary>Number of logical points in each page slot.</summary>
        public int PageCapacity => m_pageCapacity;

        /// <summary>Number of fixed page slots in this renderer.</summary>
        public int SlotCapacity => m_slotCapacity;

        /// <summary>True after the first non-empty snapshot draw has been submitted to a camera command stream.</summary>
        public bool FirstDrawSubmitted => m_firstDrawSubmitted;

        // Only actual reuse changes these epochs. Scheduling may poll retirement, but must not rescan an order
        // or retry an identical physical admission once per frame while a RenderGraph consumer still owns it.
        internal long FreeSlotEpoch { get; private set; }
        internal long OrderEpoch { get; private set; }
        internal string RetirementFailure { get; private set; }

        internal void MarkRetirementFailure(string reason) => RetirementFailure ??= reason;
        internal bool CanPublishOrder => m_acceptingDraws && m_viewAvailable && TryGetReusableOrderBuffer() != null;

        internal void ObserveRetirement() => CollectCompletedSnapshots();

        // The session can pause without unpublishing its last valid cut or weakening any recorded graph borrow.
        internal void SetViewAvailable(bool available) => m_viewAvailable = available;

        internal ulong GetSlotGeneration(int slotIndex) => m_slots[slotIndex].Generation;

        internal bool IsSlotUploaded(int slotIndex, ulong generation, int requiredCount)
        {
            if ((uint)slotIndex >= (uint)m_slots.Length || requiredCount <= 0)
                return false;
            Slot slot = m_slots[slotIndex];
            return slot.Acquired && !slot.ReleaseRequested && slot.Uploaded && slot.Generation == generation &&
                slot.ValidCount >= requiredCount;
        }

        // Session ownership (committed/claimed/borrowed keys) is checked before asking here. This query only
        // adds knowledge of GPU eligibility, and never returns capacity that a future fence might provide.
        internal bool CanRecycleSlotNow(int slotIndex, ulong generation)
        {
            if ((uint)slotIndex >= (uint)m_slots.Length)
                return false;
            Slot slot = m_slots[slotIndex];
            if (!slot.Acquired || slot.ReleaseRequested || slot.Generation != generation)
                return false;
            foreach (var snapshot in m_retainedSnapshots)
                if ((snapshot == m_currentSnapshot || !snapshot.CanRetire) &&
                    Array.IndexOf(snapshot.Slots, slotIndex) >= 0)
                    return false;
            return true;
        }

        internal bool TryReleaseUnreferencedSlot(int slotIndex, ulong generation)
        {
            if (!CanRecycleSlotNow(slotIndex, generation))
                return false;
            ReleaseSlot(slotIndex);
            return true;
        }

        /// <summary>Number of slots currently available for acquisition after safe retirement.</summary>
        public int FreeSlotCount
        {
            get
            {
                CollectCompletedSnapshots();
                int count = 0;
                foreach (Slot slot in m_slots)
                    if (!slot.Acquired && !slot.ReleaseRequested) ++count;
                return count;
            }
        }

        /// <summary>True after disposal, or after drawing stops and all graph references and GPU consumers retire.</summary>
        public bool CanFinishClose => m_disposed || (!m_acceptingDraws && AllFencesPassed());

        /// <summary>Reserves a stable slot or returns false while capacity is retired or exhausted.</summary>
        public bool TryAcquireSlot(out int slotIndex)
        {
            ThrowIfDisposed();
            CollectCompletedSnapshots();
            for (int i = 0; i < m_slots.Length; ++i)
            {
                Slot slot = m_slots[i];
                if (slot.Acquired || slot.ReleaseRequested)
                    continue;
                slot.Generation = checked(slot.Generation + 1);
                slot.Acquired = true;
                slot.Uploaded = false;
                slot.ValidCount = 0;
                slotIndex = i;
                return true;
            }

            slotIndex = -1;
            return false;
        }

        /// <summary>Uploads one prepared page into its fixed physical slot using destination element offsets.</summary>
        public bool TryUploadPage(int slotIndex, NativeArray<float3> centers,
            NativeArray<uint3> core, NativeArray<uint2> sh1, NativeArray<uint4> sh2,
            NativeArray<uint4> sh3, int validCount)
        {
            ThrowIfDisposed();
            if ((uint)slotIndex >= (uint)m_slots.Length || centers.Length < validCount ||
                core.Length < validCount || validCount <= 0 || validCount > m_pageCapacity)
                return false;
            if (m_shDegree >= 1 && sh1.Length < validCount ||
                m_shDegree >= 2 && sh2.Length < validCount ||
                m_shDegree >= 3 && sh3.Length < validCount)
                return false;

            Slot slot = m_slots[slotIndex];
            if (!slot.Acquired || slot.Uploaded || slot.ReleaseRequested)
                return false;

            int destinationElement = checked(slotIndex * m_pageCapacity);
            m_centers.SetData(centers, 0, destinationElement, validCount);
            m_core.SetData(core, 0, destinationElement, validCount);
            if (m_shDegree >= 1) m_sh1.SetData(sh1, 0, destinationElement, validCount);
            if (m_shDegree >= 2) m_sh2.SetData(sh2, 0, destinationElement, validCount);
            if (m_shDegree >= 3) m_sh3.SetData(sh3, 0, destinationElement, validCount);
            slot.ValidCount = validCount;
            slot.Uploaded = true;
            return true;
        }

        /// <summary>Stops future snapshots from using a slot; physical reuse waits for all draw fences.</summary>
        public void ReleaseSlot(int slotIndex)
        {
            ThrowIfDisposed();
            if ((uint)slotIndex >= (uint)m_slots.Length)
                throw new ArgumentOutOfRangeException(nameof(slotIndex));
            Slot slot = m_slots[slotIndex];
            if (!slot.Acquired)
                return;
            slot.ReleaseRequested = true;
            if (m_currentSnapshot != null && Array.IndexOf(m_currentSnapshot.Slots, slotIndex) >= 0)
                m_currentSnapshot = null;
            CollectCompletedSnapshots();
            TryMakeSlotReusable(slotIndex);
        }

        /// <summary>
        /// Publishes absolute slot IDs, or clears the snapshot for a created empty array.
        /// Returns false for invalid IDs, unavailable views or a busy ring. Throws
        /// <see cref="ObjectDisposedException"/> after disposal.
        /// </summary>
        public bool TryPublish(NativeArray<uint> orderedPhysicalIds, Bounds worldBounds,
            Matrix4x4 localToWorld, int layerMask)
        {
            ThrowIfDisposed();
            if (!m_acceptingDraws || !m_viewAvailable || !orderedPhysicalIds.IsCreated)
                return false;

            int count = orderedPhysicalIds.Length;
            if (count > (long)m_pageCapacity * m_slotCapacity)
                return false;
            if (count == 0)
            {
                m_currentSnapshot = null;
                return true;
            }

            int slotCount = 0;
            using (s_validateOrder.Auto())
            {
                Array.Clear(m_usedSlots, 0, m_usedSlots.Length);
                for (int i = 0; i < count; ++i)
                    if (!CollectRange(orderedPhysicalIds[i], 1, ref slotCount))
                        return false;
            }
            return PublishValidated(orderedPhysicalIds, slotCount, worldBounds, localToWorld, layerMask) ==
                PublishResult.Published;
        }

        static readonly Unity.Profiling.ProfilerMarker s_validateOrder = new("Gsplat.Stream.ValidateOrder");
        static readonly Unity.Profiling.ProfilerMarker s_acquireOrder = new("Gsplat.Stream.AcquireOrder");
        static readonly Unity.Profiling.ProfilerMarker s_uploadOrder = new("Gsplat.Stream.UploadOrder");
        static readonly Unity.Profiling.ProfilerMarker s_captureOrder = new("Gsplat.Stream.CaptureOrder");

        // All session sorters permute the physical IDs of their borrowed ranges. Arbitrary
        // arrays have no such guarantee and must still pass the per-ID checks in TryPublish.
        internal PublishResult TryPublishOrder(LocalStreamSession.CpuOrder input, int count,
            Bounds worldBounds, Matrix4x4 localToWorld, int layerMask)
        {
            if (m_disposed || !m_acceptingDraws || !m_viewAvailable)
                return PublishResult.Stopped;
            if (count > (long)m_pageCapacity * m_slotCapacity ||
                !input.TryOpen(count, out var order, out int ranges))
                return PublishResult.InvalidMapping;

            int slotCount = 0;
            using (s_validateOrder.Auto())
            {
                Array.Clear(m_usedSlots, 0, m_usedSlots.Length);
                int cursor = 0;
                for (int i = 0; i < ranges; ++i)
                {
                    var span = input.Range(i);
                    if (span.Count > count - cursor || (span.End is uint end && end != cursor + span.Count) ||
                        !CollectRange(span.Start, span.Count, ref slotCount))
                        return PublishResult.InvalidMapping;
                    cursor += (int)span.Count;
                }
                if (cursor != count)
                    return PublishResult.InvalidMapping;
#if GSPLAT_LOD_VALIDATE_CPU_ORDER
                ValidatePermutation(input, ranges, order);
#endif
            }
            return PublishValidated(order, slotCount, worldBounds, localToWorld, layerMask);
        }

#if GSPLAT_LOD_VALIDATE_CPU_ORDER
        // Test builds verify the exact multiset, including same-page gaps. A slot-only
        // comparison could miss duplicate IDs or valid padded addresses from a different cut.
        void ValidatePermutation(LocalStreamSession.CpuOrder input, int ranges, NativeArray<uint> order)
        {
            var bits = new NativeArray<uint>(checked((int)(((long)m_pageCapacity * m_slotCapacity + 31) / 32)),
                Allocator.Persistent, NativeArrayOptions.ClearMemory);
            using var lifetime = bits;
            for (int i = 0; i < ranges; ++i)
            {
                var span = input.Range(i);
                for (uint offset = 0; offset < span.Count; ++offset)
                {
                    uint id = span.Start + offset;
                    int word = (int)(id >> 5);
                    bits[word] |= 1u << (int)(id & 31);
                }
            }
            foreach (uint id in order)
            {
                int word = (int)(id >> 5);
                uint bit = 1u << (int)(id & 31);
                if (word >= bits.Length || (bits[word] & bit) == 0)
                    throw new InvalidOperationException("CPU order is not a permutation of its input spans.");
                bits[word] &= ~bit;
            }
        }
#endif

        bool CollectRange(uint physicalStart, uint count, ref int slotCount)
        {
            int slot = (int)(physicalStart / (uint)m_pageCapacity);
            int start = (int)(physicalStart % (uint)m_pageCapacity);
            if ((uint)slot >= (uint)m_slots.Length || count == 0 || count > m_pageCapacity - start)
                return false;
            var page = m_slots[slot];
            if (!page.Acquired || !page.Uploaded || page.ReleaseRequested || start + count > page.ValidCount)
                return false;
            if (!m_usedSlots[slot])
            {
                m_usedSlots[slot] = true;
                ++slotCount;
            }
            return true;
        }

        PublishResult PublishValidated(NativeArray<uint> orderedPhysicalIds, int slotCount, Bounds worldBounds,
            Matrix4x4 localToWorld, int layerMask)
        {
            int count = orderedPhysicalIds.Length;
            GraphicsBuffer orderBuffer;
            using (s_acquireOrder.Auto())
            {
                CollectCompletedSnapshots();
                orderBuffer = TryGetReusableOrderBuffer();
            }
            if (orderBuffer == null)
                return PublishResult.WaitForOrder;
            using (s_uploadOrder.Auto())
                orderBuffer.SetData(orderedPhysicalIds);
            using var capture = s_captureOrder.Auto();
            var snapshot = new Snapshot(this, count, worldBounds, localToWorld, layerMask,
                CaptureSlots(slotCount), orderBuffer);
            m_currentSnapshot = snapshot;
            m_retainedSnapshots.Add(snapshot);
            return PublishResult.Published;
        }

        /// <summary>Prevents future camera submissions while preserving already recorded draw resources.</summary>
        public void StopDrawing()
        {
            m_acceptingDraws = false;
        }

        /// <summary>Stops new draws and releases buffers once graph references and GPU consumers have retired.</summary>
        /// <returns>False while completion is unconfirmed by a pollable fence or asynchronous readback.</returns>
        public bool TryFinishClose()
        {
            StopDrawing();
            CollectCompletedSnapshots();
            if (!CanFinishClose)
                return false;
            DisposeBuffers();
            return true;
        }

        /// <summary>Attempts terminal shutdown without disposing buffers still referenced by the graph or GPU.</summary>
        /// <remarks>Platforms with pollable fences may synchronously drain at terminal shutdown. The
        /// readback path stays asynchronous; WebGPU does not support a synchronous buffer read.</remarks>
        /// <returns>True when buffers have been released; false when safe retirement cannot yet be confirmed.</returns>
        public bool TryFinishTerminalClose()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGPU forbids a synchronous GetData drain. Do not free or recycle an unconfirmed pool.
            return TryFinishClose();
#else
            if (UsesReadbackRetirement)
                return TryFinishClose();

            StopDrawing();
            foreach (Snapshot snapshot in m_retainedSnapshots)
                if (snapshot.PendingGraphReferences > 0)
                    return false;

            try
            {
                var probe = new float3[1];
                m_centers.GetData(probe, 0, 0, 1);
            }
            catch (Exception)
            {
                return false;
            }

            CollectCompletedSnapshots();
            return TryFinishClose();
#endif
        }

        public void Dispose()
        {
            StopDrawing();
            if (!CanFinishClose)
                throw new InvalidOperationException("Stream buffers are still referenced by submitted GPU draws.");
            DisposeBuffers();
        }

        internal static GraphicsBuffer NewBuffer(int count, int stride, string name)
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride) { name = name };
            return buffer;
        }

        internal static bool UsesReadbackRetirement
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return true;
#else
                // Unity 6000.3 only documents AsyncQueueSynchronisation for CreateGraphicsFence,
                // but polling its passed property throws without async compute. A graphics-only
                // device can instead prove completion with a one-word copy.
                return NeedsReadbackRetirement(SystemInfo.supportsGraphicsFence, SystemInfo.supportsAsyncCompute);
#endif
            }
        }

        internal static GraphicsBuffer NewOrderBuffer(int count, string name)
        {
            var target = GraphicsBuffer.Target.Structured;
            if (UsesReadbackRetirement)
                target |= GraphicsBuffer.Target.CopySource;
            return new GraphicsBuffer(target, count, sizeof(uint)) { name = name };
        }

        internal Snapshot CurrentSnapshot => m_acceptingDraws && m_viewAvailable ? m_currentSnapshot : null;
        internal bool UsesGpuOrder => m_gpuOrder != null;
        internal GsplatStreamGpuOrder GpuWorkspace => m_gpuOrder;

        internal void SetGpuPrimaryCamera(int camera) => m_gpuPrimaryCamera = camera;

        internal int GpuCacheIndex(Camera camera) => camera.GetInstanceID() == m_gpuPrimaryCamera ? 0 : 1;

        internal GraphicsBuffer AcceptanceGpuOrder(int cacheIndex) => m_gpuOrder?.Output(cacheIndex);

        internal Snapshot SnapshotForCamera(Camera camera)
        {
            if (!m_acceptingDraws || !m_viewAvailable)
                return null;
            // Only the primary Game camera consumes a new scheduled cut. Other views sort that
            // camera's committed geometry in their own order cache without changing LOD ownership.
            if (UsesGpuOrder && m_pendingGpuSnapshot != null && GpuCacheIndex(camera) == 0 &&
                (m_retainedSnapshots.Count < MaxGpuRetainedCuts || m_retainedSnapshots.Contains(m_pendingGpuSnapshot)))
                return m_pendingGpuSnapshot;
            return m_currentSnapshot;
        }

        // The mask is temporary, but a captured snapshot can outlive several later offers.
        int[] CaptureSlots(int count)
        {
            var result = new int[count];
            for (int i = 0, write = 0; i < m_usedSlots.Length; ++i)
                if (m_usedSlots[i]) result[write++] = i;
            return result;
        }

        internal Snapshot OfferGpuCut(GsplatStreamGpuSpan[] spans, int count, Bounds bounds,
            Matrix4x4 localToWorld, int layerMask)
        {
            if (!UsesGpuOrder || !m_acceptingDraws || count <= 0 || count > m_gpuOrder.Output(0).count)
                return null;

            int cursor = 0;
            Array.Clear(m_usedSlots, 0, m_usedSlots.Length);
            int slotCount = 0;
            foreach (var span in spans)
            {
                if (span.Destination != cursor || span.Count > count - cursor ||
                    !CollectRange(span.PhysicalStart, span.Count, ref slotCount))
                    return null;
                cursor += (int)span.Count;
            }
            if (cursor != count)
                return null;
            var pinnedSlots = CaptureSlots(slotCount);
            m_pendingGpuSnapshot = new Snapshot(this, count, bounds, localToWorld,
                layerMask, pinnedSlots, m_gpuOrder.Output(0), spans, ++m_nextGpuCut);
            return m_pendingGpuSnapshot;
        }

        internal void ClearOfferedGpuCut() => m_pendingGpuSnapshot = null;

        internal void ConfirmGpuDraw(Snapshot snapshot, int cacheIndex, GsplatStreamGpuOrder.WriteTicket ticket)
        {
            m_gpuOrder.ConfirmSubmitted(cacheIndex, ticket);
            if (cacheIndex != 0 || !m_acceptingDraws || !ReferenceEquals(snapshot, m_pendingGpuSnapshot))
                return;
            // The Graph has already acquired this snapshot. Promote its new references before asking
            // the session to release old logical owners, and never retire earlier queued draws early.
            m_pendingGpuSnapshot = null;
            m_currentSnapshot = snapshot;
            GpuCutSubmitted?.Invoke(snapshot);
        }

        internal bool CameraIncludesLiveLayer(int cameraMask)
        {
            // An old order may stay committed while the ring is occupied. Recheck the actual object layer
            // for new captures, without clearing that snapshot or touching references already in the graph.
            return ReferenceEquals(m_layerOwner, null) ||
                (m_layerOwner && (cameraMask & (1 << m_layerOwner.layer)) != 0);
        }

        // Appearance changes apply at draw submission without changing the candidate order or pool.
        internal void SetAppearance(GsplatStreamRenderer owner)
        {
            m_drawDegree = Mathf.Clamp(owner.SHDegree, 0, m_shDegree);
            float downscale = owner.SplatDownscaleFactor;
            m_scaleFactor = float.IsFinite(downscale) ? 1f - Mathf.Clamp01(downscale) : 1f;
            m_gamma = owner.GammaToLinear;
            float brightness = owner.Brightness;
            m_brightness = float.IsNaN(brightness) || float.IsInfinity(brightness) ? 1f : Mathf.Max(0f, brightness);
        }

        internal void WriteAppearance(MaterialPropertyBlock properties)
        {
            properties.SetInteger(k_shDegree, m_drawDegree);
            properties.SetInteger(k_antialiased, m_antialiased ? 1 : 0);
            properties.SetInteger(k_gammaToLinear, m_gamma && QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
            properties.SetFloat(k_brightness, m_brightness);
            properties.SetFloat(k_scaleFactor, m_scaleFactor);
        }

        internal bool AcceptsDomain(Camera camera)
        {
#if UNITY_EDITOR
            if (m_domain == StreamSessionDomain.EditorPreview)
                return !Application.isPlaying && CanPreviewInCamera(m_layerOwner, camera);
#endif
            return m_domain == StreamSessionDomain.Play;
        }

#if UNITY_EDITOR
        // Procedural draws bypass the Editor's Renderer visibility filter. Use one predicate for
        // choosing the LOD driver and gathering each Scene view; disabling picking alone is not hiding.
        internal static bool CanPreviewInCamera(GameObject owner, Camera camera)
        {
            if (!owner || !camera || camera.cameraType != CameraType.SceneView || camera.stereoEnabled ||
                (camera.cullingMask & (1 << owner.layer)) == 0 ||
                !StageUtility.GetStageHandle(owner).Equals(StageUtility.GetCurrentStageHandle()) ||
                !StageUtility.IsGameObjectRenderedByCamera(owner, camera))
                return false;
            var visibility = SceneVisibilityManager.instance;
            return visibility == null || !visibility.IsHidden(owner, false);
        }
#endif

        internal Material Material => m_material;

        internal GraphicsBuffer Centers => m_centers;

        internal GraphicsBuffer Core => m_core;

        internal GraphicsBuffer Sh1 => m_sh1;

        internal GraphicsBuffer Sh2 => m_sh2;

        internal GraphicsBuffer Sh3 => m_sh3;

        // Graph recording is synchronous, but its buffers live through later execution. Keep every
        // setup borrow here, including ones whose DrawEntry could not be constructed or imported.
        internal sealed class GraphSetupBorrows : IDisposable
        {
            readonly List<Snapshot> m_candidates;
            int m_reserved;

            internal GraphSetupBorrows(List<Snapshot> candidates) => m_candidates = candidates;

            internal int Reserve()
            {
                // Compact in place: a rejected snapshot is never recorded, and a successful pin is
                // tracked before the next fallible operation, without allocating another list.
                for (int i = 0; i < m_candidates.Count; ++i)
                {
                    Snapshot snapshot = m_candidates[i];
                    if (TryReserveGraphReference(snapshot))
                        m_candidates[m_reserved++] = snapshot;
                }
                m_candidates.RemoveRange(m_reserved, m_candidates.Count - m_reserved);
                return m_reserved;
            }

            // Only the armed graph's retirement callback can release borrows after this hand-off.
            internal void TransferToGraph() => m_reserved = 0;

            public void Dispose()
            {
                while (m_reserved > 0)
                    ReleaseGraphReference(m_candidates[--m_reserved]);
            }
        }

        internal static bool TryReserveGraphReference(Snapshot snapshot)
        {
            if (snapshot == null || snapshot.Owner.m_disposed || !snapshot.Owner.m_acceptingDraws || !snapshot.Owner.m_viewAvailable)
                return false;
            if (snapshot.Owner.UsesGpuOrder && !snapshot.Owner.m_retainedSnapshots.Contains(snapshot))
            {
                if (snapshot.Owner.m_retainedSnapshots.Count >= MaxGpuRetainedCuts)
                    return false;
                snapshot.Owner.m_retainedSnapshots.Add(snapshot);
            }
            ++snapshot.PendingGraphReferences;
            return true;
        }

        internal static void ReleaseGraphReference(Snapshot snapshot)
        {
            if (snapshot == null || snapshot.PendingGraphReferences <= 0)
                throw new InvalidOperationException("Unbalanced streamed render graph snapshot reference.");
            --snapshot.PendingGraphReferences;
        }

#if GSPLAT_ENABLE_URP && UNITY_6000_0_OR_NEWER
        internal static void RecordDraw(Snapshot snapshot, RasterCommandBuffer cmd, Matrix4x4 localToWorld,
            GraphicsBuffer gpuOrder = null)
        {
            GsplatStreamRendererImpl owner = snapshot.Owner;
            var properties = new MaterialPropertyBlock();
            properties.SetBuffer(k_centers, owner.m_centers);
            properties.SetBuffer(k_core, owner.m_core);
            properties.SetBuffer(k_order, gpuOrder ?? snapshot.OrderBuffer);
            if (owner.m_shDegree >= 1) properties.SetBuffer(k_sh1, owner.m_sh1);
            if (owner.m_shDegree >= 2) properties.SetBuffer(k_sh2, owner.m_sh2);
            if (owner.m_shDegree >= 3) properties.SetBuffer(k_sh3, owner.m_sh3);
            properties.SetInteger(k_count, snapshot.Count);

            // A settled cut can outlive an Inspector edit that rebuilds the instance mesh.
            // Derive both shader stride and draw count from that same live layout, not the cut.
            var settings = GsplatSettings.Instance;
            uint instanceSize = settings.SplatInstanceSize;
            properties.SetInteger(k_instanceSize, (int)instanceSize);
            owner.WriteAppearance(properties);
            properties.SetMatrix(k_matrixM, localToWorld);
            cmd.DrawMeshInstancedProcedural(settings.Mesh, 0, owner.m_material,
                0, GsplatUtils.InstanceCount((uint)snapshot.Count, instanceSize), properties);
        }
#endif

        GraphicsBuffer TryGetReusableOrderBuffer()
        {
            for (int i = 0; i < m_orders.Length; ++i)
            {
                GraphicsBuffer candidate = m_orders[i];
                bool inUse = false;
                foreach (Snapshot snapshot in m_retainedSnapshots)
                {
                    if (snapshot.OrderBuffer != candidate)
                        continue;
                    if (snapshot == m_currentSnapshot || !snapshot.CanRetire)
                    {
                        inUse = true;
                        break;
                    }
                }
                if (!inUse)
                    return candidate;
            }
            return null;
        }

        void CollectCompletedSnapshots()
        {
            for (int i = m_retainedSnapshots.Count - 1; i >= 0; --i)
            {
                Snapshot snapshot = m_retainedSnapshots[i];
                if (snapshot != m_currentSnapshot || !m_acceptingDraws)
                    snapshot.BeginReadbackRetirement();
                if (snapshot == m_currentSnapshot && m_acceptingDraws || !snapshot.CanRetire)
                    continue;
                m_retainedSnapshots.RemoveAt(i);
                ++OrderEpoch;
            }

            for (int slotIndex = 0; slotIndex < m_slots.Length; ++slotIndex)
                TryMakeSlotReusable(slotIndex);
        }

        void TryMakeSlotReusable(int slotIndex)
        {
            Slot slot = m_slots[slotIndex];
            if (!slot.ReleaseRequested)
                return;
            foreach (Snapshot snapshot in m_retainedSnapshots)
            {
                if (Array.IndexOf(snapshot.Slots, slotIndex) >= 0 && !snapshot.CanRetire)
                    return;
            }
            slot.Acquired = false;
            slot.Uploaded = false;
            slot.ReleaseRequested = false;
            slot.ValidCount = 0;
            ++FreeSlotEpoch;
        }

        bool AllFencesPassed()
        {
            foreach (Snapshot snapshot in m_retainedSnapshots)
                if (!snapshot.CanRetire) return false;
            return true;
        }

        void DisposeBuffers()
        {
            if (m_disposed)
                return;
            GsplatStreamRenderRegistry.Unregister(this);
            m_centers?.Dispose();
            m_core?.Dispose();
            m_sh1?.Dispose();
            m_sh2?.Dispose();
            m_sh3?.Dispose();
            for (int i = 0; i < m_orders.Length; ++i)
                m_orders[i]?.Dispose();
            m_gpuOrder?.Dispose();
            m_pendingGpuSnapshot = null;
            GpuCutSubmitted = null;
            if (m_material)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(m_material);
                else UnityEngine.Object.DestroyImmediate(m_material);
            }
            m_retainedSnapshots.Clear();
            m_currentSnapshot = null;
            m_disposed = true;
        }

        void ThrowIfDisposed()
        {
            if (m_disposed)
                throw new ObjectDisposedException(nameof(GsplatStreamRendererImpl));
        }
    }

    /// <summary>Tracks the active stream renderers independently of ordinary asset sorting resources.</summary>
    internal static class GsplatStreamRenderRegistry
    {
        static List<GsplatStreamRendererImpl> s_renderers;

        public static void Register(GsplatStreamRendererImpl renderer)
        {
            if (renderer == null) throw new ArgumentNullException(nameof(renderer));
            s_renderers ??= new List<GsplatStreamRendererImpl>();
            if (!s_renderers.Contains(renderer)) s_renderers.Add(renderer);
        }

        public static void Unregister(GsplatStreamRendererImpl renderer)
        {
            s_renderers?.Remove(renderer);
        }

        internal static bool HasDrawables(Camera camera) => GatherVisible(camera, null) != 0;

        public static int Gather(Camera camera, List<GsplatStreamRendererImpl.Snapshot> snapshots)
        {
            snapshots.Clear();
            return GatherVisible(camera, snapshots);
        }

        static int GatherVisible(Camera camera, List<GsplatStreamRendererImpl.Snapshot> snapshots)
        {
            // A relighting capture is a real Game camera and may share the splat layer. Like the
            // primary-view selector, exclude it so the lighting texture never contains splats.
            if (s_renderers == null || s_renderers.Count == 0 || !camera || camera.stereoEnabled ||
                (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView) ||
                GsplatRelighting.IsProxyCamera(camera))
                return 0;
            int cameraLayerMask = camera.cullingMask;
            foreach (GsplatStreamRendererImpl renderer in s_renderers)
            {
                if (!renderer.AcceptsDomain(camera)) continue;
                GsplatStreamRendererImpl.Snapshot snapshot = renderer.SnapshotForCamera(camera);
                if (snapshot == null || snapshot.Count == 0 || !renderer.CameraIncludesLiveLayer(cameraLayerMask) ||
                    (snapshot.LayerMask & cameraLayerMask) == 0)
                    continue;
                // Pre-cull needs only an enqueue decision; graph recording gathers the then-current cut.
                if (snapshots == null)
                    return 1;
                snapshots.Add(snapshot);
            }
            return snapshots?.Count ?? 0;
        }
    }
}
