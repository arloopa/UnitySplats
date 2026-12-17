// SPDX-License-Identifier: MIT

#if UNITY_EDITOR
using System;
using System.IO;
using Gsplat.Streaming;
using UnityEngine;

namespace Gsplat.Formats
{
    internal static partial class BakedStreamCatalogCodec
    {
        internal static byte[] Write(BakedStreamIndex index)
        {
            // The envelope is the shipping representation, not an object serializer. Write all
            // fields in fixed little-endian order, then exercise the same reader before publishing.
            int bytesRequired = Measure(index);
            using var stream = new MemoryStream(bytesRequired);
            using var w = new BinaryWriter(stream, Utf8, leaveOpen: true);
            var catalog = index.Catalog;
            w.Write(0x4c435347); w.Write(1); w.Write(Head); w.Write(1);
            w.Write(BakedStreamBlockCodec.PageSize); w.Write(catalog.Version); w.Write(catalog.LodLevels);
            w.Write(checked((byte)catalog.SourceCoordinates)); w.Write(index.Profile.ShDegree);
            w.Write((byte)(index.Profile.Antialiased ? 1 : 0)); w.Write((byte)0);
            w.Write(BakedStreamIds.Hex(index.Dataset, 16)); w.Write(BakedStreamIds.Hex(index.Generation, 16));
            if (index.SourceFingerprint.Length != 32) throw Bad("Invalid baked source fingerprint.");
            w.Write(index.SourceFingerprint);
            w.Write(index.Files.Length); w.Write(catalog.Leaves.Count); w.Write(catalog.Nodes.Count);
            w.Write(index.Blocks.Length); w.Write(index.Pages.Length); w.Write(0);
            w.Write(catalog.Model switch { null => 0, "3dgs" => 1, "antialiased" => 2, _ => throw Bad("Unsupported baked model.") });
            w.Write(0); w.Write(new byte[32]);
            Name(catalog.Environment);
            for (int i = 0; i < index.Files.Length; ++i) { Name(catalog.Filenames[i]); w.Write(index.Files[i]); }
            foreach (var leaf in catalog.Leaves)
            {
                WriteBounds(leaf.Bounds);
                foreach (var range in leaf.Lods) WriteRange(range);
            }
            foreach (var node in catalog.Nodes)
            {
                w.Write(node.ParentIndex); w.Write(node.Level); w.Write(node.LeafStart); w.Write(node.LeafCount);
                w.Write(node.PointCount); WriteBounds(node.Bounds); WriteRange(node.LodRange);
                w.Write(node.Children.Length);
                foreach (int c in node.Children) w.Write(c);
            }
            foreach (var block in index.Blocks)
            {
                w.Write(block.StoredBytes); w.Write(block.StoredBytes); w.Write(0);
                w.Write(block.FirstPage); w.Write(block.Count);
                if (block.Sha.Length != 32) throw Bad("Invalid baked block digest.");
                w.Write(block.Sha);
            }
            foreach (var page in index.Pages)
            {
                w.Write(page.Key.FileIndex); w.Write(page.Key.PageInFile); w.Write(page.Block);
                w.Write(page.Offset); w.Write(page.Bytes);
            }
            if (stream.Length != bytesRequired)
                throw Bad("Frozen catalog byte count disagrees with its checked preflight.");
            int body = checked((int)stream.Length - Head);
            stream.Position = 124;
            w.Write(body);
            w.Flush();
            byte[] result = stream.ToArray();
            _ = Read(result, index.Dataset, index.Generation);
            return result;

            void Name(string value)
            {
                if (value == null) { w.Write(0); return; }
                var bytes = Utf8.GetBytes(StreamLocation.Normalize(value));
                w.Write(bytes.Length); w.Write(bytes);
            }

            void WriteBounds(Bounds box)
            {
                var center = box.center;
                var e = box.extents;
                w.Write(center.x); w.Write(center.y); w.Write(center.z); w.Write(e.x); w.Write(e.y); w.Write(e.z);
            }

            void WriteRange(StreamLodRange range)
            {
                w.Write(range.FileIndex); w.Write(range.Offset); w.Write(range.Count);
            }
        }

        static int Measure(BakedStreamIndex index)
        {
            var c = index.Catalog;
            if (index.Files.Length != c.Filenames.Length || index.Files.Length < 1 ||
                index.Files.Length > MaxFiles || c.Leaves.Count > MaxRows || c.Nodes.Count > MaxRows ||
                index.Pages.Length > MaxRows || index.Blocks.Length > MaxBlocks)
                throw Bad("Invalid frozen catalog counts.");
            long bytes = Head + NameBytes(c.Environment) + c.Leaves.Count * (24L + 12L * c.LodLevels) +
                c.Nodes.Count * 60L + index.Blocks.Length * 52L + index.Pages.Length * 20L;
            foreach (var name in c.Filenames) bytes = checked(bytes + NameBytes(name) + 4);
            foreach (var node in c.Nodes) bytes = checked(bytes + node.Children.Length * 4L);
            long memory = 2L * bytes + 12L * c.LodLevels * c.Nodes.Count +
                192L * (index.Files.Length + c.Leaves.Count + c.Nodes.Count) +
                96L * index.Blocks.Length + 36L * index.Pages.Length + 1024 * 1024;
            if (bytes > MaxBytes || memory > LocalStreamSession.CatalogReservation)
                throw Bad("Frozen catalog exceeds its byte or runtime accounting limit.");
            return checked((int)bytes);

            static int NameBytes(string value) => value == null ? 4 : checked(4 + Utf8.GetByteCount(StreamLocation.Normalize(value)));
        }
    }
}
#endif
