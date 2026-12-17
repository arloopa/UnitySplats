// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        bool m_reportedRetentionPressure;

        void ReportActivity()
        {
            // Preview can tick around entering Play Mode, and a Play session can be retiring on exit.
            // Keep the recurring console summary exclusive to running Play sessions; the Inspector
            // observes the session independently.
            if (m_spec.Domain != StreamSessionDomain.Play)
                return;
#if UNITY_EDITOR
            if (!Application.isPlaying)
                return;
#endif
            var settings = GsplatSettings.LoadExisting();
            if (!settings || !settings.ShowDebugLog)
                return;
            var gpuOrder = m_draw?.GpuWorkspace;
            var primary = gpuOrder == null ? default : gpuOrder.Counters(0);
            var auxiliary = gpuOrder == null ? default : gpuOrder.Counters(1);
            long sorts = m_debug.SortStarts + primary.Sorts + auxiliary.Sorts;
            int progress = HashCode.Combine(m_debug.RequestStarts, m_debug.Uploaded, sorts, m_committedSequence,
                m_covered, m_target, m_firstDraw, Diagnostic);
            progress = HashCode.Combine(progress, m_orderBackend, m_sortFallbackReason, m_nativeSortFallbackReason);
            if (!m_debug.CanReport(progress))
                return;

            var budget = m_budget.Facts;
            string reads = "";
            if (m_adapter is IStreamReadRun run && run.Transport.TrackReads)
            {
                var t = run.Transport;
                double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                reads = $"fetchMs={t.FetchTicks * ms:F1} workerWaitMs={System.Threading.Interlocked.Read(ref t.WorkerWaitTicks) * ms:F1} " +
                    $"unityWaitMs={t.UnityWaitTicks * ms:F1} budgetDeferrals={t.BudgetDeferrals} " +
                    $"openFetch={t.OpenAttempts}/{t.OpenBytes} bodyFetch={t.Attempts - t.OpenAttempts}/{t.ResponseBytes - t.OpenBytes} " +
                    $"retries={t.Retries} failedBytes={t.FailedBytes} decodes={t.Decodes} blockChecks={t.BlockChecks} " +
                    $"reuse={t.Reuses} budgetDrops={t.BudgetDrops} peakBuffers={t.PeakBuffers} compactBytes={t.CompactBytes} ";
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
                reads += $"overwrittenReads={Math.Max(0, m_debug.CompletedReads - m_debug.Reads.Length)} ";
#endif
                if (m_adapter is UriRawPageSource)
                {
                    if (!m_reportedRetentionPressure && t.BudgetDrops > 1 && t.ReopenedAfterDrop)
                    {
                        m_reportedRetentionPressure = true;
                        Debug.LogWarning($"[Gsplat Stream] Raw input reopened after falling back to grouped decoding. " +
                            $"Observed buffer demand {t.RejectedPeak} bytes exceeds {t.RejectedLimit} bytes. " +
                            "Consider smaller source shards or a baked stream.", m_owner);
                    }
                    reads += $"rawReordering={PreferRaw} decodeMs={t.DecodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} " +
                        $"prefer={m_debug.Count(StreamReadChoice.PreferRaw)} eligible={m_debug.Count(StreamReadChoice.Opportunity)} " +
                        $"same={m_debug.Count(StreamReadChoice.SameUnit)} missing={m_debug.Count(StreamReadChoice.Missing)} " +
                        $"distance={m_debug.Count(StreamReadChoice.Distance)} limit={m_debug.Count(StreamReadChoice.Limit)} " +
                        $"fair={m_debug.Count(StreamReadChoice.Fair)} repair={m_debug.Count(StreamReadChoice.Repair)} " +
                        $"changed={m_debug.Count(StreamReadChoice.Changed)} capacity={m_debug.Count(StreamReadChoice.Capacity)} " +
                        $"blocked={m_debug.BlockedRuns} pressureRereads={m_debug.RecentRereads} " +
                        $"evictionOverwrites={m_debug.EvictionOverwrites} rejectedBytes={t.RejectedPeak}/{t.RejectedLimit} ";
                }
            }
            if (m_wave == null && m_adapter is LocalRawPageSource local && local.Reader is { } reader)
                reads += $"decodes={reader.Decodes} reuse={reader.Reuses} budgetDrops={reader.Drops} peakBuffers={reader.PeakBuffers} ";
            var memory = Memory;
            if (!m_reportedRetentionPressure && m_inputs.Reopens >= 2)
            {
                m_reportedRetentionPressure = true;
                Debug.LogWarning($"[Gsplat Stream] Repeated input requests after CPU pressure. {memory.Advice}", m_owner);
            }
            reads += $"inputShared={memory.Shared}/{memory.Limit} inputSession={memory.Bytes} peakInput={memory.Peak} " +
                $"resumes={memory.Hits} stores={m_inputs.Stores} evictions={m_inputs.Evictions} reclaims={m_inputs.Reclaims} " +
                $"expired={m_inputs.Expired} denied={m_inputs.Denied} pressureRequests={m_inputs.Reopens} " +
                $"largestDenied={m_inputs.LargestDenied} wave={memory.Wave} centers={memory.Centers} sortCpu={memory.Sort} ";
            Debug.Log($"[Gsplat Stream Debug] generation={m_generation} {reads}phase={Status} catalogReady={m_poolReady} " +
                $"covered={m_covered}/{m_floor?.RequiredLeaves ?? 0} fullCoarse={m_fullCoarseReady} firstDraw={m_firstDraw} " +
                $"target={m_target} desiredMembers={m_desired.Count} committedMembers={m_committed.Count} sequence={m_committedSequence} " +
                $"C={m_sortCapacity} K={m_terminalPages} S={m_physicalSlots} resident={m_pages.Count} " +
                $"basis={m_debug.OpenBasis ?? "Pending"} quotedPages={m_debug.QuotedDirectPages} " +
                $"cpuUsed={budget.CpuUsed}/{budget.CpuLimit} gpuUsed={budget.GpuUsed}/{budget.GpuLimit} " +
                $"waves={m_debug.RequestStarts} requestedPages={m_debug.RequestedPages} uploaded={m_debug.Uploaded} " +
                $"preparation={(m_adapter == null ? "Pending" : m_adapter.Affinity == StreamJobAffinity.WorkerOnly || GsplatDecodeOptions.ThreadingAvailable ? "Worker" : "Cooperative")} " +
                $"sortBackend={(m_poolReady ? m_orderBackend.DiagnosticName() : "Pending")} " +
                $"nativeWorkers={m_nativeWebWorkers} gpuScratch={gpuOrder?.ScratchBytes ?? 0L} " +
                $"sorts={sorts} gpuPrimary={primary.Sorts}/{primary.Hits} gpuOther={auxiliary.Sorts}/{auxiliary.Hits} " +
                $"fallback={m_sortFallbackReason ?? "None"} nativeFallback={m_nativeSortFallbackReason ?? "None"} " +
                $"staleSorts={m_debug.StaleSorts} ringWaits={m_debug.RingWaits} " +
                $"pressureEvictions={m_debug.PressureEvictions} maxMs[read={m_debug.MaxPrepareMs:F1}," +
                $"upload={m_debug.MaxUploadMs:F1},sort={m_debug.MaxSortMs:F1},orderWait={m_debug.MaxOrderWaitMs:F1}] " +
                $"reason={Diagnostic ?? "None"}", m_owner);
        }

