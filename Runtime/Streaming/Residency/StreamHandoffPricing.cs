// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal readonly struct StreamHandoffPrice
    {
        internal readonly StreamHandoffQuote StaticBlock;
        // Sorted and immutable after pricing. Only an otherwise admissible exchange needs this data.
        internal readonly PageKey[] NextKeys;

        internal StreamHandoffPrice(StreamHandoffQuote staticBlock, PageKey[] nextKeys = null)
        {
            StaticBlock = staticBlock;
            NextKeys = nextKeys ?? Array.Empty<PageKey>();
        }

        internal bool TerminalFits => StaticBlock.Allowed || StaticBlock.Reason == StreamHandoffBlock.HandoffHardLimit;
        internal bool TerminalConflict => StaticBlock.Reason == StreamHandoffBlock.TerminalPoints ||
            StaticBlock.Reason == StreamHandoffBlock.TerminalPages;
    }

    /// <summary>Prices exact replacement groups against an immutable committed cut, without reserving slots.</summary>
    internal sealed class StreamHandoffPricing
    {
        internal IReadOnlyList<StreamCutMember> Committed { get; private set; }
        CutCost m_baseline;
        readonly int m_pageSize;
        int[] m_sourceOrder = Array.Empty<int>();
        readonly IComparer<int> m_bySource;
        readonly Dictionary<PageKey, (int Delta, bool Next)> m_changes = new();

        internal StreamHandoffPricing(IReadOnlyList<StreamCutMember> committed, int pageSize,
            StreamCutMember[] scratch = null)
        {
            m_pageSize = pageSize;
            m_bySource = Comparer<int>.Create(CompareSource);
            Reset(committed, scratch);
        }

        int CompareSource(int left, int right)
        {
            var a = Committed[left];
            var b = Committed[right];
            return a.File != b.File ? a.File.CompareTo(b.File) : a.Offset.CompareTo(b.Offset);
        }

        // Existing prices own their sorted NextKeys. Only the baseline and the reverse
        // index are private scratch. Never search the unused tail after a cut shrinks.
        internal void Reset(IReadOnlyList<StreamCutMember> committed, StreamCutMember[] scratch)
        {
            m_baseline = PlayCanvasLodSelector.MeasureCost(committed, m_pageSize,
                m_baseline?.PageRefs ?? new Dictionary<PageKey, int>(), scratch);
            Committed = committed;
            if (m_sourceOrder.Length < committed.Count)
                m_sourceOrder = new int[Math.Max(committed.Count, m_sourceOrder.Length * 2)];
            for (int i = 0; i < committed.Count; ++i)
                m_sourceOrder[i] = i;
            Array.Sort(m_sourceOrder, 0, committed.Count, m_bySource);
        }

        internal bool IsCommitted(PageKey key) => m_baseline.PageRefs.ContainsKey(key);

        internal StreamHandoffPrice Prepare(StreamCoverageTransaction group, int[] required,
            long pointLimit, int keyLimit, int poolSlots)
        {
            // Quote only the connected replacement, not a freshly merged/sorted whole-scene cut.
            // Keep the same coverage and overlap proof here; publication still independently uses
            // TryReplace and physical readiness. Large compound batches use heap scratch to bound
            // stack use, while a typical local group needs only a few old identities.
            Span<int> removed = group.Old.Count <= 64 ? stackalloc int[group.Old.Count] : new int[group.Old.Count];
            if (!ProvesReplacement(group, required, removed))
                return Block(StreamHandoffBlock.Coverage, 0, 0);

            long points = m_baseline.Points;
            m_changes.Clear();
            foreach (int index in removed)
            {
                // Use the actual old range matched by identity, not the candidate's description of it.
                var member = Committed[index];
                points -= member.Count;
                AddRange(member, -1);
            }
            foreach (var member in group.Next)
                points += member.Count;
            if (points > pointLimit)
                return Block(StreamHandoffBlock.TerminalPoints, points, pointLimit);

            foreach (var member in group.Next)
                AddRange(member, 1);
            int terminal = m_baseline.PageRefs.Count, peak = terminal, nextCount = 0;
            foreach (var pair in m_changes)
            {
                m_baseline.PageRefs.TryGetValue(pair.Key, out int before);
                int after = before + pair.Value.Delta;
                if (before == 0 && after > 0)
                    ++terminal;
                else if (before > 0 && after == 0)
                    --terminal;

                // Terminal K may drop an old reference, but S still has to hold that page for
                // the old draw until handoff. Count the unique committed union Next, not deltas.
                if (pair.Value.Next)
                {
                    ++nextCount;
                    if (before == 0)
                        ++peak;
                }
            }
            if (terminal > keyLimit)
                return Block(StreamHandoffBlock.TerminalPages, terminal, keyLimit);
            if (peak > poolSlots)
                return Block(StreamHandoffBlock.HandoffHardLimit, peak, poolSlots);

            var nextKeys = nextCount == 0 ? Array.Empty<PageKey>() : new PageKey[nextCount];
            int fill = 0;
            foreach (var pair in m_changes)
                if (pair.Value.Next)
                    nextKeys[fill++] = pair.Key;
            Array.Sort(nextKeys, static (a, b) => StreamTransitionPlanner.CompareKeys(a, b));
            return new StreamHandoffPrice(default, nextKeys);
        }

        bool ProvesReplacement(StreamCoverageTransaction group, int[] required, Span<int> removed)
        {
            if (!group.PreservesCoverage(required) || !StreamCoverage.IsDisjoint(group.Next))
                return false;

            int consumed = 0;
            for (int i = 0; i < Committed.Count && consumed < removed.Length; ++i)
                if (Committed[i].SameMember(group.Old[consumed]))
                    removed[consumed++] = i;
            if (consumed != removed.Length)
                return false;

            // Survivors were validated together once at this committed revision; Next was
            // validated above. The only new possible overlaps are Next against a survivor.
            // Check both interval types: disjoint leaf IDs do not excuse duplicate source points.
            foreach (var next in group.Next)
            {
                for (int i = FirstLeafOverlap(next.LeafStart); i < Committed.Count; ++i)
                {
                    if (Committed[i].LeafStart >= next.LeafEnd)
                        break;
                    if (removed.IndexOf(i) < 0)
                        return false;
                }
                int end = next.Offset + next.Count;
                for (int i = FirstSourceOverlap(next.File, next.Offset); i < Committed.Count; ++i)
                {
                    int index = m_sourceOrder[i];
                    var other = Committed[index];
                    if (other.File != next.File || other.Offset >= end)
                        break;
                    if (removed.IndexOf(index) < 0)
                        return false;
                }
            }
            return true;
        }

        int FirstLeafOverlap(int leafStart)
        {
            int lo = 0, hi = Committed.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (Committed[mid].LeafEnd <= leafStart)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        int FirstSourceOverlap(int file, int offset)
        {
            int lo = 0, hi = Committed.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                var item = Committed[m_sourceOrder[mid]];
                // Within one file the validated source ranges don't overlap, so their ends are
                // monotonic too. Touching half-open endpoints share no source points.
                if (item.File < file || item.File == file && item.Offset + item.Count <= offset)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        void AddRange(StreamCutMember member, int delta)
        {
            // A span touches exactly one reference in each intersected page, even with an
            // unaligned start; neighboring spans can share the page but not the source points.
            int first = member.Offset / m_pageSize;
            int last = (member.Offset + member.Count - 1) / m_pageSize;
            for (int i = first; i <= last; ++i)
            {
                var key = new PageKey((uint)member.File, (uint)i);
                m_changes.TryGetValue(key, out var change);
                m_changes[key] = (change.Delta + delta, change.Next || delta > 0);
            }
        }

        static StreamHandoffPrice Block(StreamHandoffBlock reason, long required, long available) =>
            new(new StreamHandoffQuote(reason, required, available));
    }

    /// <summary>One admission pass's shared physical headroom, updated only after whole-group claims are installed.</summary>
    internal sealed class StreamHandoffSlotPricing
    {
        readonly HashSet<PageKey> m_reclaimable = new();
        StreamTransitionClaims m_claims;
        Predicate<PageKey> m_materialized;
        long m_available;

        internal void Begin(int free, StreamTransitionClaims claims, Predicate<PageKey> materialized)
        {
            m_claims = claims;
            m_materialized = materialized;
            m_reclaimable.Clear();
            m_available = free;
            // The wave's versioned slots count as materialized even before upload. Counting their
            // outstanding promise again would underquote other groups while a decoder is in flight.
            foreach (var key in claims.HeldKeys)
                if (!materialized(key))
                    --m_available;
        }

        internal void AddCold(PageKey key, StreamHandoffPricing pricing)
        {
            if (!pricing.IsCommitted(key) && !m_claims.IsHeld(key) && m_materialized(key) && m_reclaimable.Add(key))
                ++m_available;
        }

        internal StreamHandoffQuote Quote(StreamHandoffPrice price, bool workspaceAvailable,
            bool captureNewKeys = false)
        {
            if (!price.StaticBlock.Allowed)
                return price.StaticBlock;
            long available = m_available;
            int missing = 0;
            List<PageKey> newKeys = null;
            foreach (var key in price.NextKeys)
            {
                // A cold slot that would be pinned by this particular group is not also available
                // for its other keys. Claims may share keys; only their first owner spends headroom.
                if (m_reclaimable.Contains(key))
                    --available;
                if (m_claims.IsHeld(key) || m_materialized(key))
                    continue;
                ++missing;
                if (captureNewKeys)
                    (newKeys ??= new List<PageKey>()).Add(key);
            }
            if (missing > available)
                return new StreamHandoffQuote(StreamHandoffBlock.WaitForSlots,
                    missing + Math.Max(0, -available), Math.Max(0, available));
            if (!workspaceAvailable)
                return new StreamHandoffQuote(StreamHandoffBlock.WaitForWorkspace, 1, 0);
            return new StreamHandoffQuote(StreamHandoffBlock.None, missing, available, newKeys?.AsReadOnly());
        }

        internal void RecordAdmission(StreamHandoffPrice price, long missing)
        {
            // No physical slot changes inside AdmitGroups. The only new facts within this pass
            // are the admitted promises and formerly reclaimable slots that they just pinned.
            m_available -= missing;
            foreach (var key in price.NextKeys)
                if (m_reclaimable.Remove(key))
                    --m_available;
        }
    }
}
