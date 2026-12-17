// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Gsplat.Formats;
using Gsplat.Streaming;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;

namespace Gsplat.Tests
{
    internal sealed class StreamRenderGraphAcceptanceTests
    {
        const int StreamLayer = 28;
        const int StaticLayer = 29;
        const int TimeoutSeconds = 25;
        const int PixelSize = 65;
        // Test Framework reconstructs the coroutine's fixture instance across EnterPlayMode. Only
        // create and use this context in Play Mode; do not retain pre-reload fixture instance fields.
        static TestWorld s_world;

        [UnitySetUp]
        public IEnumerator EnterRenderGraphPlayMode()
        {
            // Yield before the actual test iterator is created. EnterPlayMode reloads managed
            // assemblies; placing it inside a test loses the iterator's captured predicate locals.
            if (!Application.isPlaying)
                yield return new EnterPlayMode();
        }

        [UnityTest]
        public IEnumerator RG2_RawSh3RetainsViewDependentColorOnGpuRadix()
        {
            RequireD3D12();
            if (!GsplatSorter.Instance.GpuSortEnabled)
                Assert.Ignore("This Play Mode test needs the package's real wave radix path.");
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("Raw SH3 GPU radix camera", 1 << StreamLayer, primary: true);
            var stream = w.MakeStream(w.WriteDirectionalFixture(), 1, 2, "Raw SH3 stream", Vector3.zero);
            yield return TaskDone(w.LastOpen, "raw SH3 open");
            Assert.That(stream.AcceptanceRenderer.UsesGpuOrder, Is.True);
            Assert.That(stream.AcceptanceRenderer.Sh3, Is.Not.Null, "Upload and draw must have a genuine third-band plane.");

            Vector3 point = new(0, 0, 3);
            yield return Wait(() => stream.GetProgress().WholeCoarseReady && w.Read(camera, point).g > 0.20f,
                "raw SH3 first view submitted and drawn");
            Color first = w.Read(camera, point);
            camera.transform.SetPositionAndRotation(new Vector3(0, 0, 6), Quaternion.Euler(0, 180, 0));
            yield return Wait(() =>
            {
                Color reverse = w.Read(camera, point);
                return reverse.g > 0.20f && Mathf.Abs(first.r - reverse.r) > 0.35f;
            }, "raw SH3 opposite view changes the rendered color");
            Color second = w.Read(camera, point);
            Assert.That(second.g, Is.EqualTo(first.g).Within(0.12f));
            Assert.That(second.b, Is.EqualTo(first.b).Within(0.12f));
            yield return TaskDone(stream.CloseAsync(), "submit and retire the raw SH3 stream");
        }


        [UnityTest]
        public IEnumerator RG2_SettledCutUsesRebuiltInstanceMeshWithoutRepublishing()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("Instance stride probe", 1 << StreamLayer, primary: true);
            var pool = w.MakePool();
            uint previousSize = w.Settings.SplatInstanceSize;
            var validate = typeof(GsplatSettings).GetMethod("OnValidate",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.That(validate, Is.Not.Null);
            void SetSize(uint size)
            {
                w.Settings.SplatInstanceSize = size;
                validate.Invoke(w.Settings, null);
            }

            try
            {
                SetSize(2);
                Assert.That(pool.TryAcquireSlot(out int first), Is.True);
                Assert.That(pool.TryAcquireSlot(out int last), Is.True);
                Upload(pool, first, Color.red, -0.52f);
                Upload(pool, last, Color.green, 0.52f);
                using (var ids = new NativeArray<uint>(new[]
                    { (uint)(first * pool.PageCapacity), (uint)(last * pool.PageCapacity) }, Allocator.Temp))
                    Assert.That(pool.TryPublish(ids, new Bounds(new Vector3(0, 0, 3), Vector3.one * 12),
                        Matrix4x4.identity, 1 << StreamLayer), Is.True);
                var snapshot = pool.CurrentSnapshot;
                var tail = new Vector3(0.52f, 0, 3);
                yield return Wait(() => Near(w.Read(camera, tail), Color.green), "second splat in the first instance");

                // Moving the camera forces a different readback pixel: the previous frame cannot
                // satisfy the check when a stale one-instance draw silently drops the second splat.
                SetSize(1);
                camera.transform.position = new Vector3(0, 0.8f, 0);
                yield return Wait(() => Near(w.Read(camera, tail), Color.green), "second splat in its own instance");
                Assert.That(pool.CurrentSnapshot, Is.SameAs(snapshot));
            }
            finally
            {
                SetSize(previousSize);
            }
        }

