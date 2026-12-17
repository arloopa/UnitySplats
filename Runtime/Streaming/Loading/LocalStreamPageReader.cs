// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Gsplat.Streaming
{
    internal sealed class PreparedStreamPage : IDisposable
    {
        internal readonly PageKey Key;
        internal readonly int Count;
        NativeArray<byte> m_bytes;

        internal PreparedStreamPage(PageKey key, int count, int degree, bool aa)
        {
            Key = key;
            Count = count;
            m_bytes = new NativeArray<byte>(SogStreamRawPagePacker.RequiredByteLength(count, (byte)degree),
                Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                SogStreamRawPagePacker.WritePageHeader(key, count, (byte)degree, aa, Writable);
            }
            catch
            {
                m_bytes.Dispose();
                throw;
            }
        }

        internal unsafe Span<byte> Writable => new(m_bytes.GetUnsafePtr(), m_bytes.Length);

        NamedPlanes Planes => new(m_bytes, Count);

        internal NativeArray<float3> Centers => Planes.Read<float3>(32, 12);

        internal NativeArray<uint3> Core => Planes.Read<uint3>(32 + Count * 12, 12);

        internal NativeArray<uint2> Sh1 => Planes.Read<uint2>(32 + Count * 24, 8);

        internal NativeArray<uint4> Sh2 => Planes.Read<uint4>(32 + Count * 32, 16);

        internal NativeArray<uint4> Sh3 => Planes.Read<uint4>(32 + Count * 48, 16);

        public void Dispose()
        {
            if (m_bytes.IsCreated)
                m_bytes.Dispose();
        }

        readonly struct NamedPlanes
        {
            readonly NativeArray<byte> m_data;
            readonly int m_count;

            internal NamedPlanes(NativeArray<byte> data, int count)
            {
                m_data = data;
                m_count = count;
            }

            internal NativeArray<T> Read<T>(int offset, int stride) where T : struct
            {
                int length = m_count * stride;
                return offset + length <= m_data.Length ? m_data.GetSubArray(offset, length).Reinterpret<T>(1) : default;
            }
        }
    }

    internal sealed class LocalStreamPageReader
    {
        readonly RawStreamHeaderCache m_headers = new();
        readonly IRawStreamInput m_source;
        readonly StreamCatalog m_catalog;
        readonly int m_pageCapacity;
        internal StreamInput Active = new();
        internal long Decodes, Reuses, Drops, PeakBuffers, RejectedPeak;
        int m_nextPlane, m_packed;
        long m_limit;
        bool m_continue;

        internal void BeginWave(int file, bool more, long budget)
        {
            m_limit = StreamCapacityPlanner.RawBufferLimit(budget);
            if (Active.Index != file || Active.PlaneBytes > m_limit) Active.Clear();
            Active.Index = file;
            m_continue = more;
        }

        internal void EndRun()
        {
            Active.Clear();
            m_continue = false;
        }

        internal LocalStreamPageReader(IRawStreamInput source, StreamCatalog catalog, int pageCapacity)
        {
            m_source = source;
            m_catalog = catalog;
            m_pageCapacity = pageCapacity;
        }

        internal SogStreamShardHeader ReadHeader(int file, CancellationToken ct)
        {
            var header = ReadMetadata(file, ct);
            if (header.ShDegree < 0)
            {
                // Older encoders omit bands. Only these require a palette request during pool admission.
                using var encoded = ReadEncoded(m_catalog.Filenames[file], header.ShFiles[0], ct);
                RawStreamPageSource.ReadPaletteLayout(header, encoded, encoded.Length);
            }
            return header;
        }

        SogStreamShardHeader ReadMetadata(int file, CancellationToken ct)
        {
            string metadata = m_catalog.Filenames[file];
            using var bytes = m_source.Read(metadata, LocalStreamSource.MaxMetadataBytes, ct);
            var header = m_headers.Read(file, m_catalog.Model, bytes, bytes.Length);
            RawStreamPageSource.ValidateShardCount(m_catalog, file, header.Count);
            return header;
        }

        internal PreparedStreamPage[] ReadBatch(int file, IReadOnlyList<PageKey> keys, SogStreamShardHeader profile,
            CancellationToken ct)
        {
            // Only a runtime BeginWave can extend ownership. Baking and inventory must
            // read every dependency even when several consecutive batches share a file.
            if (Active.Index != file) EndRun();
            m_nextPlane = m_packed = 0;
            bool success = false;
            try
            {
                var result = PackBatch(file, keys, profile, ct);
                success = true;
                return result;
            }
            finally
            {
                if (!success || !m_continue) EndRun();
                m_continue = false;
            }
        }

        PreparedStreamPage[] PackBatch(int file, IReadOnlyList<PageKey> keys, SogStreamShardHeader profile,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var header = Active.Header ?? ReadMetadata(file, ct);
            if (Active.Header != null) ++Reuses;
            if (!header.MatchesProfile(profile))
                throw new InvalidDataException("The shard's effective SH/AA profile differs from the session profile.");

            var result = new PreparedStreamPage[keys.Count];
            try
            {
                for (int i = 0; i < keys.Count; ++i)
                {
                    var key = keys[i];
                    long remaining = header.Count - (long)key.PageInFile * m_pageCapacity;
                    if (key.FileIndex != file || remaining <= 0)
                        throw new InvalidDataException("A page request is outside its declared shard.");
                    int count = (int)Math.Min(m_pageCapacity, remaining);
                    result[i] = new PreparedStreamPage(key, count, profile.ShDegree, header.Antialiased);
                }

                string metadata = m_catalog.Filenames[file];
                var size = PackCore(metadata, header, result, ct);
                Packed();
                PackCenters(metadata, header, result, size.width, size.height, ct);
                Packed();
                if (profile.ShDegree > 0)
                    PackSh(metadata, header, result, size.width, size.height, ct);
                if (m_continue) Active.Header = header;
                return result;
            }
            catch
            {
                foreach (var page in result)
                    page?.Dispose();
                throw;
            }
        }

        (int width, int height) PackCore(string metadata, SogStreamShardHeader header, PreparedStreamPage[] pages,
            CancellationToken ct)
        {
            var scales = ReadImage(metadata, header.ScalesFile, ct, out int w, out int h);
            var quats = ReadImage(metadata, header.QuatsFile, ct, out int qw, out int qh);
            var sh0 = ReadImage(metadata, header.Sh0File, ct, out int sw, out int sh);
            CheckSize(w, h, qw, qh, header.Count);
            CheckSize(w, h, sw, sh, header.Count);
            foreach (var page in pages)
            {
                ct.ThrowIfCancellationRequested();
                SogStreamRawPagePacker.PackSogCore(Rgba(scales, w, h), Rgba(quats, w, h), Rgba(sh0, w, h),
                    header.ScaleCodebook, header.Sh0Codebook, m_catalog.SourceCoordinates,
                    page.Key, page.Count, m_pageCapacity, page.Writable, header.Legacy);
            }
            return (w, h);
        }

        void PackCenters(string metadata, SogStreamShardHeader header, PreparedStreamPage[] pages,
            int w, int h, CancellationToken ct)
        {
            var low = ReadImage(metadata, header.MeansFiles[0], ct, out int lw, out int lh);
            var high = ReadImage(metadata, header.MeansFiles[1], ct, out int hw, out int hh);
            CheckSize(w, h, lw, lh, header.Count);
            CheckSize(w, h, hw, hh, header.Count);
            foreach (var page in pages)
            {
                ct.ThrowIfCancellationRequested();
                SogStreamRawPagePacker.PackSogCenters(Rgba(low, w, h), Rgba(high, w, h), header.MeansMin,
                    header.MeansMax, m_catalog.SourceCoordinates, page.Key, page.Count, m_pageCapacity, page.Writable);
            }
        }

        void PackSh(string metadata, SogStreamShardHeader header, PreparedStreamPage[] pages,
            int w, int h, CancellationToken ct)
        {
            var centroids = ReadImage(metadata, header.ShFiles[0], ct, out int cw, out int ch, header);
            var labels = ReadImage(metadata, header.ShFiles[1], ct, out int lw, out int lh);
            CheckSize(w, h, lw, lh, header.Count);
            foreach (var page in pages)
            {
                ct.ThrowIfCancellationRequested();
                SogStreamRawPagePacker.PackSogSh(Rgba(centroids, cw, ch), Rgba(labels, w, h), header.ShCodebook,
                    m_catalog.SourceCoordinates, page.Key, page.Count, m_pageCapacity, page.Writable, header.PaletteCount);
            }
        }

        static unsafe SogStreamRgbaImage Rgba(NativeArray<byte> pixels, int w, int h) =>
            new(new ReadOnlySpan<byte>(pixels.GetUnsafeReadOnlyPtr(), pixels.Length), w, h, false);

        NativeArray<byte> ReadEncoded(string metadata, string image, CancellationToken ct)
        {
            string dir = metadata.Substring(0, metadata.LastIndexOf('/') + 1);
            return m_source.Read(dir + StreamCatalog.NormalizeReference(image), LocalStreamSource.MaxImageBytes, ct);
        }

        void Packed()
        {
            m_packed = m_nextPlane;
            if (!m_continue) Active.ReleaseThrough(m_packed);
        }

        internal void CheckPeak(long additional)
        {
            long demand = Active.PlaneBytes + additional;
            if (m_continue && demand > m_limit)
            {
                // Only completed groups may be released while the worker has borrowed views.
                m_continue = false;
                ++Drops;
                RejectedPeak = Math.Max(RejectedPeak, demand);
                Active.ReleaseThrough(m_packed);
            }
            PeakBuffers = Math.Max(PeakBuffers, Active.PlaneBytes + additional);
        }

        NativeArray<byte> ReadImage(string metadata, string image, CancellationToken ct, out int width, out int height,
            SogStreamShardHeader palette = null)
        {
            int slot = m_nextPlane++;
            if (Active.Planes[slot] is RgbaOwner hit)
            {
                width = hit.Width;
                height = hit.Height;
                return hit.Bytes;
            }
            // Local reads allocate the exact file length. Until it is known, bound the
            // allocation by the same validated per-image maximum as the source.
            CheckPeak(LocalStreamSource.MaxImageBytes);
            using var encoded = ReadEncoded(metadata, image, ct);
            if (palette != null) RawStreamPageSource.ReadPaletteLayout(palette, encoded, encoded.Length);
            var pixels = LocalStreamSource.DecodeWebp(encoded, ct, out width, out height, this);
            Active.Planes[slot] = new RgbaOwner(pixels, width, height);
            Active.PlaneBytes += pixels.Length;
            ++Decodes;
            return pixels;
        }

        static void CheckSize(int width, int height, int actualWidth, int actualHeight, int count)
        {
            if (actualWidth != width || actualHeight != height || (long)width * height < count)
                throw new InvalidDataException("The SOG base image dimensions do not match or cannot address all source points.");
        }
    }
}
