// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    internal readonly struct StreamCutMember
    {
        internal readonly int Node;
        internal readonly int Lod;
        internal readonly int LeafStart;
        internal readonly int LeafEnd;
        internal readonly int File;
        internal readonly int Offset;
        internal readonly int Count;

        internal StreamCutMember(int node, int lod, int leafStart, int leafCount, int file, int offset, int count)
        {
            if (node < 0 || lod < 0 || leafStart < 0 || leafCount <= 0 || file < 0 || offset < 0 || count <= 0)
                throw new ArgumentOutOfRangeException(nameof(count), "Invalid stream cut member.");
            Node = node;
            Lod = lod;
            LeafStart = leafStart;
            LeafEnd = checked(leafStart + leafCount);
            File = file;
            Offset = offset;
            Count = count;
            _ = checked(offset + count);
        }

        internal bool SameMember(StreamCutMember other) => Node == other.Node && Lod == other.Lod;
    }

    internal sealed class StreamCoverageTransaction
    {
        internal readonly List<StreamCutMember> Old = new();
        internal readonly List<StreamCutMember> Next = new();

        internal bool PreservesCoverage(int[] requiredPrefix) => PreservesCoverage(Old, Next, requiredPrefix);

        // Both cuts must already be disjoint and in DFS order. A whole-cut scan proves the
        // same required-leaf containment as rebuilding every overlap group before publication.
        internal static bool PreservesCoverage(IReadOnlyList<StreamCutMember> previous,
            IReadOnlyList<StreamCutMember> proposed, int[] requiredPrefix)
        {
            if (requiredPrefix == null || requiredPrefix.Length == 0)
                throw new ArgumentException("A fixed catalog leaf prefix is required.", nameof(requiredPrefix));
            // A snapshot assembled from another catalog is not a removable optional leaf. Reject
            // an out-of-domain span before reading the prefix, including on an empty old baseline.
            for (int i = 0; i < proposed.Count; ++i)
                if (proposed[i].LeafEnd >= requiredPrefix.Length)
                    return false;
            int next = 0;
            for (int i = 0; i < previous.Count; ++i)
            {
                var old = previous[i];
                if (old.LeafEnd >= requiredPrefix.Length)
                    return false;
                int cursor = old.LeafStart;
                while (cursor < old.LeafEnd)
                {
                    while (next < proposed.Count && proposed[next].LeafEnd <= cursor)
                        ++next;
                    int gapEnd = next == proposed.Count ? old.LeafEnd : Math.Min(proposed[next].LeafStart, old.LeafEnd);
                    if (gapEnd > cursor && requiredPrefix[gapEnd] != requiredPrefix[cursor])
                        return false;
                    if (next == proposed.Count || proposed[next].LeafStart >= old.LeafEnd)
                        break;
                    cursor = proposed[next].LeafEnd;
                }
            }
            return true;
        }

        internal bool TryReplace(IReadOnlyList<StreamCutMember> committed, int[] requiredPrefix,
            Predicate<StreamCutMember> ready, out List<StreamCutMember> snapshot)
        {
            var members = new List<StreamCutMember>();
            bool replaced = TryReplaceInto(committed, requiredPrefix, ready, members);
            snapshot = replaced ? members : null;
            return replaced;
        }

        internal bool TryReplaceInto(IReadOnlyList<StreamCutMember> committed, int[] requiredPrefix,
            Predicate<StreamCutMember> ready, List<StreamCutMember> members, StreamCutMember[] sourceOrder = null)
        {
            if (!PreservesCoverage(requiredPrefix) || !Next.TrueForAll(ready))
                return false;

            members.Clear();
            int capacity = committed.Count + Next.Count;
            if (members.Capacity < capacity)
                members.Capacity = capacity;
            // Both inputs already follow DFS; preserve that order by merging rather than re-sorting
            // the entire scene for each independent region. The exact old members must still exist.
            int consumed = 0, inserted = 0;
            for (int i = 0; i < committed.Count; ++i)
            {
                var member = committed[i];
                if (consumed < Old.Count && member.SameMember(Old[consumed]))
                {
                    ++consumed;
                    continue;
                }
                while (inserted < Next.Count && Next[inserted].LeafStart < member.LeafStart)
                    members.Add(Next[inserted++]);
                members.Add(member);
            }
            if (consumed != Old.Count)
                return false;
            while (inserted < Next.Count)
                members.Add(Next[inserted++]);
            return StreamCoverage.IsDisjoint(members, sourceOrder);
        }
    }

    internal static class StreamCoverage
    {
        static readonly IComparer<StreamCutMember> s_sourceOrder = Comparer<StreamCutMember>.Create(
            static (a, b) => a.File == b.File ? a.Offset.CompareTo(b.Offset) : a.File.CompareTo(b.File));


        internal static int[] BuildRequiredPrefix(IReadOnlyList<bool> required)
        {
            var prefix = new int[checked(required.Count + 1)];
            for (int i = 0; i < required.Count; ++i)
                prefix[i + 1] = prefix[i] + (required[i] ? 1 : 0);
            return prefix;
        }

        // A sufficiently large scratch array also receives the validated source order.
        // Only the prefix of ordered.Count belongs to this cut, even when there is just one member.
        internal static bool IsDisjoint(IReadOnlyList<StreamCutMember> ordered, StreamCutMember[] sourceOrder = null)
        {
            if (ordered.Count == 0)
                return true;
            int leafEnd = 0;
            var bySource = sourceOrder != null && sourceOrder.Length >= ordered.Count
                ? sourceOrder : ordered.Count < 2 ? null : new StreamCutMember[ordered.Count];
            for (int i = 0; i < ordered.Count; ++i)
            {
                var member = ordered[i];
                if (member.LeafStart < leafEnd || member.LeafEnd <= member.LeafStart ||
                    member.File < 0 || member.Offset < 0 || member.Count <= 0)
                    return false;
                leafEnd = member.LeafEnd;
                if (bySource != null)
                    bySource[i] = member;
            }
            if (ordered.Count < 2)
                return true;

            Array.Sort(bySource, 0, ordered.Count, s_sourceOrder);
            for (int i = 1; i < ordered.Count; ++i)
            {
                var previous = bySource[i - 1];
                if (previous.File == bySource[i].File && previous.Offset + previous.Count > bySource[i].Offset)
                    return false;
            }
            return true;
        }

        static readonly Unity.Profiling.ProfilerMarker s_planMarker = new("Gsplat.Stream.Plan");

        internal sealed class PlanWorkspace
        {
            internal int[] Parents = Array.Empty<int>();
            internal Component[] Components = Array.Empty<Component>();
            internal readonly Dictionary<int, StreamCoverageTransaction> Previous = new();
            internal readonly List<StreamCoverageTransaction> Groups = new();
        }

        // Each connected interval of the overlap graph is contiguous in both disjoint DFS
        // cuts. Record slices first so unchanged groups need no temporary lists or endpoints.
        internal struct Component
        {
            internal int OldStart, OldCount, NextStart, NextCount;

            internal StreamCoverageTransaction Resolve(IReadOnlyList<StreamCutMember> old,
                IReadOnlyList<StreamCutMember> desired, Dictionary<int, StreamCoverageTransaction> previous)
            {
                int leaf = OldCount > 0 ? old[OldStart].LeafStart : desired[NextStart].LeafStart;
                if (previous.TryGetValue(leaf, out var group) &&
                    Matches(group.Old, old, OldStart, OldCount) &&
                    Matches(group.Next, desired, NextStart, NextCount))
                    return group;

                group = new StreamCoverageTransaction();
                if (OldCount != 0) group.Old.Capacity = OldCount;
                if (NextCount != 0) group.Next.Capacity = NextCount;
                for (int i = 0; i < OldCount; ++i) group.Old.Add(old[OldStart + i]);
                for (int i = 0; i < NextCount; ++i) group.Next.Add(desired[NextStart + i]);
                return group;
            }

            static bool Matches(List<StreamCutMember> prior, IReadOnlyList<StreamCutMember> cut, int start, int count)
            {
                if (prior.Count != count) return false;
                for (int i = 0; i < count; ++i)
                {
                    var a = prior[i];
                    var b = cut[start + i];
                    if (!a.SameMember(b) || a.LeafStart != b.LeafStart || a.LeafEnd != b.LeafEnd ||
                        a.File != b.File || a.Offset != b.Offset || a.Count != b.Count)
                        return false;
                }
                return true;
            }
        }

        // Only the list is borrowed until the next plan. Claims and fairness tickets can keep
        // individual transactions as dictionary keys across replans, so never recycle their endpoints.
        internal static List<StreamCoverageTransaction> Plan(IReadOnlyList<StreamCutMember> old,
            IReadOnlyList<StreamCutMember> desired, Comparison<StreamCutMember> priority = null,
            PlanWorkspace workspace = null, StreamCutMember[] sourceOrder = null)
        {
            using var sample = s_planMarker.Auto();
            if (!IsDisjoint(old, sourceOrder) || !IsDisjoint(desired, sourceOrder))
                throw new ArgumentException("Each stream cut must be in DFS order and disjoint.");

            int count = checked(old.Count + desired.Count);
            workspace ??= new PlanWorkspace();
            if (workspace.Parents.Length < count)
                workspace.Parents = new int[Math.Max(count, workspace.Parents.Length * 2)];
            var parents = workspace.Parents;
            for (int i = 0; i < count; ++i)
                parents[i] = i;

            // Leaf overlap is the atomicity boundary. Two independent leaves may share a page
            // claim, but coupling their readiness would stall valid coverage for an unrelated leaf.
            int a = 0, b = 0;
            while (a < old.Count && b < desired.Count)
            {
                var left = old[a];
                var right = desired[b];
                // Exact matching intervals in two disjoint cuts cannot join another swap.
                // Skip them before allocating groups: a small camera move leaves most members unchanged.
                if (left.LeafStart == right.LeafStart && left.LeafEnd == right.LeafEnd && left.SameMember(right))
                {
                    parents[a++] = -1;
                    parents[old.Count + b++] = -1;
                    continue;
                }
                if (left.LeafStart < right.LeafEnd && right.LeafStart < left.LeafEnd)
                    parents[Find(parents, a)] = Find(parents, old.Count + b);
                if (left.LeafEnd <= right.LeafEnd)
                    ++a;
                if (right.LeafEnd <= left.LeafEnd)
                    ++b;
            }

            if (workspace.Components.Length < count)
                workspace.Components = new Component[parents.Length];
            var components = workspace.Components;
            Array.Clear(components, 0, count);
            for (int i = 0; i < count; ++i)
            {
                if (parents[i] < 0)
                    continue;
                ref var component = ref components[Find(parents, i)];
                if (i < old.Count)
                {
                    if (component.OldCount++ == 0) component.OldStart = i;
                }
                else if (component.NextCount++ == 0)
                    component.NextStart = i - old.Count;
            }

            var plan = workspace.Groups;
            var previous = workspace.Previous;
            foreach (var prior in plan)
            {
                var first = prior.Old.Count > 0 ? prior.Old[0] : prior.Next[0];
                previous.Add(first.LeafStart, prior);
            }
            plan.Clear();
            for (int i = 0; i < count; ++i)
            {
                if (parents[i] != i) continue;
                var group = components[i].Resolve(old, desired, previous);
                if (group.Old.Count == 1 && group.Next.Count == 1 && group.Old[0].SameMember(group.Next[0]))
                    continue;
                plan.Add(group);
            }
            previous.Clear();
            plan.Sort((x, y) =>
            {
                // Fill uncovered coarse regions before refinements. An omitted region is diagnostic
                // only in a live session, not an early exit that creates space by dropping coverage.
                int px = x.Next.Count == 0 ? 2 : x.Old.Count == 0 ? 0 : 1;
                int py = y.Next.Count == 0 ? 2 : y.Old.Count == 0 ? 0 : 1;
                if (px != py)
                    return px.CompareTo(py);
                var mx = x.Next.Count > 0 ? x.Next[0] : x.Old[0];
                var my = y.Next.Count > 0 ? y.Next[0] : y.Old[0];
                int lod = my.Lod.CompareTo(mx.Lod);
                if (lod != 0)
                    return lod;
                int order = priority?.Invoke(mx, my) ?? 0;
                return order != 0 ? order : mx.LeafStart.CompareTo(my.LeafStart);
            });
            return plan;
        }

        static int Find(int[] parents, int element)
        {
            while (parents[element] != element)
            {
                parents[element] = parents[parents[element]];
                element = parents[element];
            }
            return element;
        }
    }
}
