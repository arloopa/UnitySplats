// SPDX-License-Identifier: MIT
// Real graphics regressions; no scene assets or user fixtures are required.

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
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    public sealed class StreamGpuOrderTests
    {
        const int Layer = 28;
        const int PixelSize = 129;
        const float X = 0.025f;
        const float Z = 2f;
        const float Pose = 38f;
        const float Dominance = 0.04f;
        const string Marker = "[Gsplat GPU Order]";
        const string Zero = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw==";
        const string QuaternionPixel = "UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAEAdQwAIWsPyBiOh/AAA=";
        const string Red = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAEAeQkQUMRET/Aw==";
        const string Blue = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAEAeQGQUMRET/Aw==";

        readonly List<(Camera Camera, int Mask)> m_savedMasks = new();
        string m_directory, m_manifest;
        Camera m_game, m_scene;
        RenderTexture m_gameTarget, m_sceneTarget;
        Texture2D m_cpuPixel;
        GsplatStreamRenderer m_owner;
        long m_cpuBaseline, m_gpuBaseline;
        int m_gamePasses, m_scenePasses;
        GsplatSettings m_settings;
        int m_savedTarget;

        [UnitySetUp]
        public IEnumerator Enter()
        {
            yield return new EnterPlayMode();
            Assert.That(SystemInfo.graphicsDeviceType, Is.Not.EqualTo(GraphicsDeviceType.Null));
            var facts = GsplatStreamRenderer.AcceptanceReadBudget();
            m_settings = GsplatSettings.Instance;
            m_savedTarget = m_settings.StreamedLodTargetSplats;
            m_cpuBaseline = facts.CpuUsed;
            m_gpuBaseline = facts.GpuUsed;
            foreach (var existing in Camera.allCameras)
            {
                m_savedMasks.Add((existing, existing.cullingMask));
                existing.cullingMask &= ~(1 << Layer);
            }

            m_directory = Path.Combine(Path.GetTempPath(), "GsplatGpuMatrix-" + Guid.NewGuid().ToString("N"));
            m_manifest = WriteDataset(m_directory);
            m_game = MakeCamera("GPU matrix Game", CameraType.Game, -Pose, out m_gameTarget);
            m_scene = MakeCamera("GPU matrix synthetic SceneView", CameraType.SceneView, Pose, out m_sceneTarget);
            m_scene.enabled = false;
            m_cpuPixel = new Texture2D(PixelSize, PixelSize, TextureFormat.RGBAFloat, false, true);
            RenderPipelineManager.endCameraRendering += CountCamera;
            var root = new GameObject("GPU matrix stream") { layer = Layer };
            m_owner = root.AddComponent<GsplatStreamRenderer>();
        }

        [UnityTearDown]
        public IEnumerator Leave()
        {
            RenderPipelineManager.endCameraRendering -= CountCamera;
            Task close = m_owner ? m_owner.CloseAsync() : Task.CompletedTask;
            double deadline = Time.realtimeSinceStartupAsDouble + 15d;
            while (!close.IsCompleted && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            bool drained = close.Status == TaskStatus.RanToCompletion;
            var budget = GsplatStreamRenderer.AcceptanceReadBudget();
            if (m_settings) m_settings.StreamedLodTargetSplats = m_savedTarget;
            foreach (var pair in m_savedMasks)
                if (pair.Camera) pair.Camera.cullingMask = pair.Mask;
            m_savedMasks.Clear();
            if (m_owner) Object.Destroy(m_owner.gameObject);
            if (m_game) Object.Destroy(m_game.gameObject);
            if (m_scene) Object.Destroy(m_scene.gameObject);
            if (m_gameTarget) Object.Destroy(m_gameTarget);
            if (m_sceneTarget) Object.Destroy(m_sceneTarget);
            if (m_cpuPixel) Object.Destroy(m_cpuPixel);
            if (drained && m_directory != null && Directory.Exists(m_directory))
            {
                string actual = Path.GetFullPath(m_directory);
                string expected = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
                if (Path.GetDirectoryName(actual) == expected && Path.GetFileName(actual).StartsWith("GsplatGpuMatrix-"))
                    Directory.Delete(actual, true);
            }
            yield return new ExitPlayMode();
            Assert.That(drained, Is.True, "diagnostic stream did not close");
            Assert.That((budget.CpuUsed, budget.GpuUsed), Is.EqualTo((m_cpuBaseline, m_gpuBaseline)));
        }

        void CountCamera(ScriptableRenderContext _, Camera camera)
        {
            if (camera == m_game) m_gamePasses++;
            if (camera == m_scene) m_scenePasses++;
        }

        static Camera MakeCamera(string name, CameraType type, float yaw, out RenderTexture target)
        {
            var go = new GameObject(name);
            var c = go.AddComponent<Camera>();
            c.cameraType = type;
            c.cullingMask = 1 << Layer;
            c.fieldOfView = 110f; // Both opposing off-axis views still contain the overlapping two-splat witness.
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = Color.black;
            c.allowHDR = false; c.allowMSAA = false;
            c.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
            target = new RenderTexture(PixelSize, PixelSize, 24, RenderTextureFormat.ARGBHalf,
                RenderTextureReadWrite.Linear) { name = name + " colors" };
            Assert.That(target.Create(), Is.True, "real RenderGraph target must allocate");
            c.targetTexture = target;
            return c;
        }

        IEnumerator Open()
        {
            Task open = m_owner.OpenAsync(m_manifest);
            yield return Wait(() => open.IsCompleted, "open");
            Assert.That(open.Status, Is.EqualTo(TaskStatus.RanToCompletion), open.Exception?.ToString());
            yield return Wait(() => m_owner.AcceptanceReadState().CoarseReady &&
                m_owner.AcceptanceReadState().FirstDrawSubmitted && m_gamePasses > 0, "actual Game RenderGraph draw");
        }

        /// <summary>Checks actual indexed GPU draw order, source-stable ties, and measured mode on a real API.</summary>
        [UnityTest, Category("LodSched_GpuOrder")]
        public IEnumerator ActualBackendReordersTheFixedCutAndPreservesSourceStableDepthTies()
        {
            yield return Open();
            var initial = m_owner.AcceptanceReadState();
            bool gpu = GsplatSorter.Instance.GpuSortEnabled;
            Assert.That(initial.SortBackend, Is.EqualTo(gpu ? "GpuRadix" : "ThreadedCpu"), "route must follow the ordinary compute capability");
            long c = initial.SortPoints;
            long expectedScratch = gpu ? checked(12 * c + 1024 * ((c + 3839) / 3840) + 8192) : 0;
            long expectedLease = gpu ? checked(24L * 4096 * initial.PhysicalSlots + 8 * c + expectedScratch)
                : checked(36L * 4096 * initial.PhysicalSlots);
            Assert.That(initial.GpuScratchBytes, Is.EqualTo(expectedScratch));
            Assert.That(initial.GpuUsed - m_gpuBaseline, Is.EqualTo(expectedLease), "actual allocation must include the radix scratch");
            Assert.That(initial.RequestStarts, Is.EqualTo(2));
            uint left = SlotId(0), right = SlotId(1);
            uint[] before = Expected(m_game, left, right);
            yield return Wait(() => MatchingOrder(before), "initial hardware order");
            m_game.transform.rotation = Quaternion.Euler(0f, Pose, 0f);
            uint[] opposite = Expected(m_game, left, right);
            CollectionAssert.AreEqual(new[] { before[1], before[0] }, opposite);
            yield return Wait(() => MatchingOrder(opposite), "opposite hardware order");
            m_game.transform.rotation = Quaternion.identity;
            var tied = new[] { left, right };
            yield return Wait(() => MatchingOrder(tied), "stable equal-depth order by logical source index");
            for (int i = 0; i < 5; ++i) yield return null;
            CollectionAssert.AreEqual(tied, ReadOrder());
            var after = m_owner.AcceptanceReadState();
            Assert.That((after.Covered, after.Required, after.RequestStarts), Is.EqualTo((2, 2, initial.RequestStarts)));
            Assert.That(SlotId(0), Is.EqualTo(left)); Assert.That(SlotId(1), Is.EqualTo(right));
            if (gpu)
            {
                Assert.That(after.GpuPrimarySorts, Is.GreaterThanOrEqualTo(3));
                Assert.That(after.GpuPrimaryCacheHits, Is.GreaterThan(0));
            }
            else
            {
                Assert.That(after.GpuPrimarySorts, Is.Zero);
                Assert.That(after.SortStarts, Is.GreaterThan(0));
                Assert.That(after.SortFallbackReason, Is.Not.Null.And.Not.Empty);
            }
            Debug.Log($"{Marker} phase=primary actualAPI={SystemInfo.graphicsDeviceType} compute={SystemInfo.supportsComputeShaders} " +
                $"ordinaryGpu={gpu} sortBackend={after.SortBackend} gpuDispatches={after.GpuPrimarySorts} " +
                $"fallbackReason={after.SortFallbackReason ?? "none"} " +
                $"gpuCacheHits={after.GpuPrimaryCacheHits} scratch={after.GpuScratchBytes} before={string.Join(",", before)} " +
                $"opposite={string.Join(",", opposite)} ties={string.Join(",", tied)} gpuLease={after.GpuUsed - m_gpuBaseline}");
        }

        /// <summary>Uses a real second URP camera tagged SceneView to distinguish opposite alpha composites.</summary>
        [UnityTest, Category("LodSched_GpuOrder")]
        public IEnumerator OpposingGameAndSceneTypeCamerasExposeTheirActuallyRenderedSignedOrder()
        {
            yield return Open();
            m_scene.enabled = true;
            yield return Wait(() => m_scenePasses >= 3 && m_gamePasses >= 3, "both RenderGraph cameras executed");
            bool expectGameRed = NearIsLeft(m_game);
            bool expectSceneRed = NearIsLeft(m_scene);
            Assert.That(expectSceneRed, Is.Not.EqualTo(expectGameRed), "opposing views must reverse the depth pair");
            yield return Wait(() => Matches(ReadDominance(m_game, m_gameTarget), expectGameRed), "primary alpha-order color");
            float gameBefore = ReadDominance(m_game, m_gameTarget);
            float sceneBefore = ReadDominance(m_scene, m_sceneTarget);
            bool ownSceneOrder = Matches(sceneBefore, expectSceneRed);
            var begin = m_owner.AcceptanceReadState();
            int startGame = m_gamePasses, startScene = m_scenePasses;
            int pendingSamples = 0, coverageMisses = 0;
            for (int i = 0; i < 12; ++i)
            {
                float yaw = Mathf.Lerp(-Pose, Pose, i / 11f);
                m_game.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                m_scene.transform.rotation = Quaternion.Euler(0f, -yaw, 0f);
                yield return null;
                var state = m_owner.AcceptanceReadState();
                if (state.PendingPublish) pendingSamples++;
                if (state.Covered != 2) coverageMisses++;
            }
            yield return Wait(() => Matches(ReadDominance(m_game, m_gameTarget), !expectGameRed), "primary final color switched");
            float gameAfter = ReadDominance(m_game, m_gameTarget);
            float sceneAfter = ReadDominance(m_scene, m_sceneTarget);
            bool ownSceneAfter = Matches(sceneAfter, !expectSceneRed);
            var end = m_owner.AcceptanceReadState();
            Assert.That(coverageMisses, Is.Zero);
            if (end.SortBackend == "GpuRadix")
            {
                Assert.That(ownSceneOrder && ownSceneAfter, Is.True, "actual SceneView-like alpha must match its own axis");
                Assert.That(end.GpuPrimarySorts - begin.GpuPrimarySorts, Is.GreaterThanOrEqualTo(6));
                Assert.That(end.GpuOtherSorts - begin.GpuOtherSorts, Is.GreaterThanOrEqualTo(6));
                Assert.That(pendingSamples, Is.Zero, "GPU two-output path must not park this fixed cut in the CPU order ring");
            }
            Assert.That(end.RequestStarts, Is.EqualTo(begin.RequestStarts));
            Assert.That(Mathf.Abs(sceneBefore), Is.GreaterThan(Dominance), "SceneView-like camera must actually render a signed color");
            Assert.That(Mathf.Abs(sceneAfter), Is.GreaterThan(Dominance), "SceneView-like camera must still render after the yaw sweep");
            Debug.Log($"{Marker} phase=opposing actualAPI={SystemInfo.graphicsDeviceType} sceneType={m_scene.cameraType} " +
                $"ownSceneBefore={ownSceneOrder} ownSceneAfter={ownSceneAfter} " +
                $"gameRminusB={gameBefore:F3}->{gameAfter:F3} sceneRminusB={sceneBefore:F3}->{sceneAfter:F3} " +
                $"gamePasses={m_gamePasses - startGame} scenePasses={m_scenePasses - startScene} " +
                $"pendingSamples={pendingSamples} sortStarts={end.SortStarts - begin.SortStarts} readDelta={end.RequestStarts - begin.RequestStarts} " +
                $"sortBackend={end.SortBackend} gpuPrimaryDelta={end.GpuPrimarySorts - begin.GpuPrimarySorts} " +
                $"gpuOtherDelta={end.GpuOtherSorts - begin.GpuOtherSorts}");
        }

        /// <summary>Proves GPU payloads contain exactly the retained nonzero-offset shared span, even when another leaf downgrades.</summary>
        [UnityTest, Category("LodSched_GpuOrder")]
        public IEnumerator SharedSourcePageOnlySeedsCommittedPhysicalOffsets()
        {
            m_manifest = WriteSharedDataset(Path.Combine(m_directory, "shared"));
            m_game.transform.SetPositionAndRotation(new Vector3(0.9f, 0, 0), Quaternion.identity);
            m_owner.AcceptanceSetCapacityCap(3, 4);
            m_settings.StreamedLodTargetSplats = 4;
            yield return Open();
            yield return Wait(() =>
            {
                var state = m_owner.AcceptanceReadState();
                return state.Members.Length == 2 && state.Members.All(m => m.File == 0 && m.Lod == 0);
            }, "two independent fine spans share one physical page");
            var shared = m_owner.AcceptancePageCounts(0, 0);
            Assert.That(shared.Uploads, Is.EqualTo(1));
            uint baseSlot = checked((uint)(shared.Slot * 4096));
            Assert.That(shared.Slot, Is.GreaterThanOrEqualTo(0));
            CollectionAssert.AreEqual(new[] { baseSlot, baseSlot + 1, baseSlot + 2, baseSlot + 3 },
                ReadCurrentOrder(4));

            m_settings.StreamedLodTargetSplats = 3;
            yield return Wait(() =>
            {
                var state = m_owner.AcceptanceReadState();
                return state.Members.Length == 2 && state.Members.Any(m => m.File == 1 && m.Lod == 1 && m.Count == 1) &&
                    state.Members.Any(m => m.File == 0 && m.Lod == 0 && m.Offset == 2 && m.Count == 2);
            }, "only the right fine span remains alongside the left coarse leaf");
            var held = m_owner.AcceptancePageCounts(0, 0);
            Assert.That((held.Slot, held.SlotGeneration, held.Uploads, held.Releases),
                Is.EqualTo((shared.Slot, shared.SlotGeneration, 1, 0)));
            uint coarse = SlotId(1);
            // All points have the same view depth, so the exact stable seed order is logical file/offset,
            // not allocation order. This excludes both the stale left fine IDs and all page padding.
            CollectionAssert.AreEqual(new[] { baseSlot + 2, baseSlot + 3, coarse }, ReadCurrentOrder(3));
            Assert.That(m_owner.AcceptanceReadState().Covered, Is.EqualTo(2));
        }

        uint[] ReadCurrentOrder(int count)
        {
            var snapshot = m_owner.AcceptanceRenderer.CurrentSnapshot;
            Assert.That(snapshot?.Count, Is.EqualTo(count));
            var result = new uint[count];
            snapshot.OrderBuffer.GetData(result, 0, 0, count);
            return result;
        }

        static bool Matches(float dominance, bool redNear) => redNear ? dominance > Dominance : dominance < -Dominance;
        static bool NearIsLeft(Camera camera)
        {
            var view = camera.worldToCameraMatrix;
            return GsplatCpuDepth.ViewDepth(new Vector3(-X, 0, Z), view) >
                GsplatCpuDepth.ViewDepth(new Vector3(X, 0, Z), view);
        }
        static uint[] Expected(Camera c, uint l, uint r) => NearIsLeft(c) ? new[] { r, l } : new[] { l, r };

        uint SlotId(int file)
        {
            var page = m_owner.AcceptancePageCounts(file, 0);
            Assert.That(page.Slot, Is.GreaterThanOrEqualTo(0));
            return (uint)(page.Slot * 4096);
        }

        uint[] ReadOrder()
        {
            var s = m_owner.AcceptanceRenderer.CurrentSnapshot;
            if (s == null || s.Count != 2)
                return null;
            var ids = new uint[2];
            s.OrderBuffer.GetData(ids, 0, 0, ids.Length);
            return ids;
        }

        bool MatchingOrder(uint[] order)
        {
            var actual = ReadOrder();
            return actual != null && actual[0] == order[0] && actual[1] == order[1];
        }

        float ReadDominance(Camera camera, RenderTexture target)
        {
            Vector3 projected = camera.WorldToViewportPoint(new Vector3(0, 0, Z));
            int cx = Mathf.Clamp((int)(projected.x * PixelSize), 2, PixelSize - 3);
            int cy = Mathf.Clamp((int)(projected.y * PixelSize), 2, PixelSize - 3);
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = target;
                m_cpuPixel.ReadPixels(new Rect(0, 0, PixelSize, PixelSize), 0, 0, false);
                float total = 0f;
                for (int y = cy - 1; y <= cy + 1; ++y)
                    for (int x = cx - 1; x <= cx + 1; ++x)
                    {
                        var sample = m_cpuPixel.GetPixel(x, y);
                        total += sample.r - sample.b;
                    }
                return total / 9f;
            }
            finally { RenderTexture.active = previous; }
        }

        IEnumerator Wait(Func<bool> predicate, string stage)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 10d;
            while (!predicate() && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(predicate(), Is.True, $"{stage}: {m_owner.Diagnostic}");
        }

        static string WriteSharedDataset(string directory)
        {
            const string zero4 = "UklGRhoAAABXRUJQVlA4TA4AAAAvAwAAAAcQEf0PRET/Aw==";
            const string quat4 = "UklGRh4AAABXRUJQVlA4TBEAAAAvAwAAEAdQwAIWsPyBiOh/AAA=";
            // Both low/high mean bytes are 0 for the two left samples and 255 for the two right ones.
            const string split4 = "UklGRh4AAABXRUJQVlA4TBEAAAAvAwAAAA8Q8x/zH4YyRPQ/AAA=";
            string fine = Path.Combine(directory, "fine");
            Directory.CreateDirectory(fine);
            foreach (string plane in new[] { "means_l", "means_u" })
                File.WriteAllBytes(Path.Combine(fine, plane + ".webp"), Convert.FromBase64String(split4));
            foreach (string plane in new[] { "scales", "sh0" })
                File.WriteAllBytes(Path.Combine(fine, plane + ".webp"), Convert.FromBase64String(zero4));
            File.WriteAllBytes(Path.Combine(fine, "quats.webp"), Convert.FromBase64String(quat4));
            string scales = string.Join(",", Enumerable.Repeat("-2.3", 256));
            string dc = string.Join(",", Enumerable.Repeat("0", 256));
            File.WriteAllText(Path.Combine(fine, "meta.json"),
                "{\"version\":2,\"count\":4,\"means\":{\"mins\":[-0.470003629,0,-1.098612289]," +
                "\"maxs\":[0.470003629,0,-1.098612289],\"files\":[\"means_l.webp\",\"means_u.webp\"]}," +
                "\"scales\":{\"codebook\":[" + scales + "],\"files\":[\"scales.webp\"]}," +
                "\"quats\":{\"files\":[\"quats.webp\"]},\"sh0\":{\"codebook\":[" + dc + "],\"files\":[\"sh0.webp\"]}}");
            WriteShard(Path.Combine(directory, "coarseL"), -0.6f, Red);
            WriteShard(Path.Combine(directory, "coarseR"), 0.6f, Blue);
            string manifest = Path.Combine(directory, "lod-meta.json");
            // Separate coarse files preserve the two leaves through catalog normalization even though the fine intervals are contiguous.
            File.WriteAllText(manifest, @"{
  ""version"":1,""lodLevels"":2,""count"":6,""counts"":[4,2],
  ""filenames"":[""fine/meta.json"",""coarseL/meta.json"",""coarseR/meta.json""],
  ""tree"":{""bound"":{""min"":[-0.75,-0.2,-2.2],""max"":[0.75,0.2,-1.8]},""children"":[
    {""bound"":{""min"":[-0.75,-0.2,-2.2],""max"":[-0.45,0.2,-1.8]},""lods"":{""0"":{""file"":0,""offset"":0,""count"":2},""1"":{""file"":1,""offset"":0,""count"":1}}},
    {""bound"":{""min"":[0.45,-0.2,-2.2],""max"":[0.75,0.2,-1.8]},""lods"":{""0"":{""file"":0,""offset"":2,""count"":2},""1"":{""file"":2,""offset"":0,""count"":1}}}
  ]}
}");
            return manifest;
        }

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
