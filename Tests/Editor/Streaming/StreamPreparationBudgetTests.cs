// SPDX-License-Identifier: MIT

using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace Gsplat.Tests
{
    public sealed class StreamPreparationBudgetTests
    {
        [Test]
        public void HashAllowanceSharesElapsedTimeWithPacking()
        {
            var budget = new StreamPreparationBudget();
            var reader = new object();
            Assert.That(budget.TryBegin(reader, 1), Is.True);
            budget.Charge(StreamPreparationBudget.TicksPerFrame);
            Assert.That(budget.TryBegin(reader, 1), Is.False);
            Assert.That(budget.TryBegin(reader, 1, hashing: true), Is.True);
            budget.Charge(StreamPreparationBudget.TicksPerFrame / 2);
            Assert.That(budget.TryBegin(reader, 1, hashing: true), Is.False);
        }

        [Test]
        public void BakedHashRespectsRawWorkAndWithdrawsAfterCancellation()
        {
            using var bytes = new Unity.Collections.NativeArray<byte>(70000, Unity.Collections.Allocator.Temp);
            using var cancel = new System.Threading.CancellationTokenSource();
            var budget = new StreamPreparationBudget();
            object raw = new();
            Assert.That(budget.TryBegin(raw, budget.PreviewFrame), Is.True);
            budget.Charge(2 * StreamPreparationBudget.TicksPerFrame);
            var transport = new UriStreamSource(new System.Uri("https://example.invalid/catalog.bin"),
                _ => System.Threading.Tasks.Task.CompletedTask) { Preparation = budget };
            System.Threading.Tasks.Task Cancel(System.Threading.CancellationToken token)
            {
                cancel.Cancel();
                return System.Threading.Tasks.Task.FromCanceled(token);
            }
            var failed = Formats.BakedStreamHash.ComputeAsync(bytes, bytes.Length, Cancel, cancel.Token, transport: transport);
            Assert.That(failed.IsCanceled, Is.True);
            budget.AdvancePreview();
            Assert.That(budget.TryBegin(raw, budget.PreviewFrame), Is.True);
            int yields = 0;
            System.Threading.Tasks.Task Resume(System.Threading.CancellationToken token)
            {
                ++yields;
                budget.AdvancePreview();
                return System.Threading.Tasks.Task.CompletedTask;
            }
            budget.Charge(2 * StreamPreparationBudget.TicksPerFrame);
            var actual = Formats.BakedStreamHash.ComputeAsync(bytes, bytes.Length, Resume, default, transport: transport);
            Assert.That(yields, Is.Positive);
            var expected = Formats.BakedStreamHash.ComputeAsync(bytes, bytes.Length, null, default);
            CollectionAssert.AreEqual(expected.Result, actual.Result);
        }

        [Test]
        public void OvershootStopsThisFrameOnlyAndTheOldestWaiterWins()
        {
            var budget = new StreamPreparationBudget();
            object a = new(), b = new();
            Assert.That(budget.TryBegin(a, 7), Is.True);
            budget.Charge(StreamPreparationBudget.TicksPerFrame - 1);
            Assert.That(budget.TryBegin(a, 7), Is.True);
            budget.Charge(20);
            Assert.That(budget.TryBegin(b, 7), Is.False);
            Assert.That(budget.TryBegin(a, 7), Is.False);
            Assert.That(budget.TryBegin(a, 8), Is.False);
            Assert.That(budget.TryBegin(b, 8), Is.True);
            Assert.That(budget.TryBegin(b, 8), Is.False);
            Assert.That(budget.TryBegin(a, 8), Is.True);
        }

        [Test]
        public void CanceledReaderCannotBlockAnotherDomainOrTheNextFrame()
        {
            var play = new StreamPreparationBudget();
            var preview = new StreamPreparationBudget();
            object a = new(), b = new();
            Assert.That(play.TryBegin(a, 2), Is.True);
            play.Charge(StreamPreparationBudget.TicksPerFrame);
            Assert.That(play.TryBegin(b, 2), Is.False);
            Assert.That(play.TryBegin(b, 2), Is.False);
            Assert.That(preview.TryBegin(b, 2), Is.True);
            play.Withdraw(b);
            Assert.That(play.TryBegin(a, 3), Is.True);
        }

        [Test]
        public void CoarseTimerHasAStepLimitAndWaitingDoesNotAllocate()
        {
            var budget = new StreamPreparationBudget();
            var reader = new object();
            for (int i = 0; i < 24; ++i)
                Assert.That(budget.TryBegin(reader, 0), Is.True);
            Assert.That(budget.TryBegin(reader, 0), Is.False);
            // The Mono thread byte counter can report zero even for allocating controls.
            Assert.That(() =>
            {
                for (int i = 1; i < 100; ++i)
                {
                    budget.TryBegin(reader, i);
                    budget.Charge(2 * StreamPreparationBudget.TicksPerFrame);
                    budget.TryBegin(reader, i);
                }
            }, Is.Not.AllocatingGCMemory());
        }
    }
}
