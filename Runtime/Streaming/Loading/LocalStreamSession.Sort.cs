// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        readonly StreamTransitionPlanner.ReadyCutWorkspace m_readyWorkspace = new();
        long m_readyClaims = -1;

        List<StreamCutMember> ReadyCut()
        {
            if (m_readyDemand == m_desiredEpoch && m_readyCommit == m_committedSequence &&
                m_readyResident == SlotRevision && m_readyClaims == m_claims.Epoch)
                return m_readyCut;
            if (SameCut(m_committed, m_desired))
                return null;
            using var sample = s_readyCutMarker.Auto();
            int slots = m_draw.FreeSlotCount;
            GatherColdSlots();
            var recyclable = m_readyWorkspace.Recyclable;
            recyclable.Clear();
            for (int i = 0; i < m_cold.Count; ++i)
                recyclable.Add(m_cold[i].Key);
            m_readyDemand = m_desiredEpoch;
            m_readyCommit = m_committedSequence;
            m_readyResident = SlotRevision;
            m_readyClaims = m_claims.Epoch;
            m_readyCut = StreamTransitionPlanner.BuildReadyCut(m_catalog, m_committed, m_desired,
                m_floor.RequiredPrefix, MemberReady, Fits, m_fullCoarseReady,
                cut => StreamTransitionPlanner.CanBorrowReady(cut, PageCapacity, slots, recyclable, m_claims, Materialized,
                    m_readyWorkspace), m_readyWorkspace, m_planDirty ? null : m_plan.Groups);
            return m_readyCut;
        }

        bool m_deferSortUntilRingAvailable;
        string m_mappingFailureReason;
#if UNITY_WEBGL && !UNITY_EDITOR
        bool m_nativeCommittedTurn;
#endif

        void TryStartSort(double now)
        {
            if (m_draw.UsesGpuOrder)
            {
                OfferGpuCut();
                return;
            }
            if (m_deferSortUntilRingAvailable)
            {
                if (!m_draw.CanPublishOrder)
                    return;
                m_deferSortUntilRingAvailable = false;
            }
            if (m_badOrderFacts == (m_layoutRevision, m_residencyEpoch, m_viewEpoch))
                return;
#if UNITY_WEBGL && !UNITY_EDITOR
            // An obsolete replacement can be canceled when TARGET changes. Give the existing
            // complete cut one turn before trying another replacement if its view order is due;
            // this does not change the desired cut, publish half a job, or skip another cut forever.
            if (m_nativeCommittedTurn && NeedsCommittedViewSort(now))
            {
                BeginCommittedViewSort(now);
                return;
            }
#endif
            var cut = ReadyCut();
            if (cut != null)
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                m_nativeCommittedTurn = m_nativeWebOrder != null && m_fullCoarseReady && m_committed.Count != 0;
#endif
                BeginSort(cut);
                return;
            }
            if (NeedsCommittedViewSort(now))
                BeginCommittedViewSort(now);
        }

        void RefreshCpuPlacement()
        {
            // Placement must follow every frame, even while a worker or all three order buffers are busy.
            // Moving the full cut does not transfer page ownership or consume another publication slot.
            if (m_draw.UsesGpuOrder || m_draw.CurrentSnapshot is not { } snapshot ||
                m_publishedTransform.Equals(m_view.Transform))
                return;
            m_publishedTransform = m_view.Transform;
            snapshot.SetCpuPlacement(ToWorldBounds(m_catalog.Root.Bounds, m_publishedTransform), m_publishedTransform);
        }

        bool NeedsCommittedViewSort(double now) =>
            m_committed.Count != 0 && now >= m_nextViewSort &&
            (m_publishedCamera != m_view.Camera || m_publishedLayer != m_view.Layer ||
             !PublishedDepthAxisMatches(m_publishedView, m_view.View));

        void BeginCommittedViewSort(double now)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            m_nativeCommittedTurn = false;
