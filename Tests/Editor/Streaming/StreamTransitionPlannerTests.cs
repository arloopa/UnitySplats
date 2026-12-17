// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;

namespace Gsplat.Tests
{
    public sealed class StreamTransitionPlannerTests
    {
        static StreamCutMember Member(int id, int lod, int leaf, int leaves, int file, int offset, int count)
            => new(id, lod, leaf, leaves, file, offset, count);

        static int[] Required(int count) => Enumerable.Range(0, count + 1).ToArray();

        static readonly StreamCutMember Parent = Member(0, 1, 0, 2, 0, 0, 2);
        static readonly StreamCutMember Left = Member(1, 0, 0, 1, 1, 0, 2);
        static readonly StreamCutMember Right = Member(2, 0, 1, 1, 2, 0, 2);

        static HashSet<PageKey> Keys(IEnumerable<StreamCutMember> members, int pageSize) =>
            new(members.SelectMany(m => StreamPageSpan.Split(m, pageSize)).Select(s => s.Key));

        static List<StreamCutMember> Ready(IReadOnlyList<StreamCutMember> old, IReadOnlyList<StreamCutMember> desired,
            int[] required, Predicate<StreamCutMember> uploaded, StreamCatalog catalog = null, bool fallback = false) =>
            StreamTransitionPlanner.BuildReadyCut(catalog, old, desired, required, uploaded, _ => true, fallback);


        [Test]
        public void ReadyCut_LargeCutAllocationRegression()
        {
            const int leaves = 1200, upgrades = 16, pageSize = 4096;
            var committed = new StreamCutMember[leaves];
            var desired = new StreamCutMember[leaves];
            for (int i = 0; i < leaves; ++i)
            {
                committed[i] = Member(i, 3, i, 1, 0, i * pageSize, pageSize);
                desired[i] = i < upgrades ? Member(leaves + i, 0, i, 1, 1, i * 2 * pageSize, 2 * pageSize) : committed[i];
            }

            var required = Required(leaves);
            var claims = new StreamTransitionClaims();
            var cold = Array.Empty<PageKey>();
            var workspace = new StreamTransitionPlanner.ReadyCutWorkspace();
            bool Fits(IReadOnlyList<StreamCutMember> cut)
            {
                var keys = workspace.FitKeys;
                keys.Clear();
                foreach (var member in cut)
                    foreach (var span in StreamPageSpan.Split(member, pageSize))
                        keys.Add(span.Key);
                return keys.Count <= leaves + upgrades;
            }

            Predicate<IReadOnlyList<StreamCutMember>> borrow = cut =>
                StreamTransitionPlanner.CanBorrowReady(cut, pageSize, 0, cold, claims, static _ => true, workspace);
            var plan = StreamCoverage.Plan(committed, desired);
            List<StreamCutMember> Plan(Predicate<StreamCutMember> ready) =>
                StreamTransitionPlanner.BuildReadyCut(null, committed, desired, required, ready, Fits, false, borrow,
                    workspace, plan);
            Predicate<StreamCutMember> allReady = static _ => true;
            Assert.That(Plan(allReady), Is.EqualTo(desired));
            GC.Collect();
            int collections = GC.CollectionCount(0);
            long before = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = Plan(allReady);
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            long allocated = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() - before;
            int collected = GC.CollectionCount(0) - collections;
            Assert.That(result, Is.EqualTo(desired));
            TestContext.WriteLine($"[ReadyCut allocation] {allocated} bytes of managed heap growth, {collected} collections; {elapsed * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F3} ms, {leaves} members, {upgrades} ready swaps.");

            var partial = Plan(member => member.Node != leaves);
            Assert.That(partial[0], Is.EqualTo(committed[0]), "The unavailable replacement must retain coarse coverage.");
            Assert.That(partial[1], Is.EqualTo(desired[1]), "An independent ready replacement may still publish.");
            Assert.That(result, Is.EqualTo(desired), "Reusing planning scratch must not mutate a previously returned cut.");
        }

