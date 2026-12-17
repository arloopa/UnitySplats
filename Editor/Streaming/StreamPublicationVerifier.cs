// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;

namespace Gsplat.Editor
{
    [InitializeOnLoad]
    internal static class StreamPublicationVerifier
    {
        static StreamPublicationVerifier() => GsplatStreamRuntime.VerifyEditorPublication = VerifyAsync;

        internal static GsplatStreamDescriptor Descriptor(string id, out string path, out string source)
        {
            path = AssetDatabase.GUIDToAssetPath(id);
            if (string.IsNullOrEmpty(path) || AssetDatabase.AssetPathToGUID(path) != id ||
                !path.EndsWith(".sogstream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Published dataset has no unique descriptor owner: " + id);
            var descriptor = GsplatStreamDescriptor.Read(path);
            if (!descriptor.Embed) throw new InvalidDataException("Enable Embed in StreamingAssets before publishing.");
            string logical = descriptor.SourcePath();
            string[] parts = logical.Split('/');
            for (int i = 1; i + 1 < parts.Length; ++i)
                if (string.Equals(parts[i], "Resources", StringComparison.OrdinalIgnoreCase) ||
                    i == 1 && string.Equals(parts[i], "StreamingAssets", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Move the raw source out of Resources/StreamingAssets to avoid two shipping copies.");
            source = GsplatStreamDescriptor.AbsoluteAsset(logical);
            return descriptor;
        }

        internal static BakedStreamIndex ReadVerifiedDirectory(string directory, string dataset, StreamGenerationRecord gen,
            CancellationToken ct = default)
        {
            LocalStreamSource.RejectReparsePoints(directory);
            var index = ReadIndex(directory, dataset, gen, ct);
            var expected = new Dictionary<string, StreamPublishedFile>(StringComparer.Ordinal)
            { ["catalog.bin"] = new StreamPublishedFile("catalog.bin", gen.CatalogLength, gen.CatalogSha) };
            for (int i = 0; i < index.Blocks.Length; ++i)
            {
                string name = BakedStreamIds.BlockName(i);
                expected.Add(name, new StreamPublishedFile(name, index.Blocks[i].StoredBytes, BakedStreamIds.Hex(index.Blocks[i].Sha)));
            }
            // Old sidecars redundantly listed files. Verify both sources during migration;
            // after migration the authenticated catalog alone supplies the block list.
            if (gen.Files.Length != 0)
            {
                if (expected.Count != gen.Files.Length) throw new InvalidDataException("Legacy inventory length differs from catalog.");
                foreach (var row in gen.Files)
                    if (!expected.TryGetValue(row.Name, out var f) || row.Length != f.Length || row.Sha != f.Sha)
                        throw new InvalidDataException("Legacy inventory differs from catalog: " + row.Name);
            }
            foreach (string item in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                LocalStreamSource.RejectReparsePoints(item);
                if (Directory.Exists(item)) throw new InvalidDataException("Unexpected directory in managed generation.");
                string name = Path.GetFileName(item);
                if (name.EndsWith(".meta", StringComparison.Ordinal) && expected.ContainsKey(name.Substring(0, name.Length - 5)))
                    continue;
                if (!expected.ContainsKey(name)) throw new InvalidDataException("Unknown generation file: " + name);
            }
            for (int i = 0; i < index.Blocks.Length; ++i)
            {
                string name = BakedStreamIds.BlockName(i);
                var row = expected[name];
                BakedStreamBlockCodec.Verify(VerifiedFile(Path.Combine(directory, name), row.Length, row.Sha, ct), index, i);
            }
            return index;
        }

        internal static BakedStreamIndex ReadIndex(string directory, string dataset, StreamGenerationRecord gen, CancellationToken ct)
        {
            byte[] catalog = VerifiedFile(Path.Combine(directory, "catalog.bin"), gen.CatalogLength, gen.CatalogSha, ct);
            var index = BakedStreamCatalogCodec.Read(catalog, dataset, gen.Generation);
            if (BakedStreamIds.Hex(index.SourceFingerprint) != gen.Fingerprint)
                throw new InvalidDataException("Frozen catalog fingerprint differs from its pinned publication.");
            return index;
        }

        static byte[] VerifiedFile(string path, long length, string sha, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            LocalStreamSource.RejectReparsePoints(path);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length != length) throw new InvalidDataException("Wrong generation file length: " + path);
            var bytes = new byte[checked((int)length)];
            for (int at = 0; at < bytes.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int n = fs.Read(bytes, at, Math.Min(bytes.Length - at, 64 * 1024));
                if (n == 0) throw new EndOfStreamException("Truncated generation file: " + path);
                at += n;
            }
            using var hash = System.Security.Cryptography.SHA256.Create();
            if (fs.ReadByte() != -1 || BakedStreamIds.Hex(hash.ComputeHash(bytes)) != sha)
                throw new InvalidDataException("Generation SHA-256 mismatch: " + path);
            return bytes;
        }

        // A second session may be opening the same archive. Keep the extra native image
        // storage and dedicated digest workers bounded across both Play and Preview.
        static readonly SemaphoreSlim s_verification = new(1, 1);

        internal static void CheckSource(GsplatStreamDescriptor descriptor, string source, string fingerprint,
            CancellationToken ct, int imageSlots = 1)
        {
            using var raw = GsplatStreamAssetImporter.OpenInput(descriptor.Type, source);
            var inventory = new StreamSourceInventory(raw, descriptor.Coordinates, ct, imageSlots);
            if (BakedStreamIds.Hex(inventory.Fingerprint) != fingerprint)
                throw new InvalidDataException("StalePublication: source content changed. Bake and Publish again.");
        }

        internal static int ReserveImageSlots(StreamBudget budget, int processors, out StreamBudget.Lease extra)
        {
            extra = null;
            if (budget == null) return 1;
            // The serial reader already fits the catalog reservation. Only use unoccupied
            // bytes for additional slots; a verification must never evict resident inputs.
            var facts = budget.Facts;
            const long slotBytes = LocalStreamSource.MaxImageBytes + BakedStreamHash.ChunkBytes;
            int slots = (int)Math.Min(Math.Min(4, processors - 2), 1 + (facts.CpuLimit - facts.CpuUsed) / slotBytes);
            return slots > 1 && budget.TryReserve((slots - 1) * slotBytes, 0, out extra) ? slots : 1;
        }

        internal static async Task<IDisposable> VerifyAsync(StreamPublishedPin pin, StreamBudget budget, CancellationToken ct)
        {
            var descriptor = Descriptor(pin.Dataset, out string owner, out string source);
            var record = StreamPublishRecord.Read(pin.Dataset);
            if (record?.Phase != StreamPublishPhase.Published || record.Active == null ||
                record.Active.Generation != pin.Generation || record.Active.CatalogSha != pin.Sha)
                throw new InvalidDataException("PublicationPending: recover or republish this descriptor before opening.");
            var lease = StreamPublicationGate.Borrow(pin.Dataset, pin.Generation);
            try
            {
                await s_verification.WaitAsync(ct);
                try
                {
                    int slots = ReserveImageSlots(budget, Environment.ProcessorCount, out var extra);
                    using (extra)
                        await Task.Run(() => CheckSource(descriptor, source, record.Active.Fingerprint, ct, slots), ct);
                }
                finally
                {
                    s_verification.Release();
                }
                ct.ThrowIfCancellationRequested();
                if (owner != AssetDatabase.GUIDToAssetPath(pin.Dataset) ||
                    source != GsplatStreamDescriptor.AbsoluteAsset(descriptor.SourcePath()) ||
                    StreamPublishRecord.Read(pin.Dataset)?.Active?.Generation != pin.Generation)
                    throw new InvalidDataException("Publication changed while its source was being verified.");
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }
}
