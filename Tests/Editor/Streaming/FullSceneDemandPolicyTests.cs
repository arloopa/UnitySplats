// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    // Replaces the obsolete visibility-window, soft-reserve and recent-detail policy assertions.
    // Cameras influence switch order, but never the denominator or the set of required coarse leaves.
    [Category("LodSched_T2")]
    internal sealed class FullSceneDemandPolicyTests
    {
        const string OppositeBranches = @"{
            ""lodLevels"":2,""filenames"":[""coarseA.sog"",""fineA.sog"",""coarseB.sog"",""fineB.sog""],
            ""tree"":{""bound"":{""min"":[-1,-1,-21],""max"":[1,1,21]},""children"":[
              {""bound"":{""min"":[-1,-1,-21],""max"":[1,1,-19]},""lods"":{
                ""0"":{""file"":1,""count"":3},""1"":{""file"":0,""count"":1}}},
              {""bound"":{""min"":[-1,-1,19],""max"":[1,1,21]},""lods"":{
                ""0"":{""file"":3,""count"":3},""1"":{""file"":2,""count"":1}}}
            ]}}";

        static LodView View(Vector3 forward, bool primary = true) =>
            new(Vector3.zero, forward, LodProjection.Perspective, 45, 1, false, 1, 1, primary);

        [Test]
        public void TurningOrAddingAViewCannotConvertAnIncompleteSnapshotIntoFullCoverage()
        {
            var catalog = StreamCatalog.Parse(OppositeBranches, SourceCoordinates.RUF);
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            var forward = View(Vector3.forward);
            var back = View(Vector3.back, false);
            foreach (var views in new[] { new[] { forward }, new[] { back }, new[] { forward, back } })
            {
                var demand = PlayCanvasLodSelector.SelectTarget(catalog, views, floor, 100, 10, 1);
                Assert.That(demand.FirstRejected.Value.Reason, Is.EqualTo(TargetRejectReason.TerminalPages));
                Assert.That(demand.Cost.PageRefs.Count, Is.EqualTo(2)); // Page 0 in two files is two physical pages.
                CollectionAssert.AreEqual(new[] { 0, 1 }, demand.DesiredMembers.Select(m => m.LeafStart).ToArray());
                Assert.That(floor.RequiredLeaves, Is.EqualTo(2));
                Assert.That(floor.IsFullyPublished(new[] { floor.Members[1] }), Is.False);
            }
        }

        [Test]
        public void FacingChangesRankButAnEarlierDetailedViewCannotBiasARepeatedSelection()
        {
            var catalog = StreamCatalog.Parse(OppositeBranches, SourceCoordinates.RUF);
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            int[] Details(Vector3 forward) => PlayCanvasLodSelector.SelectTarget(catalog, new[] { View(forward) },
                floor, 4, 4, 2).DesiredMembers.Select(m => m.Lod).ToArray();

            CollectionAssert.AreEqual(new[] { 1, 0 }, Details(Vector3.forward));
            CollectionAssert.AreEqual(new[] { 0, 1 }, Details(Vector3.back));
            CollectionAssert.AreEqual(new[] { 1, 0 }, Details(Vector3.forward));
        }

        [Test]
        public void LiveSelectionNeverOverwritesCurrentDemandDuringComparison()
        {
            var catalog = StreamCatalog.Parse(OppositeBranches, SourceCoordinates.RUF);
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            var workspace = new PlayCanvasLodSelector.TargetWorkspace();
            System.Collections.Generic.IReadOnlyList<StreamCutMember> current = floor.Members;
            foreach (int target in new[] { 4, 6, 1, 4 })
            foreach (var direction in new[] { Vector3.forward, Vector3.back, Vector3.forward })
            {
                var views = new[] { View(direction) };
                var saved = current.ToArray();
                var expected = PlayCanvasLodSelector.SelectTarget(catalog, views, floor, target, 6, 2);
                var live = workspace.SelectLive(catalog, views, floor, target, 6, 2, current);
                CollectionAssert.AreEqual(saved, current);
                CollectionAssert.AreEqual(expected.DesiredMembers, live.DesiredMembers);
                Assert.That(live.FirstRejected, Is.EqualTo(expected.FirstRejected));
                current = live.DesiredMembers;
            }
        }

        [Test]
        public void TargetWorkspace_RestartsFromFloorAndPreservesEarlierCuts()
        {
            var catalog = StreamCatalog.Parse(OppositeBranches, SourceCoordinates.RUF);
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            var workspace = new PlayCanvasLodSelector.TargetWorkspace();
            var forward = new[] { View(Vector3.forward) };
            var first = workspace.Select(catalog, forward, floor, 4, 4, 2).DesiredMembers;
            var saved = first.ToArray();
            Assert.That(workspace.Select(catalog, forward, floor, 4, 4, 2).DesiredMembers, Is.SameAs(first));
            foreach (var direction in new[] { Vector3.back, Vector3.forward })
            foreach (int target in new[] { 4, 1, 6, 4 })
            {
                var views = new[] { View(direction) };
                var expected = PlayCanvasLodSelector.SelectTarget(catalog, views, floor, target, 6, 2);
                var actual = workspace.Select(catalog, views, floor, target, 6, 2);
                Assert.That(actual.DesiredMembers, Is.EqualTo(expected.DesiredMembers));
                Assert.That(actual.FirstRejected, Is.EqualTo(expected.FirstRejected));
                Assert.That(first, Is.EqualTo(saved));
            }
        }

        [Test]
        public void IncompleteRealChildrenCannotRefineAnAggregatedParent()
        {
            const string manifest = @"{""lodLevels"":2,""filenames"":[""fine.sog"",""coarse.sog""],""tree"":{
              ""bound"":{""min"":[0,0,0],""max"":[2,1,1]},""children"":[
                {""bound"":{""min"":[0,0,0],""max"":[1,1,1]},""lods"":{
                    ""0"":{""file"":0,""count"":4},""1"":{""file"":1,""count"":1}}},
                {""bound"":{""min"":[1,0,0],""max"":[2,1,1]},""lods"":{
                    ""1"":{""file"":1,""offset"":1,""count"":1}}}]}}";
            var catalog = StreamCatalog.Parse(manifest);
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            Assert.That(floor.Members, Has.Length.EqualTo(1));
            Assert.That(floor.Members[0].LeafEnd, Is.EqualTo(2));
            Assert.That(PlayCanvasLodSelector.TryGetRefinement(catalog, floor.Members[0], out _), Is.False);
            var target = PlayCanvasLodSelector.SelectTarget(catalog, new[] { View(Vector3.forward) }, floor, 100, 100, 100);
            Assert.That(target.DesiredMembers, Has.Length.EqualTo(1));
            Assert.That(target.DesiredMembers[0].Node, Is.EqualTo(floor.Members[0].Node));
        }

        [Test]
        public void CutCostRejectsBothLeafAndSameFileSourceOverlap()
        {
            var a = new StreamCutMember(1, 0, 0, 1, 0, 3, 3);
            var sharedPage = new StreamCutMember(2, 0, 1, 1, 0, 6, 1);
            var cost = PlayCanvasLodSelector.GetCost(new[] { a, sharedPage }, 8);
            Assert.That(cost.Points, Is.EqualTo(4));
            Assert.That(cost.PageRefs[new PageKey(0, 0)], Is.EqualTo(2));
            var sourceOverlap = new StreamCutMember(2, 0, 1, 1, 0, 5, 1);
            var leafOverlap = new StreamCutMember(2, 0, 0, 1, 1, 0, 1);
            Assert.Throws<ArgumentException>(() => PlayCanvasLodSelector.GetCost(new[] { a, sourceOverlap }, 8));
            Assert.Throws<ArgumentException>(() => PlayCanvasLodSelector.GetCost(new[] { a, leafOverlap }, 8));
        }
    }
}