        [Test]
        public void ReusedPlan_ShrinkingCutsDoNotRetainEndpointsOrRewriteClaims()
        {
            var workspace = new StreamCoverage.PlanWorkspace();
            var scratch = new StreamCutMember[8];
            var claims = new StreamTransitionClaims();
            var plan = StreamCoverage.Plan(new[] { Parent }, new[] { Left, Right }, workspace: workspace, sourceOrder: scratch);
            var original = plan.Single();
            claims.Admit(original, 4);
            var keys = Keys(original.Next, 4);
            plan = StreamCoverage.Plan(new[] { Left }, new[] { Left }, workspace: workspace, sourceOrder: scratch);
            Assert.That(plan, Is.Empty);
            Assert.That(scratch[0], Is.EqualTo(Left));
            Assert.That(original.Next, Is.EqualTo(new[] { Left, Right }));
            Assert.That(claims.HeldKeys, Is.EquivalentTo(keys));
            claims.RetainOnly(plan);
            Assert.That(claims.HeldKeys, Is.Empty);
        }

        [Test]
        public void Replan_ReusesOnlyUnchangedComponentsWithoutRewritingPriorEndpoints()
        {
            var workspace = new StreamCoverage.PlanWorkspace();
            var a = new[] { Left, Right };
            var plan = StreamCoverage.Plan(Array.Empty<StreamCutMember>(), a, workspace: workspace);
            var left = plan.Single(g => g.Next[0].Node == Left.Node);
            var right = plan.Single(g => g.Next[0].Node == Right.Node);
            plan = StreamCoverage.Plan(new[] { Left }, a, workspace: workspace);
            Assert.That(plan.Single(), Is.SameAs(right));
            var moved = Member(Right.Node, Right.Lod, 1, 1, Right.File, 100, 2);
            plan = StreamCoverage.Plan(new[] { Left }, new[] { Left, moved }, workspace: workspace);
            Assert.That(plan.Single(), Is.Not.SameAs(right));
            Assert.That(plan.Single().Next[0], Is.EqualTo(moved));
            plan = StreamCoverage.Plan(new[] { Parent }, a, workspace: workspace);
            Assert.That(plan.Single().Next, Is.EqualTo(a));
            Assert.That(left.Next.Single(), Is.EqualTo(Left));
            Assert.That(right.Next.Single(), Is.EqualTo(Right));
        }

        [Test]
        public void Replan_OneNewlyCoveredLeafKeepsAllOtherPendingTransactions()
        {
            const int count = 800;
            var desired = Enumerable.Range(0, count).Select(i => Member(i, 1, i, 1, 0, i * 4096, 4096)).ToArray();
            var workspace = new StreamCoverage.PlanWorkspace();
            var prior = StreamCoverage.Plan(Array.Empty<StreamCutMember>(), desired, workspace: workspace).ToArray();
            var next = StreamCoverage.Plan(new[] { desired[0] }, desired, workspace: workspace);
            Assert.That(next.Count, Is.EqualTo(count - 1));
            for (int i = 0; i < next.Count; ++i)
                Assert.That(next[i], Is.SameAs(prior[i + 1]));
        }

        [Test]
        public void WholeCutCoverage_MatchesGroupProofAcrossSplitsMergesAndGaps()
        {
            var cuts = new[] { Array.Empty<StreamCutMember>(), new[] { Parent }, new[] { Left },
                new[] { Right }, new[] { Left, Right } };
            foreach (var old in cuts)
            foreach (var next in cuts)
            foreach (var prefix in new[] { Required(2), new[] { 0, 0, 1 }, new[] { 0, 1, 1 } })
            {
                bool expected = StreamCoverage.Plan(old, next).All(group => group.PreservesCoverage(prefix));
                Assert.That(StreamCoverageTransaction.PreservesCoverage(old, next, prefix), Is.EqualTo(expected));
            }
        }

