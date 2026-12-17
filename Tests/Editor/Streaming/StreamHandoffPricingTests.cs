// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;

namespace Gsplat.Tests
{
    public sealed class StreamHandoffPricingTests
    {
        static void SameQuote(StreamHandoffQuote expected, StreamHandoffQuote actual)
        {
            Assert.That((actual.Reason, actual.Required, actual.Available),
                Is.EqualTo((expected.Reason, expected.Required, expected.Available)));
            CollectionAssert.AreEqual(expected.NewKeys, actual.NewKeys);
        }

        static StreamCoverageTransaction Adding(params StreamCutMember[] members)
        {
            var group = new StreamCoverageTransaction();
            group.Next.AddRange(members);
            return group;
        }

        static int[] Required(int leaves) =>
            StreamCoverage.BuildRequiredPrefix(Enumerable.Repeat(true, leaves).ToArray());

        [Test]
        public void RepricingShrinksTheSearchRangeAndKeepsExistingPricesStable()
        {
            var many = Enumerable.Range(0, 128).Select(i =>
                new StreamCutMember(i, 0, i, 1, 0, i * 4, 4)).ToArray();
            var few = new[] { many[0] };
            var add = Adding(new StreamCutMember(1, 0, 1, 1, 0, 4, 4));
            var required = Required(128);
            var layout = new StreamHandoffPricing(many, 4);
            var scratch = new StreamCutMember[128];
            layout.Reset(few, scratch);
            Assert.That(layout.IsCommitted(new PageKey(0, 1)), Is.False);
            var price = layout.Prepare(add, required, 512, 128, 128);
            Assert.That(price.NextKeys, Is.EqualTo(new[] { new PageKey(0, 1) }));
            layout.Reset(many, scratch);
            Assert.That(layout.IsCommitted(new PageKey(0, 1)), Is.True);
            Assert.That(price.NextKeys, Is.EqualTo(new[] { new PageKey(0, 1) }));
        }

        [Test]
        public void AdjacentMembersSharingBothPagesStillNeedTheCoupledTerminalSwap()
        {
            const int pageSize = 4;
            var old = new[] { new StreamCutMember(0, 2, 0, 1, 0, 0, 2), new StreamCutMember(1, 2, 1, 1, 0, 2, 2) };
            var desired = new[] { new StreamCutMember(2, 0, 0, 1, 1, 0, 3), new StreamCutMember(3, 0, 1, 1, 1, 3, 1) };
            var layout = new StreamHandoffPricing(old, pageSize);
            int[] required = Required(2);
            var groups = StreamCoverage.Plan(old, desired);
            var compound = StreamTransitionPlanner.Combine(groups);
            var claims = new StreamTransitionClaims();
            var slots = new StreamHandoffSlotPricing();
            bool Materialized(PageKey key) => key.Equals(new PageKey(0, 0));

            foreach (var group in groups)
            {
                var isolated = layout.Prepare(group, required, 5, 1, 2);
                Assert.That(isolated.TerminalConflict, Is.True, "One leaf must not drop the other leaf's old page reference.");
                Assert.That(isolated.StaticBlock.Reason, Is.EqualTo(StreamHandoffBlock.TerminalPages));
            }

            var tooSmall = layout.Prepare(compound, required, 5, 1, 1);
            Assert.That(tooSmall.TerminalFits, Is.True, "K=1 describes only the published terminal cut.");
            Assert.That(tooSmall.StaticBlock.Reason, Is.EqualTo(StreamHandoffBlock.HandoffHardLimit));
            var whole = layout.Prepare(compound, required, 5, 1, 2);
            slots.Begin(1, claims, Materialized);
            var actual = slots.Quote(whole, true, true);
            var expected = StreamTransitionPlanner.Quote(compound, old, required, pageSize, 5, 1, 2, 1, null,
                claims, Materialized, true);
            SameQuote(expected, actual);
            CollectionAssert.AreEqual(new[] { new PageKey(1, 0) }, actual.NewKeys);
        }

