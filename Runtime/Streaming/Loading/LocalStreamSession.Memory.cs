// SPDX-License-Identifier: MIT

using System;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        long m_poolGpuBytes;

        // Snapshot only main-thread accounting. The decoder can be replacing planes while
        // the Inspector repaints, so even an apparently valid active header is off limits.
        internal readonly struct MemorySnapshot
        {
            internal readonly BudgetFacts Domain;
            internal readonly long Required, Shared, Limit, Catalog, Pool, Gpu, Wave, Centers, Sort;
            internal readonly long Bytes, Peak, Hits, Losses, Largest;
            internal readonly int Target, C, K, S;
            internal readonly StreamOrderBackend Backend;
            internal readonly StreamSourceKind Source;
            internal readonly bool Raw;
            internal readonly string Reason;

            internal MemorySnapshot(LocalStreamSession s)
            {
                var b = s.m_budget;
                Domain = b?.Facts ?? default;
                Required = b?.PlanningFacts.CpuUsed ?? 0;
                Shared = b?.InputUsed ?? 0;
                Limit = b?.InputLimit ?? 0;
                Catalog = s.m_catalogLease?.CpuBytes ?? 0;
                Pool = s.m_poolLease?.CpuBytes ?? 0;
                Gpu = Pool == 0 ? 0 : s.m_poolGpuBytes;
                Wave = Pool == 0 ? 0 : s.m_waveBudget;
                Target = s.m_target;
                C = s.m_sortCapacity;
                K = s.m_terminalPages;
                S = s.m_physicalSlots;
                Backend = s.m_orderBackend;
                Source = s.m_spec.Kind;
                Raw = s.m_adapter is RawStreamPageSource;
                Centers = Pool == 0 || Backend == StreamOrderBackend.GpuRadix ? 0 : 12L * PageCapacity * S;
                Sort = Pool - Wave - Centers;
                var account = s.m_inputs;
                Bytes = account.Bytes;
                Peak = account.Peak;
                Hits = account.Hits;
                Losses = account.Denied + account.Reclaims + account.Evictions;
                Largest = account.Largest;
                Reason = s.m_capacityReason ?? s.m_handoffReason ?? s.m_targetReason;
            }

            internal string Advice => !Raw
                ? "Verified blocks share an 8 MiB ceiling. Check concurrent streams and block locality."
                : Largest > StreamBudget.BurstLimit
                    ? "Input exceeds the suspension limit. Use smaller shards or a baked stream."
                    : $"Largest observed candidate including bookkeeping {Largest} bytes. " +
                      "More free CPU space may reduce repeated reads and decoding. Check concurrent streams and shard size.";
        }

        internal MemorySnapshot Memory => new(this);

#if UNITY_EDITOR
        (long Buffer, int Sort, int Slots) m_checkLimits;

        // Explicit Inspector action only. Re-quote the same backend and current view without
        // double billing the live pool. Keep competing mandatory leases and the catalog.
        internal string CheckMemory()
        {
            var m = Memory;
            if (!m_poolReady || m_closing || m.Pool == 0)
                return Diagnostic ?? "Waiting for catalog and capacity admission.";
            long other = m.Required - m.Pool;
            long gpu = m.Domain.GpuUsed - m.Gpu;
            const long unit = StreamBudget.MiB;
            long Round(long n) => (n + unit - 1) / unit;
            CapacityQuote Price(long cpu, bool expand, bool guard = true) => StreamCapacityPlanner.Quote(
                m_source.Catalog, m_floor, m_target, m_view.Present ? m_views : null, m_checkLimits.Buffer,
                new BudgetFacts(cpu, m.Domain.GpuLimit, other, gpu), CatalogReservation, m_orderBackend,
                m_checkLimits.Sort, expand, m_checkLimits.Slots, waveBytes: m_adapter.WaveBytes,
                nativeWebContextBytes: m_nativeWebContextBytes, shDegree: m_source.Profile.ShDegree,
                inputHeadroom: guard ? StreamBudget.InputHeadroom(cpu, m.Raw || m_budget.HasRawPools) : 0);

            var floor = Price(m.Domain.CpuLimit, false);
            string result = $"Coverage estimate ({floor.Kind}) incl. other required leases " +
                $"CPU {Round(other + floor.CpuBytes)} / GPU {Round(gpu + floor.GpuBytes)} MiB. " +
                $"Current layout requires CPU {Round(m.Required)} / GPU {Round(m.Domain.GpuUsed)} MiB. ";
            var unguarded = Price(m.Domain.CpuLimit, true, false);
            if (unguarded.Kind == CapacityKind.Full)
                result += $"Current view without input headroom C/K/S {unguarded.Caps.SortPoints}/" +
                    $"{unguarded.Caps.TerminalPages}/{unguarded.Caps.PhysicalSlots}. ";
            if (m.C < m.Target)
                result += "Sort capacity is below target. Check page overlap, CPU sort costs, GPU space and device limits. ";
            if (m.Losses == 0) return result + "No suspension pressure recorded.";
            result += m.Advice;
            long need = m.Peak + m.Largest;
            if (!m.Raw) return result;
            if (need > StreamBudget.BurstLimit)
                return result + " Peak plus the largest candidate exceeds the shared ceiling. Extra CPU alone cannot guarantee reuse.";
            for (long n = Math.Max(Round(m.Required + need), Round(m.Domain.CpuLimit) + 1);
                n <= Round(m.Domain.CpuLimit + StreamBudget.BurstLimit); n += 16)
            {
                var q = Price(n * unit, true);
                if (q.Kind != CapacityKind.Full || q.Caps.SortPoints < m.C || q.Caps.TerminalPages < m.K ||
                    q.Caps.PhysicalSlots < m.S || n * unit - other - q.CpuBytes < need) continue;
                return result + $" Current view re-quoted at {n} MiB CPU preserves capacities with room for " +
                    $"{Round(need)} MiB. Future hits depend on demand.";
            }
            return result + " No verified increase within the checked range. Pool expansion can consume extra CPU space.";
        }
#endif
    }
}
