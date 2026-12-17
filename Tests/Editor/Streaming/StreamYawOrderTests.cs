// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    public sealed class StreamYawOrderTests
    {
        const int Layer = 29;
        const float HalfYaw = 1.5f;
        const float X = 0.025f;
        const float Z = 2f;
        const string Zero = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw==";
        const string QuaternionPixel = "UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAEAdQwAIWsPyBiOh/AAA=";
        // Lossless one-pixel SOG attributes: red and blue indices, both with alpha 128.
        const string Red = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAEAeQkQUMRET/Aw==";
        const string Blue = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAEAeQGQUMRET/Aw==";

        readonly List<(Camera Camera, int Mask)> m_savedMasks = new();
        string m_directory, m_manifest;
        Camera m_camera;
        GsplatStreamRenderer m_owner;

        [UnitySetUp]
        public IEnumerator Enter()
        {
            yield return new EnterPlayMode();
            foreach (var existing in Camera.allCameras)
            {
                m_savedMasks.Add((existing, existing.cullingMask));
                existing.cullingMask &= ~(1 << Layer);
            }
            m_directory = Path.Combine(Path.GetTempPath(), "GsplatYawOrder-" + Guid.NewGuid().ToString("N"));
            m_manifest = WriteDataset(m_directory);
            var cameraObject = new GameObject("Yaw order only camera");
            m_camera = cameraObject.AddComponent<Camera>();
            m_camera.cullingMask = 1 << Layer;
            m_camera.transform.rotation = Quaternion.Euler(0f, -HalfYaw, 0f);
            var root = new GameObject("Yaw order stream") { layer = Layer };
            m_owner = root.AddComponent<GsplatStreamRenderer>();
            m_owner.AcceptanceForceCpuSort = true;
        }

        [UnityTearDown]
        public IEnumerator Leave()
        {
            var close = m_owner ? m_owner.CloseAsync() : Task.CompletedTask;
            double deadline = Time.realtimeSinceStartupAsDouble + 20d;
            while (!close.IsCompleted && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            bool drained = close.Status == TaskStatus.RanToCompletion;
            foreach (var pair in m_savedMasks)
                if (pair.Camera) pair.Camera.cullingMask = pair.Mask;
            m_savedMasks.Clear();
            if (m_owner) Object.Destroy(m_owner.gameObject);
            if (m_camera) Object.Destroy(m_camera.gameObject);
            if (drained && m_directory != null && Directory.Exists(m_directory))
                Directory.Delete(m_directory, true); // The GUID fixture directory created by this test.
            yield return new ExitPlayMode();
            Assert.That(drained, Is.True, "The yaw fixture did not drain its stream session.");
        }

        [UnityTest, Category("LodSched_YawOrder")]
        public IEnumerator PublishedCutResortsAfterSubToleranceYawWithoutReadingOrRefining()
        {
            yield return OpenFullCut();
            var before = m_owner.AcceptanceReadState();
            Assert.That((before.Covered, before.Required, before.RequestStarts), Is.EqualTo((2, 2, 2L)));

            var leftBefore = m_owner.AcceptancePageCounts(0, 0);
            var rightBefore = m_owner.AcceptancePageCounts(1, 0);
            Assert.That(leftBefore.Slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(rightBefore.Slot, Is.GreaterThanOrEqualTo(0));
            Assert.That(leftBefore.Slot, Is.Not.EqualTo(rightBefore.Slot));
            int pageSize = m_owner.AcceptanceRenderer.PageCapacity;
            uint left = checked((uint)(leftBefore.Slot * pageSize));
            uint right = checked((uint)(rightBefore.Slot * pageSize));
            var previousView = m_camera.worldToCameraMatrix;
            var previousOrder = CaptureOrder();
            CollectionAssert.AreEqual(ExpectedOrder(previousView, left, right), previousOrder);

            double turnAt = Time.realtimeSinceStartupAsDouble;
            m_camera.transform.rotation = Quaternion.Euler(0f, HalfYaw, 0f);
            var changedView = m_camera.worldToCameraMatrix;
            Assert.That(Vector3.Angle(previousView.GetRow(2), changedView.GetRow(2)),
                Is.EqualTo(2 * HalfYaw).Within(0.01f), "The fixture must exercise a small, nonzero depth-axis change.");
            var changedOrder = ExpectedOrder(changedView, left, right);
            CollectionAssert.AreEqual(new[] { previousOrder[1], previousOrder[0] }, changedOrder,
                "The true depth order reverses although the camera moved only three degrees.");

            // There is no finer LOD or additional page to wake this order. Hold the new pose: the same
            // two committed ranges must be globally re-sorted and published by the view-only path.
            yield return Until(() => m_owner.AcceptanceReadState().Sequence > before.Sequence,
                "view-only publication after the sub-tolerance yaw", 4);
            double publishMs = (Time.realtimeSinceStartupAsDouble - turnAt) * 1000d;
            var after = m_owner.AcceptanceReadState();
            Assert.That(after.Covered, Is.EqualTo(before.Covered));
            Assert.That(after.RequestStarts, Is.EqualTo(before.RequestStarts));
            Assert.That(after.SortStarts, Is.EqualTo(before.SortStarts + 1));
            CollectionAssert.AreEqual(Members(before), Members(after));
            Assert.That(m_owner.AcceptancePageCounts(0, 0).SlotGeneration, Is.EqualTo(leftBefore.SlotGeneration));
            Assert.That(m_owner.AcceptancePageCounts(1, 0).SlotGeneration, Is.EqualTo(rightBefore.SlotGeneration));
            CollectionAssert.AreEqual(changedOrder, CaptureOrder());

            // A stationary view does not keep generating order work after the final reconciliation.
            double until = Time.realtimeSinceStartupAsDouble + 0.23d;
            while (Time.realtimeSinceStartupAsDouble < until)
                yield return null;
            Assert.That(m_owner.AcceptanceReadState().SortStarts, Is.EqualTo(after.SortStarts));
            Debug.Log(FormattableString.Invariant(
                $"[Gsplat Yaw] viewDeltaDeg={2 * HalfYaw:F1} publishMs={publishMs:F1} before={string.Join(",", previousOrder)} after={string.Join(",", changedOrder)} requestDelta={after.RequestStarts - before.RequestStarts} stableCut=true"));
        }

        [UnityTest, Category("LodSched_YawOrder")]
        public IEnumerator ColdCpuCutPublishesDuringContinuousTranslation()
        {
            var open = m_owner.OpenAsync(m_manifest);
            double deadline = Time.realtimeSinceStartupAsDouble + 20d;
            int frame = 0;
            // Keep moving through dispatch AND completion. Stopping to wait for readiness would let
            // a pose-invalidated worker finally return and hide the cold-start starvation.
            do
            {
                m_owner.transform.position = new Vector3(++frame % 31 * 0.002f, 0f, frame % 17 * 0.001f);
                yield return null;
                if (open.IsCompleted)
                    open.GetAwaiter().GetResult();
            }
            while (!m_owner.AcceptanceReadState().CoarseReady && Time.realtimeSinceStartupAsDouble < deadline);

            var moving = m_owner.AcceptanceReadState();
            Assert.That(moving.CoarseReady, Is.True, $"reads={moving.RequestStarts}, sorts={moving.SortStarts}");
            Assert.That(moving.SortBackend, Is.EqualTo("ThreadedCpu"));
            Assert.That((moving.Covered, moving.Required, moving.RequestStarts), Is.EqualTo((2, 2, 2L)));
            Assert.That(moving.SortStarts, Is.EqualTo(moving.Sequence), "Translation must not discard any work.");
            AssertCurrentPlacement();
        }

        [UnityTest, Category("LodSched_YawOrder")]
        public IEnumerator CommittedCpuCutFollowsTranslationWithoutUploadingAnotherOrder()
        {
            yield return OpenFullCut();
            var before = m_owner.AcceptanceReadState();
            var snapshot = m_owner.AcceptanceRenderer.CurrentSnapshot;
            var order = CaptureOrder();
            for (int frame = 1; frame <= 12; ++frame)
            {
                m_owner.transform.position = new Vector3(0.01f * frame, 0f, -0.005f * frame);
                yield return null;
                AssertCurrentPlacement();
                Assert.That(m_owner.AcceptanceRenderer.CurrentSnapshot, Is.SameAs(snapshot));
            }

            var after = m_owner.AcceptanceReadState();
            Assert.That((after.SortStarts, after.Sequence, after.RequestStarts),
                Is.EqualTo((before.SortStarts, before.Sequence, before.RequestStarts)));
            CollectionAssert.AreEqual(order, CaptureOrder());
        }

        [UnityTest, Category("LodSched_YawOrder")]
        public IEnumerator ObjectTurnDuringCpuSortPublishesAtLivePoseThenReconcilesDepthAxis()
        {
            yield return OpenFullCut();
            var before = m_owner.AcceptanceReadState();
            var initialOrder = CaptureOrder();
            var held = new StreamAcceptanceJobGate();
            var catchUp = new StreamAcceptanceJobGate();
            try
            {
                m_owner.AcceptanceWaitAfterSort = held;
                m_owner.transform.rotation = Quaternion.Euler(0f, -2f * HalfYaw, 0f);
                yield return Until(() => held.Arrived, "object yaw reverses the two depths", 4);
                AssertCurrentPlacement();

                // The first worker owns a reversed order. Change pose again while it still owns
                // the workspace; gate its successor to observe the intermediate publication.
                m_owner.AcceptanceWaitAfterSort = catchUp;
                m_owner.transform.rotation = Quaternion.identity;
                m_owner.transform.localScale = new Vector3(1.25f, 0.5f, 1f);
                held.AllowReturn();
                yield return Until(() => catchUp.Arrived, "the live axis requests reconciliation", 4);
                AssertCurrentPlacement();
                Assert.That(m_owner.AcceptanceReadState().Sequence, Is.EqualTo(before.Sequence + 1));
                CollectionAssert.AreEqual(new[] { initialOrder[1], initialOrder[0] }, CaptureOrder());

                catchUp.AllowReturn();
                yield return Until(() => m_owner.AcceptanceReadState().Sequence == before.Sequence + 2,
                    "the final depth axis publishes", 4);
                CollectionAssert.AreEqual(initialOrder, CaptureOrder());
                Assert.That(m_owner.AcceptanceReadState().RequestStarts, Is.EqualTo(before.RequestStarts));
            }
            finally
            {
                held.AllowReturn();
                catchUp.AllowReturn();
                m_owner.AcceptanceWaitAfterSort = null;
            }
        }

        IEnumerator OpenFullCut()
        {
            var open = m_owner.OpenAsync(m_manifest);
            yield return Until(() => open.IsCompleted, "fixture opens", 20);
            open.GetAwaiter().GetResult();
            yield return Until(() => m_owner.AcceptanceReadState().CoarseReady, "both coarse points publish", 20);
        }

        void AssertCurrentPlacement()
        {
            var snapshot = m_owner.AcceptanceRenderer.CurrentSnapshot;
            Assert.That(snapshot.LocalToWorld, Is.EqualTo(m_owner.transform.localToWorldMatrix));
            Assert.That(m_owner.TryGetWorldBounds(out var bounds), Is.True);
            Assert.That(Vector3.Distance(snapshot.Bounds.center, bounds.center), Is.LessThan(1e-5f));
            Assert.That(Vector3.Distance(snapshot.Bounds.extents, bounds.extents), Is.LessThan(1e-5f));
        }

        IEnumerator Until(Func<bool> condition, string stage, double seconds)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + seconds;
            while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(condition(), Is.True, stage + ": " + m_owner.Diagnostic);
        }

        uint[] CaptureOrder()
        {
            var snapshot = m_owner.AcceptanceRenderer.CurrentSnapshot;
            Assert.That(snapshot.Count, Is.EqualTo(2));
            var ids = new uint[2];
            snapshot.OrderBuffer.GetData(ids, 0, 0, ids.Length);
            return ids;
        }

        static uint[] ExpectedOrder(Matrix4x4 view, uint left, uint right) =>
            GsplatCpuDepth.ViewDepth(new Vector3(-X, 0, Z), view) <
            GsplatCpuDepth.ViewDepth(new Vector3(X, 0, Z), view)
                ? new[] { left, right } : new[] { right, left };

        static (int Start, int End, int Lod, int File, int Offset, int Count)[] Members(GsplatStreamAcceptanceState state) =>
            Array.ConvertAll(state.Members, m => (m.LeafStart, m.LeafEnd, m.Lod, m.File, m.Offset, m.Count));

        static string WriteDataset(string directory)
        {
            WriteShard(Path.Combine(directory, "left"), -X, Red);
            WriteShard(Path.Combine(directory, "right"), X, Blue);
            var path = Path.Combine(directory, "lod-meta.json");
            File.WriteAllText(path, @"{
  ""version"":1,""lodLevels"":1,""count"":2,""counts"":[2],
  ""filenames"":[""left/meta.json"",""right/meta.json""],
  ""tree"":{""bound"":{""min"":[-0.3,-0.3,-2.3],""max"":[0.3,0.3,-1.7]},""children"":[
    {""bound"":{""min"":[-0.3,-0.3,-2.3],""max"":[0.27,0.3,-1.7]},""lods"":{""0"":{""file"":0,""offset"":0,""count"":1}}},
    {""bound"":{""min"":[-0.27,-0.3,-2.3],""max"":[0.3,0.3,-1.7]},""lods"":{""0"":{""file"":1,""offset"":0,""count"":1}}}
  ]}
}");
            return path;
        }

        static void WriteShard(string folder, float x, string color)
        {
            Directory.CreateDirectory(folder);
            var zero = Convert.FromBase64String(Zero);
            foreach (string plane in new[] { "means_l", "means_u", "scales" })
                File.WriteAllBytes(Path.Combine(folder, plane + ".webp"), zero);
            File.WriteAllBytes(Path.Combine(folder, "quats.webp"), Convert.FromBase64String(QuaternionPixel));
            File.WriteAllBytes(Path.Combine(folder, "sh0.webp"), Convert.FromBase64String(color));
            string scales = string.Join(",", Enumerable.Repeat("-2.3", 256));
            string dc = "1.77245385," + string.Join(",", Enumerable.Repeat("-1.77245385", 255));
            // SOG means are stored in the signed-log domain. Default RUB turns source z=-2 into Unity +2.
            string sx = (Math.Sign(x) * Math.Log(1 + Math.Abs(x))).ToString("R", CultureInfo.InvariantCulture);
            string xyz = "[" + sx + ",0,-1.098612289]";
            File.WriteAllText(Path.Combine(folder, "meta.json"),
                "{\"version\":2,\"count\":1,\"means\":{\"mins\":" + xyz + ",\"maxs\":" + xyz +
                ",\"files\":[\"means_l.webp\",\"means_u.webp\"]},\"scales\":{\"codebook\":[" + scales +
                "],\"files\":[\"scales.webp\"]},\"quats\":{\"files\":[\"quats.webp\"]},\"sh0\":{\"codebook\":[" +
                dc + "],\"files\":[\"sh0.webp\"]}}");
        }
    }
}
