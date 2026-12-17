// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Gsplat.Formats;

namespace Gsplat.Streaming
{
    // One identity per session, even if a test adapter or a URL is reused across opens.
    internal sealed class StreamInputAccount
    {
        internal long Bytes, Peak, Hits, Stores, Evictions, Reclaims, Expired, Denied, LargestDenied;
        internal int Count;
        internal long Scan, Largest, Reopens;
        internal StreamReadUnit? LastLoss;
        internal StreamReadUnit? Active;
        internal bool ActiveNeeded;
    }

    internal sealed partial class StreamBudget
    {
        internal const long MiB = 1024L * 1024;
        internal const long RawAllowance = LocalStreamSource.MaxImageBytes + 3L * LocalStreamSource.MaxRgbaBytes;
        internal const long BlockAllowance = 4L * BakedStreamBlockCodec.MaxBytes;
        const int MaxInputs = 64;
        // Bounded managed bookkeeping, charged once while the domain holds suspended input.
        // Empty containers are reused so a switch never needs another native image or lease.
        internal const long RegistryBytes = 64 * 1024;
        const long BaseLayout = 320 * MiB;
        internal const long BurstLimit = 4 * RawAllowance;

        struct Entry
        {
            internal StreamInputAccount Owner;
            internal StreamReadUnit Unit;
            internal StreamInput Input;
            internal long Stamp, Scan, Bytes;
        }

        readonly Entry[] m_inputs = new Entry[MaxInputs];
        readonly Dictionary<(StreamInputAccount, StreamReadUnit), int> m_lookup = new(MaxInputs);
        long m_clock, m_inputsUsed, m_blocksUsed, m_optionalCpu;
        int m_rawPools;

        internal bool HasRawPools => m_rawPools > 0;
        internal long InputUsed => m_inputsUsed;
        internal long BlockUsed => m_blocksUsed;
        internal long InputLimit => Math.Min(BurstLimit, m_cpuLimit - m_cpuUsed + m_inputsUsed);
        internal BudgetFacts PlanningFacts => new(m_cpuLimit, m_gpuLimit,
            m_cpuUsed - m_inputsUsed - m_optionalCpu, m_gpuUsed, m_epoch);

        internal static long InputHeadroom(long cpuLimit, bool raw) =>
            Math.Min(raw ? RawAllowance : BlockAllowance, Math.Max(0, cpuLimit - BaseLayout));

        internal long PreferredHeadroom(bool raw) => InputHeadroom(m_cpuLimit, raw || m_rawPools > 0);
        internal void AttachRawPool() => ++m_rawPools;
        internal void DetachRawPool() => --m_rawPools;

        internal void BeginInputScan(StreamInputAccount owner, StreamReadUnit? active)
        {
            ++owner.Scan;
            owner.Active = active;
            owner.ActiveNeeded = false;
        }

        internal void MarkNeeded(StreamInputAccount owner, StreamReadUnit unit)
        {
            if (owner.Active is StreamReadUnit active && active.Equals(unit)) owner.ActiveNeeded = true;
            if (owner.Count > 0 && m_lookup.TryGetValue((owner, unit), out int slot))
                m_inputs[slot].Scan = owner.Scan;
        }

        // Must run between job completion and BeginWave. The incoming entry is removed first:
        // both sides trade the already quoted active space and only the net excess needs room.
        internal void Exchange(StreamInputAccount owner, IStreamInputSource source, StreamReadUnit next)
        {
            Transfer(owner, source, next);
            CheckInputLedger(owner, source.Active);
        }

        void Transfer(StreamInputAccount owner, IStreamInputSource source, StreamReadUnit next)
        {
            if (owner.Count != 0) Trim(owner, false);
            var previous = source.Active;
            if (previous.Verified is StreamReadUnit current && current.Equals(next)) return;
            StreamInput incoming = null;
            int free = -1;
            if (m_lookup.TryGetValue((owner, next), out int slot))
            {
                incoming = RemoveInput(slot);
                free = slot;
                ++owner.Hits;
            }

            if (incoming == null && owner.LastLoss is StreamReadUnit lost && lost.Equals(next))
            {
                ++owner.Reopens;
                owner.LastLoss = null;
            }

            if (previous.Verified is StreamReadUnit key && owner.ActiveNeeded)
            {
                long bytes = previous.Charge;
                owner.Largest = Math.Max(owner.Largest, bytes + RegistryBytes);
                bool block = key.Kind == StreamReadKind.BakedBlock;
                if (bytes > 0 && bytes + RegistryBytes <= InputLimit && (!block || bytes <= BlockAllowance))
                {
                    while (m_lookup.Count >= MaxInputs || bytes + m_inputsUsed +
                        (m_lookup.Count == 0 ? RegistryBytes : 0) > InputLimit ||
                        block && m_blocksUsed + bytes > BlockAllowance)
                    {
                        int victim = Victim(block && m_blocksUsed + bytes > BlockAllowance, owner);
                        Evict(victim, false);
                        if (free < 0) free = victim;
                    }
                    if (free < 0)
                    {
                        free = 0;
                        while (m_inputs[free].Owner != null) ++free;
                    }
                    ref var entry = ref m_inputs[free];
                    var spare = entry.Input;
                    entry = new Entry { Owner = owner, Unit = key, Input = previous,
                        Stamp = ++m_clock, Bytes = bytes, Scan = owner.Scan };
                    long charge = bytes + (m_lookup.Count == 0 ? RegistryBytes : 0);
                    m_lookup.Add((owner, key), free);
                    m_cpuUsed += charge;
                    m_inputsUsed += charge;
                    if (block) m_blocksUsed += bytes;
                    owner.Bytes += bytes;
                    owner.Peak = Math.Max(owner.Peak, owner.Bytes);
                    ++owner.Count;
                    ++owner.Stores;
                    source.Active = incoming ?? spare;
                    return;
                }
                owner.LastLoss = key;
                ++owner.Denied;
                owner.LargestDenied = Math.Max(owner.LargestDenied, bytes + RegistryBytes);
            }

            previous.Clear();
            if (incoming != null)
            {
                source.Active = incoming;
                m_inputs[free].Input = previous;
            }
        }