        [Test, Category("LodSched_T4")]
        public void T4_Coverage_AtomicParentChildrenBothDirections()
        {
            var required = Required(2);
            var old = new[] { Parent };
            var fine = new[] { Left, Right };
            var firstPage = new HashSet<PageKey> { new PageKey(0, 0) };
            bool FullyUploaded(StreamCutMember m) => StreamPageSpan.Split(m, 1).All(s => firstPage.Contains(s.Key));
            Assert.That(Ready(Array.Empty<StreamCutMember>(), old, required, FullyUploaded), Is.Null,
                "One uploaded page cannot publish half a multi-page aggregate, even on a cold baseline.");
            firstPage.Add(new PageKey(0, 1));
            Assert.That(Ready(Array.Empty<StreamCutMember>(), old, required, FullyUploaded), Is.EqualTo(old));
            var uploads = Keys(new[] { Parent, Left }, 4);
            bool Uploaded(StreamCutMember m) => StreamPageSpan.Split(m, 4).All(s => uploads.Contains(s.Key));

            Assert.That(Ready(old, fine, required, Uploaded), Is.Null, "One child cannot occlude half the parent.");
            Assert.That(Ready(old, new[] { Left }, required, _ => true), Is.Null, "Omitted leaf still counts.");
            Assert.That(Ready(old, Array.Empty<StreamCutMember>(), required, _ => true), Is.Null);
            uploads.Add(new PageKey(2, 0));
            var candidate = Ready(old, fine, required, Uploaded);
            Assert.That(candidate, Is.EqualTo(fine));
            Assert.That(old, Is.EqualTo(new[] { Parent }), "Uploading and planning did not publish or retire the parent.");
            Assert.That(StreamCoverage.IsDisjoint(candidate), Is.True);

            // Simulate publication by changing the committed input only after the complete order is available.
            // On a later downgrade the cold parent must be reloaded, never fabricated from one old child.
            uploads.Remove(new PageKey(0, 0));
            Assert.That(Ready(candidate, old, required, Uploaded), Is.Null);
            uploads.Add(new PageKey(0, 0));
            var down = Ready(candidate, old, required, Uploaded);
            Assert.That(down, Is.EqualTo(old));
            Assert.That(candidate, Is.EqualTo(fine));

            var aliasesLeft = Member(3, 0, 1, 1, Left.File, Left.Offset + 1, 2);
            Assert.That(StreamCoverage.IsDisjoint(new[] { Left, aliasesLeft }), Is.False,
                "Disjoint leaves do not license drawing an overlapping same-file source interval twice.");
        }

        [Test, Category("LodSched_T4")]
        public void T4_Coverage_ReadyFallbackAndIndependentPublish()
        {
            var oldC = Member(3, 1, 2, 1, 3, 0, 1);
            var fineC = Member(4, 0, 2, 1, 4, 0, 2);
            var old = new[] { Parent, oldC };
            var wanted = new[] { Left, Right, fineC };
            var independent = Ready(old, wanted, Required(3), m => m.Node != Right.Node);
            Assert.That(independent, Is.EqualTo(new[] { Parent, fineC }));
            Assert.That(old, Is.EqualTo(new[] { Parent, oldC }));
            Assert.That(Ready(old, wanted, Required(3), m => m.Node != Right.Node && m.Node != Parent.Node),
                Is.Null, "No new candidate may inherit a missing physical mapping from a supposedly committed member.");

            // The leaves' coarse ranges are contiguous, but their fine ranges are in distinct files:
            // parsing must really produce one drawable parent and two independently addressable children.
            var catalog = StreamCatalog.Parse("{\"lodLevels\":2,\"filenames\":[\"c/meta.json\",\"a/meta.json\",\"b/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[2,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"1\":{\"file\":0,\"offset\":0,\"count\":1},\"0\":{\"file\":1,\"count\":2}}}," +
                "{\"bound\":{\"min\":[1,0,0],\"max\":[2,1,1]},\"lods\":{\"1\":{\"file\":0,\"offset\":1,\"count\":1},\"0\":{\"file\":2,\"count\":2}}}]}}");
            var coarseNode = catalog.Nodes.Single(n => n.Level == 1);
            var coarse = new[] { PlayCanvasLodSelector.Member(coarseNode) };
            var children = coarseNode.Children.Select(i => PlayCanvasLodSelector.Member(catalog.Nodes[i])).ToArray();
            Assert.That(children, Has.Length.EqualTo(2));
            var empty = Array.Empty<StreamCutMember>();
            var required = Required(2);

            Assert.That(Ready(empty, coarse, required, m => m.Lod == 0, catalog, true), Is.EqualTo(children));
            Assert.That(Ready(empty, children, required, m => m.Lod == 1, catalog, true), Is.EqualTo(coarse));
            Assert.That(Ready(empty, coarse, required, m => m.Lod == 0, catalog, false), Is.Null,
                "A cold session may not use ready fine data to open the coarse gate.");
            Assert.That(Ready(coarse, children, required, m => m.Node != children[1].Node, catalog, true), Is.Null,
                "Keep legal committed coverage; a lone ready child cannot punch through it.");

            var half = Ready(empty, coarse, required, m => m.Node == children[0].Node, catalog, true);
            Assert.That(half, Is.EqualTo(new[] { children[0] }), "Empty baseline can grow an independent region.");
            Assert.That(Ready(half, children, required, m => m.Lod == 1 || m.Node == children[0].Node,
                catalog, true), Is.EqualTo(coarse), "A ready ancestor can safely fill the other required leaf.");
        }

