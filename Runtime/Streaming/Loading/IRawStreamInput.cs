// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Gsplat.Streaming
{
    /// <summary>Owns bounded logical bytes from one raw manifest subtree. Does not import or upload.</summary>
    internal interface IRawStreamInput : IDisposable
    {
        /// <summary>
        /// Returns caller-owned Persistent bytes. The name is relative to the manifest's logical schema root;
        /// the positive limit applies to actual bytes, not just the provider's declared length.
        /// </summary>
        NativeArray<byte> Read(string relativeName, int maximum, CancellationToken ct);
    }

    // A raw URL or local path can change in place. Re-read metadata even on a hit, including
    // when the Editor inventory tracks source bytes for publication. Never cache image payloads.
    internal sealed class RawStreamHeaderCache
    {
        // The four coarse TestLOD shards have ~16 KiB headers. Cap retained input at 64 KiB
        // per reader. Larger valid metadata still uses the normal bounded parser.
        internal const int MaxEntryBytes = 16 * 1024;
        const int Slots = 4;
        static readonly Unity.Profiling.ProfilerMarker s_parse = new("Gsplat.Stream.ParseHeader");
        static readonly Unity.Profiling.ProfilerMarker s_match = new("Gsplat.Stream.MatchHeader");
        readonly Entry[] m_entries = new Entry[Slots];
        int m_next;

        struct Entry
        {
            internal int File, Length;
            internal string Model;
            internal byte[] Bytes;
            internal SogStreamShardHeader Header;
        }

        internal unsafe SogStreamShardHeader Read(int file, string model, NativeArray<byte> data, int length)
        {
            if (length <= 0 || length > data.Length)
                throw new InvalidDataException("Invalid SOG metadata length.");
            var bytes = new ReadOnlySpan<byte>(data.GetUnsafeReadOnlyPtr(), length);
            int slot = -1;
            if (length <= MaxEntryBytes)
            {
                using var sample = s_match.Auto();
                for (int i = 0; i < Slots; ++i)
                {
                    ref var entry = ref m_entries[i];
                    if (entry.Header == null || entry.File != file)
                        continue;
                    if (entry.Model == model && entry.Length == length && bytes.SequenceEqual(entry.Bytes.AsSpan(0, length)))
                        return entry.Header.ForRead();
                    slot = i;
                    break;
                }
            }

            using var parse = s_parse.Auto();
            var header = SogStreamShardHeader.Parse(RawStreamBytes.DecodeUtf8(bytes), model);
            if (length > MaxEntryBytes)
                return header;
            if (slot < 0)
            {
                slot = m_next;
                m_next = (m_next + 1) % Slots;
            }
            ref var target = ref m_entries[slot];
            target.Bytes ??= new byte[MaxEntryBytes];
            bytes.CopyTo(target.Bytes);
            target.File = file;
            target.Length = length;
            target.Model = model;
            target.Header = header;
            return header.ForRead();
        }
    }

    internal static class RawStreamBytes
    {
        static readonly UTF8Encoding Utf8 = new(false, true);

        internal static unsafe string ReadText(IRawStreamInput input, string name, int limit, CancellationToken ct)
        {
            using var data = input.Read(name, limit, ct);
            return DecodeUtf8(new ReadOnlySpan<byte>(data.GetUnsafeReadOnlyPtr(), data.Length));
        }

        internal static string DecodeUtf8(ReadOnlySpan<byte> bytes) =>
            Utf8.GetString(bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf
                ? bytes.Slice(3) : bytes);

        // A bounded copy supports archive/transport streams that cannot expose a native pointer. Never
        // trust an advertised size for end-of-stream, and never leave a partial allocation to its caller.
        internal static unsafe NativeArray<byte> Copy(Stream stream, long expected, int maximum, CancellationToken ct)
        {
            if (expected <= 0 || expected > maximum)
                throw new InvalidDataException("The stream entry is empty or exceeds its byte limit.");
            var result = new NativeArray<byte>((int)expected, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                var bytes = new Span<byte>(result.GetUnsafePtr(), result.Length);
                while (!bytes.IsEmpty)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = stream.Read(bytes.Slice(0, Math.Min(bytes.Length, 64 * 1024)));
                    if (count == 0) throw new EndOfStreamException("Stream entry ended before its declared length.");
                    bytes = bytes.Slice(count);
                }
                if (stream.ReadByte() != -1)
                    throw new InvalidDataException("Stream entry exceeds its declared length.");
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
    }
}
