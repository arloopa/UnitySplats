// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    internal sealed class StreamReadFacingPriorityTests
    {
        static readonly Bounds s_nearer = new(new Vector3(0f, 0f, -5f), Vector3.one * 2f);
        static readonly Bounds s_farther = new(new Vector3(0f, 0f, 6f), Vector3.one * 2f);

        static LodView View(Vector3 forward) =>
            new(Vector3.zero, forward, LodProjection.Perspective, 45f, 1f, false, 1f, 1f, true);

        static StreamReadIntent Intent(PageKey key, Bounds bounds, LodView view, int tier, int lod, int leaf) =>
            new(key, tier, lod, LocalStreamSession.ReadPriorityDistanceSquared(bounds, view), leaf);

        static StreamReadUnit Raw(PageKey key) => StreamReadUnit.Raw((int)key.FileIndex);

        static StreamReadIntent Ranked(uint file, float squared, int tier = 0, int lod = 3, uint page = 0) =>
            new(new PageKey(file, page), tier, lod, squared, (int)file);

        [TestCase(49f, 64f, true)]
        [TestCase(49f, 6400f, false)]
        [TestCase(10000f, 13225f, true)]
        [TestCase(10000f, 13226f, false)]
        [TestCase(0f, 0f, true)]
        [TestCase(0f, 0.0001f, false)]
        [TestCase(float.PositiveInfinity, float.PositiveInfinity, false)]
        [TestCase(float.NaN, float.NaN, false)]
        public void RawPreferenceUsesWeightedSquaredDistance(float winner, float candidate, bool prefer)
        {
            var preference = new StreamReadPreference(StreamReadUnit.Raw(1), 0, false, 1, true);
            var keys = StreamShardWave.SelectUnit(new List<StreamReadIntent> { Ranked(0, winner), Ranked(1, candidate) },
                1, _ => true, Raw, false, null, preference, out var reason, out var original, out _, out _);
            Assert.That(original.Key.FileIndex, Is.Zero);
            Assert.That(keys[0].FileIndex, Is.EqualTo(prefer ? 1 : 0));
            Assert.That(reason == StreamReadChoice.PreferRaw, Is.EqualTo(prefer));
        }

        [Test]
        public void RawPreferencePreservesFallbackAndNeverBorrowsAnUnclaimedPage()
        {
            var raw = StreamReadUnit.Raw(1);
            void Check(StreamReadPreference preference, StreamReadChoice expected, bool blocked = false,
                bool repair = false, int lod = 3)
            {
                var intents = new List<StreamReadIntent> { Ranked(0, 49), Ranked(1, 64, 0, lod) };
                var keys = StreamShardWave.SelectUnit(intents, 1, k => !blocked || k.FileIndex == 0, Raw,
                    repair, null, preference, out var reason, out _, out _, out bool more);
                Assert.That(reason, Is.EqualTo(expected));
                Assert.That(keys[0].FileIndex, Is.Zero);
                Assert.That(more, Is.False);
            }
            var active = new StreamReadPreference(raw, 0, false, 1, true);
            Check(default, StreamReadChoice.Original);
            Check(new StreamReadPreference(new StreamReadUnit(StreamReadKind.BakedBlock, 1), 0, false, 1, true),
                StreamReadChoice.Original);
            Check(new StreamReadPreference(raw, 0, false, 1, false), StreamReadChoice.Opportunity);
            Check(new StreamReadPreference(raw, 2, false, 1, true), StreamReadChoice.Limit);
            Check(new StreamReadPreference(raw, 0, true, 1, true), StreamReadChoice.Changed);
            Check(new StreamReadPreference(raw, 0, false, 1, true, 42), StreamReadChoice.Changed);
            Check(new StreamReadPreference(raw, 0, false, 0, true), StreamReadChoice.Capacity);
            Check(active, StreamReadChoice.Missing, blocked: true);
            Check(active, StreamReadChoice.Repair, repair: true);
            Check(active, StreamReadChoice.Missing, lod: 2);
        }

        [Test]
        public void DetailPreferenceCannotDisplaceOldestOrAdvanceTicketsDuringSelection()
        {
            var fair = new StreamReadFairness<PageKey>();
            var preference = new StreamReadPreference(StreamReadUnit.Raw(1), 1, false, 1, true);
            var asks = new List<StreamReadIntent>
            {
                Ranked(2, 900, 1), Ranked(0, 49, 1), Ranked(1, 64, 1, 0), Ranked(1, 64, 1, 0, 1)
            };
            for (int i = 0; i < 4; ++i)
            {
                var keys = StreamShardWave.SelectUnit(asks, 1, _ => true, Raw, true, fair, preference,
                    out var reason, out _, out bool detail, out bool more);
                Assert.That(detail, Is.True);
                Assert.That(fair.Ticket(new PageKey(2, 0)), Is.EqualTo(1));
                Assert.That(fair.OldestFirst, Is.EqualTo(i == 3));
                Assert.That(reason, Is.EqualTo(i == 3 ? StreamReadChoice.Fair : StreamReadChoice.PreferRaw));
                Assert.That(keys[0].FileIndex, Is.EqualTo(i == 3 ? 2 : 1));
                Assert.That(more, Is.EqualTo(i != 3));
                fair.RecordSuccess();
            }
        }

        [Test]
        public void CapacityUsesDistinctBatchSizeAndRestoresOriginalContinuationOnFallback()
        {
            var asks = new List<StreamReadIntent>
            {
                Ranked(0, 49), Ranked(1, 64), Ranked(1, 64), Ranked(1, 65, page: 1), Ranked(1, 81, page: 2)
            };
            foreach (int slots in new[] { 1, 2 })
            {
                var preference = new StreamReadPreference(StreamReadUnit.Raw(1), 0, false, slots, true);
                var keys = StreamShardWave.SelectUnit(asks, 2, _ => true, Raw, false, null, preference,
                    out var choice, out _, out _, out bool more);
                Assert.That(keys.Length, Is.EqualTo(slots));
                Assert.That(choice, Is.EqualTo(slots == 1 ? StreamReadChoice.Capacity : StreamReadChoice.PreferRaw));
                Assert.That(keys[0].FileIndex, Is.EqualTo(slots - 1));
                Assert.That(more, Is.EqualTo(slots == 2));
            }
        }

        [Test]
        public void RawPreferenceMakesProgressAcrossFourInterleavedUnits()
        {
            var asks = new List<StreamReadIntent>();
            for (uint page = 0; page < 4; ++page)
                for (uint file = 0; file < 4; ++file)
                    asks.Add(Ranked(file, 100 + 4 * page + file, page: page));
            StreamReadUnit? input = null;
            int deviations = 0, opens = 0;
            var seen = new HashSet<PageKey>();
            while (asks.Count > 0)
            {
                var preference = new StreamReadPreference(input, deviations, false, 1, true);
                var keys = StreamShardWave.SelectUnit(asks, 1, _ => true, Raw, false, null, preference,
                    out var reason, out _, out _, out bool more);
                var key = keys[0];
                Assert.That(seen.Add(key), Is.True);
                if (!Raw(key).Equals(input)) ++opens;
                deviations = reason == StreamReadChoice.PreferRaw ? deviations + 1 : 0;
                Assert.That(deviations, Is.LessThanOrEqualTo(2));
                input = more ? Raw(key) : (StreamReadUnit?)null;
                asks.RemoveAll(item => item.Key.Equals(key));
            }
            Assert.That(seen.Count, Is.EqualTo(16));
            Assert.That(opens, Is.LessThan(seen.Count));
        }

        [Test]
        public void EvictionHistoryIsBoundedAndOnlyChargesTheFirstReread()
        {
            var diagnostics = new LocalStreamDiagnostics();
            for (uint i = 0; i < 65; ++i) diagnostics.RememberEviction(new PageKey(i, 0));
            var requests = new[] { new PageKey(0, 0), new PageKey(64, 0) };
            for (int i = 0; i < 2; ++i)
                diagnostics.RecordDispatch(StreamReadChoice.Original, requests, default, 0, 0, 0, 0, default);
            Assert.That(diagnostics.EvictionOverwrites, Is.EqualTo(1));
            Assert.That(diagnostics.RecentRereads, Is.EqualTo(1));
        }

        [Test, Category("LodSched_T6")]
        public void ContinuationRequiresAnotherDistinctRunnablePageOfWinningUnit()
        {
            var first = new PageKey(0, 0);
            var next = new PageKey(0, 2);
            var asks = new List<StreamReadIntent>
            {
                new(first, 0, 3, 0, 0), new(first, 0, 3, 0, 1),
                new(new PageKey(1, 0), 0, 3, 1, 2), new(next, 0, 3, 2, 3)
            };
            foreach (bool allow in new[] { false, true })
            {
                var keys = StreamShardWave.Select(asks, 1, k => allow || !k.Equals(next), Raw,
                    false, null, out _, out bool more);
                CollectionAssert.AreEqual(new[] { first }, keys);
                Assert.That(more, Is.EqualTo(allow));
            }
        }

        [Test, Category("LodSched_T6")]
        public void PureYawReordersTheNextDetailWaveAcrossLods()
        {
            var nearer = new PageKey(0u, 0u);
            var farther = new PageKey(1u, 0u);
            var siblingPage = new PageKey(1u, 1u);
            var forward = View(Vector3.forward);
            var backward = View(Vector3.back);

            // Nearest source is four units away behind the first view. Weighting by 1.5 puts the
            // five-unit front source first. Turning reverses that order even when it means taking LOD0.
            Assert.That(LocalStreamSession.ReadPriorityDistanceSquared(s_nearer, forward), Is.EqualTo(36f));
            Assert.That(LocalStreamSession.ReadPriorityDistanceSquared(s_farther, forward), Is.EqualTo(25f));
            PageKey[] Plan(LodView view) => StreamShardWave.Select(new List<StreamReadIntent>
            {
                Intent(nearer, s_nearer, view, 1, 0, 0),
                Intent(farther, s_farther, view, 1, 2, 1),
                Intent(siblingPage, s_farther, view, 1, 2, 1)
            }, 2, static _ => true, Raw, true, null, out _);

            CollectionAssert.AreEqual(new[] { farther, siblingPage }, Plan(forward));
            CollectionAssert.AreEqual(new[] { nearer }, Plan(backward));
            CollectionAssert.AreEqual(new[] { farther, siblingPage }, Plan(forward));
        }

        [Test, Category("LodSched_T6")]
        public void CoverageKeepsCoarsePriorityEvenOnAnOldestDetailTurn()
        {
            var coverage = new PageKey(0u, 0u);
            var coarse = new PageKey(1u, 0u);
            var detail = new PageKey(2u, 0u);
            var fairness = new StreamReadFairness<PageKey>();
            while (!fairness.OldestFirst)
                fairness.RecordSuccess();
            var asks = new List<StreamReadIntent> { new(coverage, 0, 1, 0, 0),
                new(coarse, 0, 3, 200, 1), new(detail, 1, 0, 0, 2) };

            var beforeGate = StreamShardWave.Select(asks, 1, static _ => true, Raw, false, fairness, out bool detailWave);
            Assert.That(detailWave, Is.False);
            CollectionAssert.AreEqual(new[] { coarse }, beforeGate);
            var repair = StreamShardWave.Select(asks, 1, static _ => true, Raw, true, fairness, out detailWave);
            Assert.That(detailWave, Is.False);
            Assert.That(fairness.OldestFirst, Is.True, "Coverage does not spend the detail opportunity.");
            CollectionAssert.AreEqual(new[] { coarse }, repair);
        }

        [Test, Category("LodSched_T6")]
        public void CameraInsideBoundsAndDistanceTiesStayStable()
        {
            var near = new PageKey(0u, 0u);
            var far = new PageKey(1u, 0u);
            var forward = View(Vector3.forward);

            // An enclosing AABB is genuinely zero distance. A logarithm floor from TARGET
            // must not deprioritize the region containing the camera.
            var enclosing = new Bounds(Vector3.zero, Vector3.one * 100f);
            Assert.That(LocalStreamSession.ReadPriorityDistanceSquared(enclosing, forward), Is.Zero);
            Assert.That(LocalStreamSession.ReadPriorityDistanceSquared(s_nearer, View(Vector3.zero)), Is.EqualTo(16f));

            var finer = Intent(near, enclosing, forward, 1, 0, 0);
            var coarser = Intent(far, enclosing, forward, 1, 1, 1);
            Assert.That(StreamShardWave.Compare(coarser, finer, true), Is.LessThan(0));
            var sameLodLaterLeaf = Intent(far, enclosing, forward, 1, 0, 1);
            Assert.That(StreamShardWave.Compare(finer, sameLodLaterLeaf, true), Is.LessThan(0));
        }

        [Test, Category("LodSched_T6")]
        public void FourthDetailWaveServesOldestRunnableAcrossCameraChanges()
        {
            var blocked = new PageKey(0, 0);
            var waiting = new PageKey(1, 7);
            var sameFile = new PageKey(1, 1);
            var stale = new PageKey(2, 0);
            var fairness = new StreamReadFairness<PageKey>();
            long waitingTicket = 0, retiredTicket = 0;

            for (uint turn = 0; turn < 5; ++turn)
            {
                var toward = View(turn % 2 == 0 ? Vector3.forward : Vector3.back);
                var newNear = new PageKey(10 + turn, 0);
                var asks = new List<StreamReadIntent> { new(blocked, 1, 0, 1, 0) };
                if (turn != 4)
                {
                    asks.Add(new(waiting, 1, 2, 110, 1));
                    asks.Add(new(sameFile, 1, 2, 100, 2));
                }
                if (turn == 0 || turn == 4)
                    asks.Add(new(stale, 1, 2, 200, 3));
                asks.Add(Intent(newNear, s_farther, toward, 1, 0, 4));

                // A permanently gated earlier key cannot claim the fair turn, even though its
                // age and distance outrank the work that can actually run.
                var keys = StreamShardWave.Select(asks, 2, k => !k.Equals(blocked), Raw, true, fairness, out bool detail);
                Assert.That(detail, Is.True);
                if (turn == 0)
                {
                    waitingTicket = fairness.Ticket(waiting);
                    retiredTicket = fairness.Ticket(stale);
                }
                if (turn < 4)
                    Assert.That(fairness.Ticket(waiting), Is.EqualTo(waitingTicket));
                else
                    Assert.That(fairness.Ticket(stale), Is.GreaterThan(retiredTicket), "Obsolete requests lose their ticket.");

                CollectionAssert.AreEqual(turn == 3 ? new[] { waiting, sameFile } : new[] { newNear }, keys);
                foreach (var key in keys)
                    fairness.Forget(key);
                fairness.RecordSuccess();
            }
        }

        static StreamCoverageTransaction Group(int leaf)
        {
            var group = new StreamCoverageTransaction();
            group.Old.Add(new StreamCutMember(leaf * 2, 3, leaf, 1, leaf + 100, 0, 1));
            group.Next.Add(new StreamCutMember(leaf * 2 + 1, 0, leaf, 1, leaf, 0, 2));
            return group;
        }

        [Test, Category("LodSched_T6")]
        public void AdmissionKeepsOldestRunnableGroupAcrossReplansAndWithinOnePass()
        {
            var order = new StreamReadAdmissionOrder();
            void Offer(int leaf, int lod, float distance, bool compound = false) =>
                order.Add(Group(leaf), new StreamReadIntent(new PageKey((uint)leaf, 0), 1, lod, distance, leaf), compound);

            for (int pose = 0; pose < 3; ++pose)
            {
                order.Begin(true);
                Offer(0, 3, 600); // Oldest, but assume every quote is denied.
                Offer(1, 2, 500); // Still runnable after each new camera's closer group.
                Offer(pose + 10, 0, pose % 2 == 0 ? 0 : 2);
                Offer(100, 0, 0, compound: true);
                order.End();

                Assert.That(order.TryNext(out var nearest), Is.True);
                Assert.That(nearest.Next[0].LeafStart, Is.EqualTo(pose + 10));
                order.RecordAdmission(nearest);
                if (pose != 2)
                    continue;

                // Fairness must switch between successful admissions, not only between frames.
                // Camera replans created different objects, but preserved these exact endpoints.
                Assert.That(order.OldestFirst, Is.True);
                Assert.That(order.TryNext(out var denied), Is.True);
                Assert.That(denied.Next[0].LeafStart, Is.Zero);
                Assert.That(order.OldestFirst, Is.True, "A denied quote cannot consume a turn.");
                Assert.That(order.TryNext(out var oldestRunnable), Is.True);
                Assert.That(oldestRunnable.Next[0].LeafStart, Is.EqualTo(1));
                order.RecordAdmission(oldestRunnable);
                Assert.That(order.OldestFirst, Is.False);
                Assert.That(order.TryNext(out var compound), Is.True);
                Assert.That(compound.Next[0].LeafStart, Is.EqualTo(100));
                Assert.That(order.TryNext(out _), Is.False);
            }
        }
    }
}