        [Test, Category("LodSched_T5")]
        public void T5_Handoff_TransientVsHardAndNoRetry()
        {
            const int pageSize = 8;
            var old = new[] { Member(0, 1, 0, 1, 0, 0, 16) };
            var shared = new[] { Member(1, 0, 0, 1, 0, 8, 16) };
            var disjoint = new[] { Member(2, 0, 0, 1, 0, 16, 16) };
            var a = StreamCoverage.Plan(old, shared).Single();
            var b = StreamCoverage.Plan(old, disjoint).Single();
            var claims = new StreamTransitionClaims();
            var required = Required(1);
            var materialized = Keys(old, pageSize);
            StreamHandoffQuote Quote(StreamCoverageTransaction g, int slots, int free, bool workspace = true) =>
                StreamTransitionPlanner.Quote(g, old, required, pageSize, 32, 2, slots, free,
                    Array.Empty<PageKey>(), claims, materialized.Contains, workspace);

            Assert.That(Quote(a, 3, 1).NewKeys, Is.EqualTo(new[] { new PageKey(0, 2) }));
            var hard = Quote(b, 3, 1);
            Assert.That(hard.Reason, Is.EqualTo(StreamHandoffBlock.HandoffHardLimit));
            Assert.That((hard.Required, hard.Available), Is.EqualTo((4L, 3L)));
            var wait = Quote(b, 4, 1);
            Assert.That(wait.Reason, Is.EqualTo(StreamHandoffBlock.WaitForSlots));
            Assert.That((wait.Required, wait.Available), Is.EqualTo((2L, 1L)));
            Assert.That(Quote(b, 4, 2, false).Reason, Is.EqualTo(StreamHandoffBlock.WaitForWorkspace));
            Assert.That(claims.HeldKeys, Is.Empty, "No quote holds or evicts even its first wave.");

            var gate = new StreamHandoffRetryGate();
            int quotes = 0, admissions = 0;
            long slotRevision = 0;
            void Tick(int freeSlots)
            {
                if (claims.Contains(b) || !gate.ShouldQuote(b, 7, slotRevision, claims.Epoch, 0))
                    return;
                ++quotes;
                var result = Quote(b, 4, freeSlots);
                gate.Record(b, result.Reason, 7, slotRevision, claims.Epoch, 0);
                if (result.Allowed)
                {
                    claims.Admit(b, pageSize);
                    ++admissions;
                }
            }

            for (int i = 0; i < 100; ++i)
                Tick(1);
            Assert.That((quotes, admissions), Is.EqualTo((1, 0)));
            ++slotRevision; // The old graph returned its slot; a stationary camera must still wake.
            for (int i = 0; i < 100; ++i)
                Tick(2);
            Assert.That((quotes, admissions), Is.EqualTo((2, 1)));
            Assert.That(old[0].Node, Is.EqualTo(0));

            gate.Record(b, hard.Reason, 7, slotRevision, claims.Epoch, 0);
            Assert.That(gate.ShouldQuote(b, 7, slotRevision + 100, claims.Epoch + 100, 100), Is.False);
            Assert.That(gate.ShouldQuote(b, 8, slotRevision, claims.Epoch, 0), Is.True);
        }

