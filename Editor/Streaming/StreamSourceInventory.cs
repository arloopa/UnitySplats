// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Gsplat.Formats;
using Gsplat.Streaming;
using Unity.Collections;

namespace Gsplat.Editor
{
    internal sealed class StreamSourceInventory
    {
        readonly SortedDictionary<string, Entry> m_entries = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> m_aliases = new(StringComparer.OrdinalIgnoreCase);
        readonly bool m_loose;
        internal readonly StreamCatalog Catalog;
        internal readonly SogStreamShardHeader[] Headers;
        internal readonly byte[] Fingerprint;

        readonly struct Entry
        {
            internal readonly int Bytes, Maximum;
            internal readonly byte[] Digest;
            internal Entry(int bytes, int maximum, byte[] digest)
            {
                Bytes = bytes; Maximum = maximum; Digest = digest;
            }
        }

        internal StreamSourceInventory(IRawStreamInput input, SourceCoordinates coordinates, CancellationToken ct,
            int imageSlots = 1)
        {
            using var hashes = imageSlots > 1 ? new StreamImageHashes(imageSlots, ct) : null;
            var recording = new CaptureInput(this, input);
            m_loose = input is LocalStreamSource;
            Catalog = RawStreamPageSource.ParseManifest(RawStreamBytes.ReadText(recording, "lod-meta.json",
                LocalStreamSource.MaxCatalogBytes, ct), coordinates);
            var reader = new LocalStreamPageReader(recording, Catalog, BakedStreamBlockCodec.PageSize);
            Headers = new SogStreamShardHeader[Catalog.Filenames.Length];
            for (int f = 0; f < Headers.Length; ++f)
            {
                ct.ThrowIfCancellationRequested();
                var header = reader.ReadHeader(f, ct);
                // A pool has one plane layout. Never silently truncate a shard to match the first one.
                if (f > 0 && (header.ShDegree != Headers[0].ShDegree || header.Antialiased != Headers[0].Antialiased))
                    throw new InvalidDataException($"Shard '{Catalog.Filenames[f]}' has a different SH degree or antialiasing profile.");
                Headers[f] = header;
                string path = Catalog.Filenames[f];
                string parent = path.Substring(0, path.LastIndexOf('/') + 1);
                foreach (string name in header.MeansFiles) Image(name);
                Image(header.ScalesFile);
                Image(header.QuatsFile);
                Image(header.Sh0File);
                foreach (string name in header.ShFiles) Image(name);

                void Image(string image)
                {
                    string key = parent + StreamLocation.Normalize(image);
                    if (m_entries.ContainsKey(key)) return;
                    if (hashes == null)
                    {
                        using var bytes = recording.Read(key, LocalStreamSource.MaxImageBytes, ct);
                        return;
                    }

                    // Keep archive access, CRC checks and inventory identity on the producer.
                    // Workers only see independent owned bytes and their final digest destination.
                    Register(key);
                    var digest = new byte[32];
                    int size = hashes.Read(input, key, digest);
                    m_entries.Add(key, new Entry(size, LocalStreamSource.MaxImageBytes, digest));
                }
            }

            hashes?.Complete();
            ct.ThrowIfCancellationRequested();

            // Fingerprint uses portable exact bytes (not mtime, compression, or the descriptor GUID).
            // Incrementally hash sorted small record sections; never stage all source bytes in memory.
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var record = new MemoryStream(16432);
            using var w = new BinaryWriter(record, new UTF8Encoding(false, true), leaveOpen: true);
            w.Write(Encoding.ASCII.GetBytes("GSP3SRC1"));
            w.Write(BakedStreamBlockCodec.Layout);
            w.Write(BakedStreamBlockCodec.PageSize);
            w.Write((int)Catalog.SourceCoordinates);
            w.Write(m_entries.Count);
            HashRecord();
            foreach (var pair in m_entries)
            {
                var name = Encoding.UTF8.GetBytes(pair.Key);
                w.Write(name.Length); w.Write(name); w.Write((long)pair.Value.Bytes); w.Write(pair.Value.Digest);
                HashRecord();
            }
            Fingerprint = sha.GetHashAndReset();

            void HashRecord()
            {
                w.Flush();
                sha.AppendData(record.GetBuffer(), 0, (int)record.Length);
                record.SetLength(0);
            }
        }

