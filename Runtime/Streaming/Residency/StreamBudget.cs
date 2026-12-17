// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    // All admissions and lease returns run on the Unity thread. Worker completion is not a return.
    internal sealed partial class StreamBudget
    {
        internal readonly StreamPreparationBudget Preparation = new();
        readonly bool m_followProjectLimits;
        long m_cpuLimit;
        long m_gpuLimit;
        readonly List<Lease> m_optional = new();
        // Before an opener has its pool and one decode wave, a second 64 MiB catalog
        // can take the last bytes needed by the first. Queue before reading, not after.
        readonly List<object> m_catalogQueue = new();
        sealed class Parked
        {
            internal object Owner;
            internal long Catalog, Cpu, Gpu, FallbackCpu;
        }
        readonly List<Parked> m_parked = new();
        object m_preflight;
        long m_preflightBytes;
        long m_epoch;
        long m_cpuUsed;
        long m_gpuUsed;
        int m_liveLeases;

        internal long CpuUsed => m_cpuUsed;

        internal long GpuUsed => m_gpuUsed;

        internal long Epoch => m_epoch;
        internal BudgetFacts Facts => new(m_cpuLimit, m_gpuLimit, m_cpuUsed, m_gpuUsed, m_epoch);

        internal bool TryBeginCatalog(object owner, long bytes, out Lease lease)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
            lease = null;
            foreach (var w in m_parked)
                if (ReferenceEquals(w.Owner, owner)) return false; // Its one billed catalog is still alive.
            if (!m_catalogQueue.Contains(owner)) m_catalogQueue.Add(owner);
            if (m_preflight != null || !ReferenceEquals(m_catalogQueue[0], owner)) return false;
            // Returning a large active pool must benefit the earliest *affordable* waiter first.
            // A new catalog cannot take those bytes merely because it ticks earlier this frame.
            if (EarlierFunded(owner) || !CanHoldAnotherCatalog(bytes) || !TryReserve(bytes, 0, out lease)) return false;
            m_preflight = owner;
            m_preflightBytes = bytes;
            return true;
        }

        internal bool AllowOptionalHeadroom(object owner)
        {
            foreach (var waiter in m_parked)
                if (!ReferenceEquals(waiter.Owner, owner)) return false;
            foreach (var queued in m_catalogQueue)
                if (!ReferenceEquals(queued, owner)) return false;
            return true;
        }

        bool CanHoldAnotherCatalog(long bytes)
        {
            long retained = 0, largestPackage = 0;
            foreach (var w in m_parked)
            {
                retained = checked(retained + w.Catalog);
                largestPackage = Math.Max(largestPackage, Math.Max(w.Cpu, w.FallbackCpu));
            }
            // Parked sources are already billed. Even if every probe parks, leave enough
            // *hard* CPU for an existing necessary package after active leases are returned.
            // A native initialization can still fail: budget retention against its mandatory
            // fallback too, without reserving those bytes or using them to decide who is funded.
            return bytes <= m_cpuLimit - retained - largestPackage;
        }

        bool EarlierFunded(object owner)
        {
            foreach (var w in m_parked)
            {
                if (ReferenceEquals(w.Owner, owner)) break;
                if (w.Cpu <= m_cpuLimit - PlanningFacts.CpuUsed && w.Gpu <= m_gpuLimit - m_gpuUsed) return true;
            }
            return false;
        }

        internal void ParkCatalog(object owner, CapacityQuote required, long fallbackCpuBytes = 0)
        {
            if (fallbackCpuBytes < 0) throw new ArgumentOutOfRangeException(nameof(fallbackCpuBytes));
            if (owner == null) return;
            Parked existing = null;
            foreach (var waiter in m_parked)
                if (ReferenceEquals(waiter.Owner, owner)) { existing = waiter; break; }
            if (existing == null && !ReferenceEquals(owner, m_preflight)) return;
            if (required.CpuBytes <= 0)
                throw new ArgumentException("A parked opener must have a feasible stand-alone work package.", nameof(required));

            // The original parsed catalog stays billed once. A failed native allocation changes
            // this waiter's mandatory package, not its place in line. An unchanged quote must not
            // wake the queue again: static waiters otherwise spin on one another's epochs.
            if (existing != null)
            {
                if (existing.Cpu == required.CpuBytes && existing.Gpu == required.GpuBytes &&
                    existing.FallbackCpu == fallbackCpuBytes) return;
                existing.Cpu = required.CpuBytes;
                existing.Gpu = required.GpuBytes;
                existing.FallbackCpu = fallbackCpuBytes;
            }
            else
            {
                m_parked.Add(new Parked { Owner = owner, Catalog = m_preflightBytes, Cpu = required.CpuBytes,
                    Gpu = required.GpuBytes, FallbackCpu = fallbackCpuBytes });
                m_catalogQueue.Remove(owner);
                m_preflight = null; m_preflightBytes = 0;
            }
            ++m_epoch;
        }

        // The optional init probe runs under the quoted reservation, without letting another
        // opener overtake this catalog. The caller owns and cleans native objects on probe failure.
        internal bool TryCommitCapacity(object owner, CapacityQuote quote, out Lease lease, Func<bool> prepare = null,
            long fallbackCpuBytes = 0)
        {
            if (quote.Kind != CapacityKind.Full && quote.Kind != CapacityKind.Partial)
                throw new ArgumentException("Only an affordable fixed layout can be committed.", nameof(quote));
            if (fallbackCpuBytes < 0) throw new ArgumentOutOfRangeException(nameof(fallbackCpuBytes));
            bool ownsCatalog = ReferenceEquals(owner, m_preflight) && owner != null;
            foreach (var w in m_parked) ownsCatalog |= ReferenceEquals(w.Owner, owner);
            if (!ownsCatalog) throw new InvalidOperationException("Cannot commit without owning one preflight or parked catalog.");
            lease = null;
            if (!EarlierFunded(owner) && TryReserve(quote.CpuBytes, quote.GpuBytes, out lease))
            {
                bool accepted = false;
                try
                {
                    if (prepare != null && !prepare()) return false;
                    // Only successful admission consumes the catalog claim. If native allocation
                    // failed, the same already-counted source can quote the cooperative workspace.
                    EndCatalog(owner);
                    accepted = true;
                    return true;
                }
                finally
                {
                    if (!accepted)
                    {
                        lease.Dispose();
                        lease = null;
                    }
                }
            }
            ParkCatalog(owner, quote, fallbackCpuBytes);
            return false;
        }

        internal void EndCatalog(object owner)
        {
            if (owner == null) return;
            bool removed = m_catalogQueue.Remove(owner);
            for (int i = 0; i < m_parked.Count; ++i)
                if (ReferenceEquals(m_parked[i].Owner, owner)) { m_parked.RemoveAt(i); removed = true; break; }
            if (!removed) return;
            if (ReferenceEquals(owner, m_preflight)) { m_preflight = null; m_preflightBytes = 0; }
            // The FIFO turn becoming available matters even when this catalog lease is
            // retained by a newly opened pool: a static successor still needs to retry.
            ++m_epoch;
        }

        // Static owners can construct their independent account without touching Unity Resources.
        // Only the main-thread owner of the first opening session reads the project asset.
        internal StreamBudget() : this(GsplatSettings.DefaultStreamedCpuBudgetMiB * GsplatSettings.StreamedBytesPerMiB,
            GsplatSettings.DefaultStreamedGpuBudgetMiB * GsplatSettings.StreamedBytesPerMiB)
        {
            m_followProjectLimits = true;
        }

        // A scoped ledger with explicit limits remains deterministic for synthetic admission tests.
        internal StreamBudget(long cpuLimit, long gpuLimit)
        {
            if (cpuLimit < 0 || gpuLimit < 0)
                throw new ArgumentOutOfRangeException(nameof(cpuLimit));
            for (int i = 0; i < m_inputs.Length; ++i) m_inputs[i].Input = new StreamInput();
            m_cpuLimit = cpuLimit;
            m_gpuLimit = gpuLimit;
        }

        bool IsIdle => m_inputsUsed == 0 && m_liveLeases == 0 && m_preflight == null && m_catalogQueue.Count == 0 && m_parked.Count == 0;

        internal void RefreshProjectLimitsWhileIdle()
        {
            if (!m_followProjectLimits || !IsIdle) return;
            var limits = GsplatSettings.EffectiveStreamedBudgetBytes;
            TryUpdateLimitsWhileIdle(limits.Cpu, limits.Gpu);
        }

        internal bool TryUpdateLimitsWhileIdle(long cpuLimit, long gpuLimit)
        {
            if (cpuLimit < 0) throw new ArgumentOutOfRangeException(nameof(cpuLimit));
            if (gpuLimit < 0) throw new ArgumentOutOfRangeException(nameof(gpuLimit));

            // Treat unpublished reservations and a byte-free FIFO waiter as live. A new limit
            // must not invalidate an accepted admission or strand a waiter on an old quote/epoch.
            if (!IsIdle)
                return false;

            if (cpuLimit == m_cpuLimit && gpuLimit == m_gpuLimit) return true;
            m_cpuLimit = cpuLimit;
            m_gpuLimit = gpuLimit;
            ++m_epoch;
            return true;
        }

        internal bool TryReserve(long cpu, long gpu, out Lease lease)
        {
            if (cpu < 0 || gpu < 0)
                throw new ArgumentOutOfRangeException(nameof(cpu));
            lease = null;
            if (gpu > m_gpuLimit - m_gpuUsed)
                return false;

            // Quoting and FIFO admission must see the same reclaimable space. Do not
            // evict on a request that cannot possibly fit even after all optional returns.
            if (cpu > m_cpuLimit - PlanningFacts.CpuUsed)
                return false;
            while (cpu > m_cpuLimit - m_cpuUsed && m_lookup.Count != 0)
                Evict(Victim(false, null), true);
            while (cpu > m_cpuLimit - m_cpuUsed)
                m_optional[m_optional.Count - 1].Reclaim();

            m_cpuUsed += cpu;
            m_gpuUsed += gpu;
            lease = new Lease(this, cpu, gpu);
            return true;
        }

        internal bool TryReserveOptionalCpu(long cpu, Action reclaim, out Lease lease)
        {
            if (cpu <= 0 || reclaim == null)
                throw new ArgumentException("Optional CPU reservations require positive bytes and a reclaim callback.");
            lease = null;
            if (cpu > m_cpuLimit - m_cpuUsed)
                return false;
            m_cpuUsed += cpu;
            lease = new Lease(this, cpu, 0, reclaim);
            m_optionalCpu += cpu;
            m_optional.Add(lease);
            return true;
        }

        internal sealed class Lease : IDisposable
        {
            StreamBudget m_budget;
            readonly long m_cpu;
            readonly long m_gpu;
            readonly Action m_reclaim;

            internal long CpuBytes => m_cpu;

            internal Lease(StreamBudget budget, long cpu, long gpu, Action reclaim = null)
            {
                m_budget = budget;
                m_cpu = cpu;
                m_gpu = gpu;
                m_reclaim = reclaim;
                ++m_budget.m_liveLeases;
            }

            internal void Reclaim()
            {
                m_reclaim();
                Dispose();
            }

            public void Dispose()
            {
                if (m_budget == null)
                    return;
                if (m_reclaim != null)
                {
                    m_budget.m_optional.Remove(this);
                    m_budget.m_optionalCpu -= m_cpu;
                }
                m_budget.m_gpuUsed -= m_gpu;
                m_budget.m_cpuUsed -= m_cpu;
                --m_budget.m_liveLeases;
                if (m_reclaim == null) ++m_budget.m_epoch;
                m_budget = null;
            }
        }
    }
}