        [Test, Category("LodSched_T5")]
        public void T5_Handoff_SharedHoldsAndCombinedCost()
        {
            const int pageSize = 4;
            var first = Member(0, 0, 0, 1, 0, 0, 2);
            var second = Member(1, 0, 1, 1, 0, 3, 2);
            var empty = Array.Empty<StreamCutMember>();
            var desired = new[] { first, second };
            var groups = StreamCoverage.Plan(empty, desired);
            Assert.That(groups, Has.Count.EqualTo(2), "Physical sharing is not a coverage edge.");
            var claims = new StreamTransitionClaims();
            var inSlot = new HashSet<PageKey>();
            var shared = new PageKey(0, 0);
            var nextKey = new PageKey(0, 1);
            StreamHandoffQuote Quote(StreamCoverageTransaction g, int free, IEnumerable<PageKey> victims = null) =>
                StreamTransitionPlanner.Quote(g, empty, Required(2), pageSize, 4, 2, 2, free, victims,
                    claims, inSlot.Contains, true);

            Assert.That(Quote(groups[0], 2).Allowed, Is.True);
            claims.Admit(groups[0], pageSize);
            Assert.That(Quote(groups[1], 2).NewKeys, Is.EqualTo(new[] { nextKey }));
            Assert.That(Quote(groups[1], 2).Available, Is.EqualTo(1), "An unmaterialized shared claim costs one slot.");
            inSlot.Add(shared);
            Assert.That(Quote(groups[1], 1, new[] { shared, shared }).Available, Is.EqualTo(1),
                "Already allocated by a worker: neither double-subtract its claim nor recycle the same key.");
            Assert.That(Quote(groups[1], 0, new[] { shared }).Reason, Is.EqualTo(StreamHandoffBlock.WaitForSlots));
            var cold = new PageKey(9, 0);
            inSlot.Add(cold);
            Assert.That(Quote(groups[1], 0, new[] { cold, cold }).Available, Is.EqualTo(1));
            Assert.That(Quote(groups[1], 0, new[] { cold }).Allowed, Is.True);
            claims.Admit(groups[1], pageSize);
            claims.Admit(groups[1], pageSize);
            Assert.That(claims.OwnerCount(shared), Is.EqualTo(2));
            var replanned = StreamCoverage.Plan(empty, desired);
            claims.RetainOnly(replanned);
            Assert.That(claims.Contains(replanned[1]), Is.True);
            claims.RetainOnly(new[] { replanned[1] });
            Assert.That(claims.OwnerCount(shared), Is.EqualTo(1));
            claims.Release(replanned[1]);
            Assert.That(claims.HeldKeys, Is.Empty);

            // Both resident keys are cold. The first accepted future wave needs one of their slots.
            // A subsequent zero-read candidate that pins *both* would silently steal its reservation.
            var future = Member(8, 0, 0, 1, 9, 0, 1);
            var bothCold = Member(9, 0, 1, 1, 0, 0, 8);
            var oneCold = Member(10, 0, 1, 1, 0, 0, 1);
            var futureGroup = StreamCoverage.Plan(empty, new[] { future }).Single();
            var coldGroup = StreamCoverage.Plan(empty, new[] { bothCold }).Single();
            inSlot.Clear();
            inSlot.Add(shared);
            inSlot.Add(nextKey);
            Assert.That(StreamTransitionPlanner.Quote(futureGroup, empty, Required(2), pageSize, 16, 2, 2, 0,
                inSlot, claims, inSlot.Contains, true).Allowed, Is.True);
            claims.Admit(futureGroup, pageSize);
            var noReads = StreamTransitionPlanner.Quote(coldGroup, empty, Required(2), pageSize, 16, 2, 2, 0,
                inSlot, claims, inSlot.Contains, true);
            Assert.That(noReads.Reason, Is.EqualTo(StreamHandoffBlock.WaitForSlots));
            bool CanBorrow(IReadOnlyList<StreamCutMember> cut) =>
                StreamTransitionPlanner.CanBorrowReady(cut, pageSize, 0, inSlot, claims, inSlot.Contains);
            Assert.That(CanBorrow(new[] { bothCold }), Is.False);
            Assert.That(CanBorrow(new[] { oneCold }), Is.True);
            Assert.That(StreamTransitionPlanner.BuildReadyCut(null, empty, new[] { bothCold }, Required(2),
                _ => true, _ => true, false, CanBorrow), Is.Null);
            claims.Release(futureGroup);

            var limited = StreamTransitionPlanner.BuildReadyCut(null, empty, desired, Required(2), _ => true,
                cut => PlayCanvasLodSelector.GetCost(cut, pageSize).Points <= 2, false);
            Assert.That(limited, Is.EqualTo(new[] { first }), "Two individually legal groups can exceed C together.");

            var old = new[] { Member(2, 1, 0, 1, 0, 0, 1), Member(3, 1, 1, 1, 0, 2, 1) };
            var fine = new[] { Member(4, 0, 0, 1, 1, 0, 1), Member(5, 0, 1, 1, 1, 2, 1) };
            var replacements = StreamCoverage.Plan(old, fine);
            var oldKeys = Keys(old, pageSize);
            StreamHandoffQuote CoupledQuote(StreamCoverageTransaction g) => StreamTransitionPlanner.Quote(g,
                old, Required(2), pageSize, 2, 1, 2, 1, null, claims, oldKeys.Contains, true);
            Assert.That(replacements, Has.Count.EqualTo(2));
            Assert.That(replacements.All(g => CoupledQuote(g).Reason == StreamHandoffBlock.TerminalPages), Is.True);
            var coupled = StreamTransitionPlanner.Combine(replacements);
            Assert.That(CoupledQuote(coupled).NewKeys, Is.EqualTo(new[] { new PageKey(1, 0) }));
            var complete = StreamTransitionPlanner.BuildReadyCut(null, old, fine, Required(2), _ => true,
                cut => PlayCanvasLodSelector.GetCost(cut, pageSize).PageRefs.Count <= 1, false);
            Assert.That(complete, Is.EqualTo(fine), "Both leaves release their shared old key only in the combined order.");
        }

        [Test, Category("LodSched_T5")]
        public void T5_Handoff_SlotEpochRejectsLateSort()
        {
            var key = new PageKey(1, 2);
            var original = new StreamSlotStamp(3, 0, 26);
            var physical = new Dictionary<PageKey, StreamSlotStamp> { { key, original } };
            var proof = new StreamMappingProof(physical);
            StreamSlotStamp? Lookup(PageKey k) => physical.TryGetValue(k, out var stamp) ? stamp : (StreamSlotStamp?)null;

            Assert.That(proof.Matches(Lookup), Is.True);
            physical[key] = new StreamSlotStamp(3, 0, 27);
            Assert.That(proof.Matches(Lookup), Is.False, "Same logical key and same slot index, new physical generation.");
            physical[key] = new StreamSlotStamp(4, 0, 26);
            Assert.That(proof.Matches(Lookup), Is.False, "An old source cannot publish into a reopened session.");
            physical[key] = new StreamSlotStamp(3, 1, 26);
            Assert.That(proof.Matches(Lookup), Is.False);
            physical.Remove(key);
            Assert.That(proof.Matches(Lookup), Is.False);
        }
    }
}
