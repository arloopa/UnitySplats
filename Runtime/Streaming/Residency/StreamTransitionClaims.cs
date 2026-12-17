// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    // A replan constructs fresh group objects. Ownership follows the same ordered endpoints within
    // one catalog generation, not that object's address or the hash of its page union.
    internal sealed class StreamGroupComparer : IEqualityComparer<StreamCoverageTransaction>
    {
        internal static readonly StreamGroupComparer Instance = new();

        public bool Equals(StreamCoverageTransaction x, StreamCoverageTransaction y)
        {
            if (ReferenceEquals(x, y))
                return true;
            return x != null && y != null && SameMembers(x.Old, y.Old) && SameMembers(x.Next, y.Next);
        }

        static bool SameMembers(List<StreamCutMember> x, List<StreamCutMember> y)
        {
            if (x.Count != y.Count)
                return false;
            for (int i = 0; i < x.Count; ++i)
                if (!x[i].SameMember(y[i]))
                    return false;
            return true;
        }

        public int GetHashCode(StreamCoverageTransaction group)
        {
            unchecked
            {
                int hash = 17;
                foreach (var member in group.Old)
                    hash = (hash * 31 + member.Node) * 31 + member.Lod;
                hash = hash * 31 + group.Old.Count;
                foreach (var member in group.Next)
                    hash = (hash * 31 + member.Node) * 31 + member.Lod;
                return hash;
            }
        }
    }

    /// <summary>Session-local logical reservations. No method materializes, frees or recycles a physical slot.</summary>
    internal sealed class StreamTransitionClaims
    {
        readonly StreamPlanRetention m_retention = new();
        readonly Dictionary<StreamCoverageTransaction, PageKey[]> m_owners = new(StreamGroupComparer.Instance);
        readonly Dictionary<PageKey, int> m_refs = new();

        internal long Epoch { get; private set; }
        internal IEnumerable<PageKey> HeldKeys => m_refs.Keys;
        internal bool IsHeld(PageKey key) => m_refs.ContainsKey(key);
        internal int OwnerCount(PageKey key) => m_refs.TryGetValue(key, out int count) ? count : 0;
        internal bool Contains(StreamCoverageTransaction group) => m_owners.ContainsKey(group);

        // Admit only after a whole-group capacity/workspace quote, before the first file wave. Reserving
        // just that wave deadlocks multi-file swaps when another group takes the remaining slot.
        internal void Admit(StreamCoverageTransaction group, int pageSize)
        {
            if (m_owners.ContainsKey(group))
                return;
            var unique = PlayCanvasLodSelector.GetCost(group.Next, pageSize).PageRefs.Keys;
            var keys = new PageKey[unique.Count];
            unique.CopyTo(keys, 0);
            foreach (var key in keys)
                m_refs[key] = OwnerCount(key) + 1;
            m_owners.Add(group, keys);
            ++Epoch;
        }

        internal bool Release(StreamCoverageTransaction group)
        {
            if (!m_owners.TryGetValue(group, out var keys))
                return false;

            m_owners.Remove(group);
            foreach (var key in keys)
            {
                int owners = m_refs[key];
                if (owners == 1)
                    m_refs.Remove(key);
                else
                    m_refs[key] = owners - 1;
            }
            ++Epoch;
            return true;
        }

        // Revocation is logical only. A canceled worker, pending order, or recorded graph may still
        // borrow the same mapping independently; its owner releases it at actual completion/retirement.
        internal void RetainOnly(IReadOnlyList<StreamCoverageTransaction> plan)
        {
            if (m_owners.Count == 0)
                return;
            foreach (var group in m_retention.FindStale(m_owners, plan))
                Release(group);
            m_retention.Clear();
        }
    }

    // Collect before removing: a release also changes the page reference counts.
    internal sealed class StreamPlanRetention
    {
        readonly HashSet<StreamCoverageTransaction> m_keep = new(StreamGroupComparer.Instance);
        readonly List<StreamCoverageTransaction> m_stale = new();

        internal List<StreamCoverageTransaction> FindStale<T>(Dictionary<StreamCoverageTransaction, T> previous,
            IReadOnlyList<StreamCoverageTransaction> plan)
        {
            for (int i = 0; i < plan.Count; ++i)
                m_keep.Add(plan[i]);
            foreach (var group in previous.Keys)
                if (!m_keep.Contains(group))
                    m_stale.Add(group);
            return m_stale;
        }

        internal void Clear()
        {
            m_keep.Clear();
            m_stale.Clear();
        }
    }

    /// <summary>Memoizes failed group quotes by the facts capable of changing their answer.</summary>
    internal sealed class StreamHandoffRetryGate
    {
        readonly struct Block
        {
            internal readonly StreamHandoffBlock Reason;
            internal readonly long Layout, Slots, Reservations, Workspace;

            internal Block(StreamHandoffBlock reason, long layout, long slots, long reservations, long workspace)
            {
                Reason = reason;
                Layout = layout;
                Slots = slots;
                Reservations = reservations;
                Workspace = workspace;
            }
        }

        readonly StreamPlanRetention m_retention = new();
        readonly Dictionary<StreamCoverageTransaction, Block> m_blocked = new(StreamGroupComparer.Instance);

        // Layout includes the actual committed baseline/caps, not a camera-motion counter. A mere
        // orbit cannot make four protected keys fit in three slots, and must not restart the read.
        internal bool ShouldQuote(StreamCoverageTransaction group, long layoutRevision, long slotRevision,
            long reservationRevision, long workspaceRevision)
        {
            if (!m_blocked.TryGetValue(group, out var block) || block.Layout != layoutRevision)
                return true;
            return block.Reason switch
            {
                StreamHandoffBlock.WaitForSlots =>
                    block.Slots != slotRevision || block.Reservations != reservationRevision,
                StreamHandoffBlock.WaitForWorkspace => block.Workspace != workspaceRevision,
                _ => false
            };
        }

        internal void Record(StreamCoverageTransaction group, StreamHandoffBlock reason,
            long layoutRevision, long slotRevision, long reservationRevision, long workspaceRevision)
        {
            if (reason == StreamHandoffBlock.None)
                m_blocked.Remove(group);
            else
                m_blocked[group] = new Block(reason, layoutRevision, slotRevision, reservationRevision, workspaceRevision);
        }

        internal void RetainOnly(IReadOnlyList<StreamCoverageTransaction> plan)
        {
            if (m_blocked.Count == 0)
                return;
            foreach (var group in m_retention.FindStale(m_blocked, plan))
                m_blocked.Remove(group);
            m_retention.Clear();
        }
    }

    internal readonly struct StreamSlotStamp : IEquatable<StreamSlotStamp>
    {
        internal readonly long SessionGeneration;
        internal readonly int Slot;
        internal readonly ulong SlotGeneration;

        internal StreamSlotStamp(long sessionGeneration, int slot, ulong slotGeneration)
        {
            if (slot < 0)
                throw new ArgumentOutOfRangeException(nameof(slot));
            SessionGeneration = sessionGeneration;
            Slot = slot;
            SlotGeneration = slotGeneration;
        }

        public bool Equals(StreamSlotStamp other) => Slot == other.Slot &&
            SlotGeneration == other.SlotGeneration && SessionGeneration == other.SessionGeneration;

        public override bool Equals(object obj) => obj is StreamSlotStamp other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(SessionGeneration, Slot, SlotGeneration);
    }

    /// <summary>
    /// Freezes logical-to-physical identities at sort launch; validates them again before publication.
    /// Even a matching proof does not release a GPU fence or make an old order's slots recyclable.
    /// </summary>
    internal sealed class StreamMappingProof
    {
        readonly Dictionary<PageKey, StreamSlotStamp> m_mappings;

        internal StreamMappingProof(Dictionary<PageKey, StreamSlotStamp> mappings)
            : this(mappings, false) { }

        // Only the single in-flight sort can borrow this table. External proofs still take
        // a defensive copy because callers can change their mapping while a job runs.
        internal static StreamMappingProof Borrow(Dictionary<PageKey, StreamSlotStamp> frozen) =>
            new(frozen, true);

        StreamMappingProof(Dictionary<PageKey, StreamSlotStamp> mappings, bool borrow)
        {
            if (mappings == null) throw new ArgumentNullException(nameof(mappings));
            m_mappings = borrow ? mappings : new Dictionary<PageKey, StreamSlotStamp>(mappings);
        }

        internal Dictionary<PageKey, StreamSlotStamp>.KeyCollection Keys => m_mappings.Keys;
        internal bool Contains(PageKey key) => m_mappings.ContainsKey(key);

        internal bool Matches(Func<PageKey, StreamSlotStamp?> lookup)
        {
            foreach (var pair in m_mappings)
            {
                var current = lookup(pair.Key);
                if (!current.HasValue || !pair.Value.Equals(current.Value))
                    return false;
            }
            return true;
        }
    }
}
