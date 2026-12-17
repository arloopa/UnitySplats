// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        TargetRejectReason? m_progressTargetRejection;
        long m_progressCutRevision;
        long m_progressStatsRevision = -1;
        long m_progressComparedCut = -1, m_progressComparedDesired = -1;
        long m_progressPoints;
        bool m_progressMatchesSelection;
        IReadOnlyList<GsplatStreamLodAllocation> m_progressLods;

        // A camera-only CPU order publication also increments the render sequence. It cannot change
        // any bucket, so cache observation work by logical-cut revision rather than render sequence.
        void MarkProgressCutChanged() => ++m_progressCutRevision;

        internal bool ProgressBelongsTo(GsplatStreamRenderer owner) => ReferenceEquals(m_owner, owner);

        internal GsplatStreamProgress ReadProgress()
        {
            bool active = !m_closing && !m_resourcesReleased;
            bool hasView = active && m_view.Present;
            bool wholeCoarse = active && m_floor != null && m_floor.IsComplete && m_covered == m_floor.RequiredLeaves;
            bool selectionCurrent = wholeCoarse && hasView && m_selectedViewEpoch >= 0 &&
                m_selectedViewEpoch == m_viewEpoch && m_lastSelectedTarget == m_target;
            bool cutMatches = selectionCurrent && ProgressCutMatchesSelection();

            if (active && m_progressStatsRevision != m_progressCutRevision)
            {
                m_progressLods = StreamProgressRules.Summarize(m_committed, m_floor?.RequiredPrefix, out m_progressPoints);
                m_progressStatsRevision = m_progressCutRevision;
            }

            // A capacity-limited prefix can equal the selected cut; do not advertise it as settled.
            // A normal TARGET-points rejection merely ends the selector's allowed prefix as designed.
            string targetLimit = selectionCurrent ? m_targetReason : null;
            bool hardLimit = m_capacityReason != null ||
                selectionCurrent && StreamProgressRules.IsHardSelectionLimit(m_progressTargetRejection);
            bool handoffBlocked = m_handoffReason != null && !cutMatches && (!wholeCoarse || selectionCurrent);
            var targetState = StreamProgressRules.TargetState(active, m_poolReady, m_budgetWaitEpoch >= 0, hasView,
                wholeCoarse, selectionCurrent, cutMatches, m_firstDraw, m_failedUnits.Count > 0, hardLimit, handoffBlocked);

            return new GsplatStreamProgress(m_generation, Status, targetState, active && m_poolReady, m_firstDraw,
                wholeCoarse, hasView, cutMatches, m_closing && !m_resourcesReleased, active ? m_covered : 0,
                active ? m_floor?.RequiredLeaves ?? 0 : 0, m_target, active ? m_progressPoints : 0,
                active ? m_progressLods : null, Diagnostic, targetLimit);
        }

        bool ProgressCutMatchesSelection()
        {
            // Each side changes only by replacement on the Unity thread. Comparing once per pair of
            // revisions makes a stationary Inspector read independent of the number of cut members.
            if (m_progressComparedCut != m_progressCutRevision || m_progressComparedDesired != m_desiredEpoch)
            {
                m_progressMatchesSelection = SameCut(m_committed, m_desired);
                m_progressComparedCut = m_progressCutRevision;
                m_progressComparedDesired = m_desiredEpoch;
            }
            return m_progressMatchesSelection;
        }
    }
}
