// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    /// <summary>Logical point cost and reference counts per physical source page. Never includes padding.</summary>
    internal sealed class CutCost
    {
        internal readonly long Points;
        internal readonly Dictionary<PageKey, int> PageRefs;

        internal CutCost(long points, Dictionary<PageKey, int> pageRefs)
        {
            Points = points;
            PageRefs = pageRefs;
        }
    }

    internal readonly struct MissingLeafInterval
    {
        internal readonly int Start, EndExclusive;
        internal MissingLeafInterval(int start, int endExclusive) { Start = start; EndExclusive = endExclusive; }
    }

    /// <summary>Catalog facts that survive camera, target, residency and failed shard changes.</summary>
    internal sealed class CoverageFloor
    {
        internal readonly StreamCatalog Catalog;
        internal readonly int PageSize;
        internal readonly int[] RequiredPrefix;
        internal readonly StreamCutMember[] Members;
        internal readonly MissingLeafInterval[] MissingIntervals;
        internal readonly int[] FileIndices;
        internal readonly CutCost Cost;
        internal long PointSum => Cost.Points;
        internal int RequiredLeaves => RequiredPrefix[RequiredPrefix.Length - 1];
        internal bool IsComplete => MissingIntervals.Length == 0;

        // Parse checked all leaf source intervals across every LOD once. A normalized member that
        // exactly covers those intervals can therefore never overlap a member of another DFS leaf
        // partition. Cache this proof at open instead of sorting every trial cut on every camera move.
        readonly bool[] drawable;
        internal readonly bool[] Splittable;

        internal CoverageFloor(StreamCatalog catalog, int pageSize)
        {
            Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
            PageSize = pageSize;

            int leaves = catalog.Leaves.Count;
            RequiredPrefix = new int[checked(leaves + 1)];
            for (int i = 0; i < leaves; ++i)
            {
                if (catalog.Leaves[i].Index != i)
                    throw new FormatException("Manifest leaves must have consecutive DFS identities.");
                // A leaf in the manifest remains required even if every one of its subsequent reads fails.
                RequiredPrefix[i + 1] = checked(RequiredPrefix[i] + 1);
            }

            if (catalog.Root == null || catalog.Root.LeafStart != 0 || catalog.Root.LeafCount != leaves)
                throw new FormatException("The normalized root does not span the manifest leaves.");
            drawable = new bool[catalog.Nodes.Count];
            Splittable = new bool[drawable.Length];
            for (int i = drawable.Length - 1; i >= 0; --i)
            {
                var node = catalog.Nodes[i];
                if (node.Index != i || node.LeafStart < 0 || node.LeafCount <= 0
                    || (long)node.LeafStart + node.LeafCount > leaves || node.Children == null)
                    throw new FormatException("Invalid normalized DFS node or leaf interval.");
                bool complete = node.Children.Length != 0;
                int end = node.LeafStart;
                foreach (int index in node.Children)
                {
                    if (index <= i || index >= drawable.Length)
                        throw new FormatException("Normalized children must follow their parent in DFS order.");
                    var child = catalog.Nodes[index];
                    if (child.ParentIndex != i || child.LeafStart < end
                        || (long)child.LeafStart + child.LeafCount > node.LeafStart + node.LeafCount
                        || (node.Level >= 0 && child.Level >= node.Level))
                        throw new FormatException("Normalized child ownership or leaf intervals are ambiguous.");
                    complete &= child.LeafStart == end && drawable[index];
                    end = child.LeafStart + child.LeafCount;
                }
                drawable[i] = HasSourceProof(catalog, node);
                Splittable[i] = drawable[i] && complete && end == node.LeafStart + node.LeafCount;
            }

            var members = new List<StreamCutMember>();
            var files = new SortedSet<int>();
            var pending = new Stack<int>();
            var roots = PlayCanvasLodSelector.Coarsest(catalog);
            for (int i = roots.Count - 1; i >= 0; --i) pending.Push(roots[i]);
            while (pending.Count > 0)
            {
                int i = pending.Pop();
                var node = catalog.Nodes[i];
                if (drawable[i])
                {
                    members.Add(PlayCanvasLodSelector.Member(node));
                    files.Add(node.LodRange.FileIndex);
                    continue;
                }
                // Levels may be genuinely absent. Follow the normalized edges, never invent level-1.
                for (int j = node.Children.Length - 1; j >= 0; --j) pending.Push(node.Children[j]);
            }

            Members = members.ToArray();
            Cost = PlayCanvasLodSelector.GetCost(Members, pageSize);
            FileIndices = new int[files.Count];
            files.CopyTo(FileIndices);
            var holes = new List<MissingLeafInterval>();
            int cursor = 0;
            foreach (var member in Members)
            {
                if (member.LeafStart > cursor) holes.Add(new MissingLeafInterval(cursor, member.LeafStart));
                cursor = member.LeafEnd;
            }
            if (cursor < leaves) holes.Add(new MissingLeafInterval(cursor, leaves));
            MissingIntervals = holes.ToArray();
        }

        /// <summary>Counts required leaves backed by the supplied published cut, not by available pages.</summary>
        /// <param name="published">A DFS-ordered snapshot for this catalog; null means nothing has been published.</param>
        /// <returns>The represented leaf count; an ambiguous/foreign member cannot certify coverage.</returns>
        internal int CountCovered(IReadOnlyList<StreamCutMember> published)
        {
            if (published == null) return 0;
            int count = 0, end = 0;
            foreach (var member in published)
            {
                if ((uint)member.Node >= (uint)drawable.Length || !drawable[member.Node] || member.LeafStart < end) return 0;
                if (!Matches(member, Catalog.Nodes[member.Node])) return 0;
                // Source disjointness was proved at open. Exact member identity plus ordered leaf
                // intervals certifies the snapshot in O(n), without allocating/sorting on publication.
                count = checked(count + (RequiredPrefix[member.LeafEnd] - RequiredPrefix[member.LeafStart]));
                end = member.LeafEnd;
            }
            return count;
        }

        /// <summary>Opens the cold refinement gate only for a committed snapshot covering every original required leaf.</summary>
        /// <param name="published">Published DFS members. Null is a cold or withdrawn snapshot, never full.</param>
        internal bool IsFullyPublished(IReadOnlyList<StreamCutMember> published) =>
            IsComplete && RequiredLeaves > 0 && CountCovered(published) == RequiredLeaves;

        internal static bool Matches(StreamCutMember member, StreamNode node) =>
            member.Node == node.Index && member.Lod == node.Level && member.LeafStart == node.LeafStart
            && member.LeafEnd == (long)node.LeafStart + node.LeafCount && member.File == node.LodRange.FileIndex
            && member.Offset == node.LodRange.Offset && member.Count == node.LodRange.Count;

        internal static bool HasSourceProof(StreamCatalog catalog, StreamNode node)
        {
            StreamLodRange range = node.LodRange;
            if (node.Level < 0 || !range.IsPresent) return false;
            if (node.Level >= catalog.LodLevels || (uint)range.FileIndex >= (uint)catalog.Filenames.Length
                || range.Offset < 0 || (long)range.Offset + range.Count > int.MaxValue)
                throw new FormatException("Normalized node contains an invalid level, file or source range.");
            return range.Count == node.PointCount && node.HasExactLeafCoverage(catalog.Leaves);
        }
    }
}
