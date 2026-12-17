// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using unity.libwebp;

namespace Gsplat.Streaming
{
    internal abstract class RawStreamPageSource : IStreamPageSource
    {
        protected readonly SourceCoordinates Coordinates;
        protected StreamCatalog Catalog;
        protected SogStreamShardHeader Profile;

        protected RawStreamPageSource(SourceCoordinates coordinates) => Coordinates = coordinates;

        /// <inheritdoc/>
        public abstract StreamJobAffinity Affinity { get; }
        /// <inheritdoc/>
        public abstract Task<StreamSourceOpen> OpenAsync(CancellationToken ct);
        /// <inheritdoc/>
        public abstract Task<PreparedStreamPage[]> ReadBatchAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct);
        /// <inheritdoc/>
        public virtual void AbortPendingOnMainThread() { }
        /// <inheritdoc/>
        public virtual void Dispose() { }
        /// <inheritdoc/>
        public StreamReadUnit ReadUnitFor(PageKey key) => StreamReadUnit.Raw(checked((int)key.FileIndex));
        /// <inheritdoc/>
        public long WaveBytes(int pageCapacity, int requestedPages) => StreamCapacityPlanner.DecodeWaveBytes(
            pageCapacity, requestedPages, checked((byte)(Profile ?? throw new InvalidOperationException("Probe before pricing pages.")).ShDegree));

        // Each mandatory attribute plane stores at least one RGBA pixel per splat. This is a
        // necessary bound for raw decode, not a point limit on whole scenes or frozen catalogs.
        const int MaxShardPoints = LocalStreamSource.MaxRgbaBytes / 4;

        internal static StreamCatalog ParseManifest(string json, SourceCoordinates coordinates)
        {
            var catalog = StreamCatalog.Parse(json, coordinates);
            // Check the furthest referenced point, not just the sum of range lengths. Even a
            // tiny manifest could otherwise expand an impossible range into a huge page table.
            for (int file = 0; file < catalog.Filenames.Length; ++file)
            {
                int required = catalog.RequiredFilePoints(file);
                if (required > MaxShardPoints)
                    throw new FormatException($"Raw shard '{catalog.Filenames[file]}' requires at least {required:N0} points, " +
                        $"exceeding the RGBA decode limit of {MaxShardPoints:N0} points per shard.");
            }
            return catalog;
        }

        internal static void ValidateShardCount(StreamCatalog catalog, int file, int count)
        {
            // A file may contain unreferenced tail points. Check the actual header separately so
            // one unreadable shard cannot supply the session profile or disqualify healthy siblings.
            if (count > MaxShardPoints)
                throw new FormatException($"Raw shard '{catalog.Filenames[file]}' declares {count:N0} points, " +
                    $"exceeding the RGBA decode limit of {MaxShardPoints:N0} points per shard.");
            catalog.ValidateFileSplatCount(file, checked((uint)count));
        }

        // Web's receive buffer is larger than the payload: pass its actual byte length to the codec.
        // The palette is bounded from its compressed header without decoding pixels during an open.
        internal static unsafe void ReadPaletteLayout(SogStreamShardHeader header, NativeArray<byte> encoded, int length)
        {
            int w, h;
            if (length <= 0 || length > encoded.Length || NativeLibwebp.WebPGetInfo(
                (byte*)encoded.GetUnsafeReadOnlyPtr(), (UIntPtr)(uint)length, &w, &h) == 0)
                throw new InvalidDataException("Invalid SOG SH centroid WebP header.");
            header.ResolvePalette(w, h);
        }

