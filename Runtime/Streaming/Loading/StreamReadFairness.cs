// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Gsplat.Streaming
{
    /// <summary>Tracks the age of still-owed detail work independently of camera revisions.</summary>
    internal sealed class StreamReadFairness<T>
    {
        // One oldest-first opportunity per four successful detail operations keeps the common case
        // near-first, yet new near work cannot keep jumping the queue. Count work, not seconds:
        // waiting on a decode or rejecting a slot quote is not a successful opportunity to serve.
        const int NearTurns = 3;

        readonly Dictionary<T, (long Ticket, long Scan)> m_waiting;
        readonly List<T> m_retired = new();
        long m_ticket, m_scan;
        int m_nearServed;

        internal StreamReadFairness(IEqualityComparer<T> comparer = null) => m_waiting = new(comparer);
        internal bool OldestFirst => m_nearServed >= NearTurns;

        internal void BeginScan() => ++m_scan;

        /// <returns>A positive FIFO ticket, stable across rescans and the caller's equivalent keys.</returns>
        internal long Keep(T item)
        {
            long ticket = m_waiting.TryGetValue(item, out var prior) ? prior.Ticket : ++m_ticket;
            m_waiting[item] = (ticket, m_scan);
            return ticket;
        }

        internal void EndScan()
        {
            // Never retain an abandoned target to "catch up" later. Only work still owed by the
            // current plan can retain its place across a turn or a committed-baseline revision.
            foreach (var pair in m_waiting)
                if (pair.Value.Scan != m_scan)
                    m_retired.Add(pair.Key);
            foreach (var item in m_retired)
                m_waiting.Remove(item);
            m_retired.Clear();
        }

        internal long Ticket(T item) => m_waiting[item].Ticket;
        internal bool Forget(T item) => m_waiting.Remove(item);
        internal void RecordSuccess() => m_nearServed = OldestFirst ? 0 : m_nearServed + 1;
    }

    /// <summary>Offers pending whole groups for quoting, without acquiring or revoking ownership.</summary>
    internal sealed class StreamReadAdmissionOrder
    {
        readonly struct Entry
        {
            internal readonly StreamCoverageTransaction Group;
            internal readonly StreamReadIntent Rank;
            internal readonly bool Compound;
            internal readonly long Ticket;

            internal Entry(StreamCoverageTransaction group, StreamReadIntent rank, bool compound, long ticket)
            {
                Group = group;
                Rank = rank;
                Compound = compound;
                Ticket = ticket;
            }
        }

        readonly StreamReadFairness<StreamCoverageTransaction> m_fair = new(StreamGroupComparer.Instance);
        readonly List<Entry> m_near = new(), m_oldest = new();
        readonly HashSet<StreamCoverageTransaction> m_examined = new();
        int m_nearCursor, m_oldestCursor;
        bool m_coarseReady;

        internal bool OldestFirst => m_coarseReady && m_fair.OldestFirst;

        internal void Begin(bool coarseReady)
        {
            m_coarseReady = coarseReady;
            m_near.Clear();
            m_oldest.Clear();
            m_examined.Clear();
            m_nearCursor = m_oldestCursor = 0;
            m_fair.BeginScan();
        }

        internal void Add(StreamCoverageTransaction group, StreamReadIntent rank, bool compound)
        {
            long ticket = m_coarseReady && rank.Tier != 0 && !compound ? m_fair.Keep(group) : 0;
            m_near.Add(new Entry(group, rank, compound, ticket));
        }

        internal void End()
        {
            m_fair.EndScan();
            if (m_coarseReady)
            {
                m_oldest.AddRange(m_near);
                m_oldest.Sort(CompareOldest);
                m_near.Sort(CompareNear);
            }
            else
                m_near.Sort(CompareCold);
        }

        static int CompareCold(Entry a, Entry b) => Compare(a, b, false, false);
        static int CompareNear(Entry a, Entry b) => Compare(a, b, true, false);
        static int CompareOldest(Entry a, Entry b) => Compare(a, b, true, true);

        static int Compare(Entry a, Entry b, bool coarseReady, bool oldestFirst)
        {
            // Try independent swaps first. An earlier compound quote can reserve pages that an independent swap needs.
            if (a.Compound != b.Compound)
                return a.Compound ? 1 : -1;
            if (oldestFirst && a.Ticket != 0 && b.Ticket != 0)
                return a.Ticket.CompareTo(b.Ticket);
            return StreamShardWave.Compare(a.Rank, b.Rank, coarseReady);
        }

        internal bool TryNext(out StreamCoverageTransaction group)
        {
            bool oldest = OldestFirst;
            var order = oldest ? m_oldest : m_near;
            ref int cursor = ref (oldest ? ref m_oldestCursor : ref m_nearCursor);
            // A turn can change within the same admit pass. Skipped/denied quotes don't spend it,
            // but retrying a group already examined in this pass cannot make an invalid quote fit.
            while (cursor < order.Count)
            {
                group = order[cursor++].Group;
                if (m_examined.Add(group))
                    return true;
            }
            group = null;
            return false;
        }

        internal void RecordAdmission(StreamCoverageTransaction group)
        {
            if (m_fair.Forget(group))
                m_fair.RecordSuccess();
        }
    }
}
