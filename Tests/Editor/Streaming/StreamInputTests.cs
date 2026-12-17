// SPDX-License-Identifier: MIT

using Gsplat.Streaming;
using NUnit.Framework;

namespace Gsplat.Tests
{
    public sealed class StreamInputTests
    {
        const long MiB = StreamBudget.MiB;

        sealed class Reader : IStreamInputSource
        {
            /// <inheritdoc/>
            public StreamInput Active { get; set; } = new();

            /// <inheritdoc/>
            public void BeginWave(StreamReadUnit unit, bool hasMore, long waveBudget) {}

            /// <inheritdoc/>
            public void EndReadRun() => Active.Clear();

            internal void Block(int index, int bytes)
            {
                Assert.That(Active.Verified, Is.Null);
                Active.Index = index;
                Active.Block = new UriStreamSource.Payload(bytes);
            }
        }

        static StreamReadUnit Block(int index) => new(StreamReadKind.BakedBlock, index);

        internal static void PauseAndResume(IStreamInputSource source, StreamReadUnit key)
        {
            var book = new StreamBudget(128 * MiB, 0);
            var owner = new StreamInputAccount();
            var original = source.Active;
            Assert.That(original.Verified, Is.EqualTo(key));
            book.BeginInputScan(owner, key);
            book.MarkNeeded(owner, key);
            book.Exchange(owner, source, new StreamReadUnit(key.Kind, key.Index + 1));
            Assert.That(source.Active.Verified, Is.Null);
            Assert.That(owner.Bytes, Is.Positive);
            book.BeginInputScan(owner, null);
            book.MarkNeeded(owner, key);
            book.Exchange(owner, source, key);
            Assert.That(source.Active, Is.SameAs(original));
            Assert.That(owner.Hits, Is.EqualTo(1));
            Assert.That(book.CpuUsed, Is.Zero);
        }

        static void Switch(StreamBudget budget, StreamInputAccount owner, Reader reader, int next)
        {
            budget.BeginInputScan(owner, reader.Active.Verified);
            budget.MarkNeeded(owner, Block(0));
            budget.MarkNeeded(owner, Block(1));
            budget.Exchange(owner, reader, Block(next));
        }

        [Test]
        public void NetSwapAtExactCapacityDoesNotAllocateOrWakeWaiters()
        {
            var reader = new Reader();
            var owner = new StreamInputAccount();
            reader.Block(0, 512);
            long bytes = reader.Active.Charge + StreamBudget.RegistryBytes;
            var budget = new StreamBudget(bytes, 100);
            try
            {
                var first = reader.Active;
                Switch(budget, owner, reader, 1);
                reader.Block(1, 512);
                Switch(budget, owner, reader, 0);
                var before = System.GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 128; ++i) Switch(budget, owner, reader, 1 - i % 2);
                long allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.That(allocated, Is.Zero);
                Assert.That(reader.Active, Is.SameAs(first));
                Assert.That(owner.Hits, Is.EqualTo(129));
                Assert.That(owner.Evictions, Is.Zero);
                Assert.That(budget.CpuUsed, Is.EqualTo(bytes));
                Assert.That(budget.PlanningFacts.CpuUsed, Is.Zero);
                Assert.That(budget.Epoch, Is.Zero);
                Assert.That(budget.TryReserve(1, 101, out _), Is.False);
                Assert.That(budget.TryReserve(bytes + 1, 0, out _), Is.False);
                Assert.That(owner.Count, Is.EqualTo(1));
                Assert.That(budget.TryReserve(bytes, 100, out var lease), Is.True);
                Assert.That(owner.Reclaims, Is.EqualTo(1));
                Assert.That(owner.Count, Is.Zero);
                Assert.That(reader.Active.Block.Bytes.IsCreated, Is.True);
                lease.Dispose();
                Assert.That(budget.CpuUsed, Is.Zero);
            }
            finally { budget.ReleaseInputs(owner); reader.EndReadRun(); }
        }

        [Test]
        public void NoPartialAdmissionAndNoStaleBorrowAfterDemandDisappears()
        {
            var reader = new Reader();
            var account = new StreamInputAccount();
            reader.Block(0, 123);
            long limit = reader.Active.Charge + StreamBudget.RegistryBytes;
            var budget = new StreamBudget(limit - 1, 0);
            try
            {
                Switch(budget, account, reader, 1);
                Assert.That(account.Denied, Is.EqualTo(1));
                Assert.That(budget.CpuUsed, Is.Zero);
                Assert.That(budget.TryUpdateLimitsWhileIdle(limit, 0), Is.True);
                reader.Block(1, 123);
                Switch(budget, account, reader, 0);
                Assert.That(budget.TryUpdateLimitsWhileIdle(limit, 0), Is.False);
                budget.BeginInputScan(account, null);
                budget.Exchange(account, reader, Block(2));
                Assert.That(account.Expired, Is.EqualTo(1));
                Assert.That(budget.InputUsed, Is.Zero);
            }
            finally { budget.ReleaseInputs(account); reader.EndReadRun(); }
        }