        protected async Task<StreamSourceOpen> ProbeAsync(string manifest, Func<int, Task<SogStreamShardHeader>> read,
            string engine, CancellationToken ct, UriStreamSource transport = null)
        {
            if (transport?.PrepareOnWorker == true)
            {
                long queued = transport.Timestamp;
                await UnityEngine.Awaitable.BackgroundThreadAsync();
                transport.RecordDispatch(queued);
            }
            ct.ThrowIfCancellationRequested();
            Catalog = ParseManifest(manifest, Coordinates);
            var floor = PlayCanvasLodSelector.BuildFloor(Catalog, LocalStreamSession.PageCapacity);
            var coarse = new SortedSet<int>(floor.FileIndices);
            var failed = new SortedDictionary<StreamReadUnit, string>();
            string firstFailure = null;
            // Fixed FileIndex and coarse-first probe preserve the original profile even when a worker
            // finishes in a different order. Fine files are probed only if the floor lacks any good header.
            foreach (int file in coarse)
                await Inspect(file);
            if (Profile == null)
            {
                var fallback = new SortedSet<int>();
                foreach (var node in Catalog.Nodes)
                    if (node.LodRange.IsPresent && !coarse.Contains(node.LodRange.FileIndex))
                        fallback.Add(node.LodRange.FileIndex);
                foreach (int file in fallback)
                {
                    await Inspect(file);
                    if (Profile != null) break;
                }
            }
            if (Profile == null)
                throw new InvalidDataException($"The catalog contains no readable {engine} SOG v1/v2 SH0–SH3 source profile. " +
                    $"Failed shards: {failed.Count}. First failure: {firstFailure}");
            return new StreamSourceOpen(Catalog, new StreamDrawProfile((byte)Profile.ShDegree, Profile.Antialiased), failed);

            async Task Inspect(int file)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var header = await read(file);
                    if (header.ShDegree < 0 || Profile != null && !header.MatchesProfile(Profile))
                        throw new InvalidDataException($"The shard does not match the {engine} SH/AA session profile.");
                    Profile ??= header;
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is FormatException ||
                    ex is NotSupportedException || ex is ArgumentException || ex is UnauthorizedAccessException ||
                    ex is OverflowException)
                {
                    string detail = $"{Catalog.Filenames[file]}: {ex.Message}";
                    firstFailure ??= detail;
                    failed.Add(StreamReadUnit.Raw(file), detail);
                }
            }
        }
    }

    internal sealed class LocalRawPageSource : RawStreamPageSource, IStreamInputSource
    {
        readonly IRawStreamInput m_input;
        LocalStreamPageReader m_reader;

        internal LocalRawPageSource(IRawStreamInput input, SourceCoordinates coordinates) : base(coordinates)
        {
            m_input = input;
        }

        /// <inheritdoc/>
        public override StreamJobAffinity Affinity => StreamJobAffinity.WorkerOnly;

        /// <inheritdoc/>
        public override Task<StreamSourceOpen> OpenAsync(CancellationToken ct) =>
            ProbeAsync(RawStreamBytes.ReadText(m_input, "lod-meta.json", LocalStreamSource.MaxCatalogBytes, ct),
                file => Task.FromResult((m_reader ??=
                new LocalStreamPageReader(m_input, Catalog, LocalStreamSession.PageCapacity)).ReadHeader(file, ct)), "local", ct);

        /// <inheritdoc/>
        public override Task<PreparedStreamPage[]> ReadBatchAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct) =>
            Task.FromResult(m_reader.ReadBatch(unit.Index, keys, Profile, ct));

        /// <inheritdoc/>
        public override void Dispose()
        {
            EndReadRun();
            m_input.Dispose();
        }

        internal LocalStreamPageReader Reader => m_reader;

        /// <inheritdoc/>
        public StreamInput Active { get => m_reader.Active; set => m_reader.Active = value; }

        /// <inheritdoc/>
        public void BeginWave(StreamReadUnit unit, bool hasMore, long waveBudget) =>
            m_reader.BeginWave(unit.Index, hasMore, waveBudget);

        /// <inheritdoc/>
        public void EndReadRun() => m_reader?.EndRun();
    }

    internal sealed class UriRawPageSource : RawStreamPageSource, IStreamReadRun
    {
        readonly UriStreamSource m_input;

        internal UriRawPageSource(UriStreamSource input, SourceCoordinates coordinates) : base(coordinates) => m_input = input;

        /// <inheritdoc/>
        public override StreamJobAffinity Affinity => StreamJobAffinity.UnityMainThread;

        /// <inheritdoc/>
        public override async Task<StreamSourceOpen> OpenAsync(CancellationToken ct)
        {
            var opened = await ProbeAsync(await m_input.ReadCatalogAsync(ct), file => m_input.ReadHeaderAsync(Catalog, file, ct), "URI", ct, m_input);
            m_input.MarkOpened();
            return opened;
        }

        /// <inheritdoc/>
        public UriStreamSource Transport => m_input;
        /// <inheritdoc/>
        public StreamInput Active { get => m_input.Active; set => m_input.Active = value; }
        /// <inheritdoc/>
        public void BeginWave(StreamReadUnit unit, bool hasMore, long waveBudget) =>
            m_input.BeginRawWave(unit.Index, hasMore, StreamCapacityPlanner.RawBufferLimit(waveBudget));

        /// <inheritdoc/>
        public void EndReadRun() => m_input.EndRawRun();

        /// <inheritdoc/>
        public override void Dispose() => EndReadRun();

        /// <inheritdoc/>
        public override Task<PreparedStreamPage[]> ReadBatchAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct) =>
            m_input.ReadBatchAsync(Catalog, unit.Index, keys, Profile, LocalStreamSession.PageCapacity, ct);

        /// <inheritdoc/>
        public override void AbortPendingOnMainThread() => m_input.Abort();
    }
}