        [Test]
        public void RepricingSlotsCannotUseAColdPageAlreadyPromisedOrPinned()
        {
            const int pageSize = 4;
            int[] required = Required(3);
            var old = Array.Empty<StreamCutMember>();
            var layout = new StreamHandoffPricing(old, pageSize);
            var claims = new StreamTransitionClaims();
            var slots = new StreamHandoffSlotPricing();
            var queued = Adding(new StreamCutMember(0, 0, 0, 1, 0, 0, 1));
            var pinsCold = Adding(new StreamCutMember(1, 0, 1, 1, 1, 0, 2));
            var shared = Adding(new StreamCutMember(2, 0, 2, 1, 1, 2, 2));
            var cold = new PageKey(1, 0);
            var victims = new[] { cold, cold };
            bool Materialized(PageKey key) => key.Equals(cold);
            claims.Admit(queued, pageSize);

            void OpenPass(int free)
            {
                slots.Begin(free, claims, Materialized);
                foreach (var victim in victims)
                    slots.AddCold(victim, layout);
            }

            StreamHandoffQuote Check(StreamCoverageTransaction group, int free, bool admit)
            {
                var price = layout.Prepare(group, required, 4, 2, 2);
                var actual = slots.Quote(price, true, true);
                SameQuote(StreamTransitionPlanner.Quote(group, old, required, pageSize, 4, 2, 2, free, victims,
                    claims, Materialized, true), actual);
                if (admit)
                {
                    Assert.That(actual.Allowed, Is.True);
                    claims.Admit(group, pageSize);
                    slots.RecordAdmission(price, actual.Required);
                }
                return actual;
            }

            OpenPass(0);
            var blocked = Check(pinsCold, 0, false);
            Assert.That((blocked.Reason, blocked.Required, blocked.Available),
                Is.EqualTo((StreamHandoffBlock.WaitForSlots, 1L, 0L)));
            OpenPass(1);
            Check(pinsCold, 1, true);
            var noExtraSlot = Check(shared, 1, true);
            Assert.That(noExtraSlot.NewKeys, Is.Empty, "A second owner of the same page must not spend another slot.");
        }

        [Test]
        public void DeltaPricingUsesActualRemovedMembersAndRejectsUnchangedSourceOverlap()
        {
            const int pageSize = 4;
            var old = new[] { new StreamCutMember(0, 2, 0, 1, 0, 0, 4), new StreamCutMember(1, 2, 1, 1, 0, 4, 4) };
            var layout = new StreamHandoffPricing(old, pageSize);
            var required = Required(2);
            // TryReplace resolves old identity, not the caller's optional description of its source range.
            var staleDescription = Adding(new StreamCutMember(2, 0, 0, 1, 2, 0, 4));
            staleDescription.Old.Add(new StreamCutMember(0, 2, 0, 1, 5, 8, 1));
            var overlap = Adding(new StreamCutMember(3, 0, 0, 1, 0, 4, 3));
            overlap.Old.Add(old[0]);
            var leafOverlap = Adding(new StreamCutMember(4, 0, 1, 1, 3, 0, 3));
            var missingOld = Adding(new StreamCutMember(5, 0, 0, 1, 3, 0, 3));
            missingOld.Old.Add(new StreamCutMember(6, 2, 0, 1, 0, 0, 4));

            var claims = new StreamTransitionClaims();
            var slots = new StreamHandoffSlotPricing();
            bool Materialized(PageKey key) => key.FileIndex == 0;
            slots.Begin(1, claims, Materialized);
            foreach (var group in new[] { staleDescription, overlap, leafOverlap, missingOld })
            {
                SameQuote(StreamTransitionPlanner.Quote(group, old, required, pageSize, 8, 2, 3, 1, null,
                    claims, Materialized, true), slots.Quote(layout.Prepare(group, required, 8, 2, 3), true, true));
            }
            Assert.That(layout.Prepare(staleDescription, required, 8, 2, 3).StaticBlock.Allowed, Is.True);
            Assert.That(layout.Prepare(overlap, required, 8, 2, 3).StaticBlock.Reason, Is.EqualTo(StreamHandoffBlock.Coverage));
        }

