// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        static readonly ProfilerMarker s_admitMarker = new("Gsplat.Stream.AdmitGroups");
        static readonly ProfilerMarker s_dispatchMarker = new("Gsplat.Stream.TryStartWave");
        static readonly ProfilerMarker s_offerMarker = new("Gsplat.Stream.OfferGpuCut");
        static readonly ProfilerMarker s_retainMarker = new("Gsplat.Stream.RetainOnly");
        static readonly ProfilerMarker s_selectTargetMarker = new("Gsplat.Stream.SelectTarget");
        static readonly ProfilerMarker s_refreshGroupsMarker = new("Gsplat.Stream.RefreshGroups");
        static readonly ProfilerMarker s_readyCutMarker = new("Gsplat.Stream.ReadyCut");
        static readonly ProfilerMarker s_uploadWaveMarker = new("Gsplat.Stream.UploadWave");
        static readonly ProfilerMarker s_buildCpuOrderMarker = new("Gsplat.Stream.BuildCpuOrder");
        static readonly ProfilerMarker s_publishCpuOrderMarker = new("Gsplat.Stream.PublishCpuOrder");

        readonly StreamHandoffRetryGate m_handoffRetries = new();
        readonly Dictionary<StreamCoverageTransaction, StreamHandoffQuote> m_handoffBlocks =
            new(StreamGroupComparer.Instance);
        readonly Dictionary<StreamCoverageTransaction, StreamHandoffPrice> m_handoffPrices = new();
        readonly StreamHandoffSlotPricing m_handoffSlots = new();
        StreamHandoffPricing m_handoffPricing;
        readonly StreamReadAdmissionOrder m_admissionOrder = new();
        readonly StreamReadFairness<PageKey> m_readFairness = new();
        readonly List<StreamReadIntent> m_intents = new();
        readonly List<KeyValuePair<PageKey, ResidentPage>> m_cold = new();
        StreamCoverageTransaction m_coupledBatch;
        long m_layoutRevision;
        long m_previousReadTarget, m_previousReadView;
        int m_previousReadLeaf, m_readDeviations;

        // Keep the original order available for paired tests, including projects with the old opt-in symbol.
#if !GSPLAT_LOD_DISABLE_RAW_REORDERING
        static readonly bool PreferRaw = true;
#else
        static readonly bool PreferRaw = false;
