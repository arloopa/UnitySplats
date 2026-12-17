// SPDX-License-Identifier: MIT

using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Gsplat.Streaming.Tests
{
    internal sealed class WebStreamCpuOrderTests
    {
        [Test]
        public void WebOrderYieldsAndKeepsLogicalTiesAcrossPages()
        {
            using var centers = new NativeArray<float3>(new[] {
                new float3(0, 0, -2), new float3(0, 0, -5),
                new float3(0, 0, -5), new float3(0, 0, -1)
            }, Allocator.Temp);
            using var order = new WebStreamCpuOrder(4);
            var job = order.Begin(new[] { new StreamCpuOrder.Slice(centers, 0, 2, 90),
                new StreamCpuOrder.Slice(centers, 2, 2, 4) }, Matrix4x4.identity, CancellationToken.None);
            order.Advance(1);
            Assert.That(job.IsCompleted, Is.False, "Starting a Web order must not finish the whole radix sort in one call.");
            for (int tick = 0; tick < 64 && !job.IsCompleted; ++tick)
                order.Advance(1);
            Assert.That(job.IsCompleted, Is.True);
            CollectionAssert.AreEqual(new uint[] { 91, 4, 90, 5 }, order.Order(job.GetAwaiter().GetResult()).ToArray());
        }

        [Test]
        public void WebOrderCancelsCooperativelyEvenWithZeroFrameWork()
        {
            using var center = new NativeArray<float3>(1, Allocator.Temp);
            using var order = new WebStreamCpuOrder(1);
            using var cancel = new CancellationTokenSource();
            var slices = new[] { new StreamCpuOrder.Slice(center, 0, 1, 13) };
            var job = order.Begin(slices, Matrix4x4.identity, cancel.Token);
            cancel.Cancel();
            order.Advance(0);
            Assert.That(job.IsCanceled, Is.True);
            job = order.Begin(slices, Matrix4x4.identity, CancellationToken.None);
            order.Advance(32);
            Assert.That(job.Result, Is.EqualTo(1));
            Assert.That(order.Order(1)[0], Is.EqualTo(13));
        }
    }
}
