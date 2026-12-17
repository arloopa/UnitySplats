// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using unity.libwebp;
using unity.libwebp.Interop;

namespace Gsplat.Streaming
{
    internal sealed partial class UriStreamSource
    {
        static readonly Unity.Profiling.ProfilerMarker s_decode = new("Gsplat.Stream.DecodeWebP");
        static readonly Unity.Profiling.ProfilerMarker s_core = new("Gsplat.Stream.PackCore");
        static readonly Unity.Profiling.ProfilerMarker s_centers = new("Gsplat.Stream.PackCenters");
        static readonly Unity.Profiling.ProfilerMarker s_sh = new("Gsplat.Stream.PackSH");

        // A run is private to one open source. The session owns the page slots; these planes
        // are borrowed only while packing and never escape into the returned pages.
        enum Plane { Scales, Quats, Sh0, Low, High, Centroids, Labels }
        internal StreamInput Active = new();
        int m_packedPlanes;
        bool m_yieldBeforePack;
        // One active wave per reader. Freeze only the requested prefix across suspensions.
        readonly PageKey[] m_frozen = new PageKey[StreamCapacityPlanner.MaxWavePages];

        // Keep the decode-to-pack boundary. Once admitted, measure actual pack work only,
        // never a network wait, an await continuation or the previous frame interval.
        bool CanPack(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (PrepareOnWorker) return true;
            if (m_yieldBeforePack)
            {
                m_yieldBeforePack = false;
                return false;
            }
            if (Preparation != null) return TryPrepare();
            // Standalone readers have no domain clock. Keep their one-step cadence.
            m_yieldBeforePack = true;
            return true;
        }

        long m_bufferLimit;
        bool m_hasMore, m_retain;
        int m_lastRejectedFile = -1;
        internal bool ReopenedAfterDrop { get; private set; }

        // A continuation hint can survive a failed retention attempt. Expose only a complete
        // verified plane set, after the session has joined the job and before the next BeginWave.
        internal StreamReadUnit? ReusableRaw(long limit) =>
            Active.Header != null && Active.Index >= 0 && Active.PlaneBytes > 0 && Active.PlaneBytes <= limit
                ? StreamReadUnit.Raw(Active.Index) : null;

        internal void BeginRawWave(int file, bool hasMore, long bufferLimit)
        {
            if (file != Active.Index || Active.PlaneBytes > bufferLimit) EndRawRun();
            if (TrackReads && file == m_lastRejectedFile && Active.Header == null)
                ReopenedAfterDrop = true;
            Active.Index = file;
            m_hasMore = hasMore;
            m_bufferLimit = bufferLimit;
        }

        internal void EndRawRun()
        {
            Active.Clear();
            m_hasMore = m_retain = false;
            m_packedPlanes = 0;
        }

        void Packed(Plane last)
        {
            m_packedPlanes = (int)last + 1;
            if (!m_retain) Active.ReleaseThrough(m_packedPlanes);
        }

        void CheckBuffers(long additional)
        {
            // Only earlier, fully packed groups are optional. Drop them before allocating the
            // next input/output, then finish the current batch using the original group lifetimes.
            if (m_retain && Active.PlaneBytes + additional > m_bufferLimit)
            {
                long demand = Active.PlaneBytes + additional;
                m_retain = false;
                Active.ReleaseThrough(m_packedPlanes);
                if (TrackReads)
                {
                    ++BudgetDrops;
                    m_lastRejectedFile = Active.Index;
                    RejectedPeak = Math.Max(RejectedPeak, demand);
                    RejectedLimit = m_bufferLimit;
                }
            }
            if (TrackReads) PeakBuffers = Math.Max(PeakBuffers, Active.PlaneBytes + additional);
        }

        internal async Task<PreparedStreamPage[]> ReadBatchAsync(StreamCatalog catalog, int file,
            IReadOnlyList<PageKey> keys, SogStreamShardHeader profile, int pageCapacity, CancellationToken ct)
        {
            bool success = false;
            try
            {
                if (file != Active.Index) EndRawRun();
                m_yieldBeforePack = true;
                m_retain = m_hasMore;
                m_hasMore = false;
                m_packedPlanes = 0;
                var pages = await PackBatchAsync(catalog, file, keys, profile, pageCapacity, ct);
                success = true;
                return pages;
            }
            finally
            {
                Preparation?.Withdraw(this);
                if (!success || !m_retain) EndRawRun();
            }
        }

