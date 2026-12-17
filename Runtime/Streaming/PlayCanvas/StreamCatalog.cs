// PlayCanvas Streamed SOG catalog parsing and BuildLodTree normalization.
// Upstream: https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-lod-tree.js
// PlayCanvas engine copyright (c) 2011-2026 PlayCanvas Ltd; MIT license.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using Gsplat.Formats;
using UnityEngine;

namespace Gsplat.Streaming
{
    /// <summary>A validated half-open source-point interval for one file and LOD.</summary>
    internal readonly struct StreamLodRange
    {
        public readonly int FileIndex;
        public readonly int Offset;
        public readonly int Count;

        public int EndExclusive => checked(Offset + Count);
        public bool IsPresent => FileIndex >= 0 && Count > 0;

        public StreamLodRange(int fileIndex, int offset, int count)
        {
            FileIndex = fileIndex;
            Offset = offset;
            Count = count;
        }

        public static StreamLodRange Missing => new(-1, 0, 0);

        public bool HasPoints => Count > 0;
    }

    /// <summary>Source-point ranges for one depth-first manifest leaf.</summary>
    internal sealed class StreamLeaf
    {
        /// <summary>Zero-based depth-first leaf index.</summary>
        public int Index { get; internal set; }

        /// <summary>Leaf bounds converted to the requested Unity coordinate frame.</summary>
        public Bounds Bounds { get; internal set; }

        /// <summary>Source file ranges indexed by LOD level.</summary>
        public StreamLodRange[] Lods { get; internal set; }
    }

    /// <summary>A drawable node in the normalized PlayCanvas LOD hierarchy.</summary>
    internal sealed class StreamNode
    {
        /// <summary>Stable depth-first index in the owning catalog.</summary>
        public int Index { get; internal set; }

        /// <summary>Parent node index, or -1 for the root.</summary>
        public int ParentIndex { get; internal set; }

        /// <summary>Depth-first child node indices.</summary>
        public int[] Children { get; internal set; }

        /// <summary>The drawable LOD level held by this node.</summary>
        public int Level { get; internal set; }

        /// <summary>First covered source leaf in depth-first order.</summary>
        public int LeafStart { get; internal set; }

        /// <summary>Number of source leaves covered by this node.</summary>
        public int LeafCount { get; internal set; }

        /// <summary>Bounds converted to the requested Unity source-coordinate frame.</summary>
        public Bounds Bounds { get; internal set; }

        /// <summary>Point count in this node's drawable LOD.</summary>
        public int PointCount { get; internal set; }

        /// <summary>Original file interval for this node's drawable LOD.</summary>
        public StreamLodRange LodRange { get; internal set; }

        /// <summary>Per-level ranges; only <see cref="Level"/> is populated in normalized nodes.</summary>
        public StreamLodRange[] Lods { get; internal set; }

        /// <summary>Whether this node has no finer children.</summary>
        public bool IsLeaf => Children.Length == 0;

        internal List<StreamNode> PendingChildren { get; set; } = new();

        // Both readers first prove disjoint leaf intervals across all LODs. Within one node,
        // containment and equal summed lengths then exclude holes, regardless of file vs DFS order.
        internal bool HasExactLeafCoverage(IReadOnlyList<StreamLeaf> leaves)
        {
            long points = 0;
            for (int i = LeafStart; i < LeafStart + LeafCount; ++i)
            {
                var part = leaves[i].Lods[Level];
                if (!part.IsPresent || part.FileIndex != LodRange.FileIndex ||
                    part.Offset < LodRange.Offset || part.EndExclusive > LodRange.EndExclusive)
                    return false;
                points += part.Count;
            }
            return points == LodRange.Count;
        }
    }

    /// <summary>Bounded, validated and normalized PlayCanvas Streamed SOG catalog.</summary>
    internal sealed class StreamCatalog
    {
        const int MaxJsonCharacters = 16 * 1024 * 1024;
        const int MaxLodLevels = 64;
        const int MaxFiles = 100_000;
        const int MaxTreeNodes = 500_000;
        const int MaxTreeDepth = 256;
        const int MaxReferenceLength = 4096;
        const int NodeSplats = 4096;

        readonly int[] m_requiredFilePoints;

        public StreamNode Root { get; }
        public IReadOnlyList<StreamNode> Nodes { get; }
        public IReadOnlyList<StreamLeaf> Leaves { get; }
        public string[] Filenames { get; }
        public string Environment { get; }
        public string Model { get; }
        public int Version { get; }
        public int LodLevels { get; }
        public SourceCoordinates SourceCoordinates { get; }

