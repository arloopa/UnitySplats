// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal enum StreamHandoffBlock
    {
        None, Coverage, TerminalPoints, TerminalPages, HandoffHardLimit, WaitForSlots, WaitForWorkspace
    }

    internal readonly struct StreamHandoffQuote
    {
        internal readonly StreamHandoffBlock Reason;
        internal readonly long Required;
        internal readonly long Available;
        internal readonly IReadOnlyList<PageKey> NewKeys;
        internal bool Allowed => Reason == StreamHandoffBlock.None;

        internal StreamHandoffQuote(StreamHandoffBlock reason, long required, long available,
            IReadOnlyList<PageKey> newKeys = null)
        {
            Reason = reason;
            Required = required;
            Available = available;
            NewKeys = newKeys ?? Array.Empty<PageKey>();
        }
    }

    /// <summary>Plans whole-node swaps. It cannot reserve renderer slots, issue reads or publish a snapshot.</summary>
    internal static class StreamTransitionPlanner
    {
        internal sealed class ReadyCutWorkspace
        {
            internal readonly List<StreamCoverageTransaction> AllReady = new();
            internal readonly List<PageKey> Recyclable = new();
            internal readonly List<StreamCutMember> First = new(), Second = new();
            internal readonly HashSet<PageKey> FitKeys = new(), BorrowKeys = new(), ColdKeys = new();
            StreamCutMember[] m_sourceOrder = Array.Empty<StreamCutMember>();

            internal StreamCutMember[] SourceOrder(int count)
            {
                if (m_sourceOrder.Length < count)
                    m_sourceOrder = new StreamCutMember[Math.Max(count, m_sourceOrder.Length * 2)];
                return m_sourceOrder;
            }
        }


        // A quote is for the current committed cut, not the adjacent events in the TARGET sweep.
        // Materialized includes a claimed slot with a read still in flight; readiness for drawing is stricter.
        internal static StreamHandoffQuote Quote(StreamCoverageTransaction group,
            IReadOnlyList<StreamCutMember> committed, int[] required, int pageSize, long pointLimit,
            int keyLimit, int poolSlots, int freeSlots, IEnumerable<PageKey> reclaimableNow,
            StreamTransitionClaims claims, Predicate<PageKey> materialized, bool workspaceAvailable)
        {
            if (pageSize <= 0 || pointLimit < 0 || keyLimit < 0 || poolSlots < 0 ||
                freeSlots < 0 || freeSlots > poolSlots)
                throw new ArgumentOutOfRangeException(nameof(poolSlots), "Invalid stream capacity facts.");
            if (!group.TryReplace(committed, required, static _ => true, out var terminal))
                return new StreamHandoffQuote(StreamHandoffBlock.Coverage, 0, 0);

            var end = PlayCanvasLodSelector.GetCost(terminal, pageSize);
            if (end.Points > pointLimit)
                return new StreamHandoffQuote(StreamHandoffBlock.TerminalPoints, end.Points, pointLimit);
            if (end.PageRefs.Count > keyLimit)
                return new StreamHandoffQuote(StreamHandoffBlock.TerminalPages, end.PageRefs.Count, keyLimit);

            var pinned = new HashSet<PageKey>(PlayCanvasLodSelector.GetCost(committed, pageSize).PageRefs.Keys);
            var next = PlayCanvasLodSelector.GetCost(group.Next, pageSize).PageRefs;
            pinned.UnionWith(next.Keys);
            // Every old key remains usable by the currently published order until the complete swap succeeds.
            // Other reservations/fences may expire; counting them here would turn a temporary wait permanent.
            if (pinned.Count > poolSlots)
                return new StreamHandoffQuote(StreamHandoffBlock.HandoffHardLimit, pinned.Count, poolSlots);

            var missing = new List<PageKey>();
            foreach (var key in next.Keys)
                if (!materialized(key) && !claims.IsHeld(key))
                    missing.Add(key);

            long available = AvailableSlots(freeSlots, pinned, reclaimableNow, claims, materialized);
            if (missing.Count > available)
            {
                // Negative headroom means merely pinning a previously cold mapping steals a slot
                // already promised to another future wave. Do not round it to zero before admission.
                return new StreamHandoffQuote(StreamHandoffBlock.WaitForSlots,
                    missing.Count + Math.Max(0, -available), Math.Max(0, available));
            }
            if (!workspaceAvailable)
                return new StreamHandoffQuote(StreamHandoffBlock.WaitForWorkspace, 1, 0);

            missing.Sort(CompareKeys);
            return new StreamHandoffQuote(StreamHandoffBlock.None, missing.Count, available, missing.AsReadOnly());
        }

        static long AvailableSlots(int freeSlots, HashSet<PageKey> protectedKeys, IEnumerable<PageKey> reclaimableNow,
            StreamTransitionClaims claims, Predicate<PageKey> materialized, HashSet<PageKey> scratch = null)
        {
            long available = freeSlots;
            foreach (var key in claims.HeldKeys)
                if (!materialized(key))
                    --available;
            // Only back-end-approved immediate retirees count. A candidate needing a mapped cold key
            // cannot also reclaim it; nor can it reclaim a key still held by another transaction.
            if (reclaimableNow != null)
            {
                var counted = scratch ?? new HashSet<PageKey>();
                counted.Clear();
                foreach (var key in reclaimableNow)
                    if (!protectedKeys.Contains(key) && !claims.IsHeld(key) && materialized(key) && counted.Add(key))
                        ++available;
            }
            return available;
        }

        // A READY fallback reads nothing, but borrowing an unclaimed resident can still consume
        // the last reclaimable slot promised to an admitted multi-file replacement. Check before sort.
        // The caller excludes committed, worker/sort borrows and renderer/fence users from reclaimableNow.
        internal static bool CanBorrowReady(IReadOnlyList<StreamCutMember> candidate, int pageSize, int freeSlots,
            IEnumerable<PageKey> reclaimableNow, StreamTransitionClaims claims, Predicate<PageKey> materialized,
            ReadyCutWorkspace workspace = null)
        {
            var keys = workspace?.BorrowKeys ?? new HashSet<PageKey>();
            keys.Clear();
            foreach (var member in candidate)
                foreach (var span in StreamPageSpan.Split(member, pageSize))
                    if (keys.Add(span.Key) && !materialized(span.Key))
                        return false;
            return AvailableSlots(freeSlots, keys, reclaimableNow, claims, materialized, workspace?.ColdKeys) >= 0;
        }

        // Page sharing does not change the leaf graph. A supplementary batch is needed only for a
        // terminal conflict: two independent leaves may both have to leave shared old page p before
        // the terminal K=1 limit permits either to use new page q. This is still the exact requested
        // endpoint, never an intermediate LOD or permission to evict a published page early.
        internal static StreamCoverageTransaction Combine(IReadOnlyList<StreamCoverageTransaction> groups)
        {
            var batch = new StreamCoverageTransaction();
            int included = 0;
            foreach (var group in groups)
            {
                if (group.Next.Count == 0)
                    continue;
                batch.Old.AddRange(group.Old);
                batch.Next.AddRange(group.Next);
                ++included;
            }
            if (included < 2)
                return null;
            batch.Old.Sort(static (a, b) => a.LeafStart.CompareTo(b.LeafStart));
            batch.Next.Sort(static (a, b) => a.LeafStart.CompareTo(b.LeafStart));
            // A group computed against another baseline can overlap these endpoints. Reject, rather
            // than silently double-counting members or constructing an ill-defined ownership transfer.
            return StreamCoverage.IsDisjoint(batch.Old) && StreamCoverage.IsDisjoint(batch.Next) ? batch : null;
        }

        internal static int CompareKeys(PageKey a, PageKey b) => a.FileIndex != b.FileIndex
            ? a.FileIndex.CompareTo(b.FileIndex) : a.PageInFile.CompareTo(b.PageInFile);

        // null means keep the existing snapshot, not "publish an empty order". The caller can hold
        // the returned candidate through sorting without changing committed or retiring its old pages.
        internal static List<StreamCutMember> BuildReadyCut(StreamCatalog catalog,
            IReadOnlyList<StreamCutMember> committed, IReadOnlyList<StreamCutMember> desired,
            int[] required, Predicate<StreamCutMember> ready, Predicate<IReadOnlyList<StreamCutMember>> fits,
            bool allowReadyFallback, Predicate<IReadOnlyList<StreamCutMember>> canBorrow = null,
            ReadyCutWorkspace workspace = null, List<StreamCoverageTransaction> unfilteredPlan = null)
        {
            workspace ??= new ReadyCutWorkspace();
            // Terminal capacity and temporary ownership are different rejection reasons. In particular,
            // a transient borrow deficit must not be interpreted as a reason to couple replacement groups.
            bool CanSubmit(IReadOnlyList<StreamCutMember> cut) => fits(cut) && (canBorrow == null || canBorrow(cut));
            // Supply failures only filter future reads. Already mapped pages can still be ready.
            var groups = unfilteredPlan ?? StreamCoverage.Plan(committed, desired,
                sourceOrder: workspace.SourceOrder(Math.Max(committed.Count, desired.Count)));
            List<StreamCutMember> candidate = null;
            var allReady = workspace.AllReady;
            allReady.Clear();
            foreach (var group in groups)
            {
                // An exit is not a source of staging capacity. Only closing the session clears an
                // otherwise live snapshot; desired omissions (including a broken shard) must not do it.
                if (group.Next.Count != 0 && group.Next.TrueForAll(ready))
                    allReady.Add(group);
            }

            // From empty, points/page unions only grow. If the whole ready batch fits, every prefix
            // fits too. Avoid sorting and pricing hundreds of successively larger coarse snapshots.
            if (committed.Count == 0 && allReady.Count > 1)
                candidate = TryReadyBatch(committed, required, CanSubmit, allReady);
            if (candidate == null)
            {
                bool terminalConflict = false;
                foreach (var group in allReady)
                {
                    // The previous admissible cut remains intact if this trial fails. Only the
                    // final result can escape these two buffers into an asynchronous sort/capture.
                    var baseline = (IReadOnlyList<StreamCutMember>)candidate ?? committed;
                    var merged = ReferenceEquals(candidate, workspace.First) ? workspace.Second : workspace.First;
                    if (!group.TryReplaceInto(baseline, required, static _ => true, merged,
                        workspace.SourceOrder(baseline.Count + group.Next.Count)))
                        continue;
                    if (!fits(merged))
                        terminalConflict = true;
                    else if (canBorrow == null || canBorrow(merged))
                        candidate = merged;
                }

                if (terminalConflict && allReady.Count > 1)
                    candidate = TryReadyBatch(committed, required, CanSubmit, allReady) ?? candidate;
            }

            // Cold start only submits the requested coarse members, not finer cache hits from another phase.
            // Even after that gate, a complete old representation outranks all non-target READY alternatives.
            if (allowReadyFallback && catalog != null && desired.Count != 0 &&
                HasUncoveredRequired(desired, candidate ?? committed, required))
                candidate = FillReadyHoles(catalog, committed, desired, required, ready, CanSubmit, candidate);

            // Unchanged committed members are normally pinned. If the supplied upload map disagrees,
            // never build a new order that silently inherits an invalid physical mapping.
            if (candidate == null || !candidate.TrueForAll(ready))
                return null;
            return ReferenceEquals(candidate, workspace.First) || ReferenceEquals(candidate, workspace.Second)
                ? new List<StreamCutMember>(candidate) : candidate;
        }

        static List<StreamCutMember> TryReadyBatch(IReadOnlyList<StreamCutMember> committed, int[] required,
            Predicate<IReadOnlyList<StreamCutMember>> fits, List<StreamCoverageTransaction> ready)
        {
            var batch = Combine(ready);
            return batch != null && batch.TryReplace(committed, required, static _ => true, out var merged) && fits(merged)
                ? merged : null;
        }

        static bool HasUncoveredRequired(IReadOnlyList<StreamCutMember> desired,
            IReadOnlyList<StreamCutMember> drawn, int[] required)
        {
            int first = 0;
            foreach (var target in desired)
            {
                int remaining = required[target.LeafEnd] - required[target.LeafStart];
                while (first < drawn.Count && drawn[first].LeafEnd <= target.LeafStart)
                    ++first;
                for (int i = first; remaining > 0 && i < drawn.Count && drawn[i].LeafStart < target.LeafEnd; ++i)
                    remaining -= required[Math.Min(target.LeafEnd, drawn[i].LeafEnd)] -
                                 required[Math.Max(target.LeafStart, drawn[i].LeafStart)];
                if (remaining > 0)
                    return true;
            }
            return false;
        }

        static List<StreamCutMember> FillReadyHoles(StreamCatalog catalog,
            IReadOnlyList<StreamCutMember> committed, IReadOnlyList<StreamCutMember> desired,
            int[] required, Predicate<StreamCutMember> ready, Predicate<IReadOnlyList<StreamCutMember>> fits,
            List<StreamCutMember> candidate)
        {
            // A broken/unrepresented interval is not permission to claim that the rest of an ancestor
            // was requested. The independent required denominator is never rebuilt from successes.
            int[] wanted = new int[required.Length];
            int target = 0;
            for (int leaf = 0; leaf + 1 < required.Length; ++leaf)
            {
                while (target < desired.Count && desired[target].LeafEnd <= leaf)
                    ++target;
                bool inTarget = target < desired.Count && desired[target].LeafStart <= leaf;
                wanted[leaf + 1] = wanted[leaf] + (inTarget ? required[leaf + 1] - required[leaf] : 0);
            }

            int covered = 0;
            foreach (var member in candidate ?? committed)
                covered += wanted[member.LeafEnd] - wanted[member.LeafStart];

            // Breadth from the actual desired nodes ranks neighbors by tree distance even with absent LODs.
            // The walk consults uploaded mappings only. No node it encounters becomes a read intent.
            var seen = new bool[catalog.Nodes.Count];
            var frontier = new Queue<int>();
            void Visit(int index)
            {
                if (index >= 0 && !seen[index])
                {
                    seen[index] = true;
                    frontier.Enqueue(index);
                }
            }

            foreach (var member in desired)
                Visit(member.Node);
            while (frontier.Count != 0 && covered < wanted[wanted.Length - 1])
            {
                var node = catalog.Nodes[frontier.Dequeue()];
                int start = node.LeafStart, end = checked(start + node.LeafCount);
                int wantedHere = wanted[end] - wanted[start];
                if (wantedHere == 0)
                    continue;
                if (node.Level >= 0 && node.LodRange.IsPresent && wantedHere == required[end] - required[start])
                {
                    var fallback = PlayCanvasLodSelector.Member(node);
                    if (TryFill(fallback, candidate ?? committed, required, ready, fits,
                        out var grown, out int gain))
                    {
                        candidate = grown;
                        covered += gain;
                    }
                }
                Visit(node.ParentIndex);
                foreach (int child in node.Children)
                    Visit(child);
            }
            return candidate;
        }

        static bool TryFill(StreamCutMember fallback, IReadOnlyList<StreamCutMember> drawn,
            int[] required, Predicate<StreamCutMember> ready, Predicate<IReadOnlyList<StreamCutMember>> fits,
            out List<StreamCutMember> result, out int gain)
        {
            result = null;
            gain = required[fallback.LeafEnd] - required[fallback.LeafStart];
            int lo = 0, hi = drawn.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (drawn[mid].LeafEnd <= fallback.LeafStart)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            int end = lo;
            for (; end < drawn.Count && drawn[end].LeafStart < fallback.LeafEnd; ++end)
            {
                var existing = drawn[end];
                // A single ready child must never punch through an existing drawable parent. Conversely,
                // a ready parent may take over a partial subtree if it actually fills a required hole.
                if (existing.LeafStart < fallback.LeafStart || existing.LeafEnd > fallback.LeafEnd)
                    return false;
                gain -= required[existing.LeafEnd] - required[existing.LeafStart];
            }

            if (gain <= 0 || !ready(fallback))
                return false;
            var transaction = new StreamCoverageTransaction();
            for (int i = lo; i < end; ++i)
                transaction.Old.Add(drawn[i]);
            transaction.Next.Add(fallback);
            return transaction.TryReplace(drawn, required, static _ => true, out result) && fits(result);
        }
    }
}