        async Task<PreparedStreamPage[]> PackBatchAsync(StreamCatalog catalog, int file,
            IReadOnlyList<PageKey> keys, SogStreamShardHeader profile, int pageCapacity, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (pageCapacity <= 0 || pageCapacity > LocalStreamSession.PageCapacity)
                throw new ArgumentOutOfRangeException(nameof(pageCapacity));
            if (keys == null || keys.Count == 0 || keys.Count > StreamCapacityPlanner.MaxWavePages)
                throw new ArgumentException("A URI wave must contain one bounded batch of pages.", nameof(keys));
            if (profile == null || profile.ShDegree < 0 || profile.ShDegree > 3)
                throw new InvalidDataException("A URI page wave needs a resolved SOG session profile.");

            // The caller borrows a single wave from the session. Freeze input before the first suspension;
            // a later TARGET cannot mutate this request into a different file or duplicate its slot claims.
            var frozen = m_frozen;
            int count = keys.Count;
            for (int i = 0; i < count; ++i)
            {
                var key = keys[i];
                if (file < 0 || key.FileIndex != (uint)file)
                    throw new InvalidDataException("A URI page wave must have distinct keys from one source shard.");
                for (int j = 0; j < i; ++j)
                    if (frozen[j].Equals(key)) throw new InvalidDataException("Duplicate URI page key.");
                frozen[i] = key;
            }
            var header = Active.Header ?? await ReadMetadataAsync(catalog, file, ct);
            if (TrackReads && Active.Header != null) ++Reuses;
            if (!header.MatchesProfile(profile))
                throw new InvalidDataException("The URI shard does not match the SH/AA session profile.");

            // The outer read resumes on Unity for cleanup. Keep a warm wave entirely on one
            // worker and return to Unity only for requests missing from the borrowed planes.
            if (PrepareOnWorker)
            {
                long queued = Timestamp;
                await UnityEngine.Awaitable.BackgroundThreadAsync();
                RecordDispatch(queued);
            }
            ct.ThrowIfCancellationRequested();
            var pages = new PreparedStreamPage[count];
            try
            {
                for (int i = 0; i < count; ++i)
                {
                    long remaining = header.Count - (long)frozen[i].PageInFile * pageCapacity;
                    if (remaining <= 0)
                        throw new InvalidDataException("A URI page request is outside its declared shard.");
                    pages[i] = new PreparedStreamPage(frozen[i], (int)Math.Min(remaining, pageCapacity), profile.ShDegree, header.Antialiased);
                }
                string metadata = catalog.Filenames[file];
                string directory = Active.Header == null ? metadata.Substring(0, metadata.LastIndexOf('/') + 1) : null;
                int width, height;
                {
                    var scales = Active.Planes[(int)Plane.Scales] ?? await ReadImageAsync(Plane.Scales, directory, header.ScalesFile, ct);
                    var quats = Active.Planes[(int)Plane.Quats] ?? await ReadImageAsync(Plane.Quats, directory, header.QuatsFile, ct);
                    var sh0 = Active.Planes[(int)Plane.Sh0] ?? await ReadImageAsync(Plane.Sh0, directory, header.Sh0File, ct);
                    width = scales.Width;
                    height = scales.Height;
                    ValidateSize(quats, width, height, header.Count);
                    ValidateSize(sh0, width, height, header.Count);
                    foreach (var page in pages)
                    {
                        while (!CanPack(ct)) await YieldAsync(ct);
                        using (new StreamPreparationBudget.Step(Preparation))
                        using (s_core.Auto())
                            PackCore(scales, quats, sh0, header, catalog.SourceCoordinates, page, pageCapacity);
                    }
                }
                Packed(Plane.Sh0);
                {
                    var low = Active.Planes[(int)Plane.Low] ?? await ReadImageAsync(Plane.Low, directory, header.MeansFiles[0], ct);
                    var high = Active.Planes[(int)Plane.High] ?? await ReadImageAsync(Plane.High, directory, header.MeansFiles[1], ct);
                    ValidateSize(low, width, height, header.Count);
                    ValidateSize(high, width, height, header.Count);
                    foreach (var page in pages)
                    {
                        while (!CanPack(ct)) await YieldAsync(ct);
                        using (new StreamPreparationBudget.Step(Preparation))
                        using (s_centers.Auto())
                            PackCenters(low, high, header, catalog.SourceCoordinates, page, pageCapacity);
                    }
                }
                Packed(Plane.High);
                if (profile.ShDegree > 0)
                {
                    // Only labels from requested pages are unpacked; Web uses the same bytes as raw/baked.
                    var centroids = Active.Planes[(int)Plane.Centroids] ?? await ReadImageAsync(Plane.Centroids, directory, header.ShFiles[0], ct, header);
                    var labels = Active.Planes[(int)Plane.Labels] ?? await ReadImageAsync(Plane.Labels, directory, header.ShFiles[1], ct);
                    ValidateSize(labels, width, height, header.Count);
                    foreach (var page in pages)
                    {
                        while (!CanPack(ct)) await YieldAsync(ct);
                        using (new StreamPreparationBudget.Step(Preparation))
                        using (s_sh.Auto())
                            PackSh(centroids, labels, header, catalog.SourceCoordinates, page, pageCapacity);
                    }
                }
                if (m_retain) Active.Header = header;
                return pages;
            }
            catch
            {
                foreach (var page in pages) page?.Dispose();
                throw;
            }
        }