        [Test]
        public void SharedPressureReclaimsLargestOwnerAndCountsReturnDemand()
        {
            var budget = new StreamBudget(StreamBudget.RegistryBytes + 2048, 0);
            var a = new StreamInputAccount();
            var b = new StreamInputAccount();
            var x = new Reader();
            var y = new Reader();
            try
            {
                x.Block(0, 1024);
                y.Block(0, 256);
                Switch(budget, a, x, 1);
                Switch(budget, b, y, 1);
                Assert.That(budget.TryReserve(512, 0, out var lease), Is.True);
                Assert.That(a.Reclaims, Is.EqualTo(1));
                Assert.That(b.Count, Is.EqualTo(1));
                Switch(budget, a, x, 0);
                Assert.That(a.Reopens, Is.EqualTo(1));
                Switch(budget, b, y, 0);
                Assert.That(b.Hits, Is.EqualTo(1));
                lease.Dispose();
                Assert.That(budget.CpuUsed, Is.Zero);
            }
            finally
            {
                budget.ReleaseInputs(a);
                budget.ReleaseInputs(b);
                x.EndReadRun();
                y.EndReadRun();
            }
        }

        [Test]
        public void IdenticalKeysDoNotCrossSessionsAndCloseReturnsOnlyOwnEntries()
        {
            var budget = new StreamBudget(32 * MiB, 0);
            var a = new StreamInputAccount();
            var b = new StreamInputAccount();
            var x = new Reader();
            var y = new Reader();
            try
            {
                x.Block(0, 4096);
                Switch(budget, a, x, 1);
                Switch(budget, b, y, 0);
                Assert.That(y.Active.Verified, Is.Null);
                y.Block(0, 4096);
                Switch(budget, b, y, 1);
                Assert.That(budget.BlockUsed, Is.EqualTo(a.Bytes + b.Bytes));
                budget.ReleaseInputs(a);
                budget.ReleaseInputs(a);
                Assert.That(budget.BlockUsed, Is.EqualTo(b.Bytes));
                Switch(budget, b, y, 0);
                Assert.That(b.Hits, Is.EqualTo(1));
                Assert.That(budget.InputUsed, Is.Zero);
            }
            finally
            {
                budget.ReleaseInputs(a);
                budget.ReleaseInputs(b);
                x.EndReadRun();
                y.EndReadRun();
            }
        }

        [TestCase(64, 1024)]
        [TestCase(4, 2 * 1024 * 1024 - 256)]
        public void RegistryAndBlockCapsEvictTheOldestEligibleInput(int capacity, int size)
        {
            var budget = new StreamBudget(256 * MiB, 0);
            var owner = new StreamInputAccount();
            var reader = new Reader();
            try
            {
                for (int i = 0; i <= capacity; ++i)
                {
                    reader.Block(i, size);
                    budget.BeginInputScan(owner, reader.Active.Verified);
                    for (int key = 0; key <= i; ++key) budget.MarkNeeded(owner, Block(key));
                    budget.Exchange(owner, reader, Block(i + 1));
                }
                Assert.That(owner.Count, Is.EqualTo(capacity));
                Assert.That(owner.Evictions, Is.EqualTo(1));
                Assert.That(budget.BlockUsed, Is.LessThanOrEqualTo(StreamBudget.BlockAllowance));
                budget.BeginInputScan(owner, null);
                budget.MarkNeeded(owner, Block(0));
                budget.MarkNeeded(owner, Block(1));
                budget.Exchange(owner, reader, Block(0));
                Assert.That(reader.Active.Verified, Is.Null);
                budget.Exchange(owner, reader, Block(1));
                Assert.That(reader.Active.Verified, Is.EqualTo(Block(1)));
                Assert.That(budget.CpuUsed, Is.Zero);
            }
            finally { budget.ReleaseInputs(owner); reader.EndReadRun(); }
        }

        [Test]
        public void HeadroomIsDomainWideAndBurstOnlyUsesUncommittedBytes()
        {
            Assert.That(StreamBudget.InputHeadroom(320 * MiB, true), Is.Zero);
            Assert.That(StreamBudget.InputHeadroom(352 * MiB, true), Is.EqualTo(32 * MiB));
            Assert.That(StreamBudget.InputHeadroom(352 * MiB, false), Is.EqualTo(8 * MiB));
            var b = new StreamBudget(448 * MiB, 0);
            Assert.That(b.InputLimit, Is.EqualTo(128 * MiB));
            Assert.That(b.TryReserve(360 * MiB, 0, out var lease), Is.True);
            Assert.That(b.InputLimit, Is.EqualTo(88 * MiB));
            lease.Dispose();
        }
    }
}