        [Test]
        public void GeneratedReplacementGroupsMatchFullQuoteAcrossSharedAdmissionPasses()
        {
            var random = new Random(2701);
            for (int trial = 0; trial < 72; ++trial)
            {
                int leaves = random.Next(3, 29);
                int[] required = Required(leaves);
                int pageSize = random.Next(3, 15);
                int[] offsets = new int[7];
                int id = 0;
                StreamCutMember[] GenerateCut()
                {
                    var cut = new List<StreamCutMember>();
                    for (int cursor = 0; cursor < leaves;)
                    {
                        int span = Math.Min(leaves - cursor, random.Next(1, 6));
                        int file = random.Next(offsets.Length), count = random.Next(1, pageSize * 3);
                        cut.Add(new StreamCutMember(id++, random.Next(0, 4), cursor, span, file, offsets[file], count));
                        offsets[file] += count + random.Next(0, 3);
                        cursor += span;
                    }
                    return cut.ToArray();
                }

                var committed = GenerateCut();
                var planned = StreamCoverage.Plan(committed, GenerateCut());
                var batch = StreamTransitionPlanner.Combine(planned);
                if (batch != null)
                    planned.Add(batch);
                var layout = new StreamHandoffPricing(committed, pageSize);
                var allBaseline = PlayCanvasLodSelector.GetCost(committed, pageSize);
                var materialized = new HashSet<PageKey>(allBaseline.PageRefs.Keys);
                var candidates = new List<PageKey>();
                foreach (var group in planned)
                    foreach (var key in PlayCanvasLodSelector.GetCost(group.Next, pageSize).PageRefs.Keys)
                    {
                        if (random.Next(2) == 0)
                            materialized.Add(key);
                        candidates.Add(key);
                    }
                var reclaimable = candidates.Where(_ => random.Next(4) == 0).ToList();
                // Raw fixture state can include in-flight materialized keys and duplicate candidate
                // cold entries; neither can create phantom capacity on a subsequent claim.
                reclaimable.AddRange(allBaseline.PageRefs.Keys.Take(2));
                reclaimable.Add(new PageKey(88, 0));
                materialized.Add(new PageKey(88, 0));
                var claims = new StreamTransitionClaims();
                if (trial % 2 == 0)
                    claims.Admit(Adding(new StreamCutMember(id++, 0, 0, 1, 87, 0, pageSize + 1)), pageSize);

                var slotQuote = new StreamHandoffSlotPricing();
                int pool = allBaseline.PageRefs.Count + random.Next(1, 15);
                int keyLimit = Math.Max(0, allBaseline.PageRefs.Count + random.Next(-2, 11));
                long pointLimit = Math.Max(0, allBaseline.Points + random.Next(-7, pageSize * 4));
                int free = random.Next(0, Math.Min(pool, 8) + 1);
                slotQuote.Begin(free, claims, materialized.Contains);
                foreach (var key in reclaimable)
                    slotQuote.AddCold(key, layout);

                foreach (var group in planned)
                {
                    var price = layout.Prepare(group, required, pointLimit, keyLimit, pool);
                    bool workspace = random.Next(10) != 0;
                    var quote = slotQuote.Quote(price, workspace, true);
                    SameQuote(StreamTransitionPlanner.Quote(group, committed, required, pageSize, pointLimit,
                        keyLimit, pool, free, reclaimable, claims, materialized.Contains, workspace), quote);
                    if (quote.Allowed)
                    {
                        claims.Admit(group, pageSize);
                        slotQuote.RecordAdmission(price, quote.Required);
                    }
                }
            }
        }
    }
}