#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
        // These exact observations exist only in Editor or explicit acceptance players. Production never
        // keeps a per-key history or publishes test controls; the same Session/Impl still do the real work here.
        readonly Dictionary<PageKey, (int Uploads, int Releases)> m_testPageCounts = new();

        internal GsplatStreamRendererImpl AcceptanceRenderer => m_draw;
        internal long AcceptanceQuoteAttempts => m_quoteAttempts;
        internal long AcceptanceTargetSelections => m_targetSelections;

        internal GsplatStreamAcceptanceState AcceptanceReadState()
        {
            var members = new GsplatStreamAcceptanceMember[m_committed.Count];
            for (int i = 0; i < members.Length; ++i)
                members[i] = new GsplatStreamAcceptanceMember(m_committed[i]);
            var budget = m_budget?.Facts ?? GsplatStreamRuntime.BudgetFacts;
            return new GsplatStreamAcceptanceState(m_covered, m_floor?.RequiredLeaves ?? 0,
                m_poolReady && !m_closing, m_fullCoarseReady && !m_closing, m_firstDraw, m_committedSequence, m_target,
                m_capacityReason ?? m_handoffReason, Diagnostic, members, budget, m_debug.CatalogReads,
                m_debug.SortStarts, m_debug.RequestStarts, m_sort?.WaitingForOrder == true, m_debug.OpenBasis,
                m_sortCapacity, m_terminalPages, m_physicalSlots, m_draw?.GpuWorkspace,
                m_orderBackend, m_sortFallbackReason, m_nativeSortFallbackReason, m_nativeWebWorkers);
        }

        internal GsplatStreamAcceptancePageCounts AcceptancePageCounts(int file, int page)
        {
            var key = new PageKey(checked((uint)file), checked((uint)page));
            m_testPageCounts.TryGetValue(key, out var counts);
            return m_pages.TryGetValue(key, out var resident)
                ? new GsplatStreamAcceptancePageCounts(counts.Uploads, counts.Releases, resident.Slot, resident.Generation)
                : new GsplatStreamAcceptancePageCounts(counts.Uploads, counts.Releases, -1, 0);
        }

        void CountTestUpload(PageKey key)
        {
            m_testPageCounts.TryGetValue(key, out var counts);
            m_testPageCounts[key] = (counts.Uploads + 1, counts.Releases);
        }

        void CountTestRelease(PageKey key)
        {
            m_testPageCounts.TryGetValue(key, out var counts);
            m_testPageCounts[key] = (counts.Uploads, counts.Releases + 1);
        }
#endif
    }

