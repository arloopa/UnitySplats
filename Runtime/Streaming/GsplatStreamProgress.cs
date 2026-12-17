// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    /// <summary>Describes the current TARGET transition, independently of the session lifecycle.</summary>
    public enum GsplatStreamTargetState
    {
        /// <summary>There is no active session that can adopt a target.</summary>
        Inactive,
        /// <summary>The catalog or the fixed resource package is still being prepared.</summary>
        WaitingForCatalog,
        /// <summary>Another session or preflight is temporarily using needed shared resources.</summary>
        WaitingForSharedCapacity,
        /// <summary>No applicable camera currently supplies a view for selection.</summary>
        WaitingForView,
        /// <summary>The required whole-scene coarse coverage is still being committed.</summary>
        BuildingCoarse,
        /// <summary>The current camera facts or requested quality have not been selected yet.</summary>
        Selecting,
        /// <summary>The current selection exists but is not yet committed or has not submitted its first draw.</summary>
        Applying,
        /// <summary>The floor or requested selection is constrained by a hard point or page limit.</summary>
        CapacityLimited,
        /// <summary>The selected replacement cannot yet make a safe handoff from the current cut.</summary>
        HandoffBlocked,
        /// <summary>One or more source units failed in the active session; surviving committed coverage may still draw.</summary>
        SourceFailed,
        /// <summary>The current view's selection is committed without a blocking condition. This is reversible.</summary>
        Settled
    }

    /// <summary>One LOD bucket in a committed cut, counted from logical members rather than physical slots.</summary>
    public readonly struct GsplatStreamLodAllocation
    {
        internal GsplatStreamLodAllocation(int level, int members, long points, int coveredLeaves)
        {
            Level = level;
            Members = members;
            Points = points;
            CoveredLeaves = coveredLeaves;
        }

        /// <summary>LOD index in the source catalog, where zero is finest.</summary>
        public int Level { get; }

        /// <summary>Number of committed members at this level. A member can cover several required leaves.</summary>
        public int Members { get; }

        /// <summary>Sum of valid point ranges at this level, excluding page padding and unselected spans.</summary>
        public long Points { get; }

        /// <summary>Number of required leaves covered by these members at this level.</summary>
        public int CoveredLeaves { get; }
    }

    /// <summary>An immutable observation of one stream session and its last committed logical cut.</summary>
    public readonly struct GsplatStreamProgress
    {
        internal static readonly IReadOnlyList<GsplatStreamLodAllocation> EmptyLods =
            Array.AsReadOnly(Array.Empty<GsplatStreamLodAllocation>());
        readonly IReadOnlyList<GsplatStreamLodAllocation> m_committedLods;

        internal GsplatStreamProgress(long generation, GsplatStreamStatus lifecycle, GsplatStreamTargetState targetState,
            bool catalogReady, bool firstDraw, bool wholeCoarse, bool hasView, bool selectedCutCommitted,
            bool retiring, int coveredLeaves, int requiredLeaves, int targetSplats, long committedPoints,
            IReadOnlyList<GsplatStreamLodAllocation> committedLods, string diagnostic, string targetLimit)
        {
            SessionGeneration = generation;
            Lifecycle = lifecycle;
            TargetState = targetState;
            CatalogReady = catalogReady;
            FirstDrawSubmitted = firstDraw;
            WholeCoarseReady = wholeCoarse;
            HasApplicableView = hasView;
            SelectedCutCommitted = selectedCutCommitted;
            RetiringResources = retiring;
            CoveredLeaves = coveredLeaves;
            RequiredLeaves = requiredLeaves;
            RequestedTargetSplats = targetSplats;
            CommittedPoints = committedPoints;
            m_committedLods = committedLods;
            Diagnostic = diagnostic;
            TargetLimit = targetLimit;
        }

        /// <summary>Identity of the observed session, or zero when none has been created. Reopening changes this value.</summary>
        public long SessionGeneration { get; }

        /// <summary>Opening, readiness, failure, cancellation or close phase; not a statement of final quality.</summary>
        public GsplatStreamStatus Lifecycle { get; }

        /// <summary>Progress of the current target at the most recent session update, or Inactive when not open.</summary>
        public GsplatStreamTargetState TargetState { get; }

        /// <summary>True when the catalog and fixed resource package are ready for this active session, even without a view.</summary>
        public bool CatalogReady { get; }

        /// <summary>True once this session submitted a real draw; historical for this generation, not a screen-presentation guarantee.</summary>
        public bool FirstDrawSubmitted { get; }

        /// <summary>True when the current committed cut covers the entire required coarse floor, possibly with finer members.</summary>
        public bool WholeCoarseReady { get; }

        /// <summary>True when a camera presently supplies this session's selection view. Last committed coverage can be retained without one.</summary>
        public bool HasApplicableView { get; }

        /// <summary>True when the selection for the latest view and requested target equals the committed cut, even if a limit prevents settling.</summary>
        public bool SelectedCutCommitted { get; }

        /// <summary>True until a stopped, canceled or failed session has finished safely releasing its resources.</summary>
        public bool RetiringResources { get; }

        /// <summary>Required leaves that the active committed cut covers, or zero if it has ended.</summary>
        public int CoveredLeaves { get; }

        /// <summary>Required whole-scene leaves known to this active session, or zero until a catalog is available.</summary>
        public int RequiredLeaves { get; }

        /// <summary>The requested quality target at the last update, not a promised point count. Zero before the first update.</summary>
        public int RequestedTargetSplats { get; }

        /// <summary>Sum of the valid points in the committed cut, not the number of points that survived camera clipping.</summary>
        public long CommittedPoints { get; }

        /// <summary>Nonempty committed LOD buckets in ascending LOD order, or an empty collection; safe to retain across future cuts.</summary>
        public IReadOnlyList<GsplatStreamLodAllocation> CommittedLods => m_committedLods ?? EmptyLods;

        /// <summary>The currently recorded session diagnostic, or null.</summary>
        public string Diagnostic { get; }

        /// <summary>The current selection's first explicit limit, or null. A normal TARGET point limit is not a hard-capacity failure.</summary>
        public string TargetLimit { get; }
    }

    internal static class StreamProgressRules
    {
        internal static bool IsHardSelectionLimit(TargetRejectReason? reason) =>
            reason is TargetRejectReason.IncompleteFloor or TargetRejectReason.BaseExceedsTarget or
                TargetRejectReason.SortPoints or TargetRejectReason.TerminalPages;

        internal static GsplatStreamTargetState TargetState(bool active, bool catalogReady, bool sharedWait,
            bool hasView, bool coverageReady, bool selectionCurrent, bool selectedCutCommitted, bool firstDraw,
            bool sourceFailed, bool hardLimit, bool handoffBlocked)
        {
            if (!active)
                return GsplatStreamTargetState.Inactive;
            if (!catalogReady)
                return sharedWait ? GsplatStreamTargetState.WaitingForSharedCapacity : GsplatStreamTargetState.WaitingForCatalog;
            if (sourceFailed)
                return GsplatStreamTargetState.SourceFailed;
            if (hardLimit)
                return GsplatStreamTargetState.CapacityLimited;
            if (!hasView)
                return GsplatStreamTargetState.WaitingForView;
            if (handoffBlocked)
                return GsplatStreamTargetState.HandoffBlocked;
            if (!coverageReady)
                return GsplatStreamTargetState.BuildingCoarse;
            if (!selectionCurrent)
                return GsplatStreamTargetState.Selecting;

            return selectedCutCommitted && firstDraw ? GsplatStreamTargetState.Settled : GsplatStreamTargetState.Applying;
        }

        internal static IReadOnlyList<GsplatStreamLodAllocation> Summarize(IReadOnlyList<StreamCutMember> cut,
            int[] requiredPrefix, out long totalPoints)
        {
            totalPoints = 0;
            if (cut.Count == 0)
                return GsplatStreamProgress.EmptyLods;

            // Selected intervals, not whole resident pages, are the publication unit. In particular,
            // two members can share one physical page and a member can cross several pages.
            var levels = new SortedDictionary<int, GsplatStreamLodAllocation>();
            foreach (var member in cut)
            {
                levels.TryGetValue(member.Lod, out var bucket);
                int leaves = requiredPrefix[member.LeafEnd] - requiredPrefix[member.LeafStart];
                levels[member.Lod] = new GsplatStreamLodAllocation(member.Lod, bucket.Members + 1,
                    bucket.Points + member.Count, bucket.CoveredLeaves + leaves);
                totalPoints += member.Count;
            }

            var result = new GsplatStreamLodAllocation[levels.Count];
            levels.Values.CopyTo(result, 0);
            // Exposing an array as IReadOnlyList still allows a caller to cast it and mutate history.
            return Array.AsReadOnly(result);
        }
    }
}
