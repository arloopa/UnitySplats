// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Gsplat.Tests
{
    /// <summary>
    /// Verifies that the chunked parallel helpers keep per-element work identical to the serial
    /// path (bit-exact results), cover every index exactly once, and surface the first failure
    /// unwrapped.
    /// </summary>
    public class GsplatParallelTests
    {
        [TearDown]
        public void RestoreOptions()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 0;
        }

        static float Element(int i) => (float)Math.Sin(i * 0.001) * i - (i % 977) * 0.5f;

        [Test]
        public void ForRange_SerialAndParallel_ProduceIdenticalOutput()
        {
            const int count = 200_003;
            const int chunk = 4096;
            var serial = new float[count];
            var parallel = new float[count];

            GsplatDecodeOptions.UseParallelDecode = false;
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++) serial[i] = Element(i);
            }, null, null, chunk);

            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++) parallel[i] = Element(i);
            }, null, null, chunk);

            Assert.AreEqual(serial, parallel);
        }

        [Test]
        public void ForRange_CoversEveryIndexExactlyOnce()
        {
            const int count = 50_001;
            const int chunk = 1000;
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            var seen = new int[count];
            // No NUnit calls inside the parallel body: the assertion framework is not
            // thread-safe, and 50k cross-thread asserts are both slow and deadlock-prone.
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++)
                    System.Threading.Interlocked.Increment(ref seen[i]);
            }, null, null, chunk);
            for (int i = 0; i < count; i++)
                Assert.AreEqual(1, seen[i], $"index {i} covered {seen[i]} times");
        }

        [Test]
        public void ForRange_RethrowsFirstExceptionUnwrapped()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            var ex = Assert.Throws<InvalidOperationException>(() =>
                GsplatParallel.ForRange(100_000, (start, end) =>
                {
                    if (start == 20_000) throw new InvalidOperationException("boom");
                }, null, null, 1000));
            Assert.AreEqual("boom", ex.Message);
        }

        [Test]
        public void ForRange_SerialModeStillCoversRange()
        {
            GsplatDecodeOptions.UseParallelDecode = false;
            int calls = 0;
            GsplatParallel.ForRange(10, (start, end) =>
            {
                calls++;
                Assert.Less(start, end);
            });
            Assert.Greater(calls, 0);
        }

        [Test]
        public void Invoke_RunsAllActions_RethrowsUnwrapped()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            int done = 0;
            GsplatParallel.Invoke(() => System.Threading.Interlocked.Increment(ref done),
                                   () => System.Threading.Interlocked.Increment(ref done));
            Assert.AreEqual(2, done);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                GsplatParallel.Invoke(() => { }, () => throw new InvalidOperationException("bang")));
            Assert.AreEqual("bang", ex.Message);
        }

        [Test]
        public void ResolveWorkerCount_RespectsOptions()
        {
            GsplatDecodeOptions.UseParallelDecode = false;
            Assert.AreEqual(1, GsplatParallel.MaxWorkers);

            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 5;
            Assert.AreEqual(5, GsplatParallel.MaxWorkers);

            GsplatDecodeOptions.MaxDecodeWorkers = 0;
            Assert.That(GsplatParallel.MaxWorkers, Is.InRange(1, 16));
        }
    }
}