        async Task<RgbaOwner> ReadImageAsync(Plane plane, string directory, string file, CancellationToken ct, SogStreamShardHeader palette = null)
        {
            // Normalize the image on its own as well: a leading URL or slash must not become benign
            // merely because it was appended to a shard directory first.
            var uri = Resource(directory + StreamCatalog.NormalizeReference(file));
            CheckBuffers(LocalStreamSource.MaxImageBytes);
            if (PrepareOnWorker)
            {
                long queued = Timestamp;
                await Awaitable.MainThreadAsync();
                if (TrackReads) UnityWaitTicks += Timestamp - queued;
            }
            using var encoded = await FetchAsync(uri, LocalStreamSource.MaxImageBytes, ct);
            if (PrepareOnWorker)
            {
                long queued = Timestamp;
                await UnityEngine.Awaitable.BackgroundThreadAsync();
                RecordDispatch(queued);
            }
            else await YieldAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (palette != null) RawStreamPageSource.ReadPaletteLayout(palette, encoded.Bytes, encoded.Length);
            var size = IncrementalRgba.Dimensions(encoded);
            long output = 4L * size.width * size.height;
            if (m_retain && CanCompact(m_bufferLimit - Active.PlaneBytes, encoded.Capacity, encoded.Length, output))
            {
                CheckBuffers((long)encoded.Capacity + encoded.Length);
                encoded.Compact();
                if (TrackReads) CompactBytes += encoded.Length;
            }
            CheckBuffers(encoded.Capacity + output);
            using var decoder = new IncrementalRgba(encoded, size);
            while (true)
            {
                long start = TrackReads ? Stopwatch.GetTimestamp() : 0;
                bool done = decoder.Advance();
                if (TrackReads) DecodeTicks += Stopwatch.GetTimestamp() - start;
                if (done) break;
                // A worker can observe cancellation between codec slices without waiting for a frame.
                if (!PrepareOnWorker) await YieldAsync(ct);
                ct.ThrowIfCancellationRequested();
            }
            ct.ThrowIfCancellationRequested();
            m_yieldBeforePack = true;
            var image = decoder.TakeImage();
            Active.Planes[(int)plane] = image;
            Active.PlaneBytes += image.Bytes.Length;
            if (TrackReads) ++Decodes;
            return image;
        }

        // Copy only when unused input capacity alone would force a second full shard decode.
        internal static bool CanCompact(long available, int capacity, int length, long output) =>
            length > 0 && length < capacity && available >= (long)capacity + length &&
            output > available - capacity && output <= available - length;

        static void ValidateSize(RgbaOwner image, int w, int h, int count)
        {
            if (image.Width != w || image.Height != h || (long)w * h < count)
                throw new InvalidDataException("The URI SOG planes disagree in size or cannot address the shard.");
        }

