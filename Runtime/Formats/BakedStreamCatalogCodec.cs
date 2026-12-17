// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Gsplat.Streaming;
using UnityEngine;

namespace Gsplat.Formats
{
    internal readonly struct BakedBlockRow
    {
        internal readonly int StoredBytes, FirstPage, Count;
        internal readonly byte[] Sha;

        internal BakedBlockRow(int length, int first, int count, byte[] sha)
        {
            StoredBytes = length; FirstPage = first; Count = count; Sha = sha;
        }
    }

    internal readonly struct BakedPageRow
    {
        internal readonly PageKey Key;
        internal readonly int Block, Offset, Bytes;

        internal BakedPageRow(PageKey key, int block, int offset, int bytes)
        {
            Key = key; Block = block; Offset = offset; Bytes = bytes;
        }
    }

    internal sealed class BakedStreamIndex
    {
        internal readonly string Dataset, Generation;
        internal readonly byte[] SourceFingerprint;
        internal readonly StreamCatalog Catalog;
        internal readonly StreamDrawProfile Profile;
        internal readonly int[] Files;
        internal readonly BakedBlockRow[] Blocks;
        internal readonly BakedPageRow[] Pages;
        readonly int[] m_firstRow;

        internal BakedStreamIndex(string dataset, string generation, byte[] fingerprint, StreamCatalog catalog,
            StreamDrawProfile profile, int[] files, BakedBlockRow[] blocks, BakedPageRow[] pages)
        {
            Dataset = dataset; Generation = generation; SourceFingerprint = fingerprint; Catalog = catalog;
            Profile = profile; Files = files; Blocks = blocks; Pages = pages;
            m_firstRow = new int[files.Length + 1];
            for (int i = 0; i < files.Length; ++i)
                m_firstRow[i + 1] = checked(m_firstRow[i] + (files[i] - 1) / BakedStreamBlockCodec.PageSize + 1);
        }

        internal int ValidCount(PageKey key) => (int)Math.Min(BakedStreamBlockCodec.PageSize,
            Files[checked((int)key.FileIndex)] - (long)key.PageInFile * BakedStreamBlockCodec.PageSize);

        internal BakedPageRow Find(PageKey key)
        {
            if (key.FileIndex >= Files.Length || key.PageInFile >= m_firstRow[key.FileIndex + 1] - m_firstRow[key.FileIndex])
                throw new InvalidDataException("Baked page key is not present in this dataset.");
            return Pages[m_firstRow[key.FileIndex] + key.PageInFile];
        }
    }

    internal static partial class BakedStreamCatalogCodec
    {
        internal const int Head = 160, MaxBytes = 16 * 1024 * 1024;
        const int MaxFiles = 100000, MaxRows = 500000, MaxBlocks = 100000, MaxDepth = 256;
        static readonly UTF8Encoding Utf8 = new(false, true);

        internal static BakedStreamIndex Read(ReadOnlySpan<byte> bytes, string expectedDataset, string expectedGeneration)
        {
            if (bytes.Length < Head || bytes.Length > MaxBytes) throw Bad("Invalid frozen catalog length.");
            var r = new Reader(bytes);
            if (r.Int() != 0x4c435347 || r.Int() != 1 || r.Int() != Head || r.Int() != 1 ||
                r.Int() != BakedStreamBlockCodec.PageSize || r.Int() != 1)
                throw Bad("Unsupported GSCL catalog envelope or manifest version.");
            int levels = r.Positive(64);
            var coords = (SourceCoordinates)r.Byte();
            byte sh = r.Byte(), aa = r.Byte(), reserved = r.Byte();
            if (coords == SourceCoordinates.Unspecified || !Enum.IsDefined(typeof(SourceCoordinates), coords) ||
                sh > 3 || aa > 1 || reserved != 0) throw Bad("Invalid catalog profile or source coordinates.");
            string dataset = BakedStreamIds.Hex(r.Take(16)), generation = BakedStreamIds.Hex(r.Take(16));
            if (dataset != expectedDataset || generation != expectedGeneration)
                throw Bad("Frozen catalog identity does not match the asset pin.");
            byte[] fingerprint = r.Take(32).ToArray();
            int f = r.Positive(MaxFiles), l = r.Positive(MaxRows), n = r.Positive(MaxRows),
                b = r.Positive(MaxBlocks), p = r.Positive(MaxRows);
            if (r.Int() != 0) throw Bad("Frozen catalog root must have index zero.");
            int model = r.Nonnegative(2);
            int body = r.Nonnegative(MaxBytes);
            foreach (byte z in r.Take(32)) if (z != 0) throw Bad("Unknown frozen catalog flags.");
            long minimum = 4 + f * 9L + l * (24L + levels * 12L) + n * 60L + b * 52L + p * 20L;
            long memory = 2L * bytes.Length + 12L * levels * n + 192L * (f + l + n) +
                96L * b + 36L * p + 1024 * 1024;
            if (body != r.Remaining || minimum > body || memory > LocalStreamSession.CatalogReservation)
                throw Bad("Frozen catalog counts exceed the file or its 64 MiB reservation.");

            string environment = r.Name(optional: true);
            var names = new string[f];
            var fileCounts = new int[f];
            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < f; ++i)
            {
                names[i] = r.Name();
                if (!aliases.Add(names[i])) throw Bad("Duplicate frozen file name.");
                fileCounts[i] = r.Positive(int.MaxValue);
            }