        [UnityTest]
        public IEnumerator RG2_Sh3ColorChangesWithViewOnRealRenderGraph()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("SH3 view-direction probe", 1 << StreamLayer, primary: true);
            var pool = w.MakePool(shDegree: 3);
            Assert.That(pool.TryAcquireSlot(out int slot), Is.True);
            Vector3 point = new(0, 0, 3);
            UploadDirectionalSh3(pool, slot);
            Publish(pool, slot);

            yield return Wait(() => w.Read(camera, point).g > 0.20f, "first SH3 view rendered");
            Color first = w.Read(camera, point);

            // Odd-degree Y(3,0) flips sign on the opposite side. All other SH coefficients are
            // zero; green is a same-pixel coverage control, so alpha or sorting cannot fake this.
            camera.transform.SetPositionAndRotation(new Vector3(0, 0, 6), Quaternion.Euler(0, 180, 0));
            yield return Wait(() =>
            {
                Color reverse = w.Read(camera, point);
                return reverse.g > 0.20f && Mathf.Abs(first.r - reverse.r) > 0.35f;
            }, "opposite views resolve different SH3 red values");
            Color second = w.Read(camera, point);
            Assert.That(second.g, Is.EqualTo(first.g).Within(0.12f));
            Assert.That(second.b, Is.EqualTo(first.b).Within(0.12f));
        }

        static void UploadDirectionalSh3(GsplatStreamRendererImpl pool, int slot)
        {
            var key = new PageKey(0, 0);
            using var page = new PreparedStreamPage(key, 1, 3, false);
            SogStreamRawPagePacker.PackPage(key, 1, pool.PageCapacity, 3, false,
                static (uint _, out SogStreamRawSplat splat, Span<float> sh) =>
                {
                    splat = new SogStreamRawSplat(new Vector3(0, 0, 3), Vector3.zero, 255,
                        Quaternion.identity, Vector3.one * -2.2f);
                    sh.Clear();
                    sh[11 * 3] = 0.45f;
                }, page.Writable);
            Assert.That(pool.TryUploadPage(slot, page.Centers, page.Core, page.Sh1, page.Sh2, page.Sh3, 1), Is.True);
        }


        [UnityTest]
        public IEnumerator RG2_SetupFailureReturnsOnlyItsOwnBorrows()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var first = w.MakePool();
            var second = w.MakePool();
            foreach (var pool in new[] { first, second })
            {
                Assert.That(pool.TryAcquireSlot(out int slot), Is.True);
                Upload(pool, slot, Color.white);
                Publish(pool, slot);
            }

