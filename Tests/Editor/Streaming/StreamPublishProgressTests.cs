// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Threading.Tasks;
using Gsplat.Editor;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Gsplat.Tests
{
    [Category("SogP3")]
    public sealed class StreamPublishProgressTests
    {
        [UnityTest]
        public IEnumerator RequestBeforeHandoffCancelsAndAllowsRetry()
        {
            var early = StreamPublishProgress.RunAsync(async p =>
            {
                await Task.Yield();
                p.RequestCancel();
                p.BeginCommit();
                Assert.Fail("A cancelled bake must never enter its commit phase.");
            });
            while (!early.IsCompleted) yield return null;
            Assert.That(early.IsCanceled, Is.True, early.Exception?.ToString());

            // Go through the same scope again after cancellation. Once handoff starts, a stale
            // button click must not turn a successfully installed generation into a cancelled result.
            var retry = StreamPublishProgress.RunAsync(async p =>
            {
                await Task.Run(() => p.Report(StreamPublishStep.Baking, 1, 1));
                p.BeginCommit();
                p.RequestCancel();
                Assert.That(p.Token.IsCancellationRequested, Is.False);
            });
            while (!retry.IsCompleted) yield return null;
            Assert.That(retry.Status, Is.EqualTo(TaskStatus.RanToCompletion), retry.Exception?.ToString());
        }

        [UnityTest]
        public IEnumerator PublishFailureDoesNotBecomeSuccess()
        {
            var failed = StreamPublishProgress.RunAsync(async p =>
            {
                await Task.Yield();
                throw new InvalidOperationException("Injected publish failure");
            });
            while (!failed.IsCompleted) yield return null;
            Assert.That(failed.Exception?.GetBaseException().Message, Is.EqualTo("Injected publish failure"));
        }
    }
}
