// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using Gsplat.Streaming;
using Unity.Collections;

namespace Gsplat.Editor
{
    /// <summary>Read-only bounded Store/Deflate archive. Never extracts entries to a filesystem.</summary>
    internal sealed class ZipStreamInput : IRawStreamInput
    {
        const int MaxDirectory = 16 * 1024 * 1024, MaxEntries = 16384;
        const long MaxTotal = 2L * 1024 * 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new(false, true);
        readonly FileStream m_file;
        readonly ZipArchive m_zip;
        readonly Dictionary<string, (uint Crc, int Size)> m_entries = new(StringComparer.Ordinal);

        internal ZipStreamInput(string path)
        {
            LocalStreamSource.RejectReparsePoints(path);
            m_file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                ValidateDirectory();
                m_file.Position = 0;
                m_zip = new ZipArchive(m_file, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: Utf8);
                if (!m_entries.ContainsKey("lod-meta.json") || m_zip.GetEntry("lod-meta.json") == null)
                    throw new InvalidDataException("The ZIP must contain lod-meta.json at archive root.");
            }
            catch
            {
                m_zip?.Dispose();
                m_file.Dispose();
                throw;
            }
        }

        internal bool Contains(string name) => m_entries.ContainsKey(name);

        /// <inheritdoc/>
        public NativeArray<byte> Read(string relativeName, int maximum, CancellationToken ct)
        {
            string name = StreamLocation.Normalize(relativeName);
            if (!m_entries.TryGetValue(name, out var verified))
                throw new FileNotFoundException("Missing archive entry: " + name);
            var entry = m_zip.GetEntry(name) ?? throw new InvalidDataException("ZIP entry does not match its validated directory.");
            using var data = entry.Open();
            var bytes = RawStreamBytes.Copy(data, verified.Size, maximum, ct);
            try
            {
                // ZipArchive does not make CRC validation an application-facing guarantee.
                // Verify our own bounded result before passing any bytes to a native decoder.
                uint crc = uint.MaxValue;
                for (int i = 0; i < bytes.Length; ++i)
                {
                    if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                    crc = (crc >> 8) ^ CrcTable[(crc ^ bytes[i]) & 255];
                }
                if (~crc != verified.Crc) throw new InvalidDataException("The ZIP entry has a bad CRC32.");
                return bytes;
            }
            catch
            {
                bytes.Dispose();
                throw;
            }
        }

        static readonly uint[] CrcTable = MakeCrcTable();

