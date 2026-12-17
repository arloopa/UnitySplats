// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Streaming;
using Unity.Collections;

namespace Gsplat.Formats
{
    internal static class BakedStreamIds
    {
        internal static string CatalogPath(string dataset, string generation)
        {
            _ = Hex(dataset, 16);
            _ = Hex(generation, 16);
            return $"UnitySplats/{dataset}/{generation}/catalog.bin";
        }

        internal static string BlockName(int index) => "block_" + index.ToString("D4", CultureInfo.InvariantCulture) + ".bin";

        internal static byte[] Hex(string value, int length)
        {
            if (value == null || value.Length != length * 2) throw new InvalidDataException("Invalid baked identity length.");
            var bytes = new byte[length];
            for (int i = 0; i < length; ++i)
                bytes[i] = (byte)((Nibble(value[2 * i]) << 4) | Nibble(value[2 * i + 1]));
            return bytes;

            static int Nibble(char c) => c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10
                : throw new InvalidDataException("Baked identities must use lowercase hexadecimal.");
        }

        internal static string Hex(ReadOnlySpan<byte> value)
        {
            const string digits = "0123456789abcdef";
            var chars = new char[value.Length * 2];
            for (int i = 0; i < value.Length; ++i)
            {
                chars[2 * i] = digits[value[i] >> 4];
                chars[2 * i + 1] = digits[value[i] & 15];
            }
            return new string(chars);
        }
    }

    internal static class BakedStreamBlockCodec
    {
        internal const int HeaderBytes = 64, MaxBytes = 2 * 1024 * 1024;
        internal const int Envelope = 1, Layout = 1, PageSize = 4096;

        internal static void WriteHeader(Span<byte> destination, string dataset, string generation, int block, int bytes)
        {
            if (destination.Length < HeaderBytes || block < 0 || bytes <= HeaderBytes || bytes > MaxBytes)
                throw new ArgumentOutOfRangeException(nameof(bytes));
            var head = destination.Slice(0, HeaderBytes);
            head.Clear();
            head[0] = 0x47; head[1] = 0x53; head[2] = 0x42; head[3] = 0x4c;
            Set(head, 4, Envelope); Set(head, 8, HeaderBytes); Set(head, 12, Layout);
            BakedStreamIds.Hex(dataset, 16).AsSpan().CopyTo(head.Slice(16, 16));
            BakedStreamIds.Hex(generation, 16).AsSpan().CopyTo(head.Slice(32, 16));
            Set(head, 48, block); Set(head, 52, bytes - HeaderBytes);
        }

        internal static void Verify(ReadOnlySpan<byte> bytes, BakedStreamIndex index, int block)
        {
            var row = index.Blocks[block];
            if (bytes.Length != row.StoredBytes || bytes.Length <= HeaderBytes || bytes.Length > MaxBytes)
                throw new InvalidDataException("Baked block length does not match its index.");
            Span<byte> expected = stackalloc byte[HeaderBytes];
            WriteHeader(expected, index.Dataset, index.Generation, block, bytes.Length);
            if (!bytes.Slice(0, HeaderBytes).SequenceEqual(expected))
                throw new InvalidDataException("Baked block identity, version, or reserved fields do not match.");

            // A verified SHA is not a substitute for structural checks. Validate every indexed GSPG
            // in the returned byte span, even when this wave will copy only one requested page.
            for (int i = row.FirstPage; i < row.FirstPage + row.Count; ++i)
            {
                var page = index.Pages[i];
                if (!SogStreamPageHeaderCodec.TryRead(bytes.Slice(page.Offset, page.Bytes), out var header) ||
                    header.LayoutVersion != Layout || header.FileIndex != page.Key.FileIndex ||
                    header.PageInFile != page.Key.PageInFile || header.ShDegree != index.Profile.ShDegree ||
                    header.Antialiased != index.Profile.Antialiased || header.ValidCount != index.ValidCount(page.Key))
                    throw new InvalidDataException("Packed GSPG page disagrees with the baked directory.");
            }
        }

        static void Set(Span<byte> bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(at, 4), value);
    }

    internal static class BakedStreamHash
    {
        internal const int ChunkBytes = 64 * 1024;
        static readonly Unity.Profiling.ProfilerMarker s_hashMarker = new("Gsplat.Stream.HashChunk");

        // Editor inventory workers do not need a task per image or access to Unity frame state.
        internal static byte[] Compute(NativeArray<byte> bytes, CancellationToken ct, byte[] scratch)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int at = 0; at < bytes.Length; at += ChunkBytes)
            {
                ct.ThrowIfCancellationRequested();
                Append(sha, bytes, at, Math.Min(ChunkBytes, bytes.Length - at), scratch);
            }
            return sha.GetHashAndReset();
        }

        static void Append(IncrementalHash sha, NativeArray<byte> bytes, int at, int count, byte[] scratch)
        {
            using var marker = s_hashMarker.Auto();
            // Mono's span overload allocates once per append. Reuse the bounded array.
            NativeArray<byte>.Copy(bytes, at, scratch, 0, count);
            sha.AppendData(scratch, 0, count);
        }

        internal static async Task<byte[]> ComputeAsync(NativeArray<byte> bytes, int length, Func<CancellationToken, Task> yield,
            CancellationToken ct, byte[] scratch = null, UriStreamSource transport = null)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var chunk = scratch ?? new byte[Math.Min(length, ChunkBytes)];
            if (scratch != null && scratch.Length != ChunkBytes)
                throw new ArgumentException("Invalid stream hash scratch size.", nameof(scratch));
            var budget = transport?.Preparation;
            // Build and source verification run on workers with no PlayerLoop. Standalone
            // asynchronous reads retain the original bounded cadence without a domain clock.
            long started = budget == null && yield != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            int slice = 0;
            try
            {
                for (int at = 0; at < length;)
                {
                    ct.ThrowIfCancellationRequested();
                    if (budget != null)
                        while (!transport.TryPrepare(hashing: true)) await yield(ct);
                    int count = Math.Min(length - at, chunk.Length);
                    using (new StreamPreparationBudget.Step(budget))
                        Append(sha, bytes, at, count, chunk);
                    at += count;
                    slice += count;
                    if (budget == null && yield != null && at < length && (slice >= 256 * 1024 ||
                        System.Diagnostics.Stopwatch.GetTimestamp() - started >= System.Diagnostics.Stopwatch.Frequency / 500))
                    {
                        await yield(ct);
                        started = System.Diagnostics.Stopwatch.GetTimestamp();
                        slice = 0;
                    }
                }
            }
            finally
            {
                budget?.Withdraw(transport);
            }
            return sha.GetHashAndReset();
        }

        internal static byte[] FileDigest(string path)
        {
            LocalStreamSource.RejectReparsePoints(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            return sha.ComputeHash(input);
        }
    }
}