        // Frozen input has already been checked for exact leaf/source coverage and bounded DFS.
        // Do not run Parse/flatten/coordinate conversion again over points already in Unity space.
        internal static StreamCatalog FromFrozen(List<StreamNode> nodes, List<StreamLeaf> leaves, string[] names,
            string environment, string model, int levels, SourceCoordinates coordinates) =>
            new(nodes[0], nodes, leaves, names, environment, model, 1, levels, coordinates);

        StreamCatalog(StreamNode root, List<StreamNode> nodes, List<StreamLeaf> leaves, string[] filenames,
            string environment, string model, int version, int lodLevels, SourceCoordinates sourceCoordinates)
        {
            Root = root;
            Nodes = nodes.AsReadOnly();
            Leaves = leaves.AsReadOnly();
            Filenames = filenames;
            Environment = environment;
            Model = model;
            Version = version;
            LodLevels = lodLevels;
            SourceCoordinates = sourceCoordinates;

            // Raw metadata can be fetched repeatedly on the Unity thread. One high-water mark per
            // file validates every reference in O(1), including sparse ranges and reverse DFS order.
            m_requiredFilePoints = new int[filenames.Length];
            foreach (var leaf in leaves)
                foreach (var range in leaf.Lods)
                    if (range.IsPresent)
                        m_requiredFilePoints[range.FileIndex] = Math.Max(m_requiredFilePoints[range.FileIndex], range.EndExclusive);
        }

        /// <summary>Parses a leaf-only PlayCanvas manifest and builds its normalized drawable hierarchy.</summary>
        public static StreamCatalog Parse(string json,
            SourceCoordinates sourceCoordinates = SourceCoordinates.Unspecified)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("Stream catalog JSON is empty.", nameof(json));
            if (json.Length > MaxJsonCharacters)
                throw new FormatException($"Stream catalog exceeds {MaxJsonCharacters:N0} characters.");
            if (!Enum.IsDefined(typeof(SourceCoordinates), sourceCoordinates))
                throw new ArgumentOutOfRangeException(nameof(sourceCoordinates));
            if (sourceCoordinates == SourceCoordinates.Unspecified)
                sourceCoordinates = SourceCoordinates.RUB;

            Dictionary<string, object> root = JsonValues.Object(
                MiniJson.DeserializeBounded(json, 2 * MaxTreeDepth + 16, 400_000), "root");
            if (root.OptionalBool("hierarchical", false))
                throw new NotSupportedException("Prebuilt hierarchical Streamed SOG catalogs are not supported.");

            int version = root.OptionalInt("version", 1);
            if (version != 1)
                throw new NotSupportedException($"Streamed SOG catalog version {version} is not supported.");

            int lodLevels = root.RequiredInt("lodLevels");
            if (lodLevels <= 0 || lodLevels > MaxLodLevels)
                throw new FormatException($"lodLevels must be between 1 and {MaxLodLevels}.");

            string[] filenames = ReadFilenames(root);
            string environment = ReadOptionalReference(root, "environment");
            string model = ReadModel(root);
            if (!root.TryGetValue("tree", out object treeValue))
                throw new FormatException("Required JSON member 'tree' is missing.");

            var leaves = new List<SourceNode>();
            var sourceNodes = new List<SourceNode>();
            SourceNode sourceRoot = ParseSourceTree(treeValue, lodLevels, filenames.Length,
                sourceCoordinates, sourceNodes, leaves);
            ValidateNoOverlaps(leaves, filenames.Length, lodLevels);
            ValidateDeclaredCounts(root, leaves, lodLevels);

            Aggregate(sourceNodes, lodLevels);
            List<StreamNode> emittedRoots = EmitBranch(sourceRoot, lodLevels - 1, lodLevels);
            if (emittedRoots.Count == 0)
                throw new FormatException("Stream catalog tree contains no drawable LOD nodes.");
            var normalizedRoot = new StreamNode
            {
                Level = -1,
                LeafStart = 0,
                LeafCount = leaves.Count,
                Bounds = sourceRoot.Bounds,
                PointCount = 0,
                LodRange = StreamLodRange.Missing,
                Lods = CreateMissingRanges(lodLevels),
                PendingChildren = emittedRoots
            };
            var nodes = new List<StreamNode>();
            Flatten(normalizedRoot, -1, nodes);
            var normalizedLeaves = new List<StreamLeaf>(leaves.Count);
            for (int i = 0; i < leaves.Count; i++)
            {
                normalizedLeaves.Add(new StreamLeaf
                {
                    Index = i,
                    Bounds = leaves[i].Bounds,
                    Lods = (StreamLodRange[])leaves[i].Lods.Clone()
                });
            }