        internal void ReleaseInputs(StreamInputAccount owner)
        {
            if (owner.Count == 0) return;
            Trim(owner, true);
            CheckInputLedger(owner, null);
        }

        // Inspect suspended owners only. Other sessions can still be decoding into their
        // active containers. Closing one stream must leave every other charge untouched.
        [System.Diagnostics.Conditional("UNITY_EDITOR")]
        [System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
        [System.Diagnostics.Conditional("GSPLAT_LOD_ACCEPTANCE")]
        void CheckInputLedger(StreamInputAccount owner, StreamInput active)
        {
            long total = 0, blocks = 0, own = 0;
            int count = 0, ownCount = 0;
            for (int i = 0; i < m_inputs.Length; ++i)
            {
                ref var e = ref m_inputs[i];
                if (e.Owner == null) continue;
                if (e.Input == active || e.Input.Verified is not StreamReadUnit key || !key.Equals(e.Unit) ||
                    !m_lookup.TryGetValue((e.Owner, e.Unit), out int index) || index != i)
                    throw new InvalidOperationException("Suspended input ownership is inconsistent.");
                ++count;
                total += e.Bytes;
                if (e.Unit.Kind == StreamReadKind.BakedBlock) blocks += e.Bytes;
                if (e.Owner != owner) continue;
                ++ownCount;
                own += e.Bytes;
            }
            if (count != 0) total += RegistryBytes;
            if (count != m_lookup.Count || ownCount != owner.Count || own != owner.Bytes ||
                total != m_inputsUsed || total > InputLimit || blocks != m_blocksUsed || blocks > BlockAllowance ||
                m_cpuUsed < total || m_cpuUsed > m_cpuLimit || m_gpuUsed > m_gpuLimit)
                throw new InvalidOperationException("Suspended input charges are inconsistent with the shared budget.");
        }

        void Trim(StreamInputAccount owner, bool all)
        {
            for (int i = 0; i < MaxInputs && owner.Count != 0; ++i)
            {
                ref var e = ref m_inputs[i];
                if (e.Owner != owner || !all && e.Scan == owner.Scan) continue;
                ++owner.Expired;
                Evict(i, false, true);
            }
        }

        int Victim(bool blocksOnly, StreamInputAccount requester)
        {
            int best = -1;
            for (int i = 0; i < MaxInputs; ++i)
            {
                ref var e = ref m_inputs[i];
                if (e.Owner == null || blocksOnly && e.Unit.Kind != StreamReadKind.BakedBlock) continue;
                // Reclaim from the largest holder first. Within one account the stamp is LRU.
                // Equal shares prefer replacing our own entries instead of displacing another session.
                if (best < 0) { best = i; continue; }
                ref var prior = ref m_inputs[best];
                if (e.Owner.Bytes > prior.Owner.Bytes || e.Owner.Bytes == prior.Owner.Bytes &&
                    (e.Owner == requester && prior.Owner != requester ||
                     (e.Owner == requester) == (prior.Owner == requester) && e.Stamp < prior.Stamp))
                    best = i;
            }
            return best;
        }

        void Evict(int slot, bool mandatory, bool expired = false)
        {
            ref var entry = ref m_inputs[slot];
            if (!expired) entry.Owner.LastLoss = entry.Unit;
            if (mandatory) ++entry.Owner.Reclaims;
            else if (!expired) ++entry.Owner.Evictions;
            entry.Input.Clear();
            var empty = RemoveInput(slot);
            entry.Input = empty;
        }

        StreamInput RemoveInput(int slot)
        {
            ref var entry = ref m_inputs[slot];
            var owner = entry.Owner;
            m_lookup.Remove((owner, entry.Unit));
            long charge = entry.Bytes + (m_lookup.Count == 0 ? RegistryBytes : 0);
            m_inputsUsed -= charge;
            m_cpuUsed -= charge;
            if (entry.Unit.Kind == StreamReadKind.BakedBlock) m_blocksUsed -= entry.Bytes;
            owner.Bytes -= entry.Bytes;
            --owner.Count;
            var input = entry.Input;
            entry = default;
            return input;
        }
    }
}
