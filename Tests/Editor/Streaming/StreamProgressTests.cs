// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    [Category("StreamProgress")]
    public sealed class StreamProgressTests
    {
        [Test]
        public void CatalogFirstDrawAndCurrentTargetAreIndependent()
        {
            Assert.That(State(catalog: false), Is.EqualTo(GsplatStreamTargetState.WaitingForCatalog));
            Assert.That(State(view: false), Is.EqualTo(GsplatStreamTargetState.WaitingForView));
            Assert.That(State(firstDraw: true, coarse: false), Is.EqualTo(GsplatStreamTargetState.BuildingCoarse));
            Assert.That(State(selection: false), Is.EqualTo(GsplatStreamTargetState.Selecting));
            Assert.That(State(matches: false), Is.EqualTo(GsplatStreamTargetState.Applying));
            Assert.That(State(firstDraw: false), Is.EqualTo(GsplatStreamTargetState.Applying));
            Assert.That(State(), Is.EqualTo(GsplatStreamTargetState.Settled));
            // A new applicable view/point target can invalidate settled without losing a committed frame.
            Assert.That(State(selection: false), Is.EqualTo(GsplatStreamTargetState.Selecting));
            Assert.That(State(active: false), Is.EqualTo(GsplatStreamTargetState.Inactive));
        }

        [Test]
        public void SharedWaitFailedSourceAndCapacityAreNotSettled()
        {
            Assert.That(State(catalog: false, sharedWait: true), Is.EqualTo(GsplatStreamTargetState.WaitingForSharedCapacity));
            Assert.That(State(failed: true), Is.EqualTo(GsplatStreamTargetState.SourceFailed));
            Assert.That(State(hardLimit: true), Is.EqualTo(GsplatStreamTargetState.CapacityLimited));
            Assert.That(State(handoff: true), Is.EqualTo(GsplatStreamTargetState.HandoffBlocked));
            Assert.That(StreamProgressRules.IsHardSelectionLimit(TargetRejectReason.BaseExceedsTarget), Is.True);
            Assert.That(StreamProgressRules.IsHardSelectionLimit(TargetRejectReason.SortPoints), Is.True);
            Assert.That(StreamProgressRules.IsHardSelectionLimit(TargetRejectReason.TerminalPages), Is.True);
            Assert.That(StreamProgressRules.IsHardSelectionLimit(TargetRejectReason.TargetPoints), Is.False,
                "Ending the ordered prefix at the configured quality limit is normal.");
            Assert.That(StreamProgressRules.IsHardSelectionLimit(null), Is.False);
        }

        [Test]
        public void AllocationCountsOnlyCommittedRangesAndIsImmutable()
        {
            var cut = new[]
            {
                new StreamCutMember(0, 0, 0, 1, 0, 0, 2),
                new StreamCutMember(1, 0, 1, 1, 0, 2, 2),
                new StreamCutMember(2, 3, 2, 2, 1, 4095, 3)
            };
            var rows = StreamProgressRules.Summarize(cut, new[] { 0, 1, 2, 2, 3 }, out long points);
            Assert.That(points, Is.EqualTo(7));
            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That((rows[0].Level, rows[0].Members, rows[0].Points, rows[0].CoveredLeaves), Is.EqualTo((0, 2, 4L, 2)));
            Assert.That((rows[1].Level, rows[1].Members, rows[1].Points, rows[1].CoveredLeaves), Is.EqualTo((3, 1, 3L, 1)));
            Assert.That(rows, Is.Not.InstanceOf<GsplatStreamLodAllocation[]>());
            Assert.Throws<NotSupportedException>(() => ((IList<GsplatStreamLodAllocation>)rows)[0] = default);
        }

        [Test]
        public void PublicQueryForAnUnopenedComponentIsClosedAndEmpty()
        {
            var go = new GameObject("Progress query before opening");
            try
            {
                var value = go.AddComponent<GsplatStreamRenderer>().GetProgress();
                Assert.That(value.Lifecycle, Is.EqualTo(GsplatStreamStatus.Closed));
                Assert.That(value.SessionGeneration, Is.Zero);
                Assert.That(value.CatalogReady || value.FirstDrawSubmitted || value.WholeCoarseReady, Is.False);
                Assert.That(value.TargetState, Is.EqualTo(GsplatStreamTargetState.Inactive));
                Assert.That(value.CommittedLods, Is.Empty);
                Assert.That(value.CommittedLods, Is.Not.InstanceOf<GsplatStreamLodAllocation[]>());
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        static GsplatStreamTargetState State(bool active = true, bool catalog = true, bool sharedWait = false,
            bool view = true, bool coarse = true, bool selection = true, bool matches = true, bool firstDraw = true,
            bool failed = false, bool hardLimit = false, bool handoff = false) =>
            StreamProgressRules.TargetState(active, catalog, sharedWait, view, coarse, selection, matches, firstDraw,
                failed, hardLimit, handoff);
    }

    [Category("StreamProgress")]
    public sealed class StreamProgressLiveTests
    {
        const int k_layer = 27;
        readonly List<(Camera Camera, int Mask)> m_masks = new();
        GsplatStreamRenderer m_owner;
        Camera m_camera;
        RenderTexture m_target;
        string m_fixture;

        [UnitySetUp]
        public IEnumerator Enter()
        {
            // A domain reload reconstructs an EditMode test fixture. Set up its fields after
            // entering in UnitySetUp so they belong to the instance that executes the test.
            yield return new EnterPlayMode();
            CreateFixtureAndOwner();
        }

        [UnityTest]
        public IEnumerator ActualSubmissionAdvancesFirstDrawAndOnlyCommittedLevelsAreReported()
        {
            m_owner.AcceptanceBlockShard(0);
            string manifest = Path.GetFullPath(Path.Combine(m_fixture, "lod-meta.json"));
            Task open = m_owner.OpenAsync(manifest);
            yield return Until(() => open.IsCompleted, "open");
            Assert.That(open.Status, Is.EqualTo(TaskStatus.RanToCompletion), open.Exception?.ToString());

            var noView = m_owner.GetProgress();
            Assert.That(noView.CatalogReady, Is.True);
            Assert.That(noView.TargetState, Is.EqualTo(GsplatStreamTargetState.WaitingForView));
            Assert.That(noView.FirstDrawSubmitted || noView.WholeCoarseReady, Is.False);
            Assert.That(noView.CommittedLods, Is.Empty);

            EnableGameCamera();
            yield return Until(() => m_owner.GetProgress().HasApplicableView, "applicable Game camera");
            var waiting = m_owner.GetProgress();
            Assert.That(waiting.TargetState, Is.EqualTo(GsplatStreamTargetState.BuildingCoarse));
            Assert.That(waiting.RequiredLeaves, Is.EqualTo(1));
            Assert.That(waiting.CommittedLods, Is.Empty, "desired pages are not a committed cut");

            m_owner.AcceptanceAllowShard(0);
            yield return Until(() => m_owner.GetProgress().TargetState == GsplatStreamTargetState.Settled, "first drawn cut");
            var ready = m_owner.GetProgress();
            Assert.That(ready.FirstDrawSubmitted && ready.WholeCoarseReady && ready.SelectedCutCommitted, Is.True);
            Assert.That(ready.SessionGeneration, Is.EqualTo(noView.SessionGeneration));
            Assert.That((ready.CoveredLeaves, ready.RequiredLeaves, ready.CommittedPoints), Is.EqualTo((1, 1, 1L)));
            Assert.That(ready.CommittedLods.Count, Is.EqualTo(1));
            Assert.That(ready.CommittedLods[0].Level, Is.Zero);
            Assert.That(m_owner.GetProgress().CommittedLods, Is.SameAs(ready.CommittedLods));

            Task close = m_owner.CloseAsync();
            var closing = m_owner.GetProgress();
            Assert.That(closing.Lifecycle, Is.EqualTo(GsplatStreamStatus.Closing));
            Assert.That(closing.RetiringResources, Is.True);
            Assert.That(closing.CommittedLods, Is.Empty);
            Assert.That(closing.FirstDrawSubmitted, Is.True, "this milestone is historical, not a current draw claim");
            yield return Until(() => close.IsCompleted, "resource retirement");
            Assert.That(close.Status, Is.EqualTo(TaskStatus.RanToCompletion), close.Exception?.ToString());
            Assert.That(m_owner.GetProgress().RetiringResources, Is.False);
            Assert.That(m_owner.GetProgress().Lifecycle, Is.EqualTo(GsplatStreamStatus.Closed));
            Assert.That(ready.CommittedLods.Count, Is.EqualTo(1), "a past snapshot can still be safely inspected");
        }

        [UnityTest]
        public IEnumerator ReentrantOpenWinsAndWaitsForTheCancelledSessionsWorker()
        {
            string manifest = Path.GetFullPath(Path.Combine(m_fixture, "lod-meta.json"));
            var initial = GsplatStreamRenderer.AcceptanceReadBudget();
            var previousUpdate = GsplatPlayerLoopHook.StreamUpdate;
            var gate = m_owner.AcceptanceWaitAfterRead = new StreamAcceptanceJobGate();
            EnableGameCamera();
            Task latest = null;
            try
            {
                Task first = m_owner.OpenAsync(manifest);
                yield return Until(() => gate.Arrived, "worker holding the first session's pages");
                first.GetAwaiter().GetResult();

                // Token callbacks run inline even though Editor task continuations are asynchronous.
                // A -> B cancels A, whose callback opens C before B can claim a session.
                var retiring = m_owner.StreamSession;
                Task superseded;
                using (retiring.AcceptanceCancellation.Register(() => latest = m_owner.OpenAsync(manifest)))
                    superseded = m_owner.OpenAsync(manifest);
                Assert.That(latest, Is.Not.Null);
                Assert.That(superseded.IsCanceled, Is.True);
                Assert.That(m_owner.StreamSession.Opened, Is.SameAs(latest));

                yield return null;
                yield return null;
                Assert.That(retiring.Closed, Is.False);
                Assert.That(m_owner.AcceptanceReadState().CatalogReads, Is.Zero,
                    "The callback must inherit the pending worker barrier, not race the retiring pool.");
            }
            finally
            {
                gate.AllowReturn();
                m_owner.AcceptanceWaitAfterRead = null;
            }

            yield return Until(() => latest.IsCompleted, "winning open after worker retirement");
            latest.GetAwaiter().GetResult();
            Assert.That(m_owner.AcceptanceReadState().CatalogReads, Is.EqualTo(1));
            Task close = m_owner.CloseAsync();
            yield return Until(() => close.IsCompleted, "all sessions retired");
            close.GetAwaiter().GetResult();
            var after = GsplatStreamRenderer.AcceptanceReadBudget();
            Assert.That((after.CpuUsed, after.GpuUsed), Is.EqualTo((initial.CpuUsed, initial.GpuUsed)));
            Assert.That(GsplatPlayerLoopHook.StreamUpdate, Is.EqualTo(previousUpdate), "No orphan may keep ticking.");
        }

        [UnityTest]
        public IEnumerator ReentrantCloseCancelsTheOuterOpenBeforeRegistration()
        {
            string manifest = Path.GetFullPath(Path.Combine(m_fixture, "lod-meta.json"));
            Task first = m_owner.OpenAsync(manifest);
            var retiring = m_owner.StreamSession;
            Task close = null;
            Task superseded;
            using (retiring.AcceptanceCancellation.Register(() => close = m_owner.CloseAsync()))
                superseded = m_owner.OpenAsync(manifest);
            Assert.That(first.IsCanceled && superseded.IsCanceled, Is.True);
            Assert.That(m_owner.StreamSession, Is.SameAs(retiring));
            Assert.That(close, Is.SameAs(retiring.Retirement));
            Assert.That(close.IsCompleted, Is.False);
            yield return Until(() => close.IsCompleted, "reentrant close");
            close.GetAwaiter().GetResult();
            Assert.That(m_owner.Status, Is.EqualTo(GsplatStreamStatus.Closed));
        }

        [UnityTest]
        public IEnumerator ARealPartialPoolMaySubmitADrawWithoutWholeCoarseOrSettled()
        {
            string root = Path.GetFullPath(m_fixture);
            string other = Path.Combine(root, "other");
            Directory.CreateDirectory(other);
            foreach (string name in new[] { "core.webp", "quat.webp" })
                File.Copy(Path.Combine(root, "shard", name), Path.Combine(other, name));
            string metadata = File.ReadAllText(Path.Combine(root, "shard", "meta.json"));
            File.WriteAllText(Path.Combine(other, "meta.json"),
                metadata.Replace("[0,0,-1]", "[0.45,0,-1]"));
            string manifest = Path.Combine(root, "lod-meta.json");
            File.WriteAllText(manifest, "{\"lodLevels\":1,\"filenames\":[\"shard/meta.json\",\"other/meta.json\"]," +
                "\"tree\":{\"bound\":{\"min\":[-1,-1,-2],\"max\":[2,1,-1]},\"children\":[" +
                "{\"bound\":{\"min\":[-1,-1,-2],\"max\":[0.1,1,-1]},\"lods\":{\"0\":{\"file\":0,\"count\":1}}}," +
                "{\"bound\":{\"min\":[0.2,-1,-2],\"max\":[2,1,-1]},\"lods\":{\"0\":{\"file\":1,\"count\":1}}}]}}");
            m_owner.AcceptanceSetCapacityCap(1);
            EnableGameCamera();
            Task open = m_owner.OpenAsync(manifest);
            yield return Until(() => open.IsCompleted, "partial open");
            Assert.That(open.Status, Is.EqualTo(TaskStatus.RanToCompletion), open.Exception?.ToString());
            yield return Until(() => m_owner.GetProgress().FirstDrawSubmitted, "partial first draw");

            var progress = m_owner.GetProgress();
            Assert.That(progress.CatalogReady && progress.FirstDrawSubmitted, Is.True);
            Assert.That((progress.CoveredLeaves, progress.RequiredLeaves, progress.CommittedPoints), Is.EqualTo((1, 2, 1L)));
            Assert.That(progress.WholeCoarseReady || progress.SelectedCutCommitted, Is.False);
            Assert.That(progress.TargetState, Is.EqualTo(GsplatStreamTargetState.CapacityLimited));
            Assert.That(progress.CommittedLods[0].CoveredLeaves, Is.EqualTo(1));
        }

        static void WriteRaw(string path)
        {
            string dir = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.Combine(dir, "shard"));
            var book = string.Join(",", System.Linq.Enumerable.Repeat("0", 256));
            File.WriteAllBytes(Path.Combine(dir, "shard", "core.webp"),
                Convert.FromBase64String("UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw=="));
            File.WriteAllBytes(Path.Combine(dir, "shard", "quat.webp"),
                Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAEAdQwAIWsPyBiOh/AAA="));
            File.WriteAllText(Path.Combine(dir, "shard", "meta.json"),
                "{\"version\":2,\"count\":1,\"means\":{\"mins\":[0,0,-1],\"maxs\":[0,0,-1],\"files\":[\"core.webp\",\"core.webp\"]}," +
                "\"scales\":{\"codebook\":[" + book + "],\"files\":[\"core.webp\"]},\"quats\":{\"files\":[\"quat.webp\"]}," +
                "\"sh0\":{\"codebook\":[" + book + "],\"files\":[\"core.webp\"]}}");
            File.WriteAllText(Path.Combine(dir, "lod-meta.json"),
                "{\"lodLevels\":1,\"filenames\":[\"shard/meta.json\"],\"tree\":{\"bound\":{\"min\":[-1,-1,-2],\"max\":[1,1,-1]}," +
                "\"lods\":{\"0\":{\"file\":0,\"count\":1}}}}");
        }

        void CreateFixtureAndOwner()
        {
            m_fixture = "Assets/__GsplatProgress_" + Guid.NewGuid().ToString("N");
            WriteRaw(m_fixture);
            foreach (var camera in Camera.allCameras)
            {
                m_masks.Add((camera, camera.cullingMask));
                camera.cullingMask &= ~(1 << k_layer);
            }

            var component = new GameObject("Progress witness renderer") { layer = k_layer };
            m_owner = component.AddComponent<GsplatStreamRenderer>();
        }

        void EnableGameCamera()
        {
            var cameraObject = new GameObject("Progress witness camera");
            m_camera = cameraObject.AddComponent<Camera>();
            m_camera.cullingMask = 1 << k_layer;
            m_camera.clearFlags = CameraClearFlags.SolidColor;
            m_camera.allowHDR = false;
            m_camera.allowMSAA = false;
            m_target = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Assert.That(m_target.Create(), Is.True);
            m_camera.targetTexture = m_target;
        }

        [UnityTearDown]
        public IEnumerator Release()
        {
            if (!Application.isPlaying)
                yield break;

            if (m_owner)
            {
                Task close = m_owner.CloseAsync();
                double deadline = Time.realtimeSinceStartupAsDouble + 8;
                while (!close.IsCompleted && Time.realtimeSinceStartupAsDouble < deadline)
                    yield return null;
                Object.DestroyImmediate(m_owner.gameObject);
            }
            if (m_camera)
                Object.DestroyImmediate(m_camera.gameObject);
            if (m_target)
                Object.DestroyImmediate(m_target);
            foreach (var pair in m_masks)
                if (pair.Camera) pair.Camera.cullingMask = pair.Mask;
            m_masks.Clear();

            // Delete only the fixture this test created under its unique Assets path.
            if (!string.IsNullOrEmpty(m_fixture) && m_fixture.StartsWith("Assets/__GsplatProgress_", StringComparison.Ordinal))
            {
                AssetDatabase.ImportAsset(m_fixture, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.DeleteAsset(m_fixture);
            }
            yield return new ExitPlayMode();
        }

        IEnumerator Until(Func<bool> predicate, string stage)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 12;
            while (!predicate() && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(predicate(), Is.True, $"{stage}: {m_owner?.GetProgress().TargetState}: {m_owner?.Diagnostic}");
        }
    }
}
