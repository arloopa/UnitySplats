// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Gsplat.Formats;
using Gsplat.Streaming;

namespace Gsplat.Editor
{
    internal static class GsplatStreamBaker
    {
        internal static BakedStreamIndex Bake(string directory, string dataset, string generation,
            StreamSourceInventory inventory, IRawStreamInput input, CancellationToken ct, StreamPublishProgress progress = null)
        {
            var catalog = inventory.Catalog;
            var counts = inventory.Headers.Select(h => h.Count).ToArray();
            long maxPages = counts.Sum(n => (n - 1L) / BakedStreamBlockCodec.PageSize + 1);
            if (maxPages > 500000)
                throw new InvalidDataException("V1 baked index cannot address this many pages.");

            using var tracked = inventory.Protect(input);
            var reader = new LocalStreamPageReader(tracked, catalog, BakedStreamBlockCodec.PageSize);
            var pages = new List<BakedPageRow>();
            var blocks = new List<BakedBlockRow>();
            var header = new byte[BakedStreamBlockCodec.HeaderBytes];
            FileStream block = null;
            string blockPath = null;
            int first = 0;
            try
            {
                for (int f = 0; f < counts.Length; ++f)
                {
                    int total = (counts[f] - 1) / BakedStreamBlockCodec.PageSize + 1;
                    for (int at = 0; at < total;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var keys = new PageKey[Math.Min(8, total - at)];
                        for (int i = 0; i < keys.Length; ++i) keys[i] = new PageKey((uint)f, (uint)(at + i));
                        var prepared = reader.ReadBatch(f, keys, inventory.Headers[0], ct);
                        try
                        {
                            foreach (var page in prepared)
                            {
                                ct.ThrowIfCancellationRequested();
                                int n = page.Writable.Length;
                                if (block != null && block.Position + n > BakedStreamBlockCodec.MaxBytes) FinalizeBlock();
                                if (block == null)
                                {
                                    if (blocks.Count >= 100000) throw new InvalidDataException("Too many baked blocks.");
                                    blockPath = Path.Combine(directory, BakedStreamIds.BlockName(blocks.Count));
                                    block = new FileStream(blockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                                    block.Position = BakedStreamBlockCodec.HeaderBytes;
                                    first = pages.Count;
                                }
                                int offset = checked((int)block.Position);
                                block.Write(page.Writable);
                                pages.Add(new BakedPageRow(page.Key, blocks.Count, offset, n));
                            }
                        }
                        finally { foreach (var page in prepared) page?.Dispose(); }
                        at += keys.Length;
                        progress?.Report(StreamPublishStep.Baking, pages.Count, checked((int)maxPages));
                    }
                    FinalizeBlock(); // Never mix files; a damaged block cannot poison unrelated shards.
                }
            }
            finally { block?.Dispose(); }

            var index = new BakedStreamIndex(dataset, generation, inventory.Fingerprint, catalog,
                new StreamDrawProfile(checked((byte)inventory.Headers[0].ShDegree), inventory.Headers[0].Antialiased), counts, blocks.ToArray(), pages.ToArray());
            string path = Path.Combine(directory, "catalog.bin");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(BakedStreamCatalogCodec.Write(index));
                file.Flush(true);
            }
            return index;

            void FinalizeBlock()
            {
                if (block == null) return;
                int bytes = checked((int)block.Position);
                BakedStreamBlockCodec.WriteHeader(header, dataset, generation, blocks.Count, bytes);
                block.Position = 0;
                block.Write(header);
                block.Flush(true);
                block.Dispose();
                block = null;
                blocks.Add(new BakedBlockRow(bytes, first, pages.Count - first, BakedStreamHash.FileDigest(blockPath)));
            }
        }
    }
}
