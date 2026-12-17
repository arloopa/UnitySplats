// SPDX-License-Identifier: MIT

using System.Threading;
using Gsplat.Streaming;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Gsplat.Tests
{
    public sealed class StreamCpuOrderTests
    {
        [Test]
        public void ReusedSlicesIgnoreOldTailAcrossThreadedAndCooperativeOrders()
        {
            using var centers = new NativeArray<float3>(new[] { new float3(0, 0, -1) }, Allocator.Temp);
            using var cpu = new StreamCpuOrder(3);
            using var web = new WebStreamCpuOrder(3);
            var slices = new System.Collections.Generic.List<StreamCpuOrder.Slice>();
            foreach (int count in new[] { 3, 1, 2 })
            {
                slices.Clear();
                for (int i = 0; i < count; ++i)
                    slices.Add(new StreamCpuOrder.Slice(centers, 0, 1, (uint)((count + i) * 4096)));
                var job = web.Begin(slices, Matrix4x4.identity, default);
                for (int step = 0; step < 100 && !job.IsCompleted; ++step) web.Advance(16);
                Assert.That(job.IsCompleted, Is.True);
                Assert.That(job.Result, Is.EqualTo(count));
                Assert.That(cpu.Sort(slices, Matrix4x4.identity, default), Is.EqualTo(count));
                CollectionAssert.AreEqual(cpu.Order(count).ToArray(), web.Order(count).ToArray());
            }
        }

        [Test]
        public void CancelledGatherCannotLeakIntoDisjointRangesOfSameLength()
        {
            using var centers = new NativeArray<float3>(new[]
            {
                new float3(0, 0, -90), new float3(0, 0, -3), new float3(0, 0, -8),
                new float3(0, 0, -70), new float3(0, 0, -8), new float3(0, 0, -1)
            }, Allocator.Temp);
            using var web = new WebStreamCpuOrder(4);
            using var cpu = new StreamCpuOrder(4);
            using var cancel = new CancellationTokenSource();
            var old = new[] { new StreamCpuOrder.Slice(centers, 0, 4, 8192) };
            var previous = web.Begin(old, Matrix4x4.identity, cancel.Token);
            web.Advance(2);
            cancel.Cancel();
            web.Advance(0);
            Assert.That(previous.IsCanceled, Is.True);

            // Two visible runs share a page. The skipped points sort earlier
            // than any selected point, so sorting the entire page would change the result.
            var ranges = new[]
            {
                new StreamCpuOrder.Slice(centers, 1, 2, 4097),
                new StreamCpuOrder.Slice(centers, 4, 2, 4100)
            };
            var job = web.Begin(ranges, Matrix4x4.identity, default);
            for (int i = 0; i < 100 && !job.IsCompleted; ++i) web.Advance(1);
            Assert.That(job.IsCompleted, Is.True);
            Assert.That(job.Result, Is.EqualTo(4));
            Assert.That(cpu.Sort(ranges, Matrix4x4.identity, default), Is.EqualTo(4));
            var expected = new uint[] { 4098, 4100, 4097, 4101 };
            CollectionAssert.AreEqual(expected, cpu.Order(4).ToArray());
            CollectionAssert.AreEqual(expected, web.Order(4).ToArray());
        }

        [Test]
        public void UnownedOrderCannotBypassPhysicalIdChecks()
        {
            using var renderer = new GsplatStreamRendererImpl(4, 1, 0, false, Shader.Find("Gsplat/Standard"));
            using var centers = new NativeArray<float3>(2, Allocator.Temp);
            using var core = new NativeArray<uint3>(2, Allocator.Temp);
            Assert.That(renderer.TryAcquireSlot(out int slot), Is.True);
            Assert.That(renderer.TryUploadPage(slot, centers, core, default, default, default, 2), Is.True);
            var view = Matrix4x4.identity;
            Assert.That(renderer.TryPublishOrder(default, 2, default, view, 1),
                Is.EqualTo(GsplatStreamRendererImpl.PublishResult.InvalidMapping));
            var ids = new NativeArray<uint>(new uint[] { 1, 2 }, Allocator.Temp);
            using var lifetime = ids;
            Assert.That(renderer.TryPublish(ids, default, view, 1), Is.False);
            ids[1] = uint.MaxValue;
            Assert.That(renderer.TryPublish(ids, default, view, 1), Is.False);
            ids[1] = 0;
            Assert.That(renderer.TryPublish(ids, default, view, 1), Is.True);
        }

        [Test]
        public void OrderInterleavesFilesAndSkipsPadding()
        {
            using var a = new NativeArray<float3>(new[] { new float3(0, 0, -30), new float3(0, 0, -10) }, Allocator.Temp);
            using var b = new NativeArray<float3>(new[] { new float3(0, 0, -20), new float3(0, 0, -40) }, Allocator.Temp);
            using var sorter = new StreamCpuOrder(3);
            var slices = new[] { new StreamCpuOrder.Slice(a, 0, 2, 4096), new StreamCpuOrder.Slice(b, 0, 1, 8192) };
            int count = sorter.Sort(slices, Matrix4x4.identity, default);
            Assert.That(sorter.Order(count).ToArray(), Is.EqualTo(new uint[] { 4096, 8192, 4097 }));
        }

        [TestCase(4096u, 8192u)]
        [TestCase(8192u, 4096u)]
        public void EqualDepthFollowsLogicalOrderNotSlotOrder(uint firstSlot, uint secondSlot)
        {
            using var centers = new NativeArray<float3>(new[] { new float3(1, 2, -5) }, Allocator.Temp);
            using var sorter = new StreamCpuOrder(2);
            var slices = new[]
            {
                new StreamCpuOrder.Slice(centers, 0, 1, firstSlot),
                new StreamCpuOrder.Slice(centers, 0, 1, secondSlot)
            };
            int count = sorter.Sort(slices, Matrix4x4.identity, default);
            Assert.That(sorter.Order(count).ToArray(), Is.EqualTo(new[] { firstSlot, secondSlot }));
        }
    }
}
