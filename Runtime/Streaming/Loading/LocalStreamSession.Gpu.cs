// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        sealed class GpuOffer
        {
            internal readonly GsplatStreamRendererImpl.Snapshot Snapshot;
            internal readonly List<StreamCutMember> Members;
            internal readonly HashSet<PageKey> Keys;
            internal readonly ViewFrame View;
            internal readonly long Baseline, Demand;

            internal GpuOffer(GsplatStreamRendererImpl.Snapshot snapshot, List<StreamCutMember> members,
                HashSet<PageKey> keys, ViewFrame view, long baseline, long demand)
            {
                Snapshot = snapshot; Members = members; Keys = keys; View = view;
                Baseline = baseline; Demand = demand;
            }
        }

        GpuOffer m_gpuOffer;
        // Only the pending offer borrows this set. Published cuts copy the keys and RenderGraph
        // captures its own slots/spans, so replacing the offer cannot mutate an older draw.
        readonly HashSet<PageKey> m_offerKeys = new();

        void ResolveSortBackend()
        {
            m_orderBackend = StreamOrderBackend.ThreadedCpu;
#if UNITY_WEBGL && !UNITY_EDITOR
            m_orderBackend = StreamOrderBackend.WebCooperativeCpu;
#endif
#if UNITY_EDITOR
            if (m_owner.AcceptanceForceCpuSort)
            {
                m_sortFallbackReason = "Editor acceptance is exercising the CPU-only path.";
                return;
            }
#endif
            if (GsplatStreamGpuOrder.TryResolve(out m_gpuRadix, out m_gpuSeed, out m_sortFallbackReason))
            {
                m_orderBackend = StreamOrderBackend.GpuRadix;
                return;
            }
            m_gpuRadix = null;
            m_gpuSeed = null;
#if UNITY_WEBGL && !UNITY_EDITOR
            if (WebNativeStreamOrder.TryResolve(out m_nativeWebWorkers, out m_nativeWebContextBytes, out m_nativeSortFallbackReason))
                m_orderBackend = StreamOrderBackend.WebNativeCpu;
#endif
        }

        void OfferGpuCut()
        {
            if (m_gpuOffer != null && m_gpuOffer.Baseline == m_committedSequence &&
                m_gpuOffer.Demand == m_desiredEpoch && m_gpuOffer.View.Camera == m_view.Camera &&
                m_gpuOffer.View.Layer == m_view.Layer && m_gpuOffer.View.Transform == m_view.Transform)
                return;

            ClearGpuOffer();
            var ready = ReadyCut();
            // Camera pose alone is evaluated by the actual camera that draws a committed GPU cut.
            // A changed object transform or layer is snapshot data, and must be offered on the primary.
            bool geometryChanged = m_committed.Count != 0 &&
                (m_publishedLayer != m_view.Layer || m_publishedTransform != m_view.Transform);
            if (ready == null && !geometryChanged)
                return;

            using var sample = s_offerMarker.Auto();
            var members = ready ?? new List<StreamCutMember>(m_committed);
            var sourceOrder = m_readyWorkspace.SourceOrder(members.Count);
            if (!ValidateForPublish(members, sourceOrder))
                return;
            int spanCount = 0;
            for (int i = 0; i < members.Count; ++i)
                foreach (var span in StreamPageSpan.Split(sourceOrder[i], PageCapacity))
                    ++spanCount;
            var spans = new GsplatStreamGpuSpan[spanCount];
            var keys = m_offerKeys;
            keys.Clear();
            int next = 0, points = 0;
            for (int i = 0; i < members.Count; ++i)
            {
                foreach (var span in StreamPageSpan.Split(sourceOrder[i], PageCapacity))
                {
                    if (!m_pages.TryGetValue(span.Key, out var page) ||
                        !m_draw.IsSlotUploaded(page.Slot, page.Generation, span.Start + span.Count))
                        return;
                    uint physical = checked((uint)((long)page.Slot * PageCapacity + span.Start));
                    spans[next++] = new GsplatStreamGpuSpan(points, physical, span.Count);
                    points = checked(points + span.Count);
                    keys.Add(span.Key);
                }
            }

            // Pin the whole cut before exposing it to the graph. Even if a later desired cut
            // supersedes this offer, an already captured graph retains these physical slot references.
            var snapshot = m_draw.OfferGpuCut(spans, points, ToWorldBounds(m_catalog.Root.Bounds, m_view.Transform),
                m_view.Transform, m_view.Layer);
            if (snapshot == null)
                return;
            m_gpuOffer = new GpuOffer(snapshot, members, keys, m_view, m_committedSequence, m_desiredEpoch);
            ++m_residencyEpoch;
        }

        void CommitGpuCut(GsplatStreamRendererImpl.Snapshot snapshot)
        {
            var offer = m_gpuOffer;
            if (m_closing || offer == null || !ReferenceEquals(offer.Snapshot, snapshot))
                return;
            CommitPublished(offer.Members, offer.Keys, offer.View, Time.realtimeSinceStartupAsDouble);
            ClearGpuOffer();
        }

        void ClearGpuOffer()
        {
            if (m_gpuOffer == null)
                return;
            m_draw?.ClearOfferedGpuCut();
            m_gpuOffer = null;
            ++m_residencyEpoch;
        }
    }
}