            var leaves = new List<StreamLeaf>(l);
            var ranges = new List<StreamLodRange>();
            for (int i = 0; i < l; ++i)
            {
                var bounds = r.Bounds();
                var lods = new StreamLodRange[levels];
                for (int j = 0; j < levels; ++j)
                {
                    lods[j] = r.Range(fileCounts);
                    if (lods[j].IsPresent) ranges.Add(lods[j]);
                }
                leaves.Add(new StreamLeaf { Index = i, Bounds = bounds, Lods = lods });
            }
            ranges.Sort((x,y) => x.FileIndex == y.FileIndex ? x.Offset.CompareTo(y.Offset) : x.FileIndex.CompareTo(y.FileIndex));
            for (int i = 1; i < ranges.Count; ++i)
                if (ranges[i - 1].FileIndex == ranges[i].FileIndex && ranges[i - 1].EndExclusive > ranges[i].Offset)
                    throw Bad("Frozen leaf source intervals overlap.");

            var nodes = new List<StreamNode>(n);
            for (int i = 0; i < n; ++i)
            {
                int parent = r.Int(), level = r.Int();
                int start = r.Nonnegative(l - 1), count = r.Positive(l - start);
                int points = r.Nonnegative(int.MaxValue);
                var bounds = r.Bounds();
                var range = r.Range(fileCounts);
                int childCount = r.Nonnegative(n - i - 1);
                if (childCount * 4L > r.Remaining) throw Bad("Truncated frozen children.");
                var children = new int[childCount];
                for (int j = 0; j < childCount; ++j) children[j] = r.Positive(n - 1);
                if (i == 0 ? parent != -1 || level != -1 || points != 0 || range.IsPresent || start != 0 || count != l
                    : parent < 0 || parent >= i || level < 0 || level >= levels || !range.IsPresent || range.Count != points)
                    throw Bad("Frozen node has invalid root/parent/LOD/source facts.");
                var lods = new StreamLodRange[levels];
                Array.Fill(lods, StreamLodRange.Missing);
                if (i > 0) lods[level] = range;
                nodes.Add(new StreamNode { Index = i, ParentIndex = parent, Level = level, LeafStart = start,
                    LeafCount = count, PointCount = points, Bounds = bounds, LodRange = range, Lods = lods, Children = children });
            }
            ValidateTree(nodes, leaves);

            var blocks = new BakedBlockRow[b];
            int first = 0;
            for (int i = 0; i < b; ++i)
            {
                int stored = r.Positive(BakedStreamBlockCodec.MaxBytes);
                if (stored <= BakedStreamBlockCodec.HeaderBytes || r.Int() != stored || r.Int() != 0 || r.Int() != first)
                    throw Bad("Invalid frozen block description.");
                int tiles = r.Positive(p - first);
                blocks[i] = new BakedBlockRow(stored, first, tiles, r.Take(32).ToArray());
                first = checked(first + tiles);
            }
            if (first != p) throw Bad("Frozen block rows do not cover the page table.");

            var pages = new BakedPageRow[p];
            int file = 0, page = 0, block = 0, blockOffset = BakedStreamBlockCodec.HeaderBytes;
            for (int i = 0; i < p; ++i)
            {
                int fi = r.Nonnegative(f - 1), pi = r.Nonnegative(MaxRows), bi = r.Nonnegative(b - 1),
                    offset = r.Positive(BakedStreamBlockCodec.MaxBytes), count = r.Positive(BakedStreamBlockCodec.MaxBytes);
                if (fi != file || pi != page || bi != block || offset != blockOffset)
                    throw Bad("Frozen pages are missing, reordered, or not tightly packed within their block.");
                int valid = Math.Min(BakedStreamBlockCodec.PageSize, fileCounts[file] - page * BakedStreamBlockCodec.PageSize);
                if (count != SogStreamRawPagePacker.RequiredByteLength(valid, sh)) throw Bad("Wrong GSPG byte count.");
                var row = blocks[block];
                int end = checked(offset + count);
                if (end > row.StoredBytes) throw Bad("A GSPG page straddles its block.");
                bool endOfBlock = i + 1 == row.FirstPage + row.Count;
                bool endOfFile = ++page == (fileCounts[file] - 1) / BakedStreamBlockCodec.PageSize + 1;
                if (endOfBlock && end != row.StoredBytes || endOfFile && !endOfBlock)
                    throw Bad("Trailing block bytes or multiple files in one frozen block.");
                pages[i] = new BakedPageRow(new PageKey((uint)fi, (uint)pi), block, offset, count);
                if (endOfBlock) { ++block; blockOffset = BakedStreamBlockCodec.HeaderBytes; }
                else blockOffset = end;
                if (endOfFile) { ++file; page = 0; }
            }
            if (r.Remaining != 0 || file != f || block != b) throw Bad("Incomplete frozen catalog or trailing bytes.");
            var catalog = StreamCatalog.FromFrozen(nodes, leaves, names, environment,
                model == 0 ? null : model == 1 ? "3dgs" : "antialiased", levels, coords);
            return new BakedStreamIndex(dataset, generation, fingerprint, catalog, new StreamDrawProfile(sh, aa != 0),
                fileCounts, blocks, pages);
        }