            return new StreamCatalog(normalizedRoot, nodes, normalizedLeaves, filenames, environment, model, version,
                lodLevels, sourceCoordinates);
        }

        internal int RequiredFilePoints(int fileIndex)
        {
            if ((uint)fileIndex >= (uint)Filenames.Length)
                throw new ArgumentOutOfRangeException(nameof(fileIndex));
            return m_requiredFilePoints[fileIndex];
        }

        /// <summary>Validates the actual shard count, allowing unused points between or after leaf ranges.</summary>
        /// <param name="fileIndex">Zero-based index in the manifest file table.</param>
        /// <param name="splatCount">Total points in the file, excluding texture padding.</param>
        /// <exception cref="ArgumentOutOfRangeException">The file index is outside the table.</exception>
        /// <exception cref="FormatException">A referenced point is missing from the shard.</exception>
        public void ValidateFileSplatCount(int fileIndex, uint splatCount)
        {
            int required = RequiredFilePoints(fileIndex);
            if (required > splatCount)
                throw new FormatException(
                    $"LOD file '{Filenames[fileIndex]}' contains {splatCount:N0} points, but the catalog references index {required - 1:N0}.");
        }

        /// <summary>Normalizes and validates a catalog-relative resource path.</summary>
        public static string NormalizeReference(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxReferenceLength)
                throw new FormatException("Resource reference is empty or exceeds the supported path length.");
            // Avoid URI/local-path aliases: references are literal relative paths, not encoded URLs.
            if (value.IndexOf('\0') >= 0 || value.IndexOf('\\') >= 0 || value[0] == '/' ||
                value.IndexOf(':') >= 0 || value.IndexOf('?') >= 0 || value.IndexOf('#') >= 0 ||
                value.IndexOf('%') >= 0)
                throw new FormatException($"Resource reference '{value}' must be a plain relative path.");

