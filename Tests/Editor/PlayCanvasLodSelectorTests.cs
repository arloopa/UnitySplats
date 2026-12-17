// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    internal sealed class PlayCanvasLodSelectorTests
    {
        // Versioned TARGET oracle: PlayCanvas v2.24.3 / SuperSplat Viewer 1.44.0, 45-degree
        // perspective and the default distance axis. Gaps are intentional: contiguous siblings
        // would be normalized into ONE node, so a one-leaf refinement could never be exercised.
        static string PairJson(int bHeight = 1, bool missingCoarseB = false, bool separateFileB = false)
        {
            string Bound(int x, int h) => $"'bound':{{'min':[{x - 1},{-h},-1],'max':[{x + 1},{h},1]}}";
            string Range(int file, int offset, int count) => $"{{'file':{file},'offset':{offset},'count':{count}}}";
            string a = "{" + Bound(-3, 1) + ",'lods':{'0':" + Range(1, 0, 6) + ",'2':" + Range(0, 0, 2) + "}}";
            string b = "{" + Bound(3, bHeight) + ",'lods':{'0':" + Range(1, 8, 3)
                + (missingCoarseB ? "" : ",'2':" + Range(separateFileB ? 2 : 0, separateFileB ? 0 : 3, 2)) + "}}";
            return ("{'lodLevels':3,'filenames':['coarse.sog','fine.sog','other.sog'],'tree':{"
                + "'bound':{'min':[-5,-5,-2],'max':[5,5,2]},'children':[" + a + "," + b + "]}}").Replace('\'', '"');
        }

        static LodView Camera(float x, float z, bool primary = true, float fov = 45f,
            LodProjection projection = LodProjection.Perspective, float size = 1f) =>
            new(new Vector3(x, 0, z), Vector3.forward, projection, fov, 1f, false, size, 1f, primary);

        static TargetSelection Select(CoverageFloor floor, long target, LodView view, long points = 100,
            int pages = 100, List<TargetPrefix> trace = null) =>
            PlayCanvasLodSelector.SelectTarget(floor.Catalog, new[] { view }, floor, target, points, pages, trace);

        static void Expect(TargetSelection cut, long points, params int[] levels)
        {
            Assert.That(cut.Cost.Points, Is.EqualTo(points));
            CollectionAssert.AreEqual(levels, cut.DesiredMembers.Select(m => m.Lod).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1 }, cut.DesiredMembers.Select(m => m.LeafStart).ToArray());
        }

        [Test, Category("LodSched_T1")]
        public void T1_Target_FirstExcessStops()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(StreamCatalog.Parse(PairJson()), 8);
            var aFirst = Camera(-3, -2);
            var belowFloor = Select(floor, 3, aFirst);
            Expect(belowFloor, 4, 2, 2);
            Assert.That(belowFloor.FirstRejected.Value.Reason, Is.EqualTo(TargetRejectReason.BaseExceedsTarget));
            Assert.That(belowFloor.FirstRejected.Value.Needed, Is.EqualTo(4));
            var blocked = Select(floor, 7, aFirst);
            Expect(blocked, 4, 2, 2);
            var barrier = blocked.FirstRejected.Value;
            Assert.That(barrier.Node, Is.EqualTo(floor.Members[0].Node));
            Assert.That(barrier.Reason, Is.EqualTo(TargetRejectReason.TargetPoints));
            Assert.That(barrier.Needed, Is.EqualTo(8));
            Assert.That(barrier.Limit, Is.EqualTo(7));

            Expect(Select(floor, 8, aFirst), 8, 0, 2);
            var trace = new List<TargetPrefix>();
            var all = Select(floor, 9, aFirst, trace: trace);
            Expect(all, 9, 0, 0);
            Assert.That(all.FirstRejected, Is.Null);
            CollectionAssert.AreEqual(new long[] { 4, 8, 9 }, trace.Select(p => p.Points).ToArray());
            CollectionAssert.AreEqual(new[] { 1, 2, 2 }, trace.Select(p => p.Pages).ToArray());
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, trace.Select(p => p.BootPages).ToArray());
            Expect(Select(floor, 7, Camera(3, -2)), 5, 2, 0);
            Expect(Select(floor, 7, aFirst), 4, 2, 2); // Returning to a view must not inherit its previous cut.
        }

        [Test, Category("LodSched_T1")]
        public void T1_Target_PositiveSwitchAndTies()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(StreamCatalog.Parse(PairJson()), 8);
            Expect(Select(floor, 9, Camera(-3, -300)), 9, 0, 0);
            Expect(Select(floor, 8, Camera(0, -2)), 8, 0, 2);
            var left = Camera(-3, -2, primary: false);
            var rightPrimary = Camera(3, -2);
            foreach (var order in new[] { new[] { left, rightPrimary }, new[] { rightPrimary, left } })
                Expect(PlayCanvasLodSelector.SelectTarget(floor.Catalog, order, floor, 7, 100, 100), 5, 2, 0);

            // A wide FOV at the same nearest distance requests less detail than a narrow one.
            var mixedFov = new[] { Camera(-3, -2, fov: 90), Camera(3, -2, primary: false, fov: 20) };
            Expect(PlayCanvasLodSelector.SelectTarget(floor.Catalog, mixedFov, floor, 7, 100, 100), 5, 2, 0);
        }

        [Test, Category("LodSched_T1")]
        public void T1_Target_ProjectionAndPageGuard()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(StreamCatalog.Parse(PairJson(bHeight: 3)), 2);
            // Unity's orthographic projection ranks projected box height, not perspective distance.
            // The taller B wins even directly in front of A, and survives a 200-unit dolly unchanged.
            Expect(Select(floor, 7, Camera(-3, -2, projection: LodProjection.Orthographic)), 5, 2, 0);
            Expect(Select(floor, 7, Camera(-3, -202, projection: LodProjection.Orthographic)), 5, 2, 0);
            Expect(Select(floor, 7, Camera(-3, -2)), 4, 2, 2);

            var pageBound = Select(floor, 9, Camera(-3, -2), pages: 3);
            Expect(pageBound, 4, 2, 2);
            Assert.That(pageBound.FirstRejected.Value.Reason, Is.EqualTo(TargetRejectReason.TerminalPages));
            // A spans 3 fine pages; B's coarse interval [3,5) spans 2 pages at P=2.
            Assert.That(pageBound.FirstRejected.Value.Needed, Is.EqualTo(5));
            Assert.That(pageBound.Cost.PageRefs.Count, Is.EqualTo(floor.Cost.PageRefs.Count));
            var sortBound = Select(floor, 9, Camera(-3, -2), points: 7);
            Expect(sortBound, 4, 2, 2);
            Assert.That(sortBound.FirstRejected.Value.Reason, Is.EqualTo(TargetRejectReason.SortPoints));
            Assert.That(sortBound.FirstRejected.Value.Needed, Is.EqualTo(8));

            var large = new[]
            {
                new StreamCutMember(1, 0, 0, 1, 0, 0, 1_500_000_000),
                new StreamCutMember(2, 0, 1, 1, 1, 0, 1_500_000_000)
            };
            Assert.That(PlayCanvasLodSelector.GetCost(large, int.MaxValue).Points, Is.EqualTo(3_000_000_000L));
        }

        [Test, Category("LodSched_T1")]
        public void T1_Target_OrthographicRollChangesProjectedHeight()
        {
            // A is wide and short; B is narrow and tall. The forward vector and position
            // do not change on roll, but the projected heights must trade places.
            var json = PairJson(bHeight: 3)
                .Replace("[-4,-1,-1]", "[-5,-1,-1]")
                .Replace("[-2,1,1]", "[-1,1,1]");
            var floor = PlayCanvasLodSelector.BuildFloor(StreamCatalog.Parse(json), 8);
            LodView View(Vector3 vertical) => new(Vector3.back * 3f, Vector3.forward,
                LodProjection.Orthographic, 45f, 1f, false, 1f, 1f, true, vertical);
            Expect(Select(floor, 8, View(Vector3.up)), 5, 2, 0);
            Expect(Select(floor, 8, View(Vector3.right)), 8, 0, 2);
        }

        [Test, Category("LodSched_T2")]
        public void T2_Floor_MissingLevelAndVirtualRoot()
        {
            var catalog = StreamCatalog.Parse(PairJson(missingCoarseB: true));
            Assert.That(catalog.Root.Level, Is.LessThan(0));
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            Assert.That(floor.IsComplete, Is.True);
            Assert.That(floor.PointSum, Is.EqualTo(5));
            Assert.That(floor.Members, Has.Length.EqualTo(2));
            CollectionAssert.AreEqual(new[] { 2, 0 }, floor.Members.Select(m => m.Lod).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1 }, floor.FileIndices);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, floor.RequiredPrefix);
            Assert.That(PlayCanvasLodSelector.TryGetRefinement(catalog, floor.Members[0], out var children), Is.True);
            Assert.That(children, Has.Length.EqualTo(1));
            Assert.That(children[0].Lod, Is.Zero);
            Assert.That(PlayCanvasLodSelector.TryGetRefinement(catalog, floor.Members[1], out _), Is.False);
            Expect(Select(floor, 1, Camera(-3, -1)), 5, 2, 0);
        }

        [Test, Category("LodSched_T2")]
        public void T2_Floor_FixedDenominatorAndColdGate()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(StreamCatalog.Parse(PairJson()), 8);
            Assert.That(floor.Cost.PageRefs.Count, Is.EqualTo(1));
            Assert.That(floor.Cost.PageRefs[new PageKey(0, 0)], Is.EqualTo(2));
            Assert.That(floor.CountCovered(null), Is.Zero);
            Assert.That(floor.IsFullyPublished(null), Is.False);
            var one = new[] { floor.Members[1] };
            Assert.That(floor.CountCovered(one), Is.EqualTo(1));
            // Both coarse members use the same physical page. Reading it, building desired, and
            // submitting a partial snapshot must not be treated as publishing the two-leaf floor.
            Expect(Select(floor, 9, Camera(3, -2)), 9, 0, 0);
            Assert.That(floor.IsFullyPublished(one), Is.False);
            Assert.That(floor.IsFullyPublished(floor.Members), Is.True);
            Assert.That(floor.RequiredLeaves, Is.EqualTo(2));
        }

        [Test, Category("LodSched_T2")]
        public void T2_Floor_BrokenIntervalNeverFull()
        {
            var catalog = StreamCatalog.Parse(PairJson(separateFileB: true));
            var floor = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            Assert.Throws<FormatException>(() => catalog.ValidateFileSplatCount(2, 1));
            Assert.DoesNotThrow(() => catalog.ValidateFileSplatCount(0, 2));
            Assert.That(floor.CountCovered(new[] { floor.Members[0] }), Is.EqualTo(1));
            Assert.That(floor.RequiredLeaves, Is.EqualTo(2));
            var falseWitness = new StreamCutMember(floor.Members[1].Node, 2, 1, 1, 2, 0, 1);
            Assert.That(floor.IsFullyPublished(new[] { floor.Members[0], falseWitness }), Is.False);
            Assert.That(floor.IsFullyPublished(new[] { floor.Members[0], floor.Members[0] }), Is.False);

            // Simulate two unavailable normalized ranges for B. A is still safe; B remains in the
            // denominator even though neither its root nor an actual finer fallback can represent it.
            var b = catalog.Nodes[floor.Members[1].Node];
            catalog.Nodes[b.Children[0]].LodRange = StreamLodRange.Missing;
            b.LodRange = StreamLodRange.Missing;
            var damaged = PlayCanvasLodSelector.BuildFloor(catalog, 8);
            Assert.That(damaged.IsComplete, Is.False);
            Assert.That(damaged.RequiredLeaves, Is.EqualTo(2));
            Assert.That(damaged.MissingIntervals, Has.Length.EqualTo(1));
            Assert.That(damaged.MissingIntervals[0].Start, Is.EqualTo(1));
            Assert.That(damaged.MissingIntervals[0].EndExclusive, Is.EqualTo(2));
            Assert.That(damaged.IsFullyPublished(damaged.Members), Is.False);
            var cut = Select(damaged, 100, Camera(3, -2));
            Assert.That(cut.FirstRejected.Value.Reason, Is.EqualTo(TargetRejectReason.IncompleteFloor));
            Assert.That(cut.DesiredMembers, Has.Length.EqualTo(1));
        }
    }
}
