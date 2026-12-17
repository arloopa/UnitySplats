// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Gsplat.Streaming
{
    internal readonly struct StreamReadIntent
    {
        internal readonly PageKey Key;
        internal readonly int Tier, Lod, LeafStart;
        internal readonly float Distance;

        internal StreamReadIntent(PageKey key, int tier, int lod, float distance, int leafStart)
        {
            Key = key;
            Tier = tier;
            Lod = lod;
            Distance = float.IsNaN(distance) ? float.PositiveInfinity : distance;
            LeafStart = leafStart;
        }

        internal StreamReadIntent WithKey(PageKey key) => new(key, Tier, Lod, Distance, LeafStart);
    }

    internal enum StreamReadChoice : byte
    {
        Original, SameUnit, Missing, Distance, Limit, Fair, Repair, Changed, Capacity, Opportunity, PreferRaw
    }

    /// <summary>One dispatch opportunity. Only the source can identify a complete, still-owned Raw input.</summary>
    internal readonly struct StreamReadPreference
    {
        internal readonly StreamReadUnit? Unit;
        internal readonly int Deviations;
        internal readonly bool Changed, Enabled;
        internal readonly int? PriorLeaf;
        internal readonly int Available;

        internal StreamReadPreference(StreamReadUnit? unit, int deviations, bool changed, int available,
            bool enabled, int? priorLeaf = null)
        {
            Unit = unit;
            Deviations = deviations;
            Changed = changed;
            Available = available;
            Enabled = enabled;
            PriorLeaf = priorLeaf;
        }

        internal static StreamReadChoice Compare(StreamReadIntent winner, StreamReadIntent candidate, bool coarseReady)
        {
            if (winner.Tier != candidate.Tier || (!coarseReady && winner.Lod != candidate.Lod))
                return StreamReadChoice.Missing;
            // Distances already include the facing penalty and are squared. No epsilon at zero:
            // a group containing the camera cannot be displaced by one outside its bounds.
            const double squaredRatio = 1.3225; // 1.15², rounded once to include the boundary.
            return winner.Distance >= 0 && candidate.Distance >= 0 &&
                !float.IsInfinity(winner.Distance) && !float.IsInfinity(candidate.Distance) &&
                candidate.Distance <= winner.Distance * squaredRatio
                ? StreamReadChoice.PreferRaw : StreamReadChoice.Distance;
        }
    }

    /// <summary>Deterministic selection for one bounded decoder wave, with no slot or worker side effects.</summary>
    internal static class StreamShardWave
    {
        internal static PageKey[] Select(List<StreamReadIntent> intents, int limit, Predicate<uint> canRun) =>
            SelectUnit(intents, limit, key => canRun(key.FileIndex), static key => key.FileIndex, false, null, out _, out _);

        internal static PageKey[] Select(List<StreamReadIntent> intents, int limit, Predicate<PageKey> canRun,
            Func<PageKey, StreamReadUnit> unitOf, bool coarseReady, StreamReadFairness<PageKey> fairness,
            out bool detailWave) =>
            SelectUnit(intents, limit, canRun, unitOf, coarseReady, fairness, out detailWave, out _);

        internal static PageKey[] Select(List<StreamReadIntent> intents, int limit, Predicate<PageKey> canRun,
            Func<PageKey, StreamReadUnit> unitOf, bool coarseReady, StreamReadFairness<PageKey> fairness,
            out bool detailWave, out bool hasMore) =>
            SelectUnit(intents, limit, canRun, unitOf, coarseReady, fairness, out detailWave, out hasMore);

        static PageKey[] SelectUnit<TUnit>(List<StreamReadIntent> intents, int limit, Predicate<PageKey> canRun,
            Func<PageKey, TUnit> unitOf, bool coarseReady, StreamReadFairness<PageKey> fairness, out bool detailWave, out bool hasMore)
        {
            return SelectUnit(intents, limit, canRun, unitOf, coarseReady, fairness, default,
                out _, out _, out detailWave, out hasMore);
        }

        internal static PageKey[] SelectUnit<TUnit>(List<StreamReadIntent> intents, int limit, Predicate<PageKey> canRun,
            Func<PageKey, TUnit> unitOf, bool coarseReady, StreamReadFairness<PageKey> fairness,
            StreamReadPreference preference, out StreamReadChoice choice, out StreamReadIntent original,
            out bool detailWave, out bool hasMore)
        {
            original = default;
            choice = StreamReadChoice.Original;
            hasMore = false;
            detailWave = false;
            if (limit <= 0)
                return Array.Empty<PageKey>();

            if (coarseReady && fairness != null)
            {
                fairness.BeginScan();
                // Issue tickets in stable plan order, never after sorting by the moving camera.
                foreach (var intent in intents)
                    if (intent.Tier != 0)
                        fairness.Keep(intent.Key);
                fairness.EndScan();
            }

            if (coarseReady)
                intents.Sort(static (a, b) => Compare(a, b, true));
            else
                intents.Sort(static (a, b) => Compare(a, b));

            int first = 0;
            while (first < intents.Count && !canRun(intents[first].Key)) ++first;
            if (first == intents.Count)
                return Array.Empty<PageKey>();

            detailWave = coarseReady && intents[first].Tier != 0;
            if (detailWave && fairness?.OldestFirst == true)
            {
                int tier = intents[first].Tier;
                long oldest = fairness.Ticket(intents[first].Key);
                for (int i = first + 1; i < intents.Count && intents[i].Tier == tier; ++i)
                {
                    long ticket = fairness.Ticket(intents[i].Key);
                    if (ticket < oldest && canRun(intents[i].Key))
                    {
                        first = i;
                        oldest = ticket;
                    }
                }
            }

            int originalIndex = first;
            original = intents[first];
            // The sorted winner remains the fallback. Do not rescan fairness or reserve extra slots
            // to extend a run. The first runnable page of the retained file is its best candidate.
            if (preference.Unit is { Kind: StreamReadKind.RawFile } raw)
            {
                var winner = intents[first];
                if (detailWave && fairness?.OldestFirst == true) choice = StreamReadChoice.Fair;
                else if (coarseReady && !detailWave) choice = StreamReadChoice.Repair;
                else if (preference.Changed || preference.PriorLeaf is int leaf && leaf != winner.LeafStart)
                    choice = StreamReadChoice.Changed;
                else if (winner.Key.FileIndex == raw.Index) choice = StreamReadChoice.SameUnit;
                else if (preference.Deviations >= 2) choice = StreamReadChoice.Limit;
                else
                {
                    choice = StreamReadChoice.Missing;
                    int candidate = -1;
                    for (int i = first + 1; i < intents.Count; ++i)
                    {
                        var item = intents[i];
                        if (item.Tier != winner.Tier || (!coarseReady && item.Lod != winner.Lod)) break;
                        if (item.Key.FileIndex != raw.Index || !canRun(item.Key)) continue;
                        choice = StreamReadPreference.Compare(winner, item, coarseReady);
                        candidate = i;
                        break;
                    }
                    if (choice == StreamReadChoice.PreferRaw)
                    {
                        if (!preference.Enabled) choice = StreamReadChoice.Opportunity;
                        else first = candidate;
                    }
                }
            }

            // The common eight-key working set fits on the stack. Only the final immutable
            // request crosses an await. A fallback must neither allocate a second request nor
            // scan fairness again. Larger limits are supported for independent selector callers.
            Span<PageKey> selected = limit <= StreamCapacityPlanner.MaxWavePages
                ? stackalloc PageKey[StreamCapacityPlanner.MaxWavePages]
                : new PageKey[Math.Min(limit, intents.Count)];
            int count = Coalesce(intents, first, limit, canRun, unitOf, selected, out hasMore);
            if (choice == StreamReadChoice.PreferRaw && count > preference.Available)
            {
                choice = StreamReadChoice.Capacity;
                count = Coalesce(intents, originalIndex, limit, canRun, unitOf, selected, out hasMore);
            }
            return selected.Slice(0, count).ToArray();
        }

        static int Coalesce<TUnit>(List<StreamReadIntent> intents, int first, int limit, Predicate<PageKey> canRun,
            Func<PageKey, TUnit> unitOf, Span<PageKey> selected, out bool hasMore)
        {
            hasMore = false;
            selected[0] = intents[first].Key;
            TUnit unit = unitOf(selected[0]);
            int count = 1;
            for (int i = 0; i < intents.Count; ++i)
            {
                var key = intents[i].Key;
                if (!canRun(key) || !EqualityComparer<TUnit>.Default.Equals(unitOf(key), unit) ||
                    selected.Slice(0, count).IndexOf(key) >= 0)
                    continue;
                // Peek only at distinct runnable claims. No speculative neighbor pages.
                if (count == limit)
                {
                    hasMore = true;
                    break;
                }
                selected[count++] = key;
            }
            return count;
        }

        internal static int Compare(StreamReadIntent a, StreamReadIntent b, bool coarseReady = false)
        {
            int comparison = a.Tier.CompareTo(b.Tier);
            if (comparison != 0) return comparison;

            // Before full coverage (or for later repair), stick to the coarse-first order.
            // For replacement groups, global LOD order can make near LOD0 wait for remote LOD2;
            // the distance is now primary, with coarse LOD retained only as a deterministic tie.
            bool nearFirst = coarseReady && a.Tier != 0;
            comparison = nearFirst ? a.Distance.CompareTo(b.Distance) : b.Lod.CompareTo(a.Lod);
            if (comparison != 0) return comparison;
            comparison = nearFirst ? b.Lod.CompareTo(a.Lod) : a.Distance.CompareTo(b.Distance);
            if (comparison != 0) return comparison;
            comparison = a.LeafStart.CompareTo(b.LeafStart);
            return comparison != 0 ? comparison : CompareKey(a.Key, b.Key);
        }

        internal static int CompareKey(PageKey a, PageKey b) => a.FileIndex == b.FileIndex ?
            a.PageInFile.CompareTo(b.PageInFile) : a.FileIndex.CompareTo(b.FileIndex);
    }

    /// <summary>Session resources cannot retire while any worker might still borrow them.</summary>
    internal static class StreamSessionEligibility
    {
        internal static bool WorkersDrained(Task open, Task decode, Task sort) =>
            open?.IsCompleted != false && decode?.IsCompleted != false && sort?.IsCompleted != false;
    }

#if UNITY_EDITOR
    /// <summary>Holds a real completed worker result so EditMode acceptance can exercise controlled late return.</summary>
    internal sealed class StreamAcceptanceJobGate
    {
        readonly TaskCompletionSource<bool> m_arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<bool> m_return = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Arrived => m_arrived.Task.IsCompleted;
        internal void AllowReturn() => m_return.TrySetResult(true);

        internal Task<T> Run<T>(Func<T> work, CancellationToken ct) => Task.Run(async () =>
        {
            T result = work();
            m_arrived.TrySetResult(true);
            // Deliberately don't abandon the borrow on cancellation: a native decoder may already be in
            // a call that cannot be interrupted. The session must hold all leases until this task returns.
            await m_return.Task.ConfigureAwait(false);
            return result;
        }, ct);
    }
#endif
}