            string[] segments = value.Split('/');
            foreach (string segment in segments)
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new FormatException($"Resource reference '{value}' contains an ambiguous or escaping path segment.");
            }
            return string.Join("/", segments);
        }

        static string[] ReadFilenames(Dictionary<string, object> root)
        {
            List<object> entries = root.RequiredArray("filenames");
            if (entries.Count == 0 || entries.Count > MaxFiles)
                throw new FormatException($"filenames must contain between 1 and {MaxFiles:N0} entries.");
            var filenames = new string[entries.Count];

            var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                filenames[i] = NormalizeReference(JsonValues.String(entries[i], $"filenames[{i}]"));
                if (!aliases.Add(filenames[i]))
                    throw new FormatException($"filenames contains an ambiguous duplicate resource path '{filenames[i]}'.");
            }
            return filenames;
        }

        static string ReadOptionalReference(Dictionary<string, object> root, string name)
        {
            if (!root.TryGetValue(name, out object value) || value == null)
                return null;
            return NormalizeReference(JsonValues.String(value, name));
        }

        static string ReadModel(Dictionary<string, object> root)
        {
            if (!root.TryGetValue("model", out object value) || value == null)
                return null;
            string model = JsonValues.String(value, "model");
            if (model == "antialiased" || model == "3dgs")
                return model;
            if (model == "2dgs")
                throw new NotSupportedException("Streamed SOG model '2dgs' is not supported.");
            throw new NotSupportedException($"Streamed SOG model '{model}' is not supported.");
        }

        static SourceNode ParseSourceTree(object value, int lodLevels, int fileCount,
            SourceCoordinates coordinates, List<SourceNode> nodes, List<SourceNode> leaves)
        {
            var stack = new Stack<PendingNode>();
            stack.Push(new PendingNode(JsonValues.Object(value, "tree"), 0, "tree", null));
            SourceNode root = null;
            while (stack.Count > 0)
            {
                PendingNode pending = stack.Pop();
                if (nodes.Count >= MaxTreeNodes)
                    throw new FormatException($"LOD tree exceeds {MaxTreeNodes:N0} nodes.");
                if (pending.Depth > MaxTreeDepth)
                    throw new FormatException($"LOD tree exceeds maximum depth {MaxTreeDepth} at {pending.Path}.");

                Dictionary<string, object> nodeData = pending.Data;
                Bounds bounds = ConvertBounds(ParseBounds(nodeData, pending.Path), coordinates, pending.Path);
                bool hasLods = nodeData.TryGetValue("lods", out object lodValue) && lodValue != null;
                bool hasChildren = nodeData.TryGetValue("children", out object childrenValue) && childrenValue != null;
                if (hasLods == hasChildren)
                    throw new FormatException($"{pending.Path} must contain exactly one of 'lods' or 'children'.");

                var node = new SourceNode(bounds, pending.Path);
                nodes.Add(node);
                if (pending.Parent != null)
                    pending.Parent.Children.Add(node);
                else
                    root = node;

                if (hasLods)
                {
                    ParseLods(JsonValues.Object(lodValue, $"{pending.Path}.lods"), node, lodLevels, fileCount);
                    leaves.Add(node);
                    node.LeafStart = leaves.Count - 1;
                    node.LeafCount = 1;
                }
                else
                {
                    List<object> children = JsonValues.Array(childrenValue, $"{pending.Path}.children");
                    if (children.Count == 0)
                        throw new FormatException($"{pending.Path}.children must not be empty.");
                    for (int i = children.Count - 1; i >= 0; i--)
                    {
                        Dictionary<string, object> child = JsonValues.Object(children[i], $"{pending.Path}.children[{i}]");
                        stack.Push(new PendingNode(child, pending.Depth + 1,
                            $"{pending.Path}.children[{i}]", node));
                    }
                }
            }
            return root;
        }

        static void ParseLods(Dictionary<string, object> lodObject, SourceNode node,
            int lodLevels, int fileCount)
        {
            node.Lods = CreateMissingRanges(lodLevels);
            bool hasDrawableRange = false;
            foreach (KeyValuePair<string, object> pair in lodObject)
            {
                if (!int.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int level) ||
                    level < 0 || level >= lodLevels || pair.Key != level.ToString(CultureInfo.InvariantCulture))
                    throw new FormatException($"{node.Path}.lods key '{pair.Key}' is not a canonical LOD index in [0,{lodLevels - 1}].");

                Dictionary<string, object> range = JsonValues.Object(pair.Value, $"{node.Path}.lods.{pair.Key}");
                int fileIndex = range.RequiredInt("file");
                int offset = range.OptionalInt("offset", 0);
                int count = range.OptionalInt("count", 0);
                if ((uint)fileIndex >= (uint)fileCount)
                    throw new FormatException($"{node.Path}.lods.{level}.file {fileIndex} is outside filenames.");
                if (offset < 0 || count < 0)
                    throw new FormatException($"{node.Path}.lods.{level} offset and count must be non-negative.");
                try { checked { _ = offset + count; } }
                catch (OverflowException)
                {
                    throw new FormatException($"{node.Path}.lods.{level} interval overflows Int32.");
                }
                if (count > 0)
                {
                    node.Lods[level] = new StreamLodRange(fileIndex, offset, count);
                    hasDrawableRange = true;
                }
            }
            if (!hasDrawableRange)
                throw new FormatException($"{node.Path}.lods must contain at least one drawable interval.");
        }

        static void Aggregate(List<SourceNode> nodes, int lodLevels)
        {
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                SourceNode node = nodes[i];
                if (node.Children.Count == 0)
                    continue;

                node.Lods = CreateMissingRanges(lodLevels);
                node.LeafStart = int.MaxValue;
                int leafEnd = 0;
                Vector3 boundsMin = Vector3.positiveInfinity;
                Vector3 boundsMax = Vector3.negativeInfinity;
                foreach (SourceNode child in node.Children)
                {
                    node.LeafStart = Math.Min(node.LeafStart, child.LeafStart);
                    leafEnd = Math.Max(leafEnd, child.LeafStart + child.LeafCount);
                    boundsMin = Vector3.Min(boundsMin, child.Bounds.min);
                    boundsMax = Vector3.Max(boundsMax, child.Bounds.max);
                }
                node.LeafCount = leafEnd - node.LeafStart;
                node.Bounds = CheckedBounds(boundsMin, boundsMax, node.Path);

                for (int level = 0; level < lodLevels; level++)
                    node.Lods[level] = AggregateLevel(node.Children, level);
            }
        }

        static StreamLodRange AggregateLevel(List<SourceNode> children, int level)
        {
            var parts = new List<StreamLodRange>();
            long total = 0;
            bool spread = false;
            foreach (SourceNode child in children)
            {
                StreamLodRange range = child.Lods[level];
                if (!range.HasPoints)
                {
                    spread = true;
                    continue;
                }
                parts.Add(range);
                total += range.Count;
                if (range.FileIndex < 0)
                    spread = true;
                if (total > int.MaxValue)
                    throw new FormatException("Aggregated LOD point count exceeds Int32 range.");
            }
            if (parts.Count == 0)
                return StreamLodRange.Missing;

            if (!spread)
            {
                parts.Sort((a, b) => a.Offset.CompareTo(b.Offset));
                int file = parts[0].FileIndex;
                long end = (long)parts[0].Offset + parts[0].Count;
                for (int i = 1; i < parts.Count && !spread; i++)
                {
                    StreamLodRange current = parts[i];
                    spread = current.FileIndex != file || current.Offset != end;
                    end += current.Count;
                }
                if (!spread)
                    return new StreamLodRange(file, parts[0].Offset, (int)total);
            }
            return new StreamLodRange(-1, 0, (int)total);
        }

        static List<StreamNode> EmitBranch(SourceNode source, int coarsest, int lodLevels)
        {
            if (coarsest < 0)
                return new List<StreamNode>();

            bool isLeaf = source.Children.Count == 0;
            int finestHeld = lodLevels;
            if (!isLeaf)
            {
                for (int level = lodLevels - 1; level >= 0; level--)
                {
                    StreamLodRange range = source.Lods[level];
                    if (range.Count > NodeSplats || (range.Count > 0 && range.FileIndex < 0))
                        break;
                    finestHeld = level;
                }
            }
            int finest = isLeaf ? 0 : Math.Min(finestHeld, coarsest + 1);
            List<StreamNode> below = new();
            if (!isLeaf)
            {
                foreach (SourceNode child in source.Children)
                    below.AddRange(EmitBranch(child, finest - 1, lodLevels));
            }
            if (finest > coarsest)
                return below;

            List<StreamNode> children = below;
            for (int level = finest; level <= coarsest; level++)
            {
                StreamLodRange range = source.Lods[level];
                if (!range.IsPresent)
                    continue;
                var lods = CreateMissingRanges(lodLevels);
                lods[level] = range;
                var current = new StreamNode
                {
                    Level = level,
                    LeafStart = source.LeafStart,
                    LeafCount = source.LeafCount,
                    Bounds = source.Bounds,
                    PointCount = range.Count,
                    LodRange = range,
                    Lods = lods,
                    PendingChildren = children
                };
                children = new List<StreamNode> { current };
            }
            return children;
        }

        static void Flatten(StreamNode node, int parentIndex, List<StreamNode> nodes)
        {
            if (nodes.Count >= MaxTreeNodes)
                throw new FormatException($"Normalized LOD tree exceeds {MaxTreeNodes:N0} nodes.");
            node.Index = nodes.Count;
            node.ParentIndex = parentIndex;
            nodes.Add(node);
            var children = node.PendingChildren;
            node.Children = new int[children.Count];
            for (int i = 0; i < children.Count; i++)
            {
                node.Children[i] = nodes.Count;
                Flatten(children[i], node.Index, nodes);
            }
            node.PendingChildren = null;
        }

        static StreamLodRange[] CreateMissingRanges(int count)
        {
            var ranges = new StreamLodRange[count];
            for (int i = 0; i < count; i++)
                ranges[i] = StreamLodRange.Missing;
            return ranges;
        }

        static void ValidateNoOverlaps(List<SourceNode> leaves, int fileCount, int lodLevels)
        {
            var ranges = new List<StreamLodRange>[fileCount];
            for (int i = 0; i < fileCount; i++)
                ranges[i] = new List<StreamLodRange>();
            foreach (SourceNode leaf in leaves)
            {
                for (int level = 0; level < lodLevels; level++)
                {
                    StreamLodRange range = leaf.Lods[level];
                    if (range.IsPresent)
                        ranges[range.FileIndex].Add(range);
                }
            }

            for (int file = 0; file < fileCount; file++)
            {
                List<StreamLodRange> fileRanges = ranges[file];
                fileRanges.Sort((a, b) => a.Offset.CompareTo(b.Offset));
                long previousEnd = -1;
                foreach (StreamLodRange range in fileRanges)
                {
                    if (range.Offset < previousEnd)
                        throw new FormatException($"Catalog contains overlapping point ranges in '{file}'.");
                    previousEnd = (long)range.Offset + range.Count;
                }
            }
        }

        static void ValidateDeclaredCounts(Dictionary<string, object> root, List<SourceNode> leaves, int lodLevels)
        {
            var actual = new long[lodLevels];
            foreach (SourceNode leaf in leaves)
                for (int level = 0; level < lodLevels; level++)
                    actual[level] += leaf.Lods[level].Count;

            if (root.TryGetValue("counts", out object countsValue) && countsValue != null)
            {
                List<object> declared = JsonValues.Array(countsValue, "counts");
                if (declared.Count != lodLevels)
                    throw new FormatException($"counts must contain exactly {lodLevels} values.");
                for (int level = 0; level < lodLevels; level++)
                {
                    long count = ReadNonNegativeInteger(declared[level], $"counts[{level}]");
                    if (count != actual[level])
                        throw new FormatException($"counts[{level}] declares {count} points but tree ranges contain {actual[level]}.");
                }
            }

            if (root.TryGetValue("count", out object countValue) && countValue != null)
            {
                long declaredTotal = ReadNonNegativeInteger(countValue, "count");
                long actualTotal = 0;
                foreach (long levelCount in actual)
                    actualTotal += levelCount;
                if (declaredTotal != actualTotal)
                    throw new FormatException($"count declares {declaredTotal} points but tree ranges contain {actualTotal}.");
            }
        }

        static long ReadNonNegativeInteger(object value, string name)
        {
            long result;
            if (value is long integer)
                result = integer;
            else if (value is double number && !double.IsNaN(number) && !double.IsInfinity(number) &&
                     number >= long.MinValue && number < 9223372036854775808d && number == Math.Truncate(number))
                result = (long)number;
            else
                throw new FormatException($"JSON member '{name}' must be an integer in Int64 range.");
            if (result < 0)
                throw new FormatException($"JSON member '{name}' must be non-negative.");
            return result;
        }

        static Bounds ParseBounds(Dictionary<string, object> node, string path)
        {
            if (!node.TryGetValue("bound", out object value))
                throw new FormatException($"Required JSON member '{path}.bound' is missing.");
            Dictionary<string, object> bound = JsonValues.Object(value, $"{path}.bound");
            float[] min = bound.FloatArray("min", 3);
            float[] max = bound.FloatArray("max", 3);
            for (int axis = 0; axis < 3; axis++)
                if (min[axis] > max[axis])
                    throw new FormatException($"{path}.bound.min[{axis}] exceeds max[{axis}].");
            Vector3 minVector = new(min[0], min[1], min[2]);
            Vector3 maxVector = new(max[0], max[1], max[2]);
            return CheckedBounds(minVector, maxVector, path);
        }

        static Bounds ConvertBounds(Bounds source, SourceCoordinates coordinates, string path)
        {
            (float xs, float ys, float zs) = GsplatUtils.AxisSigns(coordinates);
            Vector3 signs = new(xs, ys, zs);
            Vector3 a = Vector3.Scale(source.min, signs);
            Vector3 b = Vector3.Scale(source.max, signs);
            Vector3 min = Vector3.Min(a, b);
            Vector3 max = Vector3.Max(a, b);
            return CheckedBounds(min, max, path);
        }

        static Bounds CheckedBounds(Vector3 min, Vector3 max, string path)
        {
            // Finite endpoints can still overflow Unity's float center or size, especially when
            // combining distant siblings. Do not let an invalid AABB reach selection or picking.
            var bounds = new Bounds((min + max) * 0.5f, max - min);
            if (!Finite(bounds.center) || !Finite(bounds.extents) || !Finite(bounds.min) || !Finite(bounds.max))
                throw new FormatException($"{path}.bound cannot be represented as finite Unity bounds.");
            return bounds;

            static bool Finite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
        }

        sealed class SourceNode
        {
            public readonly string Path;
            public readonly List<SourceNode> Children = new();
            public Bounds Bounds;
            public StreamLodRange[] Lods;
            public int LeafStart;
            public int LeafCount;

            public SourceNode(Bounds bounds, string path)
            {
                Bounds = bounds;
                Path = path;
            }
        }

        readonly struct PendingNode
        {
            public readonly Dictionary<string, object> Data;
            public readonly int Depth;
            public readonly string Path;
            public readonly SourceNode Parent;

            public PendingNode(Dictionary<string, object> data, int depth, string path, SourceNode parent)
            {
                Data = data;
                Depth = depth;
                Path = path;
                Parent = parent;
            }
        }
    }
}