        static uint[] MakeCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < table.Length; ++n)
            {
                uint crc = n;
                for (int bit = 0; bit < 8; ++bit) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
                table[n] = crc;
            }
            return table;
        }

        void ValidateDirectory()
        {
            long length = m_file.Length;
            if (length < 22 || length > MaxTotal) throw new InvalidDataException("ZIP size is outside the V1 limit.");
            var tail = new byte[(int)Math.Min(length, 65557)];
            Fill(length - tail.Length, tail);
            int e = tail.Length - 22;
            for (; e >= 0; --e)
                if (U32(tail, e) == 0x06054b50 && e + 22 + U16(tail, e + 20) == tail.Length) break;
            if (e < 0 || e >= 20 && U32(tail, e - 20) == 0x07064b50 ||
                U16(tail, e + 4) != 0 || U16(tail, e + 6) != 0)
                throw new InvalidDataException("Missing single-disk ZIP directory, or unsupported ZIP64.");
            int count = U16(tail, e + 10);
            long size = U32(tail, e + 12), offset = U32(tail, e + 16);
            if (count == 0 || count > MaxEntries || count != U16(tail, e + 8) || size > MaxDirectory ||
                offset + size != length - tail.Length + e)
                throw new InvalidDataException("Invalid ZIP directory bounds or V1 entry count.");
            var central = new byte[(int)size];
            Fill(offset, central);
            var local = new byte[30];
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dataRanges = new List<(long Start, long End)>(count);
            long expanded = 0;
            int at = 0;
            for (int i = 0; i < count; ++i)
            {
                if (central.Length - at < 46 || U32(central, at) != 0x02014b50)
                    throw new InvalidDataException("Invalid central ZIP record.");
                int flags = U16(central, at + 8), method = U16(central, at + 10), n = U16(central, at + 28),
                    extra = U16(central, at + 30), comment = U16(central, at + 32);
                long packed = U32(central, at + 20), unpacked = U32(central, at + 24), localAt = U32(central, at + 42);
                uint attrs = U32(central, at + 38), crc = U32(central, at + 16);
                if (n == 0 || central.Length - at - 46 < n + extra + comment || localAt + local.Length > offset ||
                    U16(central, at + 34) != 0 || (flags & ~0x080e) != 0 || method != 0 && method != 8 ||
                    packed == uint.MaxValue || unpacked > LocalStreamSource.MaxImageBytes || (attrs & 0x400) != 0)
                    throw new InvalidDataException("Unsupported encrypted/multidisk/ZIP64 entry, attributes or size.");
                var nameBytes = central.AsSpan(at + 46, n);
                if ((flags & 0x0800) == 0)
                    foreach (byte b in nameBytes)
                        if (b > 127) throw new InvalidDataException("ZIP names must be ASCII or explicitly UTF-8.");
                string original = Utf8.GetString(nameBytes);
                bool directory = original.EndsWith("/", StringComparison.Ordinal);
                string name = StreamLocation.Normalize(directory ? original.Substring(0, original.Length - 1) : original);
                int fileMode = (int)(attrs >> 28);
                if (fileMode != 0 && fileMode != (directory ? 4 : 8) || !aliases.Add(name) ||
                    directory && unpacked != 0 || !directory && unpacked == 0 ||
                    method == 0 && packed != unpacked)
                    throw new InvalidDataException("The ZIP has a special file, duplicate path, or invalid size.");
                CheckExtra(central.AsSpan(at + 46 + n, extra));
                Fill(localAt, local);
                int localName = U16(local, 26), localExtra = U16(local, 28);
                long end = localAt + local.Length + localName + localExtra + packed;
                if (U32(local, 0) != 0x04034b50 || end > offset || localName != n ||
                    U16(local, 6) != flags || U16(local, 8) != method ||
                    (flags & 8) == 0 && (U32(local, 14) != crc || U32(local, 18) != packed || U32(local, 22) != unpacked))
                    throw new InvalidDataException("Local ZIP header disagrees with central record.");
                var localFields = new byte[n + localExtra];
                Fill(localAt + local.Length, localFields);
                if (!nameBytes.SequenceEqual(localFields.AsSpan(0, n)))
                    throw new InvalidDataException("Local ZIP name disagrees with the central record.");
                CheckExtra(localFields.AsSpan(n));
                dataRanges.Add((localAt, end));
                expanded = checked(expanded + unpacked);
                if (expanded > MaxTotal) throw new InvalidDataException("ZIP total expanded size exceeds V1.");
                if (!directory) m_entries.Add(name, (crc, (int)unpacked));
                at += 46 + n + extra + comment;
            }
            if (at != central.Length) throw new InvalidDataException("Unparsed ZIP directory bytes.");
            dataRanges.Sort((x,y) => x.Start.CompareTo(y.Start));
            for (int i = 1; i < dataRanges.Count; ++i)
                if (dataRanges[i].Start < dataRanges[i - 1].End) throw new InvalidDataException("ZIP entries overlap.");
        }

        static void CheckExtra(ReadOnlySpan<byte> extra)
        {
            while (!extra.IsEmpty)
            {
                if (extra.Length < 4 || U16(extra, 0) == 1 || U16(extra, 2) > extra.Length - 4)
                    throw new InvalidDataException("Unsupported ZIP64 or truncated extra field.");
                extra = extra.Slice(4 + U16(extra, 2));
            }
        }

        void Fill(long offset, byte[] target)
        {
            m_file.Position = offset;
            for (int n = 0; n < target.Length;)
            {
                int read = m_file.Read(target, n, target.Length - n);
                if (read == 0) throw new EndOfStreamException("Truncated ZIP structure.");
                n += read;
            }
        }

        static ushort U16(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i, 2));
        static uint U32(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(i, 4));

        /// <inheritdoc/>
        public void Dispose() { m_zip.Dispose(); m_file.Dispose(); }
    }
}
