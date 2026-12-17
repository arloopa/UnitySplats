// SPDX-License-Identifier: MIT

using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;

namespace Gsplat.Tests
{
    public sealed class StreamCoverageTests
    {
        static readonly StreamCutMember Old = new(0, 1, 0, 2, 0, 0, 20);
        static readonly StreamCutMember A = new(1, 0, 0, 1, 1, 0, 100);
        static readonly StreamCutMember B = new(2, 0, 1, 1, 1, 100, 200);

        [Test]
        public void IncompleteSplitRetainsOldNodeWhenOtherLeafIsStillNeeded()
        {
            var transaction = StreamCoverage.Plan(new[] { Old }, new[] { A }).Single();
            var required = StreamCoverage.BuildRequiredPrefix(new[] { true, true });
            Assert.That(transaction.PreservesCoverage(required), Is.False);
            Assert.That(transaction.TryReplace(new[] { Old }, required, _ => true, out var snapshot), Is.False);
            Assert.That(snapshot, Is.Null);
        }

        [TestCase(1)]
        [TestCase(2)]
        public void SplitDoesNotCommitUntilBothChildrenAreReady(int readyNode)
        {
            var transaction = StreamCoverage.Plan(new[] { Old }, new[] { A, B }).Single();
            var required = StreamCoverage.BuildRequiredPrefix(new[] { true, true });
            Assert.That(transaction.TryReplace(new[] { Old }, required, m => m.Node == readyNode, out _), Is.False);
            Assert.That(transaction.TryReplace(new[] { Old }, required, _ => true, out var snapshot), Is.True);
            Assert.That(snapshot, Is.EqualTo(new[] { A, B }));
        }

        [Test]
        public void ReenteringViewBlocksAnAlreadyAdmittedSplit()
        {
            var transaction = StreamCoverage.Plan(new[] { Old }, new[] { A }).Single();
            var before = StreamCoverage.BuildRequiredPrefix(new[] { true, false });
            var after = StreamCoverage.BuildRequiredPrefix(new[] { true, true });
            Assert.That(transaction.PreservesCoverage(before), Is.True);
            Assert.That(transaction.TryReplace(new[] { Old }, after, _ => true, out _), Is.False);
            Assert.That(transaction.TryReplace(new[] { Old }, before, _ => true, out var snapshot), Is.True);
            Assert.That(snapshot, Is.EqualTo(new[] { A }));
        }

        [Test]
        public void AdjacentNodesSharePagesButCommitIndependently()
        {
            var desired = new[] { A, B };
            var transactions = StreamCoverage.Plan(new StreamCutMember[0], desired);
            Assert.That(transactions, Has.Count.EqualTo(2));
            Assert.That(StreamPageSpan.Split(A, 4096).Single().Key, Is.EqualTo(StreamPageSpan.Split(B, 4096).Single().Key));
        }

        [Test]
        public void PointSpanSkipsUnusedHeadAndTailAndCrossesMultiplePages()
        {
            var spans = StreamPageSpan.Split(new StreamCutMember(0, 0, 0, 1, 2, 4090, 4110), 4096).ToArray();
            Assert.That(spans.Select(x => x.Key), Is.EqualTo(new[] { new PageKey(2, 0), new PageKey(2, 1), new PageKey(2, 2) }));
            Assert.That(spans.Select(x => x.Start), Is.EqualTo(new[] { 4090, 0, 0 }));
            Assert.That(spans.Select(x => x.Count), Is.EqualTo(new[] { 6, 4096, 8 }));
        }

        [Test]
        public void OptionalPackedCacheYieldsOnlyToAnAdmissibleMandatoryBudget()
        {
            var budget = new StreamBudget(100, 50);
            Assert.That(budget.TryReserve(60, 10, out var existing), Is.True);
            int dropped = 0;
            Assert.That(budget.TryReserveOptionalCpu(25, () => ++dropped, out var cache), Is.True);

            Assert.That(budget.TryReserve(45, 0, out _), Is.False);
            Assert.That(budget.TryReserve(30, 41, out _), Is.False);
            Assert.That(dropped, Is.Zero);
            Assert.That(budget.TryReserve(35, 40, out var incoming), Is.True);
            Assert.That(dropped, Is.EqualTo(1));
            cache.Dispose();
            Assert.That(budget.CpuUsed, Is.EqualTo(95));
            existing.Dispose();
            incoming.Dispose();
            Assert.That(budget.CpuUsed, Is.Zero);
            Assert.That(budget.GpuUsed, Is.Zero);
        }

        [Test]
        public void FailedAdmissionDoesNotClaimPartialBudgetAcrossSessions()
        {
            var budget = new StreamBudget(100, 50);
            Assert.That(budget.TryReserve(60, 10, out var first), Is.True);
            Assert.That(budget.TryReserve(20, 41, out _), Is.False);
            Assert.That(budget.TryReserve(41, 20, out _), Is.False);
            Assert.That(budget.CpuUsed, Is.EqualTo(60));
            Assert.That(budget.GpuUsed, Is.EqualTo(10));
            Assert.That(budget.TryReserve(30, 40, out var second), Is.True);
            first.Dispose();
            first.Dispose();
            Assert.That(budget.CpuUsed, Is.EqualTo(30));
            Assert.That(budget.GpuUsed, Is.EqualTo(40));
            second.Dispose();
            Assert.That(budget.CpuUsed, Is.Zero);
            Assert.That(budget.GpuUsed, Is.Zero);
        }
    }
}