        static void ValidateTree(List<StreamNode> nodes, List<StreamLeaf> leaves)
        {
            int visited = 0;
            Visit(0, 0);
            if (visited != nodes.Count) throw Bad("Frozen catalog includes unreachable nodes.");

            // Verified DFS and strictly decreasing child LOD make same-level intervals disjoint.
            // Each level visits a particular leaf at most once, even with nested coarse parents.
            foreach (var node in nodes)
                if (node.Level >= 0 && !node.HasExactLeafCoverage(leaves))
                    throw Bad("Frozen node range does not equal the contiguous original leaf ranges.");

            void Visit(int index, int depth)
            {
                if (depth > MaxDepth || index != visited++) throw Bad("Frozen node table is not a bounded DFS tree.");
                var parent = nodes[index];
                int nextLeaf = parent.LeafStart;
                foreach (int child in parent.Children)
                {
                    var row = nodes[child];
                    if (child <= index || row.ParentIndex != index ||
                        parent.Level >= 0 && row.Level >= parent.Level || row.LeafStart < nextLeaf)
                        throw Bad("Invalid frozen tree child.");
                    nextLeaf = checked(row.LeafStart + row.LeafCount);
                    if (nextLeaf > parent.LeafStart + parent.LeafCount)
                        throw Bad("Frozen tree child escapes its parent interval.");
                    Visit(child, depth + 1);
                }
            }
        }

        static InvalidDataException Bad(string message) => new(message);

        ref struct Reader
        {
            ReadOnlySpan<byte> m_data;
            internal int Remaining => m_data.Length;
            internal Reader(ReadOnlySpan<byte> bytes) => m_data = bytes;
            internal ReadOnlySpan<byte> Take(int count)
            {
                if (count < 0 || count > m_data.Length) throw Bad("Truncated frozen catalog.");
                var result = m_data.Slice(0, count);
                m_data = m_data.Slice(count);
                return result;
            }
            internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            internal byte Byte() => Take(1)[0];
            internal int Nonnegative(int max)
            {
                int n = Int();
                return n >= 0 && n <= max ? n : throw Bad("Frozen integer is out of bounds.");
            }
            internal int Positive(int max)
            {
                int n = Nonnegative(max);
                return n != 0 ? n : throw Bad("Frozen count must be positive.");
            }
            internal string Name(bool optional = false)
            {
                int n = Nonnegative(16 * 1024);
                if (n == 0 && optional) return null;
                var text = Utf8.GetString(Take(n));
                if (text.Length == 0 || text.Length > 4096 || text[0] == '\ufeff')
                    throw Bad("Invalid frozen name.");
                return StreamLocation.Normalize(text);
            }
            internal StreamLodRange Range(int[] files)
            {
                int f = Int(), offset = Nonnegative(int.MaxValue), count = Nonnegative(int.MaxValue);
                if (f == -1 && offset == 0 && count == 0) return StreamLodRange.Missing;
                if (f < 0 || f >= files.Length || count <= 0 || (long)offset + count > files[f])
                    throw Bad("Frozen source range exceeds its file.");
                return new StreamLodRange(f, offset, count);
            }
            float Number() => BitConverter.Int32BitsToSingle(Int());
            internal Bounds Bounds()
            {
                var center = new Vector3(Number(), Number(), Number());
                var extents = new Vector3(Number(), Number(), Number());
                var bounds = new Bounds { center = center, extents = extents };
                if (extents.x < 0 || extents.y < 0 || extents.z < 0 || !Finite(center) || !Finite(extents) ||
                    !Finite(bounds.min) || !Finite(bounds.max)) throw Bad("Nonfinite frozen bounds.");
                return bounds;
            }

            static bool Finite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);
            static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        }
    }
}
