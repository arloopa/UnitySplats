// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal enum TargetRejectReason
    {
        IncompleteFloor, BaseExceedsTarget, TargetPoints, SortPoints, TerminalPages
    }

    /// <summary>First barrier on the global switch axis. Node -1 denotes the unsplittable floor itself.</summary>
    internal readonly struct TargetRejection
    {
        internal readonly int Node;
        internal readonly TargetRejectReason Reason;
        internal readonly long Needed, Limit;

        internal TargetRejection(int node, TargetRejectReason reason, long needed, long limit)
        {
            Node = node;
            Reason = reason;
            Needed = needed;
            Limit = limit;
        }
    }

    /// <summary>One real TARGET prefix, including its direct cold-floor handoff cost, not an adjacent edge price.</summary>
    internal readonly struct TargetPrefix
    {
        internal readonly long Points;
        internal readonly int Pages, BootPages, SplitNode;

        internal TargetPrefix(long points, int pages, int bootPages, int splitNode)
        {
            Points = points;
            Pages = pages;
            BootPages = bootPages;
            SplitNode = splitNode;
        }
    }

    internal sealed class TargetSelection
    {
        internal readonly StreamCutMember[] DesiredMembers;
        internal readonly CutCost Cost;
        internal readonly TargetRejection? FirstRejected;

        internal TargetSelection(StreamCutMember[] members, CutCost cost, TargetRejection? rejected)
        {
            DesiredMembers = members;
            Cost = cost;
            FirstRejected = rejected;
        }
    }

    internal static partial class PlayCanvasLodSelector
    {
        /// <summary>Fixes required leaf identities and proves the coarsest complete normalized ranges before any I/O.</summary>
        /// <param name="catalog">Parsed leaf-only manifest.</param><param name="pageSize">Positive points per page.</param>
        /// <returns>A full-scene target, with gaps explicit instead of removing failed leaves from its denominator.</returns>
        /// <exception cref="ArgumentNullException">Catalog is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Page size is not positive.</exception>
        /// <exception cref="FormatException">The normalized DFS ownership or ranges are ambiguous.</exception>
        internal static CoverageFloor BuildFloor(StreamCatalog catalog, int pageSize) => new(catalog, pageSize);

        internal static StreamCutMember Member(StreamNode node)
        {
            var range = node.LodRange;
            return new StreamCutMember(node.Index, node.Level, node.LeafStart, node.LeafCount,
                range.FileIndex, range.Offset, range.Count);
        }

        /// <summary>Computes logical cost; physical padding and repeated references to the same page are not extra slots.</summary>
        /// <param name="members">A DFS-ordered cut. Both leaf intervals and same-file source intervals must be disjoint.</param>
        /// <param name="pageSize">Positive point capacity of one physical page.</param>
        /// <returns>Valid source points and positive reference counts indexed by physical page key.</returns>
        /// <exception cref="ArgumentException">A cut is missing, invalid or ambiguous.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Page size is not positive.</exception>
        internal static CutCost GetCost(IReadOnlyList<StreamCutMember> members, int pageSize) =>
            MeasureCost(members, pageSize, new Dictionary<PageKey, int>(), null);

        // A retained CutCost must own its references. Only a repriced layout supplies scratch.
        internal static CutCost MeasureCost(IReadOnlyList<StreamCutMember> members, int pageSize,
            Dictionary<PageKey, int> refs, StreamCutMember[] sourceOrder)
        {
            if (members == null) throw new ArgumentNullException(nameof(members));
            if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
            if (!StreamCoverage.IsDisjoint(members, sourceOrder))
                throw new ArgumentException("Cut must be in DFS order with disjoint leaf and source ranges.", nameof(members));
            refs.Clear();
            long points = 0;
            for (int i = 0; i < members.Count; ++i)
            {
                var member = members[i];
                if (member.File < 0 || member.Offset < 0 || member.Count <= 0 || member.LeafEnd <= member.LeafStart)
                    throw new ArgumentException("A cut member must own a nonempty drawable interval.", nameof(members));
                points = checked(points + member.Count);
                foreach (var span in StreamPageSpan.Split(member, pageSize))
                {
                    refs.TryGetValue(span.Key, out int n);
                    refs[span.Key] = checked(n + 1);
                }
            }
            return new CutCost(points, refs);
        }

        /// <summary>Looks up a single complete, real hierarchy edge for capacity pricing and ready-only replacement.</summary>
        /// <param name="catalog">The same validated catalog that owns the parent.</param>
        /// <param name="parent">A drawable logical member, not a physical page.</param>
        /// <param name="children">All immediate normalized children in DFS order, or an empty array on failure.</param>
        /// <returns>False for foreign or missing members, leaf nodes and refinements leaving a gap.</returns>
        internal static bool TryGetRefinement(StreamCatalog catalog, StreamCutMember parent, out StreamCutMember[] children)
        {
            children = Array.Empty<StreamCutMember>();
            if (catalog == null || (uint)parent.Node >= (uint)catalog.Nodes.Count) return false;
            var node = catalog.Nodes[parent.Node];
            if (!CoverageFloor.Matches(parent, node) || !CoverageFloor.HasSourceProof(catalog, node)
                || node.Children.Length == 0) return false;
            int cursor = node.LeafStart;
            foreach (int index in node.Children)
            {
                var child = catalog.Nodes[index];
                if (child.LeafStart != cursor || child.Level < 0 || child.Level >= node.Level
                    || !CoverageFloor.HasSourceProof(catalog, child)) return false;
                cursor = checked(cursor + child.LeafCount);
            }
            if (cursor != parent.LeafEnd) return false;
            children = new StreamCutMember[node.Children.Length];
            for (int i = 0; i < children.Length; ++i) children[i] = Member(catalog.Nodes[node.Children[i]]);
            return true;
        }

        internal sealed class TargetWorkspace
        {
            internal readonly SwitchHeap Heap = new();
            internal readonly Dictionary<PageKey, int> PageRefs = new();
            internal bool[] Selected = Array.Empty<bool>();
            internal StreamCatalog Catalog;
            internal StreamCutMember[] LastCut;
            readonly List<StreamCutMember> m_first = new(), m_second = new();

            // Only the live session borrows these buffers. The current demand must survive
            // until SetDesired compares it, including scans which leave the demand unchanged.
            internal (IReadOnlyList<StreamCutMember> DesiredMembers, TargetRejection? FirstRejected) SelectLive(
                StreamCatalog catalog, IReadOnlyList<LodView> views, CoverageFloor floor,
                long targetSplats, long pointCapacity, int pageQuota, IReadOnlyList<StreamCutMember> current)
            {
                var (floorOnly, size, _, rejected) = Scan(catalog, views, floor, targetSplats,
                    pointCapacity, pageQuota, null, this);
                if (floorOnly) return (floor.Members, rejected);
                if (current.Count == size)
                {
                    int same = 0;
                    while (same < size && Selected[current[same].Node]) ++same;
                    if (same == size) return (current, rejected);
                }
                var next = ReferenceEquals(current, m_first) ? m_second : m_first;
                next.Clear();
                for (int i = 0; i < Selected.Length; ++i)
                    if (Selected[i]) next.Add(Member(catalog.Nodes[i]));
                return (next, rejected);
            }

            // Cost.PageRefs belongs to this scan. Only the immutable cut and stopping reason
            // may leave the session workspace. Capacity quotes still own independent results.
            internal (StreamCutMember[] DesiredMembers, TargetRejection? FirstRejected) Select(
                StreamCatalog catalog, IReadOnlyList<LodView> views, CoverageFloor floor,
                long targetSplats, long pointCapacity, int pageQuota)
            {
                var result = SelectCore(catalog, views, floor, targetSplats, pointCapacity, pageQuota, null, this);
                Catalog = catalog;
                LastCut = result.DesiredMembers;
                return (LastCut, result.FirstRejected);
            }
        }

        /// <summary>Chooses the last whole-scene cut before the first unaffordable event on the PlayCanvas TARGET axis.</summary>
        /// <param name="catalog">The same normalized catalog used to construct the floor.</param>
        /// <param name="views">One or more real applicable camera views; no-view open is not a selection request.</param>
        /// <param name="floor">Fixed full-scene leaf identities and their coarsest available ranges.</param>
        /// <param name="targetSplats">Nonnegative effective point target. Never truncates the floor.</param>
        /// <param name="pointCapacity">Nonnegative session sort capacity in valid points, not padded slots.</param>
        /// <param name="pageQuota">Nonnegative session terminal page limit, not physical exchange capacity.</param>
        /// <param name="trace">Optional reusable destination; replaced with the floor and every accepted prefix.</param>
        /// <returns>DFS-ordered logical members, actual cost and the first stopping reason, if any.</returns>
        /// <exception cref="ArgumentException">Missing or incompatible catalog/floor, invalid views or negative limits.</exception>
        internal static TargetSelection SelectTarget(StreamCatalog catalog, IReadOnlyList<LodView> views,
            CoverageFloor floor, long targetSplats, long pointCapacity, int pageQuota, List<TargetPrefix> trace = null) =>
            SelectCore(catalog, views, floor, targetSplats, pointCapacity, pageQuota, trace, new TargetWorkspace());

        static TargetSelection SelectCore(StreamCatalog catalog, IReadOnlyList<LodView> views,
            CoverageFloor floor, long targetSplats, long pointCapacity, int pageQuota, List<TargetPrefix> trace,
            TargetWorkspace workspace)
        {
            var (floorOnly, size, cost, rejected) = Scan(catalog, views, floor, targetSplats,
                pointCapacity, pageQuota, trace, workspace);
            if (floorOnly) return new TargetSelection(floor.Members, cost, rejected);
            var selected = workspace.Selected;
            // DFS node indices are stable catalog identities. Hash or camera order is never a cut order.
            // Within one catalog node identity fixes the entire member. Never overwrite an
            // older result: it can still be the desired cut while the session compares epochs.
            var prior = workspace.LastCut;
            if (workspace.Catalog == catalog && prior != null && prior.Length == size)
            {
                int matched = 0;
                while (matched < size && selected[prior[matched].Node]) ++matched;
                if (matched == size)
                    return new TargetSelection(prior, cost, rejected);
            }
            var result = new StreamCutMember[size];
            int write = 0;
            for (int i = 0; i < selected.Length; ++i)
                if (selected[i]) result[write++] = Member(catalog.Nodes[i]);
            return new TargetSelection(result, cost, rejected);
        }

        static (bool FloorOnly, int Size, CutCost Cost, TargetRejection? Rejection) Scan(
            StreamCatalog catalog, IReadOnlyList<LodView> views, CoverageFloor floor, long targetSplats,
            long pointCapacity, int pageQuota, List<TargetPrefix> trace, TargetWorkspace workspace)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            if (floor == null || floor.Catalog != catalog) throw new ArgumentException("Floor belongs to another catalog.", nameof(floor));
            if (views == null || views.Count == 0) throw new ArgumentException("TARGET requires a real view.", nameof(views));
            if (targetSplats < 0) throw new ArgumentOutOfRangeException(nameof(targetSplats));
            if (pointCapacity < 0) throw new ArgumentOutOfRangeException(nameof(pointCapacity));
            if (pageQuota < 0) throw new ArgumentOutOfRangeException(nameof(pageQuota));
            foreach (var view in views) ValidateView(view);

            long points = floor.PointSum;
            int bootPages = floor.Cost.PageRefs.Count;
            trace?.Clear();
            trace?.Add(new TargetPrefix(points, bootPages, bootPages, -1));
            (bool, int, CutCost, TargetRejection?) StopAtFloor(TargetRejectReason why, long needed, long limit) =>
                (true, floor.Members.Length, floor.Cost, new TargetRejection(-1, why, needed, limit));

            if (!floor.IsComplete) return StopAtFloor(TargetRejectReason.IncompleteFloor, floor.RequiredLeaves, floor.CountCovered(floor.Members));
            if (points > targetSplats) return StopAtFloor(TargetRejectReason.BaseExceedsTarget, points, targetSplats);
            if (points > pointCapacity) return StopAtFloor(TargetRejectReason.SortPoints, points, pointCapacity);
            if (bootPages > pageQuota) return StopAtFloor(TargetRejectReason.TerminalPages, bootPages, pageQuota);

            // The first unaffordable event leaves siblings in the heap. A new camera scan
            // must always restart from the complete floor, even after a rejected split.
            var heap = workspace.Heap;
            heap.Clear();
            if (workspace.Selected.Length != catalog.Nodes.Count)
                workspace.Selected = new bool[catalog.Nodes.Count];
            else
                Array.Clear(workspace.Selected, 0, workspace.Selected.Length);
            var selected = workspace.Selected;
            var refs = workspace.PageRefs;
            refs.Clear();
            foreach (var pair in floor.Cost.PageRefs)
                refs.Add(pair.Key, pair.Value);
            foreach (var member in floor.Members)
            {
                selected[member.Node] = true;
                ScheduleTarget(catalog.Nodes[member.Node], floor, views, heap);
            }

            TargetRejection? rejected = null;
            int size = floor.Members.Length;
            while (heap.Count != 0)
            {
                var parent = catalog.Nodes[heap.Peek().NodeIndex];
                long trial = checked(points + CheckedChildDelta(catalog, parent));
                if (trial > targetSplats || trial > pointCapacity)
                {
                    bool target = trial > targetSplats;
                    rejected = new TargetRejection(parent.Index, target ? TargetRejectReason.TargetPoints : TargetRejectReason.SortPoints,
                        trial, target ? targetSplats : pointCapacity);
                    break; // A cheaper sibling is not the next cut on the common distance axis.
                }

                UpdatePages(parent, -1);
                foreach (int child in parent.Children) UpdatePages(catalog.Nodes[child], 1);
                if (refs.Count > pageQuota)
                {
                    rejected = new TargetRejection(parent.Index, TargetRejectReason.TerminalPages, refs.Count, pageQuota);
                    foreach (int child in parent.Children) UpdatePages(catalog.Nodes[child], -1);
                    UpdatePages(parent, 1);
                    break;
                }

                heap.Pop();
                points = trial;
                selected[parent.Index] = false;
                foreach (int child in parent.Children)
                {
                    selected[child] = true;
                    ScheduleTarget(catalog.Nodes[child], floor, views, heap);
                }
                size = checked(size + parent.Children.Length - 1);
                trace?.Add(new TargetPrefix(points, refs.Count, bootPages, parent.Index));
            }

            return (false, size, new CutCost(points, refs), rejected);

            void UpdatePages(StreamNode node, int direction)
            {
                foreach (var span in StreamPageSpan.Split(Member(node), floor.PageSize))
                {
                    refs.TryGetValue(span.Key, out int n);
                    int next = checked(n + direction);
                    if (next == 0) refs.Remove(span.Key);
                    else refs[span.Key] = next;
                    // Boot counts the *original* floor union this exact cut, not adjacent events.
                    // Floor keys never leave that union; only first/last non-floor references affect it.
                    if (trace != null && (next == 0 || n == 0) && !floor.Cost.PageRefs.ContainsKey(span.Key))
                        bootPages = checked(bootPages + direction);
                }
            }
        }

        static void ScheduleTarget(StreamNode node, CoverageFloor floor, IReadOnlyList<LodView> views, SwitchHeap heap)
        {
            if (!floor.Splittable[node.Index]) return;
            var metric = Measure(node, views);
            // A positive switch is a valid TARGET event. Scale 1 is a LIMIT convention, not a cap here.
            double point = metric.LogDistance - (node.Level - 1) * Math.Log(DefaultDistanceMultiplier);
            heap.Push(new SwitchEvent(point, node.Index, metric.IsPrimary));
        }
    }
}