            var prior = first.CurrentSnapshot;
            var other = second.CurrentSnapshot;
            Assert.That(w.Borrow(prior), Is.True);
            try
            {
                var candidates = new List<GsplatStreamRendererImpl.Snapshot> { null, prior, other };
                Assert.Throws<InvalidOperationException>(() =>
                {
                    using var setup = new GsplatStreamRendererImpl.GraphSetupBorrows(candidates);
                    Assert.That(setup.Reserve(), Is.EqualTo(2));
                    Assert.That(prior.PendingGraphReferences, Is.EqualTo(2));
                    Assert.That(other.PendingGraphReferences, Is.EqualTo(1));
                    // An import or a later pass builder can throw before any graph delegate executes.
                    throw new InvalidOperationException("injected graph setup failure");
                });

                Assert.That(second.TryFinishClose(), Is.True, "The failed setup must not pin an unrelated session.");
                Assert.That(prior.PendingGraphReferences, Is.EqualTo(1));
                Assert.That(first.TryFinishClose(), Is.False, "Rollback must not consume an older camera's borrow.");
            }
            finally
            {
                w.ReturnBorrow(prior);
            }
            Assert.That(first.TryFinishClose(), Is.True);
            yield break;
        }

        [UnityTest]
        public IEnumerator RG2_LateConsumerAndSlotRetirement()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("Primary late-consumption probe", 1 << StreamLayer, primary: true);
            var pool = w.MakePool();
            Assert.That(pool.TryAcquireSlot(out int oldSlot), Is.True);
            Upload(pool, oldSlot, new Color32(255, 0, 0, 255));
            Publish(pool, oldSlot);
            var old = pool.CurrentSnapshot;
            yield return Wait(() => old.Submitted && Near(w.Read(camera, new Vector3(0, 0, 3)), Color.red),
                "the actual RenderGraph submitted a red snapshot");

            // The synthetic extra graph borrow uses the production reference operation on an actually
            // submitted snapshot. D3D12 is still responsible for the real GPU fence, not an N-frame timeout.
            Assert.That(w.Borrow(old), Is.True);
            bool borrowed = true;
            try
            {
                Assert.That(pool.TryAcquireSlot(out int nextSlot), Is.True);
                Upload(pool, nextSlot, new Color32(0, 255, 0, 255));
                Publish(pool, nextSlot);
                pool.ReleaseSlot(oldSlot);
                for (int i = 0; i < 4; ++i)
                {
                    yield return null;
                    Assert.That(pool.TryAcquireSlot(out _), Is.False, "a late graph owner still holds the old slot");
                    Assert.That(old.CanRetire, Is.False);
                }

                var oldCore = new uint3[1];
                pool.Core.GetData(oldCore, 0, oldSlot * pool.PageCapacity, 1);
                Assert.That(oldCore[0].x, Is.EqualTo(0xFF0000FFu), "old graph's red material plane was overwritten");
                Assert.That(w.Read(camera, new Vector3(0, 0, 3)).g, Is.GreaterThan(0.55f), "new snapshot remains drawable");

                w.ReturnBorrow(old);
                borrowed = false;
                yield return Wait(() => old.CanRetire && pool.FreeSlotCount == 1, "graph reference and recorded GPU fence retirement");
                Assert.That(pool.TryAcquireSlot(out int reused), Is.True);
                Assert.That(reused, Is.EqualTo(oldSlot), "reallocation must exercise the exact released physical slot");
                Upload(pool, reused, new Color32(0, 0, 255, 255));
                Publish(pool, reused);
                yield return Wait(() => Near(w.Read(camera, new Vector3(0, 0, 3)), Color.blue),
                    "reused slot draws the new color, not a stale red draw");
            }
            finally
            {
                if (borrowed)
                    w.ReturnBorrow(old);
            }
            Debug.Log("[Gsplat RG] D3D12 late graph owner released; observed passed GPU fence and exact-slot blue.");
        }

        [UnityTest]
        public IEnumerator RG2_OrderRingWaitNoResort()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("Static order-ring camera", 1 << StreamLayer, primary: true);
            var stream = w.MakeStream(w.SingleLeafManifest, 1, 2, "order-ring session", Vector3.zero, gateFine: true);
            stream.AcceptanceForceCpuSort = true;
            yield return TaskDone(w.LastOpen, "open");
            yield return Wait(() => stream.AcceptanceReadState().CoarseReady &&
                stream.AcceptanceRenderer?.CurrentSnapshot?.Submitted == true, "initial stationary coarse snapshot");
            var pool = stream.AcceptanceRenderer;
            var first = pool.CurrentSnapshot;
            GsplatStreamRendererImpl.Snapshot second = null;
            bool firstHeld = w.Borrow(first);
            bool secondHeld = false;
            try
            {
                Assert.That(firstHeld, Is.True);
                // Translation alone only adds a constant to the depth keys. Yaw changes the
                // depth axis and exercises a new CPU order for the same point selection.
                camera.transform.rotation = Quaternion.Euler(0, 6, 0);
                yield return Wait(() => pool.CurrentSnapshot is { Submitted: true } s && s != first,
                    "second snapshot from the same attributes");
                second = pool.CurrentSnapshot;
                secondHeld = w.Borrow(second);
                Assert.That(secondHeld, Is.True);
                camera.transform.rotation = Quaternion.Euler(0, 12, 0);
                yield return Wait(() => pool.CurrentSnapshot is { Submitted: true } s && s != second,
                    "all three distinct order resources are occupied");
                var third = pool.CurrentSnapshot;
                Assert.That(first.OrderBuffer, Is.Not.SameAs(second.OrderBuffer));
                Assert.That(first.OrderBuffer, Is.Not.SameAs(third.OrderBuffer));
                Assert.That(second.OrderBuffer, Is.Not.SameAs(third.OrderBuffer));
                var before = stream.AcceptanceReadState();

                // Pose changes once to request another order, then stays frozen until a retained order retires.
                // No new attribute upload can explain advancement because fine is gated through the whole test.
                var finalPose = Quaternion.Euler(0, 18, 0);
                camera.transform.rotation = finalPose;
                yield return Wait(() => stream.AcceptanceReadState().PendingPublish,
                    "original sort completes while every order item is held");
                var blocked = stream.AcceptanceReadState();
                Assert.That(blocked.Sequence, Is.EqualTo(before.Sequence));
                Assert.That(blocked.SortStarts, Is.EqualTo(before.SortStarts + 1));
                for (int i = 0; i < 4; ++i)
                {
                    yield return null;
                    var frame = stream.AcceptanceReadState();
                    Assert.That(frame.Sequence, Is.EqualTo(blocked.Sequence));
                    Assert.That(frame.SortStarts, Is.EqualTo(blocked.SortStarts));
                    Assert.That(w.Read(camera, new Vector3(0, 0, 3)).g, Is.GreaterThan(0.55f),
                        "old green coverage disappears while sorted data waits for its order ring");
                }

                w.ReturnBorrow(first);
                firstHeld = false;
                yield return Wait(() => first.CanRetire && stream.AcceptanceReadState().Sequence > blocked.Sequence,
                    "fixed camera publishes the original order after true retirement");
                var published = stream.AcceptanceReadState();
                Assert.That(camera.transform.rotation, Is.EqualTo(finalPose));
                Assert.That(published.SortStarts, Is.EqualTo(blocked.SortStarts));
                Assert.That(published.RequestStarts, Is.EqualTo(before.RequestStarts));
                Assert.That(published.PendingPublish, Is.False);
                Assert.That(pool.CurrentSnapshot.OrderBuffer, Is.SameAs(first.OrderBuffer));
            }
            finally
            {
                if (firstHeld)
                    w.ReturnBorrow(first);
                if (secondHeld)
                    w.ReturnBorrow(second);
            }
            Debug.Log("[Gsplat RG] D3D12 order ring reused original completed sort after releasing a real snapshot.");
        }

        [UnityTest]
        public IEnumerator RG3_StaticMergeAndTwoCameras()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var main = w.MakeCamera("Ordinary/stream primary", (1 << StaticLayer) | (1 << StreamLayer), primary: true);
            var secondary = w.MakeCamera("Static-only second camera", 1 << StaticLayer, primary: false);
            w.Settings.EnableGlobalSort = true;
            if (!GsplatSorter.Instance.GpuSortEnabled)
                Assert.Ignore("D3D12 ordinary GPU radix/cross-renderer sort is inactive on this device.");

            var a = w.MakeOrdinary(new Vector3(-0.45f, 0.62f, 0));
            var b = w.MakeOrdinary(new Vector3(0.45f, 0.62f, 0));
            yield return Wait(() => GsplatSorter.Instance.GlobalRenderEnabled &&
                w.Read(main, new Vector3(-0.45f, 0.62f, 3f)).r > 0.55f &&
                w.Read(secondary, new Vector3(0.45f, 0.62f, 3f)).r > 0.55f, "two ordinary merged Spark captures");
            var aResource = a.SorterResource;
            var bResource = b.SorterResource;
            const int cadence = 16;
            int baselineSortFrames = 0;
            for (int i = 0; i < cadence; ++i)
            {
                yield return null;
                if (a.ComputeSortRequired)
                    ++baselineSortFrames;
            }

            var stream = w.MakeStream(w.SingleLeafManifest, 1, 2, "coexisting stream", Vector3.zero, gateFine: true);
            yield return TaskDone(w.LastOpen, "mixed scene stream open");
            yield return Wait(() => stream.AcceptanceReadState().CoarseReady &&
                w.Read(main, new Vector3(0, 0, 3)).g > 0.55f, "main camera sees both systems");
            Assert.That(w.Read(secondary, new Vector3(0, 0, 3)).maxColorComponent, Is.LessThan(0.19f),
                "camera layer filter must hide the stream independently from ordinary splats");
            AssertOrdinaryMerge();
            stream.AcceptanceAllowShard(0);
            yield return Wait(() => w.Read(main, new Vector3(0, 0, 3)).r > 0.55f,
                "stationary stream changes LOD without destroying ordinary draws");
            int mixedSortFrames = 0;
            for (int i = 0; i < cadence; ++i)
            {
                yield return null;
                AssertOrdinaryMerge();
                if (a.ComputeSortRequired)
                    ++mixedSortFrames;
            }
            Assert.That(Math.Abs(mixedSortFrames - baselineSortFrames), Is.LessThanOrEqualTo(1),
                "ordinary refresh cadence changed after a streamed publication");
            yield return TaskDone(stream.CloseAsync(), "mixed scene stream close");
            yield return Wait(() => w.Read(main, new Vector3(0, 0, 3)).maxColorComponent < 0.19f,
                "closing stream clears only its own pixels");
            AssertOrdinaryMerge();
            Debug.Log($"[Gsplat RG] D3D12 two-camera merge and layers; ordinary sort frames {baselineSortFrames}/{mixedSortFrames} of {cadence}.");

            void AssertOrdinaryMerge()
            {
                Assert.That(GsplatSorter.Instance.GlobalRenderEnabled, Is.True);
                Assert.That(a.SorterResource, Is.SameAs(aResource));
                Assert.That(b.SorterResource, Is.SameAs(bResource));
                Assert.That(w.Read(main, new Vector3(-0.45f, 0.62f, 3f)).r, Is.GreaterThan(0.55f));
                Assert.That(w.Read(secondary, new Vector3(0.45f, 0.62f, 3f)).r, Is.GreaterThan(0.55f));
            }
        }

        [UnityTest]
        public IEnumerator RG4_PartialCapacityAndTwoLiveSessions()
        {
            RequireD3D12();
            var w = s_world = new TestWorld();
            var camera = w.MakeCamera("Capacity/coverage probe", 1 << StreamLayer, primary: true);
            var baseline = GsplatStreamRenderer.AcceptanceReadBudget();

            var partial = w.MakeStream(w.TwoLeafManifest, 1, 1, "one-page hard ceiling", Vector3.zero);
            yield return TaskDone(w.LastOpen, "partial pool");
            yield return Wait(() => partial.AcceptanceReadState().Covered == 1 &&
                partial.AcceptanceReadState().FirstDrawSubmitted, "one whole coarse member still reaches the real draw");
            for (int i = 0; i < 8; ++i)
            {
                yield return null;
                var s = partial.AcceptanceReadState();
                Assert.That(s.Covered, Is.EqualTo(1));
                Assert.That(s.Required, Is.EqualTo(2));
                Assert.That(s.Target, Is.EqualTo(1));
                Assert.That(s.CoarseReady, Is.False);
                Assert.That(partial.Diagnostic, Is.Not.Null.And.Not.Empty);
                bool leftDraw = w.Read(camera, new Vector3(-0.52f, 0, 3)).r > 0.44f;
                bool rightDraw = w.Read(camera, new Vector3(0.52f, 0, 3)).g > 0.44f;
                Assert.That(leftDraw ^ rightDraw, Is.True, "one cap-limited region should remain visibly drawable");
            }
            yield return TaskDone(partial.CloseAsync(), "partial retirement");
            AssertBudget(baseline.CpuUsed, baseline.GpuUsed);

            var a = w.MakeStream(w.TwoLeafManifest, 1, 2, "concurrent A", new Vector3(0, 0.58f, 0));
            var openA = w.LastOpen;
            var b = w.MakeStream(w.TwoLeafManifest, 1, 2, "concurrent B", new Vector3(0, -0.58f, 0));
            var openB = w.LastOpen;
            yield return TaskDone(Task.WhenAll(openA, openB), "concurrent independent pools");
            yield return Wait(() =>
                a.AcceptanceReadState().CoarseReady && a.AcceptanceReadState().FirstDrawSubmitted &&
                b.AcceptanceReadState().CoarseReady && b.AcceptanceReadState().FirstDrawSubmitted &&
                w.Read(camera, new Vector3(-0.52f, 0.58f, 3)).r > 0.44f &&
                w.Read(camera, new Vector3(0.52f, -0.58f, 3)).g > 0.44f,
                "each session made progress through real independent RenderGraph draws");
            foreach (var s in new[] { a.AcceptanceReadState(), b.AcceptanceReadState() })
            {
                Assert.That(s.Covered, Is.EqualTo(2));
                Assert.That(s.CpuUsed, Is.InRange(0L, s.CpuLimit));
                Assert.That(s.GpuUsed, Is.InRange(0L, s.GpuLimit));
            }
            yield return TaskDone(Task.WhenAll(a.CloseAsync(), b.CloseAsync()), "concurrent close");
            AssertBudget(baseline.CpuUsed, baseline.GpuUsed);
            Debug.Log("[Gsplat RG] D3D12 physical single-slot partial visibility, two concurrent complete sessions and restored byte ledger.");
        }

        [UnityTearDown]
        public IEnumerator RetireAndLeavePlayMode()
        {
            if (s_world != null)
            {
                yield return s_world.Retire();
                s_world = null;
            }
            if (Application.isPlaying)
                yield return new ExitPlayMode();
        }

        static void RequireD3D12()
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12 || !SystemInfo.supportsGraphicsFence)
                Assert.Ignore($"Actual D3D12 GraphicsBuffer/GraphicsFence required; got {SystemInfo.graphicsDeviceType}.");
            if (GraphicsSettings.currentRenderPipeline?.GetType().Name != "UniversalRenderPipelineAsset")
                Assert.Ignore("The acceptance scene requires the active project's URP RenderGraph pipeline.");
            Debug.Log($"[Gsplat RG] device={SystemInfo.graphicsDeviceName}, api={SystemInfo.graphicsDeviceType}");
        }

        static IEnumerator Wait(Func<bool> ready, string stage)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + TimeoutSeconds;
            while (!ready())
            {
                if (Time.realtimeSinceStartupAsDouble >= deadline)
                    Assert.Fail("D3D12 acceptance timeout: " + stage);
                // Unlike WaitForEndOfFrame, yielding null continues in a batch-mode Editor. Statements using
                // pixels only accept actual completed image readbacks (not the passage of the wait itself).
                yield return null;
            }
        }

        static IEnumerator TaskDone(Task task, string stage)
        {
            yield return Wait(() => task.IsCompleted, stage);
            task.GetAwaiter().GetResult();
        }

        static void Upload(GsplatStreamRendererImpl pool, int slot, Color32 color, float x = 0f)
        {
            byte scale = SogStreamQuantization.EncodeSogLogScale(-2.2f);
            uint scaleWord = scale | ((uint)scale << 8) | ((uint)scale << 16);
            uint colorWord = color.r | ((uint)color.g << 8) | ((uint)color.b << 16) | ((uint)color.a << 24);
            using var centers = new NativeArray<float3>(new[] { new float3(x, 0, 3) }, Allocator.Temp);
            using var core = new NativeArray<uint3>(new[] { new uint3(colorWord, 0x00008080u, scaleWord) }, Allocator.Temp);
            Assert.That(pool.TryUploadPage(slot, centers, core, default, default, default, 1), Is.True);
        }

        static void Publish(GsplatStreamRendererImpl pool, int slot)
        {
            using var ids = new NativeArray<uint>(new[] { (uint)(slot * pool.PageCapacity) }, Allocator.Temp);
            Assert.That(pool.TryPublish(ids, new Bounds(new Vector3(0, 0, 3), Vector3.one * 12),
                Matrix4x4.identity, 1 << StreamLayer), Is.True);
        }

        static bool Near(Color raw, Color expected) =>
            Mathf.Abs(raw.r - expected.r) < 0.30f && Mathf.Abs(raw.g - expected.g) < 0.30f &&
            Mathf.Abs(raw.b - expected.b) < 0.30f;

        static void AssertBudget(long cpu, long gpu)
        {
            var current = GsplatStreamRenderer.AcceptanceReadBudget();
            Assert.That(current.CpuUsed, Is.EqualTo(cpu));
            Assert.That(current.GpuUsed, Is.EqualTo(gpu));
        }

        sealed class TestWorld
        {
            const string Zero = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw==";
            const string QuaternionWebp = "UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAEAdQwAIWsPyBiOh/AAA=";
            const string Red = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQGf0PRET/Aw==";
            const string Green = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAeQEf0PRET/Aw==";
            readonly List<GameObject> m_objects = new();
            readonly List<Camera> m_cameras = new();
            readonly List<Camera> m_suspended = new();
            readonly List<RenderTexture> m_textures = new();
            readonly List<GsplatStreamRendererImpl> m_pools = new();
            readonly List<GsplatStreamRendererImpl.Snapshot> m_extraGraphOwners = new();
            readonly List<GsplatStreamRenderer> m_streams = new();
            readonly List<GsplatAsset> m_assets = new();
            readonly Texture2D m_readback = new(1, 1, TextureFormat.RGBAFloat, false, true);
            readonly string m_folder;
            readonly bool m_enableGlobalSort;
            readonly int m_initialTarget;

            internal readonly GsplatSettings Settings;
            internal readonly string SingleLeafManifest;
            internal readonly string TwoLeafManifest;
            internal Task LastOpen { get; private set; }

            internal TestWorld()
            {
                foreach (var camera in Camera.allCameras)
                {
                    if (camera.cameraType != CameraType.Game || !camera.enabled)
                        continue;
                    m_suspended.Add(camera);
                    camera.enabled = false;
                }

                Settings = GsplatSettings.Instance;
                m_enableGlobalSort = Settings.EnableGlobalSort;
                m_initialTarget = Settings.StreamedLodTargetSplats;
                m_folder = Path.Combine(Application.temporaryCachePath, "GsplatRG-" + Guid.NewGuid().ToString("N"));
                SingleLeafManifest = WriteFixture(Path.Combine(m_folder, "One"), false);
                TwoLeafManifest = WriteFixture(Path.Combine(m_folder, "Two"), true);
            }

            internal Camera MakeCamera(string name, int mask, bool primary)
            {
                var go = MakeObject(name, 0, Vector3.zero);
                if (primary)
                    go.tag = "MainCamera";
                var camera = go.AddComponent<Camera>();
                camera.cullingMask = mask;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.allowMSAA = false;
                camera.allowHDR = false;
                camera.fieldOfView = 58f;
                var rt = new RenderTexture(PixelSize, PixelSize, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                camera.targetTexture = rt;
                m_cameras.Add(camera);
                m_textures.Add(rt);
                return camera;
            }

            internal GsplatStreamRendererImpl MakePool(int shDegree = 0)
            {
                var shader = Shader.Find("Gsplat/Standard");
                Assert.That(shader, Is.Not.Null);
                var p = new GsplatStreamRendererImpl(4, 2, shDegree, false, shader);
                m_pools.Add(p);
                return p;
            }

            internal GsplatStreamRenderer MakeStream(
                string manifest, int target, int maxSlots, string name, Vector3 position, bool gateFine = false)
            {
                Settings.StreamedLodTargetSplats = target;
                var s = MakeObject(name, StreamLayer, position).AddComponent<GsplatStreamRenderer>();
                s.AcceptanceSetCapacityCap(maxSlots, 4);
                if (gateFine)
                    s.AcceptanceBlockShard(0);
                m_streams.Add(s);
                LastOpen = s.OpenAsync(manifest);
                return s;
            }

            internal GsplatRenderer MakeOrdinary(Vector3 offset)
            {
                string dir = Path.Combine(Path.GetDirectoryName(SingleLeafManifest), "fineL");
                var asset = GsplatRuntimeLoader.LoadUnpackedSog(File.ReadAllText(Path.Combine(dir, "meta.json")),
                    image => File.ReadAllBytes(Path.Combine(dir, image)));
                m_assets.Add(asset);
                var ordinary = MakeObject("Ordinary Spark", StaticLayer, offset).AddComponent<GsplatRenderer>();
                ordinary.GsplatAsset = asset;
                ordinary.SortMode = GsplatRenderer.GsplatSortMode.SortEveryNFrames;
                ordinary.SortRefreshRate = 4;
                ordinary.GammaToLinear = QualitySettings.activeColorSpace == ColorSpace.Linear;
                return ordinary;
            }

            GameObject MakeObject(string name, int layer, Vector3 position)
            {
                var go = new GameObject(name) { layer = layer };
                go.transform.position = position;
                m_objects.Add(go);
                return go;
            }

            internal Color Read(Camera camera, Vector3 point)
            {
                var target = camera.targetTexture;
                if (!target.IsCreated())
                    return Color.black;
                var pixel = camera.WorldToViewportPoint(point);
                int x = Mathf.Clamp((int)(pixel.x * PixelSize), 0, PixelSize - 1);
                int y = Mathf.Clamp((int)(pixel.y * PixelSize), 0, PixelSize - 1);
                var prior = RenderTexture.active;
                try
                {
                    RenderTexture.active = target;
                    m_readback.ReadPixels(new Rect(x, y, 1, 1), 0, 0, false);
                    return m_readback.GetPixel(0, 0);
                }
                finally
                {
                    RenderTexture.active = prior;
                }
            }

            internal bool Borrow(GsplatStreamRendererImpl.Snapshot snapshot)
            {
                if (!GsplatStreamRendererImpl.TryReserveGraphReference(snapshot))
                    return false;
                m_extraGraphOwners.Add(snapshot);
                return true;
            }

            internal void ReturnBorrow(GsplatStreamRendererImpl.Snapshot snapshot)
            {
                if (m_extraGraphOwners.Remove(snapshot))
                    GsplatStreamRendererImpl.ReleaseGraphReference(snapshot);
            }

            internal IEnumerator Retire()
            {
                // Retain cameras/buffers until their pending graph consumers can complete; releasing
                // hardware objects as a shortcut would turn a lifetime regression into a passing test.
                foreach (var p in m_pools)
                    p.StopDrawing();
                while (m_extraGraphOwners.Count > 0)
                    ReturnBorrow(m_extraGraphOwners[m_extraGraphOwners.Count - 1]);
                var closes = new List<Task>();
                foreach (var s in m_streams)
                    if (s != null)
                        closes.Add(s.CloseAsync());
                yield return TaskDone(Task.WhenAll(closes), "tear down all sessions");
                foreach (var p in m_pools)
                    yield return Wait(() => p.TryFinishClose(), "tear down isolated D3D12 pool");
                foreach (var c in m_cameras)
                    if (c != null)
                        c.targetTexture = null;
                foreach (var go in m_objects)
                    if (go != null)
                        UnityEngine.Object.Destroy(go);
                foreach (var rt in m_textures)
                    UnityEngine.Object.Destroy(rt);
                foreach (var a in m_assets)
                    UnityEngine.Object.Destroy(a);
                UnityEngine.Object.Destroy(m_readback);
                Settings.EnableGlobalSort = m_enableGlobalSort;
                Settings.StreamedLodTargetSplats = m_initialTarget;
                foreach (var c in m_suspended)
                    if (c != null)
                        c.enabled = true;
                if (Directory.Exists(m_folder))
                    Directory.Delete(m_folder, true);
                yield return null;
            }

            internal string WriteDirectionalFixture()
            {
                string root = Path.Combine(m_folder, "Directional");
                WriteShard(root, "shard", 0, Zero);
                string shard = Path.Combine(root, "shard");
                // Lossless 960x1 palette: only the red Y(3,0) coefficient for label 1 is nonzero.
                File.WriteAllBytes(Path.Combine(shard, "centroids.webp"),
                    Convert.FromBase64String("UklGRiYAAABXRUJQVlA4TBoAAAAvvwMAAA8QExDzHwYzbdu47fgz3x/R/8R5CQ=="));
                File.WriteAllBytes(Path.Combine(shard, "labels.webp"),
                    Convert.FromBase64String("UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQGf0PRET/Aw=="));
                string meta = Path.Combine(shard, "meta.json");
                // The ink test used by the SH0 fixture uses opaque red/green; here a neutral DC
                // term makes the odd-band red change visible from both sides without clipping.
                string body = File.ReadAllText(meta).Replace("-1.77245385", "0").Replace("1.77245385", "0");
                string table = "0,0.45," + string.Join(",", System.Linq.Enumerable.Repeat("0", 254));
                File.WriteAllText(meta, body.Substring(0, body.Length - 1) +
                    ",\"shN\":{\"count\":64,\"bands\":3,\"codebook\":[" + table + "],\"files\":[\"centroids.webp\",\"labels.webp\"]}}");
                string manifest = Path.Combine(root, "lod-meta.json");
                File.WriteAllText(manifest,
                    "{\"version\":1,\"count\":1,\"counts\":[1],\"lodLevels\":1,\"filenames\":[\"shard/meta.json\"]," +
                    "\"tree\":{\"bound\":{\"min\":[-1,-1,-4],\"max\":[1,1,-2]},\"lods\":{\"0\":{\"file\":0,\"count\":1}}}}");
                return manifest;
            }


            static string WriteFixture(string root, bool twoLeaves)
            {
                // Reuse only exact 1×1 lossless control bytes. Keep this package test standalone
                // (no reference to the consumer project's Assets assembly or use of public smoke helpers).
                WriteShard(root, "fineL", twoLeaves ? -0.52 : 0, Red);
                WriteShard(root, "coarseL", twoLeaves ? -0.52 : 0, twoLeaves ? Red : Green);
                const string leftOne = "{\"bound\":{\"min\":[-0.9,-0.36,-3.36],\"max\":[0.36,0.36,-2.64]}," +
                    "\"lods\":{\"0\":{\"file\":0,\"count\":1},\"1\":{\"file\":1,\"count\":1}}}";
                string tree;
                string files = "\"fineL/meta.json\",\"coarseL/meta.json\"";
                if (twoLeaves)
                {
                    WriteShard(root, "fineR", 0.52, Green);
                    WriteShard(root, "coarseR", 0.52, Green);
                    files += ",\"fineR/meta.json\",\"coarseR/meta.json\"";
                    const string right = "{\"bound\":{\"min\":[0.16,-0.36,-3.36],\"max\":[0.9,0.36,-2.64]}," +
                        "\"lods\":{\"0\":{\"file\":2,\"count\":1},\"1\":{\"file\":3,\"count\":1}}}";
                    tree = "{\"bound\":{\"min\":[-0.9,-0.36,-3.36],\"max\":[0.9,0.36,-2.64]}," +
                        "\"children\":[" + leftOne + "," + right + "]}";
                }
                else
                    tree = leftOne;

                string manifest = Path.Combine(root, "lod-meta.json");
                File.WriteAllText(manifest,
                    "{\"version\":1,\"lodLevels\":2,\"count\":" + (twoLeaves ? "4" : "2") +
                    ",\"counts\":" + (twoLeaves ? "[2,2]" : "[1,1]") + ",\"filenames\":[" + files + "],\"tree\":" + tree + "}");
                return manifest;
            }

            static void WriteShard(string root, string name, double sourceX, string color)
            {
                string dir = Path.Combine(root, name);
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, "means_l.webp"), Convert.FromBase64String(Zero));
                File.WriteAllBytes(Path.Combine(dir, "means_u.webp"), Convert.FromBase64String(Zero));
                File.WriteAllBytes(Path.Combine(dir, "scales.webp"), Convert.FromBase64String(Zero));
                File.WriteAllBytes(Path.Combine(dir, "quats.webp"), Convert.FromBase64String(QuaternionWebp));
                File.WriteAllBytes(Path.Combine(dir, "sh0.webp"), Convert.FromBase64String(color));
                string book = string.Join(",", System.Linq.Enumerable.Repeat("-2.3", 256));
                string dc = "-1.77245385," + string.Join(",", System.Linq.Enumerable.Repeat("1.77245385", 255));
                string vector = FormattableString.Invariant($"[{Math.Sign(sourceX) * Math.Log(1 + Math.Abs(sourceX)):R},0,-1.386294361]");
                File.WriteAllText(Path.Combine(dir, "meta.json"),
                    $"{{\"version\":2,\"count\":1,\"means\":{{\"mins\":{vector},\"maxs\":{vector},\"files\":[\"means_l.webp\",\"means_u.webp\"]}}," +
                    $"\"scales\":{{\"codebook\":[{book}],\"files\":[\"scales.webp\"]}}," +
                    "\"quats\":{\"files\":[\"quats.webp\"]}," +
                    $"\"sh0\":{{\"codebook\":[{dc}],\"files\":[\"sh0.webp\"]}}}}");
            }
        }
    }
}