        internal IRawStreamInput Protect(IRawStreamInput input) => new VerifiedInput(this, input);

        internal void Recheck(IRawStreamInput input, CancellationToken ct)
        {
            foreach (var pair in m_entries)
            {
                ct.ThrowIfCancellationRequested();
                using var bytes = input.Read(pair.Key, pair.Value.Maximum, ct);
                Verify(pair.Key, bytes, ct);
            }
        }

        void Verify(string path, NativeArray<byte> bytes, CancellationToken ct)
        {
            if (!m_entries.TryGetValue(path, out var entry) || entry.Bytes != bytes.Length ||
                !Digest(bytes, ct).AsSpan().SequenceEqual(entry.Digest))
                throw new InvalidDataException("Source changed during bake: " + path);
        }

        void Register(string path)
        {
            // A valid root can reference a shard or a single image under Resources. Unity
            // packages those loose assets separately, but never interprets ZIP entry names.
            if (m_loose && (path.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase) ||
                path.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) >= 0))
                throw new InvalidDataException("Move the raw dependency out of Resources to avoid two shipping copies: " + path);
            if (m_aliases.TryGetValue(path, out string alias) && alias != path)
                throw new InvalidDataException("Raw source contains case-ambiguous dependencies.");
            m_aliases.Add(path, path);
        }

        static byte[] Digest(NativeArray<byte> bytes, CancellationToken ct) =>
            BakedStreamHash.ComputeAsync(bytes, bytes.Length, null, ct).GetAwaiter().GetResult();

        sealed class CaptureInput : IRawStreamInput
        {
            readonly byte[] m_scratch = new byte[BakedStreamHash.ChunkBytes];
            readonly StreamSourceInventory m_inventory;
            readonly IRawStreamInput m_inner;

            internal CaptureInput(StreamSourceInventory inventory, IRawStreamInput inner)
            {
                m_inventory = inventory; m_inner = inner;
            }

            /// <inheritdoc/>
            public NativeArray<byte> Read(string path, int maximum, CancellationToken ct)
            {
                path = StreamLocation.Normalize(path);
                var bytes = m_inner.Read(path, maximum, ct);
                try
                {
                    if (m_inventory.m_entries.ContainsKey(path)) m_inventory.Verify(path, bytes, ct);
                    else
                    {
                        m_inventory.Register(path);
                        m_inventory.m_entries.Add(path, new Entry(bytes.Length, maximum,
                            BakedStreamHash.Compute(bytes, ct, m_scratch)));
                    }
                    return bytes;
                }
                catch
                {
                    bytes.Dispose();
                    throw;
                }
            }

            /// <inheritdoc/>
            public void Dispose() { } // The caller owns the lease; read wrappers must not close it early.
        }

        sealed class VerifiedInput : IRawStreamInput
        {
            readonly StreamSourceInventory m_inventory;
            readonly IRawStreamInput m_inner;

            internal VerifiedInput(StreamSourceInventory inventory, IRawStreamInput inner)
            {
                m_inventory = inventory; m_inner = inner;
            }

            /// <inheritdoc/>
            public NativeArray<byte> Read(string path, int maximum, CancellationToken ct)
            {
                var bytes = m_inner.Read(path, maximum, ct);
                try { m_inventory.Verify(path, bytes, ct); return bytes; }
                catch { bytes.Dispose(); throw; }
            }

            /// <inheritdoc/>
            public void Dispose() { } // The caller owns the lease.
        }
    }
}
