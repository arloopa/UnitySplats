// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    [Category("LodSched_T3")]
    internal sealed class StreamCapacityTests
    {
        const long MiB = 1024L * 1024, Catalog = 64 * MiB;
        static readonly LodView[] View = { new(new Vector3(0, 0, -3), Vector3.forward,
            LodProjection.Perspective, 45, 1, false, 1, 1, true) };

        static StreamCatalog Scene(params (int file, int offset, int count)[][] leaves)
        {
            const string bound = "'bound':{'min':[-1,-1,-1],'max':[1,1,1]}";
            int files = leaves.Max(l => l.Max(r => r.file)) + 1;
            string[] nodes = leaves.Select(levels => "{" + bound + ",'lods':{" +
                string.Join(",", levels.Select((r, i) => $"'{i}':{{'file':{r.file},'offset':{r.offset},'count':{r.count}}}")) + "}}").ToArray();
            string tree = nodes.Length == 1 ? nodes[0] : "{" + bound + ",'children':[" + string.Join(",", nodes) + "]}";
            return StreamCatalog.Parse(("{'lodLevels':" + leaves.Max(l => l.Length) + ",'filenames':[" +
                string.Join(",", Enumerable.Range(0, files).Select(i => $"'f{i}.sog'")) + "],'tree':" + tree + "}").Replace('\'', '"'));
        }

        static CoverageFloor Chain(bool equal = false) => PlayCanvasLodSelector.BuildFloor(
            Scene(new[] { (0, 22, equal ? 4 : 6), (0, equal ? 14 : 13, equal ? 4 : 5), (0, 6, 4) }), 8);

        static BudgetFacts Free(long gpu = 96 * MiB, long cpu = 320 * MiB) => new(cpu, gpu, Catalog, 0);

        static CapacityQuote Quote(CoverageFloor floor, int t, BudgetFacts budget, IReadOnlyList<LodView> views,
            long plane = long.MaxValue, int maxSort = int.MaxValue) =>
            StreamCapacityPlanner.Quote(floor.Catalog, floor, t, views, plane, budget, Catalog, maxSort);

        [Test]
        public void InputHeadroomCannotPreventTheOnlyDirectHandoff()
        {
            var floor = Chain();
            var full = Quote(floor, 6, Free(), View);
            Assert.That(full.Basis, Is.EqualTo(CapacityBasis.InitialDirect));
            var guarded = StreamCapacityPlanner.Quote(floor.Catalog, floor, 6, View, long.MaxValue,
                Free(cpu: Catalog + full.CpuBytes), Catalog, StreamOrderBackend.ThreadedCpu,
                inputHeadroom: StreamBudget.RawAllowance);
            Assert.That(guarded.Basis, Is.EqualTo(full.Basis));
            Assert.That(guarded.Caps.PhysicalSlots, Is.EqualTo(full.Caps.PhysicalSlots));
        }

        [Test]
        public void T3_Cost_PageRangesAndPlaneLimit()
        {
            var members = new[] { new StreamCutMember(0, 0, 0, 1, 0, 7, 4),
                new StreamCutMember(1, 0, 1, 1, 0, 12, 2), new StreamCutMember(2, 0, 2, 1, 1, 0, 1) };
            var cost = PlayCanvasLodSelector.GetCost(members, 8);
            Assert.That(cost.Points, Is.EqualTo(7));
            Assert.That(cost.PageRefs.Count, Is.EqualTo(3));
            Assert.That(cost.PageRefs[new PageKey(0, 1)], Is.EqualTo(2));
            Assert.Throws<OverflowException>(() => new StreamCutMember(0, 0, 0, 1, 0, int.MaxValue - 1, 3));

            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, 20) }), 8);
            var q = Quote(floor, 1, Free(), View, 12 * 8 * 2);
            Assert.That(q.Kind, Is.EqualTo(CapacityKind.Partial));
            Assert.That(q.Reason.Kind, Is.EqualTo(CapacityBlockKind.SingleBuffer));
            Assert.That(q.Reason.Needed, Is.EqualTo(12 * 8 * 3));
            Assert.That(q.Caps.PhysicalSlots, Is.EqualTo(2));
            Assert.That(q.GpuBytes, Is.EqualTo(36 * 8 * 2));
            Assert.That(q.CpuBytes, Is.EqualTo(12 * 8 * 2 + StreamCpuOrder.WorkspaceBytes(q.Caps.SortPoints)
                + StreamCapacityPlanner.DecodeWaveBytes(8, 2)));

            var hugePage = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, 1) }, new[] { (1, 0, 1) }), int.MaxValue);
            var indexed = Quote(hugePage, 2, Free(long.MaxValue, long.MaxValue), null);
            Assert.That(indexed.Kind, Is.EqualTo(CapacityKind.Partial));
            Assert.That(indexed.Reason.Kind, Is.EqualTo(CapacityBlockKind.PointIndex));
        }

        [TestCase(0, 24, 12)]
        [TestCase(1, 32, 12)]
        [TestCase(2, 48, 16)]
        [TestCase(3, 64, 16)]
        public void T3_ActualBandsPricePaddedPackedPlanesButNeverEnlargeDepthSort(
            int degree, int attributeStride, int largestPlaneStride)
        {
            const int pageSize = 8, selected = 3;
            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, selected) }), pageSize);
            CapacityQuote Price(StreamOrderBackend backend, long planeLimit) => StreamCapacityPlanner.Quote(
                floor.Catalog, floor, selected, null, planeLimit, Free(), Catalog, backend, shDegree: (byte)degree);

            long physicalMax = pageSize * largestPlaneStride;
            long wave = 48 * MiB + 32 + pageSize * attributeStride;
            var cpu = Price(StreamOrderBackend.ThreadedCpu, physicalMax);
            Assert.That(cpu.Kind, Is.EqualTo(CapacityKind.Full));
            Assert.That(cpu.WaveBytes, Is.EqualTo(wave));
            Assert.That(cpu.GpuBytes, Is.EqualTo(pageSize * (attributeStride + 3 * sizeof(uint))));
            Assert.That(cpu.CpuBytes, Is.EqualTo(wave + pageSize * 12 + StreamCpuOrder.WorkspaceBytes(selected)));

            var gpu = Price(StreamOrderBackend.GpuRadix, physicalMax);
            Assert.That(gpu.Kind, Is.EqualTo(CapacityKind.Full));
            Assert.That(gpu.WaveBytes, Is.EqualTo(wave));
            Assert.That(gpu.GpuBytes, Is.EqualTo(pageSize * attributeStride + GsplatStreamGpuOrder.OutputBytes(selected) +
                GsplatStreamGpuOrder.WorkspaceBytes(selected)));
            Assert.That(gpu.CpuBytes, Is.EqualTo(wave + GsplatStreamGpuOrder.CpuDescriptorsBytes(
                selected, pageSize, floor.RequiredLeaves, GsplatStreamRendererImpl.MaxGpuRetainedCuts)));

            var shortPlane = Price(StreamOrderBackend.ThreadedCpu, physicalMax - 1);
            Assert.That(shortPlane.Kind, Is.EqualTo(CapacityKind.Impossible));
            Assert.That(shortPlane.Reason.Kind, Is.EqualTo(CapacityBlockKind.SingleBuffer));
            Assert.That(shortPlane.Reason.Needed, Is.EqualTo(physicalMax));
        }

        [Test]
        public void T3_Capacity_CoarseAboveQualityTarget()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, 1) }, new[] { (1, 0, 1) },
                new[] { (2, 0, 1978785) }), 4096);
            var q = Quote(floor, 400000, Free(), View);
            Assert.That(q.Kind, Is.EqualTo(CapacityKind.Full));
            Assert.That(q.Caps.SortPoints, Is.EqualTo(1978787));
            Assert.That(q.Caps.TerminalPages, Is.EqualTo(486));
            Assert.That(q.GpuBytes, Is.EqualTo(71663616));
            Assert.That(q.CpuBytes, Is.EqualTo(12L * 4096 * 486 + 32L * 1978787 + 1048576L + q.WaveBytes));
            Assert.That(q.WaveBytes, Is.EqualTo(48 * MiB + 8L * (32 + 24 * 4096)));
        }

        [Test]
        public void T3_Capacity_HardVsSharedWait()
        {
            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 7, 3) }), 8);
            const int slot = 36 * 8;
            var wait = Quote(floor, 3, new BudgetFacts(320 * MiB, 2 * slot, Catalog, slot), null);
            Assert.That(wait.Kind, Is.EqualTo(CapacityKind.Wait));
            Assert.That(wait.Caps.PhysicalSlots, Is.EqualTo(2), "Temporary shortage must not shrink a fixed pool.");
            Assert.That(wait.Reason.Kind, Is.EqualTo(CapacityBlockKind.Gpu));
            Assert.That(wait.Reason.Available, Is.EqualTo(slot));
            var hard = Quote(floor, 3, Free(slot), null);
            Assert.That(hard.Kind, Is.EqualTo(CapacityKind.Partial));
            Assert.That(hard.Caps.PhysicalSlots, Is.EqualTo(1));
            Assert.That(Quote(floor, 3, Free(), null, 12 * 8 - 1).Kind, Is.EqualTo(CapacityKind.Impossible));
            Assert.That(Quote(floor, 3, Free(), null, long.MaxValue, 0).Kind, Is.EqualTo(CapacityKind.Impossible));

            var sparse = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, 1) }, new[] { (1, 0, 1) },
                new[] { (2, 0, 25000) }), 4096);
            long twoSparse = Catalog + 12L * 4096 * 2 + StreamCpuOrder.WorkspaceBytes(2)
                + StreamCapacityPlanner.DecodeWaveBytes(4096, 2);
            var sparseResult = Quote(sparse, 64, Free(3 * 36 * 4096, twoSparse), null);
            Assert.That(sparseResult.Caps.PhysicalSlots, Is.EqualTo(2), "Two complete sparse members beat a padded one-slot estimate.");
            Assert.That(sparseResult.Caps.SortPoints, Is.EqualTo(2));
        }

        [Test]
        public void T3_Capacity_DirectBootstrapNotAdjacent()
        {
            const int slot = 36 * 8;
            var floor = Chain();
            var fine = Quote(floor, 6, Free(4 * slot), View);
            Assert.That(fine.Basis, Is.EqualTo(CapacityBasis.InitialDirect));
            Assert.That(fine.Caps.PhysicalSlots, Is.EqualTo(4));
            Assert.That(fine.QuotedDirectPages, Is.EqualTo(4));
            Assert.That(fine.Caps.TerminalPages, Is.EqualTo(2));
            var mid = Quote(floor, 6, Free(3 * slot), View);
            Assert.That(mid.Basis, Is.EqualTo(CapacityBasis.InitialDirect));
            Assert.That(mid.Caps.SortPoints, Is.EqualTo(5));
            Assert.That(mid.QuotedDirectPages, Is.EqualTo(3));
            var desired = PlayCanvasLodSelector.SelectTarget(floor.Catalog, View, floor, 6,
                mid.Caps.SortPoints, mid.Caps.TerminalPages);
            Assert.That(desired.DesiredMembers.Single().Lod, Is.EqualTo(1));
            Assert.That(mid.CutSignature, Is.EqualTo(StreamCapacityPlanner.Signature(desired.DesiredMembers)));
            // Fixed C/K still requests fine on a three-slot pool. Exercise the S2 production
            // group, not the prefix oracle: it can't release coarse early or request intervening LODs.
            var fineCut = PlayCanvasLodSelector.SelectTarget(floor.Catalog, View, floor, 6, 6, 2).DesiredMembers;
            var swap = StreamCoverage.Plan(floor.Members, fineCut).Single();
            var claims = new StreamTransitionClaims();
            StreamHandoffQuote Handoff(int slots) => StreamTransitionPlanner.Quote(swap, floor.Members,
                floor.RequiredPrefix, 8, 6, 2, slots, slots - 2, Array.Empty<PageKey>(), claims,
                floor.Cost.PageRefs.ContainsKey, true);
            Assert.That(Handoff(3).Reason, Is.EqualTo(StreamHandoffBlock.HandoffHardLimit));
            var preserved = StreamTransitionPlanner.BuildReadyCut(floor.Catalog, floor.Members, fineCut,
                floor.RequiredPrefix, m => m.Lod == 2, _ => true, false);
            Assert.That(preserved, Is.Null, "No new publication: the committed coarse mapping remains live.");
            Assert.That(floor.Members.Single().Lod, Is.EqualTo(2));
            Assert.That(Handoff(4).Allowed, Is.True);
            var replaced = StreamTransitionPlanner.BuildReadyCut(floor.Catalog, floor.Members, fineCut,
                floor.RequiredPrefix, m => m.Lod == 0 || m.Lod == 2, _ => true, false);
            Assert.That(replaced.Single().Lod, Is.Zero);
            // All three C/K pairs are identical. No hard limit can make the middle cut the target.
            var tied = Chain(true);
            var noClaim = Quote(tied, 4, Free(3 * slot), View);
            Assert.That(noClaim.Basis, Is.EqualTo(CapacityBasis.FloorOnly));
            Assert.That(noClaim.QuotedDirectPages, Is.Zero);
            Assert.That(noClaim.Caps.PhysicalSlots, Is.EqualTo(2));
            Assert.That(Quote(tied, 4, Free(4 * slot), View).QuotedDirectPages, Is.EqualTo(4));
        }

        [Test]
        public void T3_Capacity_WebGpuKeepsBufferLedgerAndChargesCooperativeSorter()
        {
            var f = Chain();
            var threaded = Quote(f, 6, Free(), null);
            var web = StreamCapacityPlanner.Quote(f.Catalog, f, 6, null, long.MaxValue, Free(), Catalog,
                webTimeSlicedSort: true);
            Assert.That(web.GpuBytes, Is.EqualTo(threaded.GpuBytes));
            Assert.That(web.CpuBytes, Is.EqualTo(threaded.CpuBytes - StreamCpuOrder.WorkspaceBytes(threaded.Caps.SortPoints)
                + 20L * web.Caps.SortPoints + 4 * 256));
            var slotBound = StreamCapacityPlanner.Quote(f.Catalog, f, 6, null, long.MaxValue, Free(), Catalog,
                maxPhysicalSlots: 1, webTimeSlicedSort: true);
            Assert.That(slotBound.Kind, Is.EqualTo(CapacityKind.Partial));
            Assert.That(slotBound.Reason.Kind, Is.EqualTo(CapacityBlockKind.PhysicalSlots));
        }

        [Test]
        public void T3_Capacity_WebNativeUsesOneWorkspaceAndKeepsTheGpuLedger()
        {
            const int page = 4096, c = 32768, wasmContext = 16824;
            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, c) }), page);
            var budget = Free(256 * MiB);
            var native = StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue, budget, Catalog,
                StreamOrderBackend.WebNativeCpu, nativeWebContextBytes: wasmContext);
            var cooperative = StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue, budget, Catalog,
                StreamOrderBackend.WebCooperativeCpu);
            Assert.That(native.Kind, Is.EqualTo(CapacityKind.Full));
            Assert.That(native.Caps.PhysicalSlots, Is.EqualTo(8));
            Assert.That(cooperative.Caps.PhysicalSlots, Is.EqualTo(native.Caps.PhysicalSlots));
            Assert.That(native.GpuBytes, Is.EqualTo(36L * page * 8));
            Assert.That(native.GpuBytes, Is.EqualTo(cooperative.GpuBytes));
            Assert.That(native.WaveBytes, Is.EqualTo(cooperative.WaveBytes));
            long fixedPool = 12L * page * 8 + native.WaveBytes;
            // One logical member may straddle a boundary even when length divides P.
            // Charge the allocated bound (2L + C/P), not a sample's observed eight spans.
            Assert.That(native.CpuBytes, Is.EqualTo(fixedPool + 16L * c + 16L * (2 + c / page) + wasmContext));
            Assert.That(cooperative.CpuBytes, Is.EqualTo(fixedPool + 20L * c + 4 * 256));
            Assert.That(WebNativeStreamOrder.SpanCapacity(3, page, 12), Is.EqualTo(3),
                "Every requested span contains at least one valid splat, including fragmented cuts.");
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue, budget, Catalog,
                    StreamOrderBackend.WebNativeCpu));

            // The same hardware and GPU allowance can fit native but not an unpriced cooperative
            // fallback; a failed preparation must use a real fallback quote, not reuse this layout.
            var atNativeLimit = new BudgetFacts(Catalog + native.CpuBytes, native.GpuBytes, Catalog, 0);
            var nativeExact = StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue,
                atNativeLimit, Catalog, StreamOrderBackend.WebNativeCpu, nativeWebContextBytes: wasmContext);
            var cooperativeTight = StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue,
                atNativeLimit, Catalog, StreamOrderBackend.WebCooperativeCpu);
            Assert.That(nativeExact.Kind, Is.EqualTo(CapacityKind.Full));
            Assert.That(cooperativeTight.Kind, Is.EqualTo(CapacityKind.Partial));
            Assert.That(cooperativeTight.Reason.Kind, Is.EqualTo(CapacityBlockKind.Cpu));
            Assert.That(cooperativeTight.Caps.PhysicalSlots, Is.LessThan(native.Caps.PhysicalSlots));

            Assert.That(StreamOrderBackend.GpuRadix.DiagnosticName(), Is.EqualTo("GpuRadix"));
            Assert.That(StreamOrderBackend.ThreadedCpu.DiagnosticName(), Is.EqualTo("ThreadedCpu"));
            Assert.That(StreamOrderBackend.WebNativeCpu.DiagnosticName(), Is.EqualTo("WebNativeCpu"));
            Assert.That(StreamOrderBackend.WebCooperativeCpu.DiagnosticName(), Is.EqualTo("WebCooperativeCpu"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void T3_Ledger_WebPreparationFailureRetainsCatalogAndRequotesCooperative(bool parked)
        {
            const int page = 4096, c = 32768, wasmContext = 16824;
            var floor = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, c) }), page);
            var ledger = new StreamBudget(320 * MiB, 36L * page * 8);
            var owner = new object();
            Assert.True(ledger.TryBeginCatalog(owner, Catalog, out var catalog));
            using (catalog)
            {
                CapacityQuote NativeQuote() => StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue,
                    ledger.Facts, Catalog, StreamOrderBackend.WebNativeCpu, nativeWebContextBytes: wasmContext);

                if (parked)
                {
                    Assert.True(ledger.TryReserve(0, 1, out var blocker));
                    using (blocker)
                    {
                        var waiting = NativeQuote();
                        Assert.That(waiting.Kind, Is.EqualTo(CapacityKind.Wait));
                        ledger.ParkCatalog(owner, waiting);
                    }
                }

                var native = NativeQuote();
                Assert.That(native.Kind, Is.EqualTo(CapacityKind.Full));
                var epoch = ledger.Epoch;
                Assert.False(ledger.TryCommitCapacity(owner, native, out var rejectedNative, () =>
                {
                    Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog + native.CpuBytes));
                    Assert.That(ledger.GpuUsed, Is.EqualTo(native.GpuBytes));
                    return false;
                }));
                Assert.That(rejectedNative, Is.Null);
                Assert.That(ledger.Epoch, Is.GreaterThan(epoch));
                Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog));
                Assert.That(ledger.GpuUsed, Is.Zero);

                Assert.Throws<InvalidOperationException>(() => ledger.TryCommitCapacity(owner, native, out _,
                    () => throw new InvalidOperationException("Native preparation fault.")));
                Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog));
                Assert.That(ledger.GpuUsed, Is.Zero);

                var cooperative = StreamCapacityPlanner.Quote(floor.Catalog, floor, c, null, long.MaxValue,
                    ledger.Facts, Catalog, StreamOrderBackend.WebCooperativeCpu);
                Assert.That(cooperative.Kind, Is.EqualTo(CapacityKind.Full));
                Assert.That(cooperative.CpuBytes, Is.GreaterThan(native.CpuBytes));
                Assert.True(ledger.TryCommitCapacity(owner, cooperative, out var fallback));
                using (fallback)
                {
                    Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog + cooperative.CpuBytes));
                    Assert.That(ledger.GpuUsed, Is.EqualTo(native.GpuBytes));
                    Assert.Throws<InvalidOperationException>(() => ledger.TryCommitCapacity(owner, cooperative, out _));
                }
            }
            Assert.That(ledger.CpuUsed, Is.Zero);
            Assert.That(ledger.GpuUsed, Is.Zero);
        }

        [Test]
        public void T3_Ledger_ParkedNativeRetainsFallbackHeadroomWithoutChargingIt()
        {
            var ledger = new StreamBudget(170 * MiB, 1);
            var before = new object();
            var next = new object();
            var shape = new SessionCaps(1, 1, 1, 8);
            var native = new CapacityQuote(CapacityKind.Wait, CapacityBasis.FloorOnly, shape, default, 38 * MiB, 1, 1);
            var coop = new CapacityQuote(CapacityKind.Wait, CapacityBasis.FloorOnly, shape, default, 50 * MiB, 1, 1);
            Assert.True(ledger.TryReserve(0, 1, out var previousPool));
            using (previousPool)
            {
                Assert.True(ledger.TryBeginCatalog(before, Catalog, out var retainedCatalog));
                using (retainedCatalog)
                {
                    ledger.ParkCatalog(before, native, fallbackCpuBytes: coop.CpuBytes);
                    // Two catalogs plus native would fit (166 MiB); both plus its cooperative
                    // package would not (178 MiB). Do not load another catalog during this wait.
                    Assert.False(ledger.TryBeginCatalog(next, Catalog, out _));
                    Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog));
                    Assert.That(ledger.GpuUsed, Is.EqualTo(1));

                    long parkedEpoch = ledger.Epoch;
                    ledger.ParkCatalog(before, native, fallbackCpuBytes: coop.CpuBytes);
                    Assert.That(ledger.Epoch, Is.EqualTo(parkedEpoch), "An unchanged parked quote cannot trigger retry churn.");
                    ledger.ParkCatalog(before, coop);
                    Assert.That(ledger.Epoch, Is.EqualTo(parkedEpoch + 1));
                    Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog));

                    previousPool.Dispose();
                    Assert.True(ledger.TryCommitCapacity(before, coop.With(CapacityKind.Full, CapacityBasis.FloorOnly),
                        out var committed));
                    using (committed)
                        Assert.That(ledger.CpuUsed, Is.EqualTo(Catalog + coop.CpuBytes));
                }
            }
            Assert.True(ledger.TryBeginCatalog(next, Catalog, out var nextCatalog));
            ledger.EndCatalog(next);
            nextCatalog.Dispose();
            Assert.That(ledger.CpuUsed, Is.Zero);
            Assert.That(ledger.GpuUsed, Is.Zero);
        }

        [Test]
        public void T3_Capacity_NoViewBuysAtMostOneLegalHop()
        {
            var f = Chain();
            var head = Quote(f, 6, Free(), null);
            Assert.That(head.Basis, Is.EqualTo(CapacityBasis.NoViewFloorHeadroom));
            Assert.That(head.Caps.PhysicalSlots, Is.EqualTo(3));
            Assert.That(head.Caps.SortPoints, Is.EqualTo(5));
            Assert.That(head.CutSignature, Is.Zero, "Without a camera there cannot be an actual desired cut.");
            var emptyView = Quote(f, 6, Free(), Array.Empty<LodView>());
            Assert.That(emptyView.CpuBytes, Is.EqualTo(head.CpuBytes));
            Assert.That(emptyView.GpuBytes, Is.EqualTo(head.GpuBytes));
            Assert.That(Quote(f, 3, Free(), null).Caps.PhysicalSlots, Is.EqualTo(2));
            Assert.That(Quote(f, 6, Free(2 * 36 * 8), null).Kind, Is.EqualTo(CapacityKind.Full));
        }

        [Test]
        public void T3_Ledger_SmallerOpenerPassesParkedOneWithoutCatalogDeadlock()
        {
            const int slot = 36 * 8;
            var big = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 7, 3) }), 8);
            var small = PlayCanvasLodSelector.BuildFloor(Scene(new[] { (0, 0, 1) }), 8);
            var book = new StreamBudget(320 * MiB, 3 * slot);
            object a = new(), b = new(), c = new();
            Assert.True(book.TryBeginCatalog(a, Catalog, out var ca));
            Assert.True(book.TryCommitCapacity(a, Quote(big, 1, book.Facts, null), out var pa)); book.EndCatalog(a);
            Assert.True(book.TryBeginCatalog(b, Catalog, out var cb));
            var need = Quote(big, 1, book.Facts, null);
            Assert.That(need.Kind, Is.EqualTo(CapacityKind.Wait));
            book.ParkCatalog(b, need);
            Assert.True(book.TryBeginCatalog(c, Catalog, out var cc));
            Assert.False(book.AllowOptionalHeadroom(c));
            Assert.True(book.TryCommitCapacity(c, Quote(small, 1, book.Facts, null), out var pc)); book.EndCatalog(c);
            long epoch = book.Epoch;
            ca.Dispose(); pa.Dispose();
            Assert.That(book.Epoch, Is.GreaterThan(epoch));
            Assert.True(book.TryCommitCapacity(b, Quote(big, 1, book.Facts, null), out var pb)); book.EndCatalog(b);
            cc.Dispose(); pc.Dispose(); cb.Dispose(); pb.Dispose();
            Assert.That(book.CpuUsed, Is.Zero); Assert.That(book.GpuUsed, Is.Zero);

            // If another retained directory would prevent B from ever committing even after A closes,
            // it cannot start. This guard is about CPU; B happens to be sleeping on GPU right now.
            var tight = new StreamBudget(140 * MiB, 2 * slot);
            Assert.True(tight.TryReserve(0, slot, out var active));
            Assert.True(tight.TryBeginCatalog(b, Catalog, out cb));
            tight.ParkCatalog(b, Quote(big, 1, tight.Facts, null));
            Assert.False(tight.TryBeginCatalog(c, Catalog, out _));
            active.Dispose();
            Assert.True(tight.TryCommitCapacity(b, Quote(big, 1, tight.Facts, null), out pb)); tight.EndCatalog(b);
            cb.Dispose(); pb.Dispose();
            Assert.True(tight.TryBeginCatalog(c, Catalog, out cc));
            cc.Dispose(); tight.EndCatalog(c);
            Assert.That(tight.CpuUsed, Is.Zero); Assert.That(tight.GpuUsed, Is.Zero);
        }
    }
}
