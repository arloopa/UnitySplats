// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    public sealed class LocalStreamSchedulingTests
    {
        const int Layer = 29;
        const long Cpu = 512L * 1024 * 1024;
        const long Gpu = 64L * 1024 * 1024;
        const int Page = 4096;
        readonly List<(LocalStreamSession Session, StreamBudget Budget)> sessions = new();
        readonly List<GameObject> objects = new();
        readonly List<GsplatStreamRenderer> publicOwners = new();
        readonly List<(Camera Camera, int Mask)> cameraMasks = new();
        readonly List<GsplatStreamRendererImpl.Snapshot> pinned = new();
        readonly List<StreamAcceptanceJobGate> gates = new();
        readonly List<StreamBudget.Lease> leases = new();
        GsplatSettings settings;
        int previousTarget;
        string directory, manifest;
        Camera camera;

        [UnitySetUp]
        public IEnumerator Enter()
        {
            yield return new EnterPlayMode();
            settings = GsplatSettings.LoadExisting();
            Assert.That(settings, Is.Not.Null, "The desktop URP acceptance project needs its real GsplatSettings resource.");
            previousTarget = settings.StreamedLodTargetSplats;
            settings.StreamedLodTargetSplats = 4;
            foreach (var c in Camera.allCameras)
            {
                cameraMasks.Add((c, c.cullingMask));
                c.cullingMask &= ~(1 << Layer);
            }
            directory = Path.Combine(Path.GetTempPath(), "GsplatScheduling-" + Guid.NewGuid().ToString("N"));
            manifest = WriteData(directory);
        }

        [UnityTearDown]
        public IEnumerator Leave()
        {
            foreach (var gate in gates)
                gate.AllowReturn();
            gates.Clear();
            foreach (var snapshot in pinned)
                GsplatStreamRendererImpl.ReleaseGraphReference(snapshot);
            pinned.Clear();
            foreach (var pair in sessions)
                _ = pair.Session.Close();
            var external = publicOwners.Where(owner => owner).Select(owner => owner.CloseAsync()).ToArray();
            publicOwners.Clear();
            foreach (var lease in leases)
                lease.Dispose();
            leases.Clear();

            double end = Time.realtimeSinceStartupAsDouble + 20;
            while ((sessions.Any(pair => !pair.Session.Closed) || external.Any(job => !job.IsCompleted)) &&
                Time.realtimeSinceStartupAsDouble < end)
            {
                Tick();
                yield return null;
            }
            bool drained = sessions.All(pair => pair.Session.Closed) && external.All(job => job.IsCompletedSuccessfully);
            bool returned = sessions.All(pair => pair.Budget.CpuUsed == 0 && pair.Budget.GpuUsed == 0);
            sessions.Clear();
            if (settings)
                settings.StreamedLodTargetSplats = previousTarget;
            foreach (var pair in cameraMasks)
                if (pair.Camera) pair.Camera.cullingMask = pair.Mask;
            cameraMasks.Clear();
            foreach (var obj in objects)
                if (obj) Object.Destroy(obj);
            objects.Clear();
            if (drained && directory != null && Directory.Exists(directory))
                Directory.Delete(directory, true); // Per-case GUID directory; never a project asset or a user's dataset.
            yield return new ExitPlayMode();
            Assert.That(drained && returned, Is.True, "Cleanup leaked a worker, graph borrow, or shared budget lease.");
        }

        GsplatStreamRenderer Owner()
        {
            var go = new GameObject("T6/T7 isolated stream owner") { layer = Layer };
            objects.Add(go);
            var renderer = go.AddComponent<GsplatStreamRenderer>();
            renderer.AcceptanceForceCpuSort = true;
            return renderer;
        }

        Camera View(bool right = false)
        {
            if (!camera)
            {
                var go = new GameObject("T6/T7 Game camera");
                objects.Add(go);
                camera = go.AddComponent<Camera>();
                camera.cullingMask = 1 << Layer;
                camera.nearClipPlane = 0.05f;
            }
            camera.transform.SetPositionAndRotation(new Vector3(right ? 0.9f : -0.9f, 0f, -1.8f), Quaternion.identity);
            return camera;
        }

        LocalStreamSession Start(GsplatStreamRenderer owner, StreamBudget budget, CancellationToken ct = default)
        {
            // Do not register this session in PlayerLoop: these tests control exactly which real tick
            // observes a release. Rendering still uses the production registry, graphics pools and sort.
            var session = new LocalStreamSession(owner,
                new StreamSourceSpec(StreamSourceKind.LocalPath, manifest, SourceCoordinates.RUB), ct, Task.CompletedTask);
            sessions.Add((session, budget));
            return session;
        }

        void Tick()
        {
            foreach (var pair in sessions)
                if (!pair.Session.Closed)
                    pair.Session.Tick(pair.Budget);
        }

        IEnumerator Until(Func<bool> done, string reason)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 20;
            while (!done())
            {
                Tick();
                foreach (var pair in sessions)
                    if (pair.Session.Status == GsplatStreamStatus.OpenFailed)
                        Assert.Fail(reason + ": " + pair.Session.Diagnostic);
                if (done())
                    yield break;
                if (Time.realtimeSinceStartupAsDouble >= deadline)
                {
                    string facts = string.Join("; ", sessions.Select(p =>
                    {
                        var s = p.Session.AcceptanceReadState();
                        return $"{p.Session.Status}: {s.Diagnostic}; coverage={s.Covered}/{s.Required}, " +
                            $"seq={s.Sequence}, waves={s.RequestStarts}, sorts={s.SortStarts}, slots={s.PhysicalSlots}";
                    }));
                    Assert.Fail(reason + ": " + facts);
                }
                yield return null;
            }
        }

        void Idle(int ticks = 100)
        {
            // No sleeps: unchanging facts, not elapsed wall time, must suppress redundant work.
            for (int i = 0; i < ticks; ++i)
                Tick();
        }

        GsplatStreamRendererImpl.Snapshot Pin(LocalStreamSession session)
        {
            var snapshot = session.AcceptanceRenderer.CurrentSnapshot;
            Assert.That(GsplatStreamRendererImpl.TryReserveGraphReference(snapshot), Is.True);
            pinned.Add(snapshot);
            return snapshot;
        }

        void Unpin(GsplatStreamRendererImpl.Snapshot snapshot)
        {
            Assert.That(pinned.Remove(snapshot), Is.True);
            GsplatStreamRendererImpl.ReleaseGraphReference(snapshot);
        }

        StreamAcceptanceJobGate Gate()
        {
            var gate = new StreamAcceptanceJobGate();
            gates.Add(gate);
            return gate;
        }

        static bool Has(LocalStreamSession session, int file) =>
            Array.Exists(session.AcceptanceReadState().Members, m => m.File == file);

        [Test, Category("LodSched_T6")]
        public void T6_Request_OneFileCoalesceAndPriority()
        {
            var coarse = new PageKey(2, 1);
            var fine = new PageKey(3, 0);
            var another = new PageKey(2, 4);
            var list = new List<StreamReadIntent>
            {
                new(fine, 1, 0, 0, 1), new(another, 0, 1, 20, 2),
                new(coarse, 0, 1, 10, 0), new(coarse, 0, 1, 15, 1)
            };
            Assert.That(StreamShardWave.Select(list, 8, _ => true), Is.EqualTo(new[] { coarse, another }));
            Assert.That(StreamShardWave.Select(list, 1, _ => true), Is.EqualTo(new[] { coarse }));
            Assert.That(StreamShardWave.Select(list, 8, f => f != 2), Is.EqualTo(new[] { fine }));
            list.Add(new StreamReadIntent(fine, 0, 1, 0, 1));
            Assert.That(StreamShardWave.Select(list, 8, _ => true), Is.EqualTo(new[] { fine }),
                "A new view ranks the next single-file wave; an older coalescing decision cannot pin its priority.");
            list.Add(new StreamReadIntent(coarse, 0, 2, 500, 0));
            Assert.That(StreamShardWave.Select(list, 8, _ => true)[0], Is.EqualTo(coarse));
        }

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Request_MixedLodYawReprioritizesWithoutCancelingAHeldWave()
        {
            manifest = WriteMixedLodData(Path.Combine(directory, "mixed-lod"));
            settings.StreamedLodTargetSplats = 6;
            var view = View();
            view.transform.SetPositionAndRotation(new Vector3(0, 0, 2), Quaternion.LookRotation(Vector3.right));
            var owner = Owner();
            owner.AcceptanceBlockShard(5);
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => session.AcceptanceReadState().Covered == 2, "two real coarse leaves");
            Assert.That(session.AcceptanceReadState().CoarseReady, Is.False);
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(2),
                "No detail wave is allowed while the third coarse leaf is absent, even though its files are runnable.");

            for (int file = 0; file < 3; ++file)
                owner.AcceptanceBlockShard(file);
            owner.AcceptanceAllowShard(5);
            yield return Until(() => session.AcceptanceReadState().CoarseReady, "all three coarse leaves committed");
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(3));

            var running = owner.AcceptanceWaitAfterRead = Gate();
            owner.AcceptanceAllowShard(2);
            yield return Until(() => running.Arrived, "native middle LOD2 decode held before upload");
            long started = session.AcceptanceReadState().RequestStarts;
            Assert.That(started, Is.EqualTo(4));

            owner.AcceptanceAllowShard(0);
            owner.AcceptanceAllowShard(1);
            view.transform.rotation = Quaternion.LookRotation(Vector3.left);
            Idle(4);
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(started));
            Assert.That(session.AcceptancePageCounts(2, 0).Uploads, Is.Zero,
                "A view change cannot drop, replace, or publish a wave still held by the decoder.");

            var next = owner.AcceptanceWaitAfterRead = Gate();
            running.AllowReturn();
            yield return Until(() => next.Arrived, "next native decode from the latest left-facing view");
            Assert.That(session.AcceptancePageCounts(2, 0).Uploads, Is.EqualTo(1));

            var following = owner.AcceptanceWaitAfterRead = Gate();
            next.AllowReturn();
            yield return Until(() => following.Arrived, "remaining native detail decode");
            Assert.That(session.AcceptancePageCounts(0, 0).Uploads, Is.EqualTo(1),
                "The currently forward LOD0 must load before the equally distant rear LOD1.");
            Assert.That(session.AcceptancePageCounts(1, 0).Uploads, Is.Zero);
            Assert.That(session.AcceptanceReadState().Covered, Is.EqualTo(3));

            following.AllowReturn();
            yield return Until(() => Has(session, 0) && Has(session, 1) && Has(session, 2), "mixed target published");
            var settled = session.AcceptanceReadState();
            Assert.That((settled.Covered, settled.Required, settled.RequestStarts), Is.EqualTo((3, 3, 6L)));
        }

        GsplatStreamRenderer Staged()
        {
            View();
            var owner = Owner();
            owner.AcceptanceBlockShard(0);
            owner.AcceptanceBlockShard(1);
            owner.AcceptanceBlockShard(3);
            return owner;
        }

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Wake_RepricePendingRefinementAfterSiblingCommits()
        {
            manifest = WriteSiblingData(Path.Combine(directory, "siblings"));
            settings.StreamedLodTargetSplats = 6;
            var view = View();
            view.transform.position = new Vector3(40, 0, 2);
            var session = Start(Owner(), new StreamBudget(Cpu, Gpu));
            bool Cold(int page)
            {
                var mapping = session.AcceptancePageCounts(6, page);
                return mapping.Slot >= 0 && session.AcceptanceRenderer.CanRecycleSlotNow(mapping.Slot, mapping.SlotGeneration);
            }

            // Near C the floor costs 4 points. C1 costs 5 and C0 would cost 7, stopping TARGET.
            // Wait until both former C2 pages are actually reclaimable, not just logically cold.
            yield return Until(() => Has(session, 3) && Cold(0) && Cold(1), "C1 committed and C2 retired");
            var opened = session.AcceptanceReadState();
            Assert.That((opened.SortPoints, opened.TerminalPages, opened.PhysicalSlots), Is.EqualTo((6, 4, 6)));

            // A1 and B1 each fit on their own. Once either commits the other needs 7 points.
            // Holding that obsolete claim leaves only one cold slot for the two-page C2 downgrade;
            // a direct compound swap would itself require 7 slots. Do not rely on another camera change.
            view.transform.position = new Vector3(-0.6f, 0, 2);
            yield return Until(() => Has(session, 1) && Has(session, 2) && Has(session, 6),
                "the still camera should converge through C2, then the remaining refinement");
            Assert.That(session.AcceptanceReadState().Covered, Is.EqualTo(3));
            Assert.That(session.AcceptancePageCounts(6, 0).Uploads, Is.EqualTo(2));
        }

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Diagnostic_UnconsumedGpuOfferWaitsForPrimaryDraw()
        {
            var view = View();
            var owner = Owner();
            owner.AcceptanceForceCpuSort = false;
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => session.AcceptanceRenderer != null, "open GPU pool");
            var renderer = session.AcceptanceRenderer;
            if (!renderer.UsesGpuOrder)
                Assert.Ignore("Requires the GPU radix backend.");

            // Simulate a camera without the feature, without editing the project's URP assets.
            // The GPU snapshot must be drawable but not committed until a real submission.
            GsplatStreamRenderRegistry.Unregister(renderer);
            try
            {
                yield return Until(() => renderer.SnapshotForCamera(view) != null, "first pending GPU cut");
                yield return Until(() => session.Diagnostic?.Contains("Gsplat URP Feature") == true,
                    "unconsumed GPU offer should diagnose the missing renderer feature");
                var pending = session.AcceptanceReadState();
                Assert.That(pending.FirstDrawSubmitted, Is.False);
                Assert.That(pending.Sequence, Is.Zero);

                view.enabled = false;
                Tick();
                Assert.That(session.Diagnostic, Does.StartWith("NoApplicableView"));
                view.enabled = true;
                Tick();
                Assert.That(renderer.SnapshotForCamera(view), Is.Not.Null);
                Assert.That(session.Diagnostic ?? "", Does.Not.Contain("Gsplat URP Feature"),
                    "A returning camera needs a fresh opportunity to consume the offer.");
            }
            finally
            {
                GsplatStreamRenderRegistry.Register(renderer);
            }
        }

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Wake_StillCameraOnReadAndCapacity()
        {
            var owner = Staged();
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => Has(session, 2), "first independent coarse region");
            Assert.That(session.AcceptanceReadState().CoarseReady, Is.False);

            // Even a newly favored, readable fine shard cannot bypass the still-missing coarse gate.
            owner.AcceptanceAllowShard(0);
            camera.transform.rotation = Quaternion.Euler(0, 9, 0);
            Idle();
            Assert.That(session.AcceptancePageCounts(0, 0).Uploads, Is.Zero);
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(1));
            owner.AcceptanceBlockShard(0);
            owner.AcceptanceAllowShard(3);
            yield return Until(() => session.AcceptanceReadState().CoarseReady, "second coarse shard wakes stationary selection");
            var protectedCoarse = Pin(session);
            Assert.That(session.AcceptanceReadState().PhysicalSlots, Is.EqualTo(4));
            owner.AcceptanceAllowShard(0);
            yield return Until(() => Has(session, 0), "independent left refinement");
            var renderer = session.AcceptanceRenderer;
            Assert.That(renderer.TryAcquireSlot(out int lastSlot), Is.True);
            try
            {
                owner.AcceptanceAllowShard(1);
                var start = session.AcceptanceReadState();
                Idle();
                var blocked = session.AcceptanceReadState();
                Assert.That(blocked.RequestStarts, Is.EqualTo(start.RequestStarts));
                Assert.That(blocked.Sequence, Is.EqualTo(start.Sequence));
                Assert.That(session.AcceptancePageCounts(1, 0).Uploads, Is.Zero,
                    "A graph-borrowed coarse slot is not a free slot.");
            }
            finally
            {
                renderer.ReleaseSlot(lastSlot);
            }
            var still = camera.transform.rotation;
            yield return Until(() => Has(session, 1), "returned physical slot wakes right refinement");
            Assert.That(camera.transform.rotation, Is.EqualTo(still));
            Assert.That(session.AcceptancePageCounts(1, 0).Uploads, Is.EqualTo(1));
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(4));
            Unpin(protectedCoarse);
        }

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Wake_RingReusesSameCompletedOrder() => Ring(false);

        [UnityTest, Category("LodSched_T6")]
        public IEnumerator T6_Wake_TurnKeepsCompletedOrderAndResortsLastView() => Ring(true);

        IEnumerator Ring(bool turn)
        {
            var owner = Staged();
            if (turn)
                camera.transform.rotation = Quaternion.Euler(0, -40, 0);
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => Has(session, 2), "left coarse order");
            var first = Pin(session);
            owner.AcceptanceAllowShard(3);
            yield return Until(() => session.AcceptanceReadState().CoarseReady, "full coarse order");
            var second = Pin(session);
            owner.AcceptanceAllowShard(0);
            yield return Until(() => Has(session, 0), "third order uses the last free ring entry");
            owner.AcceptanceAllowShard(1);
            yield return Until(() => session.AcceptanceReadState().PendingPublish, "completed order held by the full ring");
            var waiting = session.AcceptanceReadState();
            Assert.That(Has(session, 1), Is.False);
            Idle();
            Assert.That(session.AcceptanceReadState().SortStarts, Is.EqualTo(waiting.SortStarts));
            Assert.That(session.AcceptanceReadState().Sequence, Is.EqualTo(waiting.Sequence));

            uint[] capturedOrder = null, finalOrder = null;
            if (turn)
            {
                capturedOrder = ExpectedFineOrder(session, camera.worldToCameraMatrix);
                foreach (float yaw in new[] { 35f, -75f, 40f })
                {
                    camera.transform.rotation = Quaternion.Euler(0, yaw, 0);
                    Tick();
                    var moved = session.AcceptanceReadState();
                    // Each pose moves far past both former completion thresholds, but neither
                    // the cut nor its generations changed and the ring is still genuinely busy.
                    Assert.That(moved.PendingPublish, Is.True);
                    Assert.That((moved.Sequence, moved.SortStarts, moved.RequestStarts),
                        Is.EqualTo((waiting.Sequence, waiting.SortStarts, waiting.RequestStarts)));
                }
                finalOrder = ExpectedFineOrder(session, camera.worldToCameraMatrix);
                Assert.That(finalOrder[0], Is.Not.EqualTo(capturedOrder[0]),
                    "The fixture must distinguish the previous captured depth axis from the final one.");
            }

            Unpin(first);
            yield return Until(() => Has(session, 1), "returned ring entry wakes the original completed result");
            var firstPublication = session.AcceptanceReadState();
            Assert.That(firstPublication.Sequence, Is.EqualTo(waiting.Sequence + 1));
            Assert.That(firstPublication.RequestStarts, Is.EqualTo(waiting.RequestStarts));
            Unpin(second);

            if (!turn)
            {
                Assert.That(firstPublication.SortStarts, Is.EqualTo(waiting.SortStarts));
                yield break;
            }

            CollectionAssert.AreEqual(capturedOrder, CaptureFineOrder(session));
            yield return Until(() => session.AcceptanceReadState().Sequence > firstPublication.Sequence,
                "a fresh order replaces the older captured axis after the camera stops");
            var settled = session.AcceptanceReadState();
            CollectionAssert.AreEqual(finalOrder, CaptureFineOrder(session));
            Assert.That(settled.SortStarts, Is.EqualTo(waiting.SortStarts + 1));
            Assert.That(settled.RequestStarts, Is.EqualTo(waiting.RequestStarts));
            Assert.That((settled.Covered, settled.Required), Is.EqualTo((2, 2)));
            Assert.That(Has(session, 0) && Has(session, 1), Is.True);
        }

        static uint[] ExpectedFineOrder(LocalStreamSession session, Matrix4x4 view)
        {
            var l = session.AcceptancePageCounts(0, 0);
            var r = session.AcceptancePageCounts(1, 0);
            Assert.That(l.Slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(r.Slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(l.Slot, Is.Not.EqualTo(r.Slot));
            uint left = checked((uint)(l.Slot * Page));
            uint right = checked((uint)(r.Slot * Page));
            // Both points of a shard share a center. Its signed-log x remains on that side of
            // the camera axis after decoding, and both shards have exactly the same source z.
            float leftDepth = GsplatCpuDepth.ViewDepth(new Vector3(-0.6f, 0, 2), view);
            float rightDepth = GsplatCpuDepth.ViewDepth(new Vector3(0.6f, 0, 2), view);
            return leftDepth < rightDepth
                ? new[] { left, left + 1, right, right + 1 }
                : new[] { right, right + 1, left, left + 1 };
        }

        static uint[] CaptureFineOrder(LocalStreamSession session)
        {
            var snapshot = session.AcceptanceRenderer.CurrentSnapshot;
            Assert.That(snapshot.Count, Is.EqualTo(4));
            var ids = new uint[snapshot.Count];
            snapshot.OrderBuffer.GetData(ids, 0, 0, ids.Length);
            return ids;
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Close_LateDecodeAndSortReturnLeases()
        {
            var budget = new StreamBudget(Cpu, Gpu);
            var owner = Staged();
            var sort = owner.AcceptanceWaitAfterSort = Gate();
            var session = Start(owner, budget);
            yield return Until(() => sort.Arrived, "real left sort finished but not returned");
            var decode = owner.AcceptanceWaitAfterRead = Gate();
            owner.AcceptanceAllowShard(3);
            yield return Until(() => decode.Arrived, "other shard decoded and borrowed by a live worker");
            var before = session.AcceptanceReadState();
            var closing = session.Close();
            Idle();
            Assert.That(closing.IsCompleted, Is.False);
            Assert.That(budget.GpuUsed, Is.EqualTo(before.GpuUsed));
            Assert.That(session.AcceptanceReadState().Sequence, Is.Zero);
            sort.AllowReturn();
            // Keep decode deliberately blocked. Even if cancellation is observed immediately,
            // physically allocated buffers cannot return to another session yet.
            yield return null;
            Idle();
            Assert.That(closing.IsCompleted, Is.False);
            Assert.That(budget.CpuUsed, Is.EqualTo(before.CpuUsed));
            decode.AllowReturn();
            yield return Until(() => session.Closed, "late native results drained before releasing shared bytes");
            Assert.That(session.AcceptanceReadState().Sequence, Is.Zero);
            Assert.That((budget.CpuUsed, budget.GpuUsed), Is.EqualTo((0L, 0L)));
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Fair_ConcurrentOpenMakesProgress()
        {
            // Exactly two SH0 physical pages can ever coexist. A must finish required reads/sort using
            // its prepaid workspace while an independently parsed B is parked for the same two-page pool.
            var budget = new StreamBudget(Cpu, GsplatStreamRendererImpl.GetGpuBytes(Page, 2, 0));
            View();
            var firstOwner = Owner();
            firstOwner.AcceptanceBlockShard(2);
            firstOwner.AcceptanceBlockShard(3);
            var first = Start(firstOwner, budget);
            yield return Until(() => first.Opened.IsCompletedSuccessfully, "first pool acquired");
            var second = Start(Owner(), budget);
            yield return Until(() => second.Diagnostic?.StartsWith("WaitingShared", StringComparison.Ordinal) == true &&
                second.AcceptanceReadState().CatalogReads == 1, "second catalog parked");
            Assert.That(second.Opened.IsCompleted, Is.False);
            firstOwner.AcceptanceAllowShard(2);
            firstOwner.AcceptanceAllowShard(3);
            yield return Until(() => first.AcceptanceReadState().CoarseReady, "parked neighbor did not starve active decoding");
            Assert.That(second.AcceptanceReadState().RequestStarts, Is.Zero);
            var snapshot = Pin(first);
            var closing = first.Close();
            Idle();
            Assert.That(closing.IsCompleted || second.Opened.IsCompleted, Is.False);
            Unpin(snapshot);
            yield return Until(() => first.Closed && second.Opened.IsCompletedSuccessfully, "actual retirement wakes B");
            yield return Until(() => second.AcceptanceReadState().CoarseReady, "B progresses with a stationary view");
            Assert.That(second.AcceptanceReadState().CatalogReads, Is.EqualTo(1));
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Failure_BadShardKeepsUploadedRange()
        {
            // Both fine leaves point at DIFFERENT physical pages of the same real WebP shard. Corrupt
            // it after the first successful upload, not before open (which would only test header rejection).
            manifest = WriteData(Path.Combine(directory, "late-error"), wideFine: true);
            settings.StreamedLodTargetSplats = Page + 2;
            View();
            var owner = Owner();
            owner.AcceptanceBlockShard(0);
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => session.AcceptanceReadState().CoarseReady, "wide fixture coarse floor");
            // The source has no unreferenced padding: left spans [0,4096), right [4096,4098).
            // Quote room for both, then allow either single refinement, but not their 4098-point sum.
            settings.StreamedLodTargetSplats = Page + 1;
            Tick();
            owner.AcceptanceAllowShard(0);
            yield return Until(() => Has(session, 0), "first complete field in a shared fine shard");
            int startPage = session.AcceptanceReadState().Members.Single(m => m.File == 0).Offset / Page;
            int missingPage = 1 - startPage;
            var survivor = session.AcceptancePageCounts(0, startPage);
            Assert.That(survivor.Slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(session.AcceptancePageCounts(0, missingPage).Uploads, Is.Zero);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(manifest), "fineL", "means_l.webp"),
                new byte[] { 0, 1, 2 });
            View(right: missingPage == 1);
            yield return Until(() => session.Diagnostic?.StartsWith("SourceFailed", StringComparison.Ordinal) == true,
                "uncached second page fails decoding");
            var failed = session.AcceptanceReadState();
            var stillMapped = session.AcceptancePageCounts(0, startPage);
            Assert.That((stillMapped.Slot, stillMapped.SlotGeneration), Is.EqualTo((survivor.Slot, survivor.SlotGeneration)));
            Assert.That(failed.Covered, Is.EqualTo(failed.Required));
            Idle();
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(failed.RequestStarts));
            View(right: startPage == 1);
            yield return Until(() => session.AcceptanceReadState().Members.Any(m => m.File == 0 && m.Offset / Page == startPage),
                "previously uploaded page remains a valid target of the same failed file");
            Assert.That(session.AcceptancePageCounts(0, startPage).Uploads, Is.EqualTo(1));
            Assert.That(session.AcceptanceReadState().RequestStarts, Is.EqualTo(failed.RequestStarts));
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Open_NoCameraReadyThenViewWakes()
        {
            settings.StreamedLodTargetSplats = 3;
            var owner = Owner();
            var session = Start(owner, new StreamBudget(Cpu, Gpu));
            yield return Until(() => session.Opened.IsCompletedSuccessfully, "Open completes without a Game camera");
            var opened = session.AcceptanceReadState();
            Assert.That(opened.CatalogReady && !opened.CoarseReady && !opened.FirstDrawSubmitted, Is.True);
            Assert.That(opened.OpenBasis, Is.EqualTo("NoViewFloorHeadroom"));
            Assert.That((opened.SortPoints, opened.TerminalPages, opened.PhysicalSlots), Is.EqualTo((3, 2, 3)));
            Assert.That((opened.CatalogReads, opened.RequestStarts, opened.SortStarts, opened.Sequence),
                Is.EqualTo((1L, 0L, 0L, 0L)));
            Idle();
            Assert.That(session.AcceptanceQuoteAttempts, Is.EqualTo(1));
            Assert.That(session.AcceptanceTargetSelections, Is.Zero);
            Assert.That(session.AcceptanceRenderer.CurrentSnapshot, Is.Null);

            owner.AcceptanceBlockShard(3);
            View();
            yield return Until(() => session.AcceptanceReadState().Covered == 1, "new view wakes partial coarse display");
            Assert.That(session.AcceptanceReadState().CoarseReady, Is.False);
            Assert.That(session.AcceptanceTargetSelections, Is.Zero, "No fine TARGET before complete published coverage.");
            owner.AcceptanceAllowShard(3);
            yield return Until(() => session.AcceptanceReadState().CoarseReady && session.AcceptanceReadState().Members.Any(m => m.Lod == 0),
                "same camera eventually refines exactly one leaf");
            var current = session.AcceptanceReadState();
            Assert.That(current.CatalogReads, Is.EqualTo(1));
            Assert.That(current.Covered, Is.EqualTo(current.Required));
            Assert.That(current.Members.Count(m => m.Lod == 0), Is.EqualTo(1));
            Assert.That((current.SortPoints, current.TerminalPages, current.PhysicalSlots),
                Is.EqualTo((opened.SortPoints, opened.TerminalPages, opened.PhysicalSlots)));
            var selections = session.AcceptanceTargetSelections;
            Assert.That(selections, Is.GreaterThan(0));
            Idle();
            Assert.That(session.AcceptanceTargetSelections, Is.EqualTo(selections));
            Assert.That(session.AcceptanceQuoteAttempts, Is.EqualTo(1));

            // Do not equate publication with drawing: only the renderer submission callback sets first draw.
            // If this test scene has no active URP feature, replay that consumer boundary with a real GPU fence.
            if (!session.AcceptanceRenderer.FirstDrawSubmitted)
            {
                var snapshot = session.AcceptanceRenderer.CurrentSnapshot;
                using var cmd = new UnityEngine.Rendering.CommandBuffer();
                var fence = cmd.CreateGraphicsFence(UnityEngine.Rendering.GraphicsFenceType.AsyncQueueSynchronisation,
                    UnityEngine.Rendering.SynchronisationStageFlags.AllGPUOperations);
                Graphics.ExecuteCommandBuffer(cmd);
                snapshot.SetSubmissionFence(fence);
            }
            yield return Until(() => session.AcceptanceReadState().FirstDrawSubmitted, "actual or simulated submission observed");
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Open_PublicApiUsesPlayerLoopWithoutCamera()
        {
            var before = GsplatStreamRenderer.AcceptanceReadBudget();
            Assert.That(GsplatPlayerLoopHook.StreamUpdate, Is.Null, "No active stream should attach a tick.");
            var owner = Owner();
            publicOwners.Add(owner);
            var open = owner.OpenAsync(manifest);
            Assert.That(GsplatPlayerLoopHook.StreamUpdate, Is.Not.Null);
            // Unlike the deterministic budget/worker tests, this session is registered solely by the
            // public API. No test calls its Tick: a draw-driven open would hang without a Game camera.
            yield return Until(() => open.IsCompleted, "public OpenAsync is driven by the real no-camera PlayerLoop");
            open.GetAwaiter().GetResult();
            var opened = owner.AcceptanceReadState();
            Assert.That(opened.CatalogReady && !opened.FirstDrawSubmitted && !opened.CoarseReady, Is.True);
            Assert.That((opened.CatalogReads, opened.RequestStarts, opened.SortStarts, opened.Sequence),
                Is.EqualTo((1L, 0L, 0L, 0L)));
            View();
            yield return Until(() => owner.AcceptanceReadState().CoarseReady, "late Game view wakes public session");
            Assert.That(owner.AcceptanceReadState().CatalogReads, Is.EqualTo(1));
            var close = owner.CloseAsync();
            yield return Until(() => close.IsCompleted, "public CloseAsync returns all shared leases");
            close.GetAwaiter().GetResult();
            var after = GsplatStreamRenderer.AcceptanceReadBudget();
            Assert.That((after.CpuUsed, after.GpuUsed), Is.EqualTo((before.CpuUsed, before.GpuUsed)));
            Assert.That(GsplatPlayerLoopHook.StreamUpdate, Is.Null, "Last-session retirement should detach the tick.");
        }

        [UnityTest, Category("LodSched_T7")]
        public IEnumerator T7_Open_NoCameraBudgetWakeOrCancel()
        {
            settings.StreamedLodTargetSplats = 3;
            long minimum = GsplatStreamRendererImpl.GetGpuBytes(Page, 2, 0);
            for (int cancel = 0; cancel < 2; ++cancel)
            {
                var budget = new StreamBudget(Cpu, minimum);
                Assert.That(budget.TryReserve(0, minimum, out var held), Is.True);
                leases.Add(held);
                using var token = new CancellationTokenSource();
                var session = Start(Owner(), budget, token.Token);
                yield return Until(() => session.AcceptanceQuoteAttempts > 0 && !session.Opened.IsCompleted,
                    "catalog remains parked without a camera or affordable floor");
                var pending = session.AcceptanceReadState();
                Assert.That(pending.CatalogReady || pending.FirstDrawSubmitted, Is.False);
                Assert.That((pending.CatalogReads, pending.RequestStarts, pending.SortStarts), Is.EqualTo((1L, 0L, 0L)));
                Assert.That(pending.Diagnostic, Does.StartWith("WaitingShared"));
                long attempts = session.AcceptanceQuoteAttempts;
                Idle();
                Assert.That(session.AcceptanceQuoteAttempts, Is.EqualTo(attempts));
                if (cancel == 0)
                {
                    held.Dispose();
                    yield return Until(() => session.Opened.IsCompletedSuccessfully, "shared return completes Open without a camera");
                    var opened = session.AcceptanceReadState();
                    Assert.That(opened.CatalogReady && !opened.FirstDrawSubmitted && !opened.CoarseReady, Is.True);
                    Assert.That(opened.CatalogReads, Is.EqualTo(1));
                    Assert.That(opened.RequestStarts, Is.Zero);
                    Assert.That(session.AcceptanceTargetSelections, Is.Zero);
                    _ = session.Close();
                    yield return Until(() => session.Closed, "first no-view pool returned");
                }
                else
                {
                    token.Cancel();
                    yield return Until(() => session.Closed, "cancel parsed waiter while shared capacity is still held");
                    Assert.That(session.Opened.IsCanceled, Is.True);
                    Assert.That((budget.CpuUsed, budget.GpuUsed), Is.EqualTo((0L, minimum)));
                    held.Dispose();
                    Idle();
                    Assert.That(session.AcceptanceQuoteAttempts, Is.EqualTo(attempts));
                }
                Assert.That((budget.CpuUsed, budget.GpuUsed), Is.EqualTo((0L, 0L)));
            }
        }

        // Fixed lossless VP8L rows from the bundled libwebp encoder (zero attributes and the valid
        // identity quaternion). These tests exercise real native decode without an editor encoder,
        // a checked-in binary asset or assumptions about a project scene.
        const string Zero1 = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw==";
        const string Quat1 = "UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAEAdQwAIWsPyBiOh/AAA=";
        const string Zero2 = "UklGRhoAAABXRUJQVlA4TA4AAAAvAQAAAAcQEf0PRET/Aw==";
        const string Quat2 = "UklGRh4AAABXRUJQVlA4TBEAAAAvAQAAEAdQwAIWsPyBiOh/AAA=";
        const string WideZero = "UklGRiAAAABXRUJQVlA4TBQAAAAvARAAAAcQEf0PAAnh/3stov/pHw==";
        const string WideQuat = "UklGRiQAAABXRUJQVlA4TBcAAAAvARAAEAdQwAIWsPwBICH8f69F9D/9AwA=";

        internal static string WriteData(string root, bool wideFine = false)
        {
            Directory.CreateDirectory(root);
            WriteShard(Path.Combine(root, "fineL"), wideFine ? Page + 2 : 2,
                wideFine ? WideZero : Zero2, wideFine ? WideQuat : Quat2, "-0.6");
            if (!wideFine)
                WriteShard(Path.Combine(root, "fineR"), 2, Zero2, Quat2, "0.6");
            WriteShard(Path.Combine(root, "coarseL"), 1, Zero1, Quat1, "-0.6");
            WriteShard(Path.Combine(root, "coarseR"), 1, Zero1, Quat1, "0.6");

            string Leaf(string lo, string hi, int fine, int offset, int count, int coarse) =>
                "{\"bound\":{\"min\":[" + lo + ",-0.23,-2.11],\"max\":[" + hi + ",0.23,-1.89]},\"lods\":{" +
                "\"0\":{\"file\":" + fine + ",\"offset\":" + offset + ",\"count\":" + count + "}," +
                "\"1\":{\"file\":" + coarse + ",\"offset\":0,\"count\":1}}}";
            string path = Path.Combine(root, "lod-meta.json");
            int finePoints = wideFine ? Page + 2 : 4;
            string fineFiles = wideFine ? "\"fineL/meta.json\"," : "\"fineL/meta.json\",\"fineR/meta.json\",";
            File.WriteAllText(path, "{\"version\":1,\"count\":" + (finePoints + 2) + ",\"counts\":[" + finePoints +
                ",2],\"lodLevels\":2,\"filenames\":[" + fineFiles + "\"coarseL/meta.json\",\"coarseR/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[-0.71,-0.23,-2.11],\"max\":[0.71,0.23,-1.89]},\"children\":[" +
                Leaf("-0.71", "-0.49", 0, 0, wideFine ? Page : 2, wideFine ? 1 : 2) + "," +
                Leaf("0.49", "0.71", wideFine ? 0 : 1, wideFine ? Page : 0, 2, wideFine ? 2 : 3) + "]}}");
            return path;
        }

        static string WriteSiblingData(string root)
        {
            string[] shards = { "C0", "A1", "B1", "C1", "A2", "B2", "C2" };
            foreach (var name in shards)
            {
                string folder = Path.Combine(root, name);
                if (name[0] == 'C')
                    WriteShard(folder, Page + 2, WideZero, WideQuat, "3.713572067");
                else
                    WriteShard(folder, name[1] == '1' ? 2 : 1, name[1] == '1' ? Zero2 : Zero1,
                        name[1] == '1' ? Quat2 : Quat1, name[0] == 'A' ? "-0.47" : "0.47");
            }

            string Leaf(string low, string high, int fine, int coarse) =>
                "{\"bound\":{\"min\":[" + low + ",-0.23,-2.11],\"max\":[" + high + ",0.23,-1.89]},\"lods\":{" +
                "\"1\":{\"file\":" + fine + ",\"offset\":0,\"count\":2}," +
                "\"2\":{\"file\":" + coarse + ",\"offset\":0,\"count\":1}}}";

            // Each C range crosses the page seam: two slots even for the two-point downgrade.
            string files = string.Join(",", shards.Select(shard => "\"" + shard + "/meta.json\""));
            string manifest = Path.Combine(root, "lod-meta.json");
            File.WriteAllText(manifest, "{\"version\":1,\"count\":16,\"counts\":[5,7,4],\"lodLevels\":3,\"filenames\":[" +
                files + "],\"tree\":{\"bound\":{\"min\":[-0.71,-0.23,-2.11],\"max\":[40.11,0.23,-1.89]},\"children\":[" +
                Leaf("-0.71", "-0.49", 1, 4) + "," + Leaf("0.49", "0.71", 2, 5) + "," +
                "{\"bound\":{\"min\":[39.89,-0.23,-2.11],\"max\":[40.11,0.23,-1.89]},\"lods\":{" +
                "\"0\":{\"file\":0,\"offset\":4093,\"count\":5},\"1\":{\"file\":3,\"offset\":4095,\"count\":3}," +
                "\"2\":{\"file\":6,\"offset\":4095,\"count\":2}}}]}}");
            return manifest;
        }

        static string WriteMixedLodData(string root)
        {
            string[] shards = { "nearLeft", "farRight", "middle", "coarseLeft", "coarseMiddle", "coarseRight" };
            string[] centers = { "-0.6", "0.6", "0", "-0.6", "0", "0.6" };
            for (int file = 0; file < shards.Length; ++file)
            {
                bool detail = file < 3;
                WriteShard(Path.Combine(root, shards[file]), detail ? 2 : 1,
                    detail ? Zero2 : Zero1, detail ? Quat2 : Quat1, centers[file]);
            }

            string Leaf(string low, string high, int lod, int detail, int coarse) =>
                "{\"bound\":{\"min\":[" + low + ",-0.23,-2.11],\"max\":[" + high + ",0.23,-1.89]},\"lods\":{" +
                "\"" + lod + "\":{\"file\":" + detail + ",\"offset\":0,\"count\":2}," +
                "\"3\":{\"file\":" + coarse + ",\"offset\":0,\"count\":1}}}";

            // Sparse per-leaf levels model a real mixed endpoint: the left target can jump 3 -> 0,
            // the right asks only for 1. Independent coarse files prevent normalization merging them.
            string files = string.Join(",", shards.Select(shard => "\"" + shard + "/meta.json\""));
            string manifest = Path.Combine(root, "lod-meta.json");
            File.WriteAllText(manifest, "{\"version\":1,\"count\":9,\"counts\":[2,2,2,3],\"lodLevels\":4,\"filenames\":[" +
                files + "],\"tree\":{\"bound\":{\"min\":[-0.71,-0.23,-2.11],\"max\":[0.71,0.23,-1.89]},\"children\":[" +
                Leaf("-0.71", "-0.49", 0, 0, 3) + "," + Leaf("-0.10", "0.10", 2, 2, 4) + "," +
                Leaf("0.49", "0.71", 1, 1, 5) + "]}}");
            return manifest;
        }

        static void WriteShard(string folder, int count, string zero, string quaternion, string x)
        {
            Directory.CreateDirectory(folder);
            byte[] attr = Convert.FromBase64String(zero);
            foreach (string name in new[] { "means_l", "means_u", "scales", "sh0" })
                File.WriteAllBytes(Path.Combine(folder, name + ".webp"), attr);
            File.WriteAllBytes(Path.Combine(folder, "quats.webp"), Convert.FromBase64String(quaternion));
            var book = string.Join(",", Enumerable.Repeat("-3.5", 256));
            var dc = string.Join(",", Enumerable.Repeat("0", 256));
            var xyz = "[" + x + ",0,-1.098612289]";
            File.WriteAllText(Path.Combine(folder, "meta.json"),
                "{\"version\":2,\"count\":" + count + ",\"means\":{\"mins\":" + xyz + ",\"maxs\":" + xyz +
                ",\"files\":[\"means_l.webp\",\"means_u.webp\"]},\"scales\":{\"codebook\":[" + book +
                "],\"files\":[\"scales.webp\"]},\"quats\":{\"files\":[\"quats.webp\"]},\"sh0\":{\"codebook\":[" + dc +
                "],\"files\":[\"sh0.webp\"]}}");
        }
    }
}