#endif
        (long Layout, long Slots, long Reservations) m_admissionFacts = (-1, -1, -1);
        (long Layout, long Slots, long Reservations, long View, long Gate) m_dispatchFacts = (-1, -1, -1, -1, -1);
        (long Layout, long Resident, long View) m_badOrderFacts = (-1, -1, -1);

        // A retired historical snapshot can make a mapped cold slot reclaimable without increasing
        // FreeSlotCount yet. Include actual order retirement, not just the count of already vacant slots.
        long SlotRevision => m_residencyEpoch + m_draw.FreeSlotEpoch + m_draw.OrderEpoch;

        void UpdateStream()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            m_draw.ObserveRetirement();
            if (m_draw.RetirementFailure != null)
                throw new InvalidOperationException($"StreamGpuRetirement: {m_draw.RetirementFailure}");
            if (!m_firstDraw && m_draw.FirstDrawSubmitted)
            {
                m_firstDraw = true;
                Status = GsplatStreamStatus.FirstDrawSubmitted;
            }

            if (m_view.Present)
            {
                RefreshCpuPlacement();
                RefreshTarget(now);
                RefreshGroups();
            }

            // Completion is not gated by view, selection interval, or the other worker. In particular, an
            // occupied order ring cannot prevent a ready shard from supplying a different independent leaf.
            try
            {
                FinishWave(now);
#if UNITY_WEBGL && !UNITY_EDITOR
                m_nativeWebOrder?.Advance();
                m_sorter?.Advance(64 * 1024);
#endif
                FinishSort(now);
                if (m_closing)
                    return;

                if (m_view.Present)
                {
                    RefreshTarget(now);
                    RefreshGroups();
                    AdmitGroups();
                    if (m_sort == null)
                        TryStartSort(now);
                    if (m_wave == null)
                        TryStartWave(now);
                }
            }
            finally
            {
                // Only a successfully dispatched job may keep input across this update. In particular,
                // missing cameras, occupied slots and early selection exits must not pin a shard.
                if (m_wave == null)
                {
                    m_readDeviations = 0;
                    m_budget.ReleaseInputs(m_inputs);
                    (m_adapter as IStreamInputSource)?.EndReadRun();
                }
            }

            bool firstDrawOverdue = !m_firstDraw && FirstDrawOverdue(now);
            if (!m_view.Present)
                Diagnostic = "NoApplicableView: waiting for an enabled Game camera that renders this layer.";
            else if (m_capacityReason != null)
                Diagnostic = $"{m_capacityReason} covered={m_covered}/{m_floor.RequiredLeaves}.";
            else if (m_failedUnits.Count > 0)
            {
                foreach (var failure in m_failedUnits)
                {
                    Diagnostic = $"SourceFailed: {failure.Value} covered={m_covered}/{m_floor.RequiredLeaves}.";
                    break;
                }
            }
            else if (m_sort?.WaitingForOrder == true)
                Diagnostic = "AwaitingOrder: the ordered cut and its page borrows are retained.";
            else if (m_mappingFailureReason != null)
                Diagnostic = m_mappingFailureReason;
            else if (m_handoffReason != null)
                Diagnostic = m_handoffReason;
            else if (firstDrawOverdue)
                Diagnostic = "No streamed draw submitted. Check the camera's Gsplat URP Feature in RenderGraph mode.";
            else
                Diagnostic = m_targetReason;
        }

        int m_awaitingDrawCamera;
        double m_awaitingDrawSince;

        bool FirstDrawOverdue(double now)
        {
            // CPU publishes before drawing, but a GPU offer is committed only by a submitted draw.
            // Waiting for that commit would hide a missing URP feature forever. Time one continuous
            // opportunity per camera, not the open, decode, or each superseding snapshot.
            int camera = m_gpuOffer != null || m_draw.CurrentSnapshot != null ? m_view.Camera : 0;
            if (camera != m_awaitingDrawCamera)
            {
                m_awaitingDrawCamera = camera;
                m_awaitingDrawSince = now;
            }
            return camera != 0 && now > m_awaitingDrawSince + 2;
        }

        void RefreshGroups()
        {
            if (!m_planDirty)
                return;
            using var sample = s_refreshGroupsMarker.Auto();
            m_planDirty = false;
            ++m_layoutRevision;
            m_handoffBlocks.Clear();
            m_handoffPrices.Clear();
            var unfiltered = StreamCoverage.Plan(m_committed, m_desired, workspace: m_plan,
                sourceOrder: m_readyWorkspace.SourceOrder(Math.Max(m_committed.Count, m_desired.Count)));
            var planned = m_groups;
            planned.Clear();
            // An unreadable source must not indefinitely hold slot claims for a multi-file transaction.
            // Already-uploaded, still-mapped data of the same source remains a valid representation.
            foreach (var group in unfiltered)
                if (SourceCanSupply(group))
                    planned.Add(group);
            bool repriceClaims = m_fullCoarseReady && !ReferenceEquals(m_handoffPricing?.Committed, m_committed);
            m_coupledBatch = null;
            if (m_fullCoarseReady && planned.Count > 1)
            {
                bool needCoupledAdmission = false;
                foreach (var group in planned)
                    if (group.Next.Count != 0 && PriceGroup(group).TerminalConflict)
                    {
                        needCoupledAdmission = true;
                        break;
                    }
                if (needCoupledAdmission)
                {
                    // Separate leaves can have coupled endpoint cost: when all use one shared page before
                    // and another after, swapping only one briefly needs both pages in the terminal cut.
                    // Quote a single direct batch in addition to runnable independent groups, not a LOD route.
                    var compound = StreamTransitionPlanner.Combine(planned);
                    if (compound != null && PriceGroup(compound).TerminalFits)
                    {
                        m_coupledBatch = compound;
                        planned.Add(compound);
                    }
                }
            }
            using var retain = s_retainMarker.Auto();
            m_claims.RetainOnly(m_groups);
            // Matching endpoints keep their identity, not their old quote. A sibling commit can
            // make an accepted refinement too large; keeping its pages pinned can then starve
            // the very downgrade that would make it fit. Only revoke the logical owner; shared
            // claims, in-flight waves, order borrows and RenderGraph references remain independent.
            if (repriceClaims)
                foreach (var group in planned)
                    if (m_claims.Contains(group) && !PriceGroup(group).StaticBlock.Allowed)
                        m_claims.Release(group);
            m_handoffRetries.RetainOnly(m_groups);
            m_readyDemand = -1;
        }

        StreamHandoffPricing HandoffPricing
        {
            get
            {
                if (!ReferenceEquals(m_handoffPricing?.Committed, m_committed))
                {
                    var scratch = m_readyWorkspace.SourceOrder(m_committed.Count);
                    if (m_handoffPricing == null)
                        m_handoffPricing = new StreamHandoffPricing(m_committed, PageCapacity, scratch);
                    else
                        m_handoffPricing.Reset(m_committed, scratch);
                }
                return m_handoffPricing;
            }
        }

        StreamHandoffPrice PriceGroup(StreamCoverageTransaction group)
        {
            if (m_handoffPrices.TryGetValue(group, out var existing))
                return existing;

            // Hard geometry lives with the exact committed/desired layout, never a camera, slot or
            // fence epoch. Slot waits can retry without rebuilding every committed page union.
            var price = HandoffPricing.Prepare(group, m_floor.RequiredPrefix,
                m_sortCapacity, m_terminalPages, m_physicalSlots);
            m_handoffPrices.Add(group, price);
            return price;
        }

        bool SourceCanSupply(StreamCoverageTransaction group)
        {
            // A failed block does not poison another block from the same logical file. Conversely,
            // a still-valid resident page is legal even when its source can no longer be read.
            foreach (var member in group.Next)
                foreach (var span in StreamPageSpan.Split(member, PageCapacity))
                    if (!SpanReady(span) && m_failedUnits.ContainsKey(m_adapter.ReadUnitFor(span.Key)))
                        return false;
            return true;
        }

        bool SpanReady(StreamPageSpan span) => m_pages.TryGetValue(span.Key, out var page) &&
            m_draw.IsSlotUploaded(page.Slot, page.Generation, span.Start + span.Count);

        bool MemberReady(StreamCutMember member)
        {
            foreach (var span in StreamPageSpan.Split(member, PageCapacity))
                if (!m_pages.TryGetValue(span.Key, out var page) ||
                    !m_draw.IsSlotUploaded(page.Slot, page.Generation, span.Start + span.Count))
                    return false;
            return true;
        }

        bool Fits(IReadOnlyList<StreamCutMember> cut)
        {
            long points = 0;
            var keys = m_readyWorkspace.FitKeys;
            keys.Clear();
            foreach (var member in cut)
            {
                points += member.Count;
                if (points > m_sortCapacity)
                    return false;
                foreach (var span in StreamPageSpan.Split(member, PageCapacity))
                    if (keys.Add(span.Key) && keys.Count > m_terminalPages)
                        return false;
            }
            return true;
        }

        bool Materialized(PageKey key)
        {
            if (m_pages.ContainsKey(key))
                return true;
            if (m_wave != null)
                foreach (var entry in m_wave.Pages)
                    if (entry.Key.Equals(key))
                        return true;
            return false;
        }

        void AdmitGroups()
        {
            var facts = (m_layoutRevision, SlotRevision, m_claims.Epoch);
            if (m_admissionFacts == facts)
                return;

            using var sample = s_admitMarker.Auto();
            m_handoffReason = null;
            // A pure yaw cannot create a slot or change a hard quote. On the next real admission
            // opportunity, rank against the current view even if TARGET returned the same cut.
            m_admissionOrder.Begin(m_fullCoarseReady);
            foreach (var pending in m_groups)
                if (!m_claims.Contains(pending))
                    m_admissionOrder.Add(pending, GroupReadRank(pending), ReferenceEquals(pending, m_coupledBatch));
            m_admissionOrder.End();
            if (!m_admissionOrder.TryNext(out var group))
            {
                m_admissionFacts = facts;
                return;
            }

            GatherColdSlots();
            int free = m_draw.FreeSlotCount;
            var pricing = HandoffPricing;
            m_handoffSlots.Begin(free, m_claims, Materialized);
            foreach (var page in m_cold)
                m_handoffSlots.AddCold(page.Key, pricing);
            do
            {
                if (!m_handoffRetries.ShouldQuote(group, m_layoutRevision, facts.Item2, m_claims.Epoch, 0))
                {
                    // An unrelated fence or camera-order update does not make a stable hard rejection disappear.
                    if (m_handoffBlocks.TryGetValue(group, out var prior))
                        m_handoffReason ??= DescribeHandoff(prior);
                    continue;
                }
                var price = PriceGroup(group);
                var quote = m_handoffSlots.Quote(price, m_wavePageLimit > 0);
                if (quote.Allowed)
                {
                    // Admit all future waves together. A read only materializes this group's missing keys
                    // for one shard, but unrelated work must see the entire promise in the shared slot check.
                    m_claims.Admit(group, PageCapacity);
                    m_handoffSlots.RecordAdmission(price, quote.Required);
                    m_admissionOrder.RecordAdmission(group);
                    m_handoffBlocks.Remove(group);
                }
                else
                {
                    m_handoffRetries.Record(group, quote.Reason, m_layoutRevision, facts.Item2, m_claims.Epoch, 0);
                    m_handoffBlocks[group] = quote;
                    m_handoffReason ??= DescribeHandoff(quote);
                }
            } while (m_admissionOrder.TryNext(out group));
            m_admissionFacts = (m_layoutRevision, SlotRevision, m_claims.Epoch);
        }

        static string DescribeHandoff(StreamHandoffQuote quote) =>
            $"{quote.Reason}: required={quote.Required}, available={quote.Available}.";

        /// <summary>Ranks logical read work using the primary camera's facing, without changing cut membership.</summary>
        /// <param name="bounds">A member's bounds in the catalog's local frame.</param>
        /// <param name="view">The current applicable view in that same local frame.</param>
        /// <returns>Weighted squared distance, preserving exactly zero for a camera inside the bounds.</returns>
        internal static float ReadPriorityDistanceSquared(Bounds bounds, LodView view)
        {
            // Raw distance cannot respond to pure yaw. PlayCanvas v2.24.3 uses the same facing
            // penalty before ranking file requests; it never removes rear requests.
            // https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree-instance.js#L483-L494
            // A single view's projection/world-scale factor is common to all requests here.
            Vector3 delta = bounds.ClosestPoint(view.CameraPosition) - view.CameraPosition;
            double distanceSquared = delta.sqrMagnitude;
            double factor = PlayCanvasLodSelector.BehindViewDistanceFactor(delta, distanceSquared, view.CameraForward);
            return (float)(distanceSquared * factor * factor);
        }

        StreamReadIntent MemberReadRank(StreamCutMember member, int tier) =>
            new(new PageKey((uint)member.File, (uint)(member.Offset / PageCapacity)), tier, member.Lod,
                ReadPriorityDistanceSquared(m_catalog.Nodes[member.Node].Bounds, m_views[0]), member.LeafStart);

        StreamReadIntent GroupReadRank(StreamCoverageTransaction group)
        {
            int tier = group.Old.Count == 0 ? 0 : 1;
            StreamReadIntent best = default;
            for (int i = 0; i < group.Next.Count; ++i)
            {
                var rank = MemberReadRank(group.Next[i], tier);
                if (i == 0 || StreamShardWave.Compare(rank, best, m_fullCoarseReady) < 0)
                    best = rank;
            }
            return best;
        }


        void GatherColdSlots()
        {
            m_cold.Clear();
            foreach (var entry in m_pages)
            {
                if (m_committedKeys.Contains(entry.Key) || m_claims.IsHeld(entry.Key) ||
                    m_sort != null && m_sort.Proof.Contains(entry.Key) ||
                    m_gpuOffer != null && m_gpuOffer.Keys.Contains(entry.Key))
                    continue;
                if (m_draw.CanRecycleSlotNow(entry.Value.Slot, entry.Value.Generation))
                    m_cold.Add(entry);
            }
        }

        void TryStartWave(double now)
        {
            long gate = 0;
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            gate = m_owner.AcceptanceGateEpoch;
#endif
            var facts = (m_layoutRevision, SlotRevision, m_claims.Epoch, m_viewEpoch, gate);
            if (m_dispatchFacts == facts)
                return;
            using var sample = s_dispatchMarker.Auto();
            m_dispatchFacts = facts;
            m_intents.Clear();
            var input = m_adapter as IStreamInputSource;
            var active = input?.Active.Verified;
            m_budget.BeginInputScan(m_inputs, active);
            bool trackDemand = active.HasValue || m_inputs.Count != 0;

            foreach (var group in m_groups)
            {
                if (!m_claims.Contains(group))
                    continue;
                int tier = group.Old.Count == 0 ? 0 : 1;
                // Even a READY near member remains invisible until the whole replacement is ready.
                // Its other files inherit that group's spatial rank; do not extend that promotion
                // across a compound capacity fallback that can span otherwise independent regions.
                bool useGroupRank = m_fullCoarseReady && tier != 0 && !ReferenceEquals(group, m_coupledBatch);
                var groupRank = useGroupRank ? GroupReadRank(group) : default;
                foreach (var member in group.Next)
                {
                    var rank = useGroupRank ? groupRank : MemberReadRank(member, tier);
                    foreach (var span in StreamPageSpan.Split(member, PageCapacity))
                    {
                        if (m_pages.ContainsKey(span.Key)) continue;
                        var unit = m_adapter.ReadUnitFor(span.Key);
                        if (m_failedUnits.ContainsKey(unit)) continue;
                        m_intents.Add(rank.WithKey(span.Key));
                        if (trackDemand && PageCanRun(span.Key)) m_budget.MarkNeeded(m_inputs, unit);
                    }
                }
            }
            var raw = (m_adapter as UriRawPageSource)?.Transport;
            var retained = active is { Kind: StreamReadKind.RawFile } &&
                input.Active.PlaneBytes <= StreamCapacityPlanner.RawBufferLimit(m_waveBudget) ? active : null;
            bool gathered = false;
            StreamReadPreference preference = default;
            if (retained.HasValue && (PreferRaw || raw?.TrackReads == true))
            {
                int available = m_draw.FreeSlotCount;
                if (available < m_wavePageLimit)
                {
                    GatherColdSlots();
                    gathered = true;
                    available += m_cold.Count;
                }
                // Re-evaluate ranking every time. Camera jitter alone must not cancel a run,
                // but a new winner after a turn gets the first dispatch without interference.
                preference = new StreamReadPreference(retained, m_readDeviations,
                    m_coupledBatch != null || m_previousReadTarget != m_desiredEpoch, available, PreferRaw,
                    m_previousReadView != m_viewEpoch ? m_previousReadLeaf : (int?)null);
            }
            var keys = StreamShardWave.SelectUnit(m_intents, m_wavePageLimit, PageCanRun, m_adapter.ReadUnitFor,
                m_fullCoarseReady, m_readFairness, preference, out var choice, out var original,
                out bool detailWave, out bool hasMore);
            if (keys.Length == 0 || m_adapter.WaveBytes(PageCapacity, keys.Length) > m_waveBudget)
                return;

            // Slots promised logically are still physical strangers to the worker. Only after the whole
            // bounded wave can materialize do we reclaim cold pages and give the worker versioned slots.
            int needed = keys.Length - m_draw.FreeSlotCount;
            if (needed > 0)
            {
                if (!gathered) GatherColdSlots();
                if (m_cold.Count < needed)
                {
                    if (retained.HasValue && raw?.TrackReads == true) ++m_debug.BlockedRuns;
                    return;
                }
                m_cold.Sort(CompareCold);
                for (int i = 0; i < needed; ++i)
                {
                    var cold = m_cold[i];
                    if (!m_draw.TryReleaseUnreferencedSlot(cold.Value.Slot, cold.Value.Generation))
                        return;
                    if (raw?.TrackReads == true) m_debug.RememberEviction(cold.Key);
                    m_pages.Remove(cold.Key);
                    if (cold.Value.Centers.IsCreated)
                        cold.Value.Centers.Dispose();
                    ++m_residencyEpoch;
                    ++m_debug.PressureEvictions;
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
                    CountTestRelease(cold.Key);
#endif
                }
            }

            var entries = new WavePage[keys.Length];
            int acquired = 0;
            try
            {
                for (; acquired < entries.Length; ++acquired)
                {
                    if (!m_draw.TryAcquireSlot(out int slot))
                        return;
                    entries[acquired] = new WavePage(keys[acquired], slot, m_draw.GetSlotGeneration(slot));
                }
                var source = m_adapter;
                var unit = source.ReadUnitFor(keys[0]);
                var ct = m_cancel.Token;
                if (input != null)
                {
                    m_budget.Exchange(m_inputs, input, unit);
                    input.BeginWave(unit, hasMore, m_waveBudget);
                }
                var wave = new ReadWave(m_generation, unit, entries, LocalStreamDiagnostics.Now);
#if UNITY_WEBGL && !UNITY_EDITOR
                wave.Job = source.ReadBatchAsync(unit, keys, ct);
#else
                if (source.Affinity == StreamJobAffinity.UnityMainThread)
                    wave.Job = source.ReadBatchAsync(unit, keys, ct);
                else
                {
#if UNITY_EDITOR
                    if (m_owner.AcceptanceWaitAfterRead is { } workerGate)
                        wave.Job = workerGate.Run(() => source.ReadBatchAsync(unit, keys, ct).GetAwaiter().GetResult(), ct);
                    else
#endif
                        wave.Job = Task.Run(() => source.ReadBatchAsync(unit, keys, ct), ct);
                }
#endif
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
                wave.HasMore = hasMore;
#endif
                m_wave = wave;
                m_readDeviations = choice == StreamReadChoice.PreferRaw ? m_readDeviations + 1 : 0;
                m_previousReadTarget = m_desiredEpoch;
                m_previousReadView = m_viewEpoch;
                m_previousReadLeaf = original.LeafStart;
                if (raw?.TrackReads == true)
                    m_debug.RecordDispatch(choice, keys, original, m_viewEpoch, m_desiredEpoch, m_committedSequence,
                        detailWave ? m_readFairness.Ticket(original.Key) : 0, m_views[0]);
                // A ranked candidate is not service. Advance fairness only when versioned slots
                // were acquired and the worker started; never restart the worker after a view change.
                if (m_fullCoarseReady)
                    foreach (var key in keys)
                        m_readFairness.Forget(key);
                if (detailWave)
                    m_readFairness.RecordSuccess();
                ++m_residencyEpoch;
                ++m_debug.RequestStarts;
                m_debug.RequestedPages += entries.Length;
            }
            finally
            {
                if (m_wave == null)
                    for (int i = 0; i < acquired; ++i)
                        m_draw.TryReleaseUnreferencedSlot(entries[i].Slot, entries[i].Generation);
            }
        }

        bool PageCanRun(PageKey key)
        {
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            return !m_owner.AcceptanceIsShardBlocked((int)key.FileIndex);
#else
            return true;
#endif
        }

        void FinishWave(double now)
        {
            ReadWave wave = m_wave;
            if (wave == null || !wave.Job.IsCompleted)
                return;
            using var sample = s_uploadWaveMarker.Auto();
            m_wave = null;
            int uploaded = 0;
            bool handoff = false;
            PreparedStreamPage[] pages = null;
            try
            {
                pages = wave.Job.GetAwaiter().GetResult();
                if (wave.SessionGeneration != m_generation || pages.Length != wave.Pages.Length)
                    throw new InvalidDataException("The prepared wave does not match its source session and requested pages.");
                m_debug.RecordPrepare(LocalStreamDiagnostics.Now - wave.StartedAt);
                double uploadStart = LocalStreamDiagnostics.Now;
                for (int i = 0; i < pages.Length; ++i)
                {
                    var result = pages[i];
                    var entry = wave.Pages[i];
                    if (!entry.Key.Equals(result.Key))
                        throw new InvalidDataException("A prepared page did not match the requested shard page key.");
                    if (!m_claims.IsHeld(result.Key) || m_draw.GetSlotGeneration(entry.Slot) != entry.Generation)
                        continue;
                    Upload(entry, result, now);
                    ++uploaded;
                }
                m_debug.RecordUpload(uploaded, LocalStreamDiagnostics.Now - uploadStart);
                handoff = uploaded > 0;
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is FormatException ||
                ex is ArgumentException || ex is NotSupportedException || ex is UnauthorizedAccessException)
            {
                bool inserted = !m_failedUnits.ContainsKey(wave.Unit);
                string location = wave.Unit.Kind == StreamReadKind.RawFile
                    ? m_catalog.Filenames[wave.Unit.Index] : wave.Unit.ToString();
                m_failedUnits[wave.Unit] = $"{location}: {ex.Message}";
                m_planDirty |= inserted;
            }
            finally
            {
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
                if (m_adapter is IStreamReadRun run)
                    m_debug.RecordRead(wave.Unit, wave.Pages.Length, wave.HasMore, uploaded, run.Transport);
#endif
                if (!handoff) (m_adapter as IStreamInputSource)?.EndReadRun();
                DisposePages(pages);
                foreach (var entry in wave.Pages)
                    if (!m_pages.TryGetValue(entry.Key, out var resident) || resident.Slot != entry.Slot ||
                        resident.Generation != entry.Generation)
                        m_draw.TryReleaseUnreferencedSlot(entry.Slot, entry.Generation);
                ++m_residencyEpoch;
            }
        }

        void Upload(WavePage entry, PreparedStreamPage page, double now)
        {
            var source = page.Centers;
            // GPU sort reads the same center plane as drawing; keep a mirrored array only for the
            // CPU fallback, whose worker outlives this prepared page's temporary memory.
            var centers = default(NativeArray<float3>);
            try
            {
                if (!m_draw.UsesGpuOrder)
                {
                    centers = new NativeArray<float3>(page.Count, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                    NativeArray<float3>.Copy(source, centers);
                }
                // Only the requested bands have storage. The renderer rejects a missing required plane
                // before exposing the slot, rather than silently shading a high-order page as SH0.
                byte degree = m_source.Profile.ShDegree;
                if (!m_draw.TryUploadPage(entry.Slot, source, page.Core, degree >= 1 ? page.Sh1 : default,
                        degree >= 2 ? page.Sh2 : default, degree >= 3 ? page.Sh3 : default, page.Count))
                    throw new InvalidOperationException("The reserved stream slot rejected its prepared page.");
                m_pages.Add(entry.Key, new ResidentPage(entry.Slot, entry.Generation, page.Count, centers, now));
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
                CountTestUpload(entry.Key);
#endif
            }
            catch
            {
                if (centers.IsCreated)
                    centers.Dispose();
                throw;
            }
        }

    }
}