#endif
            m_nextViewSort = now + SelectionPeriod;
            BeginSort(m_committed);
        }

        // ReadyCut detaches escaping candidates from its merge buffers. Both these members
        // and the committed cut are immutable, including while waiting for a publication slot.
        readonly Dictionary<PageKey, StreamSlotStamp> m_sortMappings = new();
        readonly List<StreamCpuOrder.Slice> m_sortSlices = new();
        StreamCoverage.PlanWorkspace m_recheckPlan;
        HashSet<int> m_recheckNodes;

        void BeginSort(IReadOnlyList<StreamCutMember> members)
        {
            using var sample = s_buildCpuOrderMarker.Auto();
            var sourceOrder = m_readyWorkspace.SourceOrder(members.Count);
            if (!StreamCoverage.IsDisjoint(members, sourceOrder))
            {
                RejectMapping();
                return;
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            var native = m_nativeWebOrder;
            native?.ResetInputs();
#endif
            var slices = m_sortSlices;
            var mappings = m_sortMappings;
            mappings.Clear();
            slices.Clear();
            for (int i = 0; i < members.Count; ++i)
            {
                foreach (var span in StreamPageSpan.Split(sourceOrder[i], PageCapacity))
                {
                    var page = m_pages[span.Key];
                    mappings[span.Key] = new StreamSlotStamp(m_generation, page.Slot, page.Generation);
                    // Order contains absolute GPU IDs. Never sort page padding or borrow the entire shared
                    // page for one leaf: another member can own a disjoint nonzero-offset span on the same key.
                    uint physical = checked((uint)((long)page.Slot * PageCapacity + span.Start));
#if UNITY_WEBGL && !UNITY_EDITOR
                    if (native != null)
                    {
                        native.AddSpan(page.Centers, span.Start, span.Count, physical);
                        continue;
                    }
#endif
                    slices.Add(new StreamCpuOrder.Slice(page.Centers, span.Start, span.Count, physical));
                }
            }

            var view = m_view;
            var depth = view.View;
            // The stream uses exact stable axis-depth order. A constant translation in all keys does not
            // change their order, and dropping it also avoids collapsing distinct keys at large offsets.
            depth.m23 = 0;
            var sorter = m_sorter;
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(m_cancel.Token);
            try
            {
                var ct = cancel.Token;
                var sort = new SortWork(members, mappings, view, m_committedSequence, m_desiredEpoch,
                    m_viewEpoch, cancel, LocalStreamDiagnostics.Now);
#if UNITY_WEBGL && !UNITY_EDITOR
                sort.Job = native != null ? native.Begin(depth, ct) : sorter.Begin(slices, depth, ct);
#else
#if UNITY_EDITOR
                if (m_owner.AcceptanceWaitAfterSort is { } gate)
                    sort.Job = gate.Run(() => sorter.Sort(slices, depth, ct), ct);
                else
#endif
                    sort.Job = Task.Run(() => sorter.Sort(slices, depth, ct), ct);
#endif
                m_sort = sort;
                ++m_debug.SortStarts;
            }
            catch
            {
                cancel.Dispose();
                throw;
            }
        }

        bool CandidateStillValid(SortWork work)
        {
            // Every CPU backend sorts the full cut. Motion changes placement and possibly depth order,
            // not the borrowed ranges. Rejecting on every turn would starve asynchronous publication.
            // A future view-filtered input must also validate membership, even on pure translation.
            if (!m_view.Present || work.Baseline != m_committedSequence ||
                work.Camera != m_view.Camera || work.Layer != m_view.Layer)
                return false;

            if (work.Demand == m_desiredEpoch || SameCut(work.Members, m_committed))
                return true;

            // A later pose may want other regions first. Keep a lawful ready fallback, or a subset of still
            // desired changes, but never publish a canceled finer replacement because its job finished late.
            var ready = ReadyCut();
            // This validation plan is short-lived. Reusing the dispatch plan would replace
            // transactions still referenced by active claims and fairness tickets.
            var available = m_recheckNodes ??= new HashSet<int>();
            available.Clear();
            foreach (var member in m_desired)
                available.Add(member.Node);
            if (ready != null)
                foreach (var member in ready)
                    available.Add(member.Node);
            var order = m_readyWorkspace.SourceOrder(Math.Max(m_committed.Count, work.Members.Count));
            foreach (var group in StreamCoverage.Plan(m_committed, work.Members,
                workspace: m_recheckPlan ??= new StreamCoverage.PlanWorkspace(), sourceOrder: order))
                foreach (var member in group.Next)
                    if (!available.Contains(member.Node))
                        return false;
            return true;
        }

        static bool PublishedDepthAxisMatches(Matrix4x4 captured, Matrix4x4 current)
        {
            // Nearly equal translucent depths can swap even after a tiny turn. Record the solved
            // axis, not the current axis, so the existing cadence requests a fresher order after
            // publishing an older completion. Translation/projection alone do not change order.
            return captured.m20 == current.m20 && captured.m21 == current.m21 && captured.m22 == current.m22;
        }

        StreamSlotStamp? LookupStamp(PageKey key) => m_pages.TryGetValue(key, out var page) &&
            m_draw.IsSlotUploaded(page.Slot, page.Generation, page.Count)
            ? new StreamSlotStamp(m_generation, page.Slot, page.Generation) : null;

        void FinishSort(double now)
        {
            var work = m_sort;
            if (work == null)
                return;
            if (work.CheckedDemand != m_desiredEpoch || work.CheckedView != m_viewEpoch)
            {
                work.CheckedDemand = m_desiredEpoch;
                work.CheckedView = m_viewEpoch;
                if (!CandidateStillValid(work))
                    work.Cancel.Cancel();
            }
            if (!work.Job.IsCompleted)
                return;
            if (work.Cancel.IsCancellationRequested || !CandidateStillValid(work))
            {
                _ = work.Job.Exception;
                ++m_debug.StaleSorts;
                // Do not repeatedly re-sort obsolete orders while the same full ring is unable to accept
                // any of them. Keep drawing the previously committed cut; unrelated shard work still runs.
                m_deferSortUntilRingAvailable |= work.WaitingForOrder && !m_draw.CanPublishOrder;
                ClearSort();
                return;
            }
            if (work.WaitingForOrder && work.OrderEpoch == m_draw.OrderEpoch && !m_draw.CanPublishOrder)
                return;

            int count = work.Job.GetAwaiter().GetResult();
            if (!work.WaitingForOrder)
                m_debug.RecordSort(LocalStreamDiagnostics.Now - work.StartedAt);
            if (!work.Proof.Matches(LookupStamp) ||
                !ValidateForPublish(work.Members, m_readyWorkspace.SourceOrder(work.Members.Count)))
            {
                RejectMapping();
                return;
            }

            GsplatStreamRendererImpl.PublishResult result;
            using (s_publishCpuOrderMarker.Auto())
            {
                var bounds = ToWorldBounds(m_catalog.Root.Bounds, m_view.Transform);
                result = m_draw.TryPublishOrder(new CpuOrder(this), count, bounds, m_view.Transform, m_view.Layer);
            }
            switch (result)
            {
                case GsplatStreamRendererImpl.PublishResult.WaitForOrder:
                    // Keep the original order data, borrowed centers and slot generation; the ring is the
                    // only result that can be retried without running the sort again.
                    if (!work.WaitingForOrder)
                    {
                        work.WaitingForOrder = true;
                        work.BlockedAt = LocalStreamDiagnostics.Now;
                        ++m_debug.RingWaits;
                    }
                    work.OrderEpoch = m_draw.OrderEpoch;
                    return;
                case GsplatStreamRendererImpl.PublishResult.InvalidMapping:
                    RejectMapping();
                    return;
                case GsplatStreamRendererImpl.PublishResult.Stopped:
                    ClearSort();
                    return;
            }

            if (work.WaitingForOrder)
                m_debug.RecordOrderWait(LocalStreamDiagnostics.Now - work.BlockedAt);
            // Publish at the live pose but credit only the axis the worker actually sorted. A turn
            // during the job (or a ring retry) still schedules the normal view-only catch-up.
            m_publishedView = work.SortView;
            CommitPublished(work.Members, work.Proof.Keys, m_view, now);
            ClearSort();
        }

        void CommitPublished(IReadOnlyList<StreamCutMember> members, IEnumerable<PageKey> keys, ViewFrame view, double now)
        {
            foreach (var key in m_committedKeys)
                m_pages[key].LastUsed = now;

            // The latest snapshot has taken its references before the previous logical owners are replaced.
            // An unowned page becomes cold, not free, until the RendererImpl checks older graph snapshots.
            bool changedCut = !SameCut(m_committed, members);
            m_committed = members;
            m_committedKeys.Clear();
            m_committedKeys.UnionWith(keys);
            foreach (var key in m_committedKeys)
                m_pages[key].LastUsed = now;
            m_covered = m_floor.CountCovered(m_committed);
            m_fullCoarseReady |= m_floor.IsComplete && m_covered == m_floor.RequiredLeaves;
            ++m_committedSequence;
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            m_draw.TraceCommit(m_committedSequence, m_desiredEpoch, m_viewEpoch, m_covered);
#endif
            ++m_debug.Publishes;
            // A view-only reorder changes its snapshot sequence, not the logical handoff layout.
            m_planDirty |= changedCut;
            if (changedCut)
                MarkProgressCutChanged();
            m_mappingFailureReason = null;
            m_publishedTransform = view.Transform;
            m_publishedLayer = view.Layer;
            m_publishedCamera = view.Camera;
        }

        bool ValidateForPublish(IReadOnlyList<StreamCutMember> proposed, StreamCutMember[] sourceOrder)
        {
            // The committed cut was validated at publication. Keep the sorted scratch for GPU
            // span generation, including the single-member case, without a second copy or sort.
            return StreamCoverage.IsDisjoint(proposed, sourceOrder) && Fits(proposed) &&
                StreamCoverageTransaction.PreservesCoverage(m_committed, proposed, m_floor.RequiredPrefix);
        }

        void RejectMapping()
        {
            ++m_debug.StaleSorts;
            ClearSort();
            m_badOrderFacts = (m_layoutRevision, m_residencyEpoch, m_viewEpoch);
            m_mappingFailureReason = "InvalidMapping: a sorted cut did not match its borrowed page generations or coverage.";
        }

        void ClearSort()
        {
            if (m_sort == null)
                return;
            // Cancellation alone cannot return worker-owned center views. ClearSort runs
            // after completion, including shutdown and the order-ring retry path.
            m_sortSlices.Clear();
            m_sortMappings.Clear();
            m_sort.Cancel.Dispose();
            m_sort = null;
            // Returning a CPU borrow may unblock cold-slot reuse even if the number of vacant GPU slots
            // and all fence facts stay the same.
            ++m_residencyEpoch;
        }

        static Bounds ToWorldBounds(Bounds relative, Matrix4x4 matrix)
        {
            var e = relative.extents;
            var x = matrix.MultiplyVector(new Vector3(e.x, 0, 0));
            var y = matrix.MultiplyVector(new Vector3(0, e.y, 0));
            var z = matrix.MultiplyVector(new Vector3(0, 0, e.z));
            static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
            return new Bounds(matrix.MultiplyPoint3x4(relative.center), (Abs(x) + Abs(y) + Abs(z)) * 2);
        }

        static int CompareCold(KeyValuePair<PageKey, ResidentPage> a, KeyValuePair<PageKey, ResidentPage> b)
        {
            int order = a.Value.LastUsed.CompareTo(b.Value.LastUsed);
            return order == 0 ? StreamShardWave.CompareKey(a.Key, b.Key) : order;
        }

        sealed class ResidentPage
        {
            internal readonly int Slot, Count;
            internal readonly ulong Generation;
            internal readonly NativeArray<float3> Centers;
            internal double LastUsed;

            internal ResidentPage(int slot, ulong generation, int count, NativeArray<float3> centers, double lastUsed)
            {
                Slot = slot;
                Generation = generation;
                Count = count;
                Centers = centers;
                LastUsed = lastUsed;
            }
        }

        readonly struct WavePage
        {
            internal readonly PageKey Key;
            internal readonly int Slot;
            internal readonly ulong Generation;

            internal WavePage(PageKey key, int slot, ulong generation)
            {
                Key = key;
                Slot = slot;
                Generation = generation;
            }
        }

        sealed class ReadWave
        {
            internal readonly long SessionGeneration;
            internal readonly StreamReadUnit Unit;
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            internal bool HasMore;
#endif
            internal readonly WavePage[] Pages;
            internal Task<PreparedStreamPage[]> Job;
            internal readonly double StartedAt;

            internal ReadWave(long generation, StreamReadUnit unit, WavePage[] pages, double startedAt)
            {
                SessionGeneration = generation;
                Unit = unit;
                Pages = pages;
                StartedAt = startedAt;
            }
        }

        // One sort owns the session workspace until ClearSort, including ring retries. Bind the
        // borrow to that exact work item: two consecutive jobs can have identical lengths.
        internal readonly ref struct CpuOrder
        {
            readonly LocalStreamSession m_session;
            readonly SortWork m_work;

            internal CpuOrder(LocalStreamSession session)
            {
                m_session = session;
                m_work = session.m_sort;
            }

            internal bool TryOpen(int count, out NativeArray<uint> order, out int ranges)
            {
                order = default;
                ranges = 0;
                if (m_work == null || m_session.m_sort != m_work || m_work.Cancel.IsCancellationRequested ||
                    m_work.Job.Status != TaskStatus.RanToCompletion || count != m_work.Job.Result ||
                    count <= 0 || count > m_session.m_sortCapacity)
                    return false;

#if UNITY_WEBGL && !UNITY_EDITOR
                if (m_session.m_nativeWebOrder is { } native)
                {
                    if (!native.OwnsResult(m_work.Job, count)) return false;
                    ranges = native.SpanCount;
                    order = native.Order(count);
                    return true;
                }
#endif
                ranges = m_session.m_sortSlices.Count;
                order = m_session.m_sorter.Order(count);
                return true;
            }

            // Use the actual sort input, never reconstruct it from Members. A visible subset
            // can omit whole pages or include multiple disjoint ranges of one resident page.
            internal (uint Start, uint Count, uint? End) Range(int index)
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                if (m_session.m_nativeWebOrder is { } native)
                    return native.Range(index);
#endif
                var slice = m_session.m_sortSlices[index];
                return (slice.PhysicalStart, (uint)slice.Count, null);
            }
        }

        sealed class SortWork
        {
            internal readonly IReadOnlyList<StreamCutMember> Members;
            internal readonly StreamMappingProof Proof;
            internal readonly int Camera, Layer;
            internal readonly Matrix4x4 SortView;
            internal readonly long Baseline, Demand;
            internal readonly CancellationTokenSource Cancel;
            internal Task<int> Job;
            internal readonly double StartedAt;
            internal bool WaitingForOrder;
            internal double BlockedAt;
            internal long CheckedDemand, CheckedView, OrderEpoch;

            internal SortWork(IReadOnlyList<StreamCutMember> members, Dictionary<PageKey, StreamSlotStamp> mappings,
                ViewFrame view, long baseline, long demand, long viewEpoch, CancellationTokenSource cancel,
                double startedAt)
            {
                Members = members;
                Proof = StreamMappingProof.Borrow(mappings);
                Camera = view.Camera;
                Layer = view.Layer;
                SortView = view.View;
                Baseline = baseline;
                CheckedDemand = Demand = demand;
                CheckedView = viewEpoch;
                Cancel = cancel;
                StartedAt = startedAt;
            }
        }
    }
}
