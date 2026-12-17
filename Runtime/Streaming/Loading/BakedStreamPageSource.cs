// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Formats;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Gsplat.Streaming
{
    internal sealed class BakedStreamPageSource : IStreamPageSource, IStreamReadRun
    {
        static readonly Unity.Profiling.ProfilerMarker s_copyMarker = new("Gsplat.Stream.CopyPage");
        // Open and the single admitted wave never overlap. SHA state remains per payload.
        readonly byte[] m_hashScratch = new byte[BakedStreamHash.ChunkBytes];
        readonly StreamPublishedPin m_pin;
        readonly Uri m_catalogUri;
        readonly UriStreamSource m_transport;
        readonly Func<CancellationToken, Task> m_yield;
        // The adapter is single-flight. Only the requested prefix is valid; the outgoing
        // page array must stay independent until the upload releases it.
        readonly BakedPageRow[] m_rows = new BakedPageRow[LocalStreamSession.MaxCoalescedPages];
#if UNITY_EDITOR
        StreamBudget m_budget;
#endif
        BakedStreamIndex m_index;

        internal void BindBudget(StreamBudget budget)
        {
            m_transport.BindPreparation(budget.Preparation);
#if UNITY_EDITOR
            m_budget = budget;
#endif
        }

        int m_maxBlock;
        /// <inheritdoc/>
        public StreamInput Active { get; set; } = new();
        bool m_continue;

        /// <inheritdoc/>
        public UriStreamSource Transport => m_transport;
        /// <inheritdoc/>
        public void BeginWave(StreamReadUnit unit, bool hasMore, long waveBudget)
        {
            if (unit.Kind != StreamReadKind.BakedBlock || unit.Index != Active.Index)
                EndReadRun();
            m_continue = hasMore;
        }

        /// <inheritdoc/>
        public void EndReadRun()
        {
            m_continue = false;
            Active.Clear();
        }

#if UNITY_EDITOR
        IDisposable m_lease;
#endif

        internal BakedStreamPageSource(StreamPublishedPin pin, Func<CancellationToken, Task> nextUpdate)
        {
            pin.Validate();
            m_pin = pin;
            m_catalogUri = StreamLocation.StreamingAssets(UnityEngine.Application.streamingAssetsPath, pin.Catalog);
            m_transport = new UriStreamSource(m_catalogUri, nextUpdate);
            m_yield = m_transport.YieldAsync;
#if UNITY_WEBGL && !UNITY_EDITOR
            if (!StreamLocation.IsHttp(m_catalogUri))
                throw new NotSupportedException("WebGPU baked StreamingAssets must be served over HTTP(S).");
#endif
        }

        /// <inheritdoc/>
        public StreamJobAffinity Affinity => StreamJobAffinity.UnityMainThread;

        /// <inheritdoc/>
        public async Task<StreamSourceOpen> OpenAsync(CancellationToken ct)
        {
#if UNITY_EDITOR
            var verify = GsplatStreamRuntime.VerifyEditorPublication ??
                throw new InvalidOperationException("Editor publication verification is unavailable.");
            // The returned lease pins this exact generation from verification through worker retirement.
            m_lease = await verify(m_pin, m_budget, ct);
#endif
            using var payload = await m_transport.FetchAsync(m_catalogUri, checked((int)m_pin.Length), ct);
            if (payload.Length != m_pin.Length)
                throw new InvalidDataException("Frozen catalog has the wrong length.");
            if (m_transport.PrepareOnWorker)
            {
                long queued = m_transport.Timestamp;
                await UnityEngine.Awaitable.BackgroundThreadAsync();
                m_transport.RecordDispatch(queued);
            }
            var digest = await HashAsync(payload, ct);
            if (!digest.AsSpan().SequenceEqual(BakedStreamIds.Hex(m_pin.Sha, 32)))
                throw new InvalidDataException("Frozen catalog SHA-256 does not match the asset pin.");
            m_index = ParseCatalog(payload, m_pin);
            if (m_index.Catalog.SourceCoordinates != m_pin.Coordinates)
                throw new InvalidDataException("Asset coordinates do not match the baked catalog.");
            foreach (var block in m_index.Blocks) m_maxBlock = Math.Max(m_maxBlock, block.StoredBytes);
            m_transport.MarkOpened();
            return new StreamSourceOpen(m_index.Catalog, m_index.Profile, new Dictionary<StreamReadUnit, string>());
        }

        // A null yield keeps the hash loop synchronous on the worker. Only the cooperative
        // reader may borrow the shared frame clock or schedule a PlayerLoop continuation.
        Task<byte[]> HashAsync(UriStreamSource.Payload payload, CancellationToken ct) =>
            BakedStreamHash.ComputeAsync(payload.Bytes, payload.Length,
                m_transport.PrepareOnWorker ? null : m_yield, ct, m_hashScratch, m_transport);

        /// <inheritdoc/>
        public StreamReadUnit ReadUnitFor(PageKey key) => new(StreamReadKind.BakedBlock, m_index.Find(key).Block);

        /// <inheritdoc/>
        public long WaveBytes(int pageCapacity, int requestedPages)
        {
            if (pageCapacity != BakedStreamBlockCodec.PageSize || requestedPages <= 0 || requestedPages > m_rows.Length || m_maxBlock <= 0)
                throw new ArgumentOutOfRangeException(nameof(requestedPages));
            // The verified block stays alive while requested pages are copied into independent buffers.
            long pageBytes = SogStreamRawPagePacker.RequiredByteLength(pageCapacity, m_index.Profile.ShDegree);
            return m_maxBlock + 64L * 1024 + BakedStreamHash.ChunkBytes + requestedPages * pageBytes;
        }

        /// <inheritdoc/>
        public async Task<PreparedStreamPage[]> ReadBatchAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct)
        {
            bool retain = m_continue;
            m_continue = false;
            bool success = false;
            try
            {
                var result = await PrepareAsync(unit, keys, ct);
                success = true;
                return result;
            }
            finally
            {
                m_transport.Preparation?.Withdraw(m_transport);
                if (!success || !retain) EndReadRun();
            }
        }

        async Task<PreparedStreamPage[]> PrepareAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (unit.Kind != StreamReadKind.BakedBlock || unit.Index >= m_index.Blocks.Length || keys.Count < 1 || keys.Count > m_rows.Length)
                throw new InvalidDataException("Invalid baked page wave.");
            var row = m_index.Blocks[unit.Index];
            var pages = m_rows;
            for (int i = 0; i < keys.Count; ++i)
            {
                pages[i] = m_index.Find(keys[i]);
                if (pages[i].Block != unit.Index) throw new InvalidDataException("Baked wave mixes read units.");
                for (int j = 0; j < i; ++j)
                    if (pages[j].Key.Equals(keys[i])) throw new InvalidDataException("Duplicate baked page.");
            }

            // Requests identify only the validated block index. The frozen catalog never supplies a
            // path or physical slot, and the entire borrowed payload is verified before any page transfer.
            // This instance owns a single pinned catalog. Block indices cannot cross generations.
            bool missing = Active.Block == null || Active.Index != unit.Index;
            if (missing)
            {
                EndReadRun();
                var uri = UriStreamSource.ResolveResource(m_catalogUri, BakedStreamIds.BlockName(unit.Index));
                Active.Block = await m_transport.FetchAsync(uri, row.StoredBytes, ct);
                if (Active.Block.Length != row.StoredBytes) throw new InvalidDataException("Baked block is truncated.");
            }

            // One handoff per wave, including a verified cache hit. The enclosing read owns
            // the block, row scratch and pages until this task has completed.
            if (m_transport.PrepareOnWorker)
            {
                long queued = m_transport.Timestamp;
                await UnityEngine.Awaitable.BackgroundThreadAsync();
                m_transport.RecordDispatch(queued);
            }
            if (missing)
            {
                var digest = await HashAsync(Active.Block, ct);
                if (!digest.AsSpan().SequenceEqual(row.Sha)) throw new InvalidDataException("Baked block SHA-256 mismatch.");
                VerifyBlock(Active.Block, m_index, unit.Index);
                Active.Index = unit.Index;
                if (m_transport.TrackReads)
                {
                    ++m_transport.BlockChecks;
                    m_transport.PeakBuffers = Math.Max(m_transport.PeakBuffers, Active.Block.Capacity);
                }
            }
            else if (m_transport.TrackReads) ++m_transport.Reuses;
            var prepared = new PreparedStreamPage[keys.Count];
            try
            {
                for (int i = 0; i < keys.Count; ++i)
                {
                    ct.ThrowIfCancellationRequested();
                    while (!m_transport.TryPrepare()) await m_yield(ct);
                    using (new StreamPreparationBudget.Step(m_transport.Preparation))
                    {
                        var p = pages[i];
                        var page = new PreparedStreamPage(p.Key, m_index.ValidCount(p.Key), m_index.Profile.ShDegree, m_index.Profile.Antialiased);
                        prepared[i] = page;
                        using (s_copyMarker.Auto())
                            CopyPage(Active.Block, p, page);
                    }
#if UNITY_WEBGL && !UNITY_EDITOR
                    // Direct readers without a session clock still need a bounded fallback.
                    if (m_transport.Preparation == null && i + 1 < keys.Count) await m_yield(ct);
#endif
                }
                return prepared;
            }
            catch
            {
                foreach (var p in prepared) p?.Dispose();
                throw;
            }
        }

        static unsafe BakedStreamIndex ParseCatalog(UriStreamSource.Payload p, StreamPublishedPin pin) =>
            BakedStreamCatalogCodec.Read(new ReadOnlySpan<byte>(p.Bytes.GetUnsafeReadOnlyPtr(), p.Length), pin.Dataset, pin.Generation);

        static unsafe void VerifyBlock(UriStreamSource.Payload p, BakedStreamIndex index, int block) =>
            BakedStreamBlockCodec.Verify(new ReadOnlySpan<byte>(p.Bytes.GetUnsafeReadOnlyPtr(), p.Length), index, block);

        static unsafe void CopyPage(UriStreamSource.Payload p, BakedPageRow row, PreparedStreamPage page) =>
            new ReadOnlySpan<byte>((byte*)p.Bytes.GetUnsafeReadOnlyPtr() + row.Offset, row.Bytes).CopyTo(page.Writable);

        /// <inheritdoc/>
        public void AbortPendingOnMainThread() => m_transport.Abort();

        /// <inheritdoc/>
        public void Dispose()
        {
            EndReadRun();
#if UNITY_EDITOR
            m_lease?.Dispose();
            m_lease = null;
#endif
            m_index = null;
        }
    }
}