        // Keep ref structs out of async state machines. Both paths use the same page codec and row order;
        // using browser image elements or Texture2D decoding would transform color/alpha in attribute bytes.
        static void PackCore(RgbaOwner scales, RgbaOwner quats, RgbaOwner sh0, SogStreamShardHeader header,
            SourceCoordinates coordinates, PreparedStreamPage page, int capacity) =>
            SogStreamRawPagePacker.PackSogCore(scales.View, quats.View, sh0.View, header.ScaleCodebook,
                header.Sh0Codebook, coordinates, page.Key, page.Count, capacity, page.Writable, header.Legacy);

        static void PackCenters(RgbaOwner low, RgbaOwner high, SogStreamShardHeader header,
            SourceCoordinates coordinates, PreparedStreamPage page, int capacity) =>
            SogStreamRawPagePacker.PackSogCenters(low.View, high.View, header.MeansMin, header.MeansMax,
                coordinates, page.Key, page.Count, capacity, page.Writable);

        static void PackSh(RgbaOwner centroids, RgbaOwner labels, SogStreamShardHeader header,
            SourceCoordinates coordinates, PreparedStreamPage page, int capacity) =>
            SogStreamRawPagePacker.PackSogSh(centroids.View, labels.View, header.ShCodebook,
                coordinates, page.Key, page.Count, capacity, page.Writable, header.PaletteCount);

        internal sealed unsafe class IncrementalRgba : IDisposable
        {
            const int PrefixStep = 64 * 1024;
            readonly Payload m_source;
            WebPIDecoder* m_decoder;
            RgbaOwner m_image;
            int m_visible;
            bool m_done;

            internal static (int width, int height) Dimensions(Payload source) =>
                RgbaOwner.Dimensions(source.Bytes, source.Length);

            internal IncrementalRgba(Payload source) : this(source, Dimensions(source)) { }

            internal IncrementalRgba(Payload source, (int width, int height) size)
            {
                m_source = source;
                var (w, h) = size;
                m_image = new RgbaOwner(w, h);
                try
                {
                    // MODE_RGBA means straight alpha. The similarly named MODE_rgbA premultiplies data and
                    // silently corrupts scale/color/quaternion bytes even though the rendered image looks valid.
                    m_decoder = NativeLibwebp.WebPINewRGB(WEBP_CSP_MODE.MODE_RGBA,
                        (byte*)m_image.Bytes.GetUnsafePtr(), (UIntPtr)(uint)m_image.Bytes.Length, checked(w * 4));
                    if (m_decoder == null)
                        throw new InvalidDataException("The WebP incremental decoder could not be initialized.");
                }
                catch
                {
                    m_image.Dispose();
                    throw;
                }
            }

            internal bool Advance()
            {
                if (m_done) return true;
                // Update borrows one stable native input prefix; Append would duplicate compressed bytes
                // inside libwebp. Give the browser a turn after ~2 ms or 512 KiB. A single codec call cannot
                // be preempted, so the existing decoded-image size cap remains necessary, even for tiny inputs.
                using var sample = s_decode.Auto();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 8; ++i)
                {
                    m_visible = Math.Min(m_source.Length, m_visible + PrefixStep);
                    var state = NativeLibwebp.WebPIUpdate(m_decoder, (byte*)m_source.Bytes.GetUnsafeReadOnlyPtr(),
                        (UIntPtr)(uint)m_visible);
                    if (state == VP8StatusCode.VP8_STATUS_OK)
                        return m_done = true;
                    if (state != VP8StatusCode.VP8_STATUS_SUSPENDED || m_visible == m_source.Length)
                        throw new InvalidDataException($"The WebP image is truncated or unsupported ({state}).");
                    if (Stopwatch.GetTimestamp() - start >= Stopwatch.Frequency / 500) break;
                }
                return false;
            }

            internal RgbaOwner TakeImage()
            {
                if (!m_done || !m_image.Bytes.IsCreated)
                    throw new InvalidOperationException("Only a fully decoded WebP image can be transferred once.");
                // Transfer only after the codec gives up its external output pointer: the new owner may
                // immediately upload or dispose these pixels without waiting for this reader's scope to end.
                NativeLibwebp.WebPIDelete(m_decoder);
                m_decoder = null;
                var image = m_image;
                m_image = default;
                return image;
            }

            public void Dispose()
            {
                if (m_decoder != null)
                {
                    NativeLibwebp.WebPIDelete(m_decoder);
                    m_decoder = null;
                }
                m_image.Dispose();
                m_image = default;
            }
        }
    }
}