#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
    /// <summary>Read-only logical member captured from the actually published coverage cut.</summary>
    public readonly struct GsplatStreamAcceptanceMember
    {
        public readonly int LeafStart, LeafEnd, Lod, File, Offset, Count;

        internal GsplatStreamAcceptanceMember(StreamCutMember member)
        {
            LeafStart = member.LeafStart;
            LeafEnd = member.LeafEnd;
            Lod = member.Lod;
            File = member.File;
            Offset = member.Offset;
            Count = member.Count;
        }
    }

    /// <summary>Read-only current mapping and cumulative GPU upload/release events for a single logical page.</summary>
    public readonly struct GsplatStreamAcceptancePageCounts
    {
        public readonly int Uploads, Releases, Slot;
        public readonly ulong SlotGeneration;

        internal GsplatStreamAcceptancePageCounts(int uploads, int releases, int slot, ulong generation)
        {
            Uploads = uploads;
            Releases = releases;
            Slot = slot;
            SlotGeneration = generation;
        }
    }

    /// <summary>Current numbers of bytes charged to the shared streaming budget, including closing sessions.</summary>
    public readonly struct GsplatStreamAcceptanceBudget
    {
        public readonly long CpuUsed, GpuUsed, CpuLimit, GpuLimit, Epoch;

        internal GsplatStreamAcceptanceBudget(BudgetFacts facts)
        {
            CpuUsed = facts.CpuUsed;
            GpuUsed = facts.GpuUsed;
            CpuLimit = facts.CpuLimit;
            GpuLimit = facts.GpuLimit;
            Epoch = facts.Epoch;
        }
    }

    /// <summary>Read-only snapshot of an acceptance session's actual publish, coverage, and resource counters.</summary>
    public readonly struct GsplatStreamAcceptanceState
    {
        public readonly int Covered, Required, Target, SortPoints, TerminalPages, PhysicalSlots;
        public readonly bool CatalogReady, CoarseReady, FirstDrawSubmitted, PendingPublish;
        public readonly long CpuUsed, GpuUsed, CpuLimit, GpuLimit, CatalogReads, SortStarts, RequestStarts, Sequence;
        public readonly string HardReason, Diagnostic, OpenBasis, SortBackend, SortFallbackReason;
        /// <summary>Why the native Web sorter was unavailable; null when in use or not applicable.</summary>
        public readonly string NativeSortFallbackReason;
        /// <summary>Number of native workers used by this open Web pool; zero on other backends.</summary>
        public readonly int WebNativeWorkers;
        public readonly long GpuScratchBytes, GpuPrimarySorts, GpuOtherSorts, GpuPrimaryCacheHits, GpuOtherCacheHits;
        public readonly long GpuPrimaryCut, GpuOtherCut;
        public readonly Vector3 GpuPrimaryDepthAxis, GpuOtherDepthAxis;
        public readonly GsplatStreamAcceptanceMember[] Members;

        internal GsplatStreamAcceptanceState(int covered, int required, bool catalogReady, bool coarseReady, bool first,
            long sequence, int target, string hardReason, string diagnostic, GsplatStreamAcceptanceMember[] members,
            BudgetFacts budget, long catalogReads, long sortStarts, long requestStarts, bool pendingPublish,
            string openBasis, int sortPoints, int terminalPages, int physicalSlots, GsplatStreamGpuOrder gpuOrder,
            StreamOrderBackend orderBackend, string sortFallbackReason, string nativeSortFallbackReason, int nativeWebWorkers)
        {
            Covered = covered; Required = required; CatalogReady = catalogReady; CoarseReady = coarseReady;
            FirstDrawSubmitted = first; Sequence = sequence; Target = target; HardReason = hardReason; Diagnostic = diagnostic;
            Members = members; CpuUsed = budget.CpuUsed; GpuUsed = budget.GpuUsed; CpuLimit = budget.CpuLimit;
            GpuLimit = budget.GpuLimit; CatalogReads = catalogReads; SortStarts = sortStarts; RequestStarts = requestStarts;
            PendingPublish = pendingPublish; OpenBasis = openBasis; SortPoints = sortPoints; TerminalPages = terminalPages;
            PhysicalSlots = physicalSlots; SortBackend = catalogReady ? orderBackend.DiagnosticName() : "Pending";
            SortFallbackReason = sortFallbackReason;
            NativeSortFallbackReason = nativeSortFallbackReason;
            WebNativeWorkers = catalogReady && orderBackend == StreamOrderBackend.WebNativeCpu ? nativeWebWorkers : 0;
            GpuScratchBytes = gpuOrder?.ScratchBytes ?? 0L;
            var primary = gpuOrder == null ? default : gpuOrder.Counters(0);
            var auxiliary = gpuOrder == null ? default : gpuOrder.Counters(1);
            GpuPrimarySorts = primary.Sorts; GpuOtherSorts = auxiliary.Sorts;
            GpuPrimaryCacheHits = primary.Hits; GpuOtherCacheHits = auxiliary.Hits;
            GpuPrimaryCut = primary.Cut; GpuOtherCut = auxiliary.Cut;
            GpuPrimaryDepthAxis = primary.Axis; GpuOtherDepthAxis = auxiliary.Axis;
            SortStarts += GpuPrimarySorts + GpuOtherSorts;
        }
    }
#endif
}
