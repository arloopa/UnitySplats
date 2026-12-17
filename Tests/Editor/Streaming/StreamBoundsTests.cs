// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Gsplat.Editor;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    [Category("StreamBounds")]
    public sealed class StreamBoundsTests
    {
        [Test]
        public void ImportedBoundsAreStableAndClearWhenARequiredSourceIsMissing()
        {
            string root = "Assets/GsplatBoundsTest-" + Guid.NewGuid().ToString("N");
            string source = root + "/loose";
            var go = new GameObject("Imported stream bounds witness");
            try
            {
                StreamP3AssetEditorTests.WriteRaw(source);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var asset = GsplatStreamCreateMenu.Create(source + "/lod-meta.json");
                Assert.That(asset.ImportError, Is.Null);
                Assert.That(asset.HasPublishedPin, Is.False, "bounds are catalog metadata, not a publication requirement");
                Assert.That(asset.TryGetLocalBounds(out var imported), Is.True);
                Assert.That(imported.center, Is.EqualTo(new Vector3(0, 0, 1.5f)));
                Assert.That(imported.size, Is.EqualTo(new Vector3(2, 2, 1)));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long id), Is.True);
                string path = AssetDatabase.GetAssetPath(asset);

                var renderer = go.AddComponent<GsplatStreamRenderer>();
                SetSource(renderer, StreamSourceKind.Asset, asset);
                Assert.That(renderer.TryGetLocalBounds(out var cold), Is.True);
                Assert.That(cold, Is.EqualTo(imported));
                Assert.That(renderer.GetProgress().SessionGeneration, Is.Zero);
                Assert.That(go.GetComponent<BoxCollider>(), Is.Null);

                string image = source + "/shard/core.webp";
                string hidden = root + "/moved.webp";
                Assert.That(AssetDatabase.MoveAsset(image, hidden), Is.Empty);
                var invalid = Reimport(path);
                Assert.That(invalid.ImportError, Is.Not.Null);
                Assert.That(invalid.TryGetLocalBounds(out _), Is.False);
                Assert.That(renderer.TryGetLocalBounds(out _), Is.False,
                    "a replacement import must not keep the previous metadata");
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(invalid, out string invalidGuid, out long invalidId), Is.True);
                Assert.That((invalidGuid, invalidId), Is.EqualTo((guid, id)));

                Assert.That(AssetDatabase.MoveAsset(hidden, image), Is.Empty);
                var descriptor = GsplatStreamDescriptor.Read(path);
                new GsplatStreamDescriptor(descriptor.Type, descriptor.SourceGuid, SourceCoordinates.RUF, descriptor.Embed)
                    .Write(path, true);
                var rebound = Reimport(path);
                Assert.That(rebound.ImportError, Is.Null);
                Assert.That(renderer.TryGetLocalBounds(out var differentAxes), Is.True);
                Assert.That(differentAxes.center, Is.EqualTo(new Vector3(0, 0, -1.5f)));
                Assert.That(differentAxes.size, Is.EqualTo(imported.size));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(rebound, out string finalGuid, out long finalId), Is.True);
                Assert.That((finalGuid, finalId), Is.EqualTo((guid, id)));
            }
            finally
            {
                Object.DestroyImmediate(go);
                AssetDatabase.DeleteAsset(root);
            }
        }

        [Test]
        public void WorldBoundsEncloseTransformedCornersAndOnlyFitAnExistingCollider()
        {
            var parent = new GameObject("Bounds affine parent");
            var child = new GameObject("Bounds affine child");
            var asset = ScriptableObject.CreateInstance<GsplatStreamAsset>();
            child.transform.SetParent(parent.transform, false);
            try
            {
                parent.transform.SetPositionAndRotation(new Vector3(3, -4, 8), Quaternion.Euler(21, 37, 6));
                parent.transform.localScale = new Vector3(-2, 0.5f, 3f);
                child.transform.localPosition = new Vector3(1, 0.2f, -2);
                child.transform.localRotation = Quaternion.Euler(14, 26, 72);
                child.transform.localScale = new Vector3(1.1f, 2f, 0.4f);

                var local = new Bounds(new Vector3(2, -1, 3), new Vector3(4, 1, 2));
                asset.SetImport("synthetic", SourceCoordinates.RUF, null, 1, Array.Empty<string>(), local);
                var owner = child.AddComponent<GsplatStreamRenderer>();
                SetSource(owner, StreamSourceKind.Asset, asset);
                Assert.That(owner.TryGetWorldBounds(out var measured), Is.True);

                var expected = new Bounds(child.transform.TransformPoint(local.min), Vector3.zero);
                for (int i = 0; i < 8; ++i)
                {
                    var point = new Vector3((i & 1) == 0 ? local.min.x : local.max.x,
                        (i & 2) == 0 ? local.min.y : local.max.y, (i & 4) == 0 ? local.min.z : local.max.z);
                    expected.Encapsulate(child.transform.TransformPoint(point));
                }

                Assert.That(Vector3.Distance(measured.min, expected.min), Is.LessThan(0.0001f));
                Assert.That(Vector3.Distance(measured.max, expected.max), Is.LessThan(0.0001f));
                Assert.That(owner.FitBoxColliderToStreamBounds(), Is.False);
                Assert.That(child.GetComponent<BoxCollider>(), Is.Null);

                var box = child.AddComponent<BoxCollider>();
                Assert.That(GsplatBoundsUtility.HasDefaultBox(box), Is.True);
                box.center = new Vector3(0.000001f, 0, 0);
                Assert.That(GsplatBoundsUtility.HasDefaultBox(box), Is.False,
                    "a tiny but explicit offset is not a newly added default box");
                box.isTrigger = true;
                var authoredCenter = box.center;
                Assert.That(owner.TryGetLocalBounds(out _), Is.True);
                Assert.That(box.center, Is.EqualTo(authoredCenter), "reading never fits a box");
                Assert.That(owner.FitBoxColliderToStreamBounds(), Is.True);
                Assert.That(box.center, Is.EqualTo(local.center));
                Assert.That(box.size, Is.EqualTo(local.size));
                Assert.That(box.isTrigger, Is.True);
                Assert.That(owner.FitBoxColliderToStreamBounds(), Is.False);
            }
            finally
            {
                Object.DestroyImmediate(parent);
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void UnopenedUrlAndLocalNeverBorrowAHiddenAssetBounds()
        {
            var go = new GameObject("Unopened source bounds witness");
            var asset = ScriptableObject.CreateInstance<GsplatStreamAsset>();
            try
            {
                var owner = go.AddComponent<GsplatStreamRenderer>();
                asset.SetImport("synthetic", SourceCoordinates.RUF, null, 1, Array.Empty<string>(),
                    new Bounds(new Vector3(2, 3, 4), Vector3.one));
                var box = go.AddComponent<BoxCollider>();
                box.center = new Vector3(1, 2, 3);
                foreach (var kind in new[] { StreamSourceKind.Unassigned, StreamSourceKind.Url,
                    StreamSourceKind.StreamingAssets, StreamSourceKind.LocalPath })
                {
                    SetSource(owner, kind, asset);
                    Assert.That(owner.TryGetLocalBounds(out var local), Is.False, kind.ToString());
                    Assert.That(local, Is.EqualTo(default(Bounds)));
                    Assert.That(owner.TryGetWorldBounds(out _), Is.False);
                    Assert.That(owner.FitBoxColliderToStreamBounds(), Is.False);
                    Assert.That(box.center, Is.EqualTo(new Vector3(1, 2, 3)));
                    Assert.That(owner.GetProgress().SessionGeneration, Is.Zero, "observation never opens the source");
                }
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(asset);
            }
        }

        static GsplatStreamAsset Reimport(string path)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            return AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
        }

        static void SetSource(GsplatStreamRenderer renderer, StreamSourceKind kind, GsplatStreamAsset asset)
        {
            using var serialized = new SerializedObject(renderer);
            serialized.FindProperty("m_sourceKind").intValue = (int)kind;
            serialized.FindProperty("m_streamAsset").objectReferenceValue = asset;
            serialized.FindProperty("m_url").stringValue = "http://127.0.0.1:2/not-started/lod-meta.json";
            serialized.FindProperty("m_streamingAssetsManifest").stringValue = "not-started/lod-meta.json";
            serialized.FindProperty("m_localManifest").stringValue = "not-started/lod-meta.json";
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }

    [Category("StreamBounds")]
    public sealed class StreamBoundsLiveTests
    {
        const int k_layer = 26;
        readonly List<(Camera Camera, int Mask)> m_masks = new();
        string m_fixture;
        GsplatStreamRenderer m_owner;
        Camera m_camera;
        RenderTexture m_target;

        [UnitySetUp]
        public IEnumerator Enter()
        {
            yield return new EnterPlayMode();
            m_fixture = "Assets/GsplatBoundsLive-" + Guid.NewGuid().ToString("N");
            StreamP3AssetEditorTests.WriteRaw(m_fixture + "/a");
            StreamP3AssetEditorTests.WriteRaw(m_fixture + "/b");
            foreach (var camera in Camera.allCameras)
            {
                m_masks.Add((camera, camera.cullingMask));
                camera.cullingMask &= ~(1 << k_layer);
            }

            var owner = new GameObject("Live catalog bounds witness") { layer = k_layer };
            m_owner = owner.AddComponent<GsplatStreamRenderer>();
        }

        [UnityTest]
        public IEnumerator VerifiedRawBoundsRemainAcrossRealLodChangesAndNeverAcrossSourceGeneration()
        {
            string a = Path.GetFullPath(Path.Combine(m_fixture, "a"));
            string lo = Path.Combine(a, "shard");
            string hi = Path.Combine(a, "fine");
            Directory.CreateDirectory(hi);
            foreach (string file in new[] { "core.webp", "quat.webp", "meta.json" })
                File.Copy(Path.Combine(lo, file), Path.Combine(hi, file));
            string first = Path.Combine(a, "lod-meta.json");
            File.WriteAllText(first, "{\"lodLevels\":2,\"filenames\":[\"fine/meta.json\",\"shard/meta.json\"]," +
                "\"tree\":{\"bound\":{\"min\":[-1,-1,-2],\"max\":[1,1,-1]}," +
                "\"lods\":{\"0\":{\"file\":0,\"count\":1},\"1\":{\"file\":1,\"count\":1}}}}");
            Assert.That(m_owner.TryGetLocalBounds(out _), Is.False);
            m_owner.AcceptanceBlockShard(0);
            Task open = m_owner.OpenAsync(first);
            Assert.That(m_owner.TryGetLocalBounds(out _), Is.False);
            yield return WaitFor(() => open.IsCompleted, "raw open");
            Assert.That(open.Status, Is.EqualTo(TaskStatus.RanToCompletion), open.Exception?.ToString());

            Assert.That(m_owner.TryGetLocalBounds(out var initial), Is.True);
            Assert.That(initial.center, Is.EqualTo(new Vector3(0, 0, 1.5f)));
            Assert.That(initial.size, Is.EqualTo(new Vector3(2, 2, 1)));
            Assert.That(m_owner.GetProgress().FirstDrawSubmitted, Is.False);

            var cameraObject = new GameObject("Live catalog bounds Game camera");
            m_camera = cameraObject.AddComponent<Camera>();
            m_camera.cullingMask = 1 << k_layer;
            m_camera.clearFlags = CameraClearFlags.SolidColor;
            m_camera.allowHDR = false;
            m_camera.allowMSAA = false;
            m_target = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Assert.That(m_target.Create(), Is.True);
            m_camera.targetTexture = m_target;
            yield return WaitFor(() => HasDrawnLevel(1), "coarse LOD");
            Assert.That(m_owner.TryGetLocalBounds(out var coarse), Is.True);
            Assert.That(coarse, Is.EqualTo(initial));

            m_owner.AcceptanceAllowShard(0);
            yield return WaitFor(() => HasDrawnLevel(0), "fine LOD");
            Assert.That(m_owner.TryGetLocalBounds(out var fine), Is.True);
            Assert.That(fine, Is.EqualTo(initial));

            m_camera.enabled = false;
            string second = Path.GetFullPath(Path.Combine(m_fixture, "b", "lod-meta.json"));
            File.WriteAllText(second, File.ReadAllText(second).Replace("[-1,-1,-2]", "[-3,-1,-2]")
                .Replace("[1,1,-1]", "[3,1,-1]"));
            Task reopen = m_owner.OpenAsync(second);
            Assert.That(m_owner.TryGetLocalBounds(out _), Is.False, "do not borrow the preceding generation");
            yield return WaitFor(() => reopen.IsCompleted, "replacement raw open");
            Assert.That(reopen.Status, Is.EqualTo(TaskStatus.RanToCompletion), reopen.Exception?.ToString());
            Assert.That(m_owner.TryGetLocalBounds(out var replacement), Is.True);
            Assert.That(replacement.size, Is.EqualTo(new Vector3(6, 2, 1)));

            Task close = m_owner.CloseAsync();
            Assert.That(m_owner.TryGetLocalBounds(out _), Is.False);
            yield return WaitFor(() => close.IsCompleted, "retirement");
            Assert.That(close.Status, Is.EqualTo(TaskStatus.RanToCompletion), close.Exception?.ToString());
            Assert.That(m_owner.TryGetLocalBounds(out _), Is.False);
        }

        bool HasDrawnLevel(int level)
        {
            var p = m_owner.GetProgress();
            return p.FirstDrawSubmitted && p.CommittedLods.Count == 1 && p.CommittedLods[0].Level == level;
        }

        IEnumerator WaitFor(Func<bool> condition, string stage)
        {
            double deadline = Time.realtimeSinceStartupAsDouble + 15;
            while (!condition() && Time.realtimeSinceStartupAsDouble < deadline)
                yield return null;
            Assert.That(condition(), Is.True, $"{stage}: {m_owner?.Diagnostic}");
        }

        [UnityTearDown]
        public IEnumerator Leave()
        {
            if (!Application.isPlaying)
                yield break;

            if (m_owner)
            {
                Task close = m_owner.CloseAsync();
                double deadline = Time.realtimeSinceStartupAsDouble + 10;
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

            // Only the uniquely named fixture created by this test is eligible for cleanup.
            if (!string.IsNullOrEmpty(m_fixture) && m_fixture.StartsWith("Assets/GsplatBoundsLive-", StringComparison.Ordinal))
            {
                AssetDatabase.ImportAsset(m_fixture, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.DeleteAsset(m_fixture);
            }
            yield return new ExitPlayMode();
        }
    }
}
