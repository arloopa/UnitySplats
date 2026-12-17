// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using CompressionLevel = System.IO.Compression.CompressionLevel;
using System.Linq;
using System.Threading;
using Gsplat.Editor;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    [Category("SogP3")]
    public sealed class StreamP3AssetEditorTests
    {
        string root;

        [SetUp]
        public void CreateFixture()
        {
            root = "Assets/GsplatP3Test-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Full(root));
            WriteRaw(root + "/loose");
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        }

        [TearDown]
        public void RemoveFixture() => AssetDatabase.DeleteAsset(root);

        [Test]
        public void ParallelImageVerificationPreservesFingerprintAndHandlesCancellation()
        {
            using var source = new LocalStreamSource(Full(root + "/loose/lod-meta.json"));
            var serial = new StreamSourceInventory(source, SourceCoordinates.Unspecified, default);
            foreach (int slots in new[] { 2, 4 })
            {
                var parallel = new StreamSourceInventory(source, SourceCoordinates.Unspecified, default, slots);
                CollectionAssert.AreEqual(serial.Fingerprint, parallel.Fingerprint);
            }
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Catch<OperationCanceledException>(() =>
                new StreamSourceInventory(source, SourceCoordinates.Unspecified, cancelled.Token, 4));
        }

        [Test]
        public void VerificationOnlyBorrowsSpareCpuForAdditionalImages()
        {
            var budget = new StreamBudget(64L << 20, 16L << 20);
            Assert.That(StreamPublicationVerifier.ReserveImageSlots(budget, 2, out var low), Is.EqualTo(1));
            Assert.That(low, Is.Null);
            Assert.That(StreamPublicationVerifier.ReserveImageSlots(budget, 16, out var extra), Is.EqualTo(4));
            Assert.That(budget.CpuUsed, Is.GreaterThan(0));
            extra.Dispose();
            Assert.That(budget.CpuUsed, Is.Zero);
            var tight = new StreamBudget(8L << 20, 16L << 20);
            Assert.That(StreamPublicationVerifier.ReserveImageSlots(tight, 16, out var denied), Is.EqualTo(1));
            Assert.That(denied, Is.Null);
        }

        [Test]
        public void P3A_Identity_ReimportMoveDuplicate()
        {
            var d = GsplatStreamCreateMenu.Create(root + "/loose");
            Assert.That(d, Is.Not.Null);
            Assert.That(d.ImportError, Is.Null);
            Assert.That(d.HasPublishedPin, Is.False);
            Identity(d, out string guid, out long local);
            var old = AssetDatabase.GetAssetPath(d);
            var path = root + "/moved.sogstream";
            Assert.That(AssetDatabase.MoveAsset(old, path), Is.Empty);
            Assert.That(AssetDatabase.MoveAsset(root + "/loose", root + "/renamed"), Is.Empty);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            d = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(d.ImportError, Is.Null);
            Identity(d, out string reGuid, out long reLocal);
            Assert.That((reGuid, reLocal), Is.EqualTo((guid, local)));

            var go = new GameObject("Descriptor reference");
            try
            {
                var renderer = go.AddComponent<GsplatStreamRenderer>();
                var so = new SerializedObject(renderer);
                so.FindProperty("m_streamAsset").objectReferenceValue = d;
                so.ApplyModifiedPropertiesWithoutUndo();
                var prefab = PrefabUtility.SaveAsPrefabAsset(go, root + "/test.prefab");
                Assert.That(prefab.GetComponent<GsplatStreamRenderer>().StreamAsset.DatasetId, Is.EqualTo(guid));
                Assert.That(AssetDatabase.CopyAsset(path, root + "/duplicate.sogstream"), Is.True);
                var other = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(root + "/duplicate.sogstream");
                Assert.That(other.DatasetId, Is.Not.EqualTo(guid));
                Assert.That(other.HasPublishedPin, Is.False);
                Assert.That(AssetDatabase.LoadAllAssetsAtPath(path).OfType<GsplatStreamAsset>().Single(), Is.SameAs(d));
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Test]
        public void P3A_RecreateSameGuidDoesNotInheritPreviousOperationError()
        {
            var descriptor = GsplatStreamCreateMenu.Create(root + "/loose");
            string path = AssetDatabase.GetAssetPath(descriptor);
            string absolute = Full(path);
            byte[] meta = File.ReadAllBytes(absolute + ".meta");
            Identity(descriptor, out string guid, out long localId);
            string key = GsplatStreamAssetImporterEditor.ErrorKey(guid);
            const string error = "Could not find the old deployed folder.";
            SessionState.SetString(key, error);
            try
            {
                // A refresh or reimport of the same descriptor must still show a real failed action.
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                Assert.That(SessionState.GetString(key, string.Empty), Is.EqualTo(error));
                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                File.WriteAllBytes(absolute + ".meta", meta);

                var rebuilt = GsplatStreamCreateMenu.Create(root + "/loose");
                Identity(rebuilt, out string rebuiltGuid, out long rebuiltLocal);
                Assert.That((rebuiltGuid, rebuiltLocal), Is.EqualTo((guid, localId)));
                Assert.That(rebuilt.ImportError, Is.Null);
                Assert.That(StreamPublishRecord.Read(guid), Is.Null);
                Assert.That(SessionState.GetString(key, string.Empty), Is.Empty);
            }
            finally { SessionState.EraseString(key); }
        }

        [UnityTest]
        public IEnumerator P3A_Dependencies_MissingAndRestored()
        {
            var d = GsplatStreamCreateMenu.Create(root + "/loose/lod-meta.json");
            var path = AssetDatabase.GetAssetPath(d);
            var image = root + "/loose/shard/core.webp";
            Identity(d, out string guid, out long local);
            byte[] stableMeta = File.ReadAllBytes(Full(image) + ".meta");
            byte[] content = File.ReadAllBytes(Full(image));
            Assert.That(d.ImportDependencies, Does.Contain(image));
            Assert.That(AssetDatabase.DeleteAsset(image), Is.True);
            for (int i = 0; i < 15 && AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).ImportError == null; ++i)
                yield return null;
            d = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(d.ImportError, Is.Not.Null);
            Identity(d, out string failedGuid, out long failedId);
            Assert.That((failedGuid, failedId), Is.EqualTo((guid, local)));

            File.WriteAllBytes(Full(image), content);
            File.WriteAllBytes(Full(image) + ".meta", stableMeta);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            for (int i = 0; i < 15 && AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).ImportError != null; ++i)
                yield return null;
            d = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(d.ImportError, Is.Null);
            Identity(d, out failedGuid, out failedId);
            Assert.That((failedGuid, failedId), Is.EqualTo((guid, local)));
            Assert.That(AssetDatabase.GetMainAssetTypeAtPath(root + "/loose/lod-meta.json"), Is.Not.EqualTo(typeof(GsplatStreamAsset)));

            var name = d.name;
            Assert.That(GsplatStreamAssetDrag.Handle(new Object[] { d, AssetDatabase.LoadMainAssetAtPath(image) },
                null, Vector3.zero, true, false), Is.EqualTo(DragAndDropVisualMode.None));
            Assert.That(GsplatStreamAssetDrag.Handle(new Object[] { d }, null, Vector3.one, true, false),
                Is.EqualTo(DragAndDropVisualMode.Copy));
            var spawned = Selection.activeGameObject;
            Assert.That(spawned.name, Is.EqualTo(name));
            Assert.That(spawned.transform.position, Is.EqualTo(Vector3.one));
            Assert.That(spawned.GetComponent<GsplatStreamRenderer>().StreamAsset.DatasetId, Is.EqualTo(guid));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.That(!spawned, Is.True);
        }

        [UnityTest]
        public IEnumerator P3A_RestoringUnresolvedSourceGuidRepairsImport()
        {
            // A never-seen GUID avoids Unity's recently-deleted path cache and models a
            // checkout in which the descriptor is imported before the source and its .meta.
            string source = root + "/loose/lod-meta.json";
            string original = AssetDatabase.AssetPathToGUID(source);
            string restored = Guid.NewGuid().ToString("N");
            string meta = File.ReadAllText(Full(source) + ".meta").Replace(original, restored);
            string path = root + "/waiting.sogstream";
            new GsplatStreamDescriptor("loose", restored, SourceCoordinates.Unspecified, false).Write(path);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(asset.ImportError, Does.Contain("Missing source GUID"));
            Identity(asset, out string guid, out long local);

            byte[] content = File.ReadAllBytes(Full(source));
            Assert.That(AssetDatabase.DeleteAsset(source), Is.True);
            File.WriteAllText(Full(source) + ".meta", meta);
            File.WriteAllBytes(Full(source), content);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            for (int i = 0; i < 15 && AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).ImportError != null; ++i)
                yield return null;
            asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(AssetDatabase.AssetPathToGUID(source), Is.EqualTo(restored));
            Assert.That(asset.ImportError, Is.Null);
            Assert.That(asset.ImportDependencies, Does.Contain(source));
            Identity(asset, out string actual, out long actualLocal);
            Assert.That((actual, actualLocal), Is.EqualTo((guid, local)));
        }

        [UnityTest]
        public IEnumerator P3A_RestoringUndeclaredBandPaletteRepairsImport()
        {
            string raw = root + "/loose";
            StreamP3HarmonicsTests.WriteRawWithHarmonics(raw, 3, legacy: true);
            string palette = raw + "/shard/palette.webp";
            byte[] content = File.ReadAllBytes(Full(palette));
            File.Delete(Full(palette));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var asset = GsplatStreamCreateMenu.Create(raw);
            string path = AssetDatabase.GetAssetPath(asset);
            Assert.That(asset.ImportError, Is.Not.Null);
            Assert.That(asset.ImportDependencies, Does.Contain(palette));
            Identity(asset, out string guid, out long local);

            File.WriteAllBytes(Full(palette), content);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            for (int i = 0; i < 15 && AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).ImportError != null; ++i)
                yield return null;
            asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            Assert.That(asset.ImportError, Is.Null);
            Assert.That(asset.ImportedShDegree, Is.EqualTo(3));
            Identity(asset, out string actual, out long actualLocal);
            Assert.That((actual, actualLocal), Is.EqualTo((guid, local)));
        }

        [Test]
        public void P3A_ResourcesDependencyBlocksLoosePublicationButNotArchiveEntries()
        {
            string loose = Full(root + "/loose");
            string shard = Path.Combine(loose, "shard");
            string metadata = Path.Combine(shard, "meta.json");
            Directory.CreateDirectory(Path.Combine(shard, "Resources"));
            File.Move(Path.Combine(shard, "quat.webp"), Path.Combine(shard, "Resources", "quat.webp"));
            File.WriteAllText(metadata, File.ReadAllText(metadata).Replace("quat.webp", "Resources/quat.webp"));
            using var local = new LocalStreamSource(Path.Combine(loose, "lod-meta.json"));
            foreach (int slots in new[] { 1, 2 })
                Assert.That(Assert.Throws<InvalidDataException>(() =>
                    new StreamSourceInventory(local, SourceCoordinates.Unspecified, default, slots)).Message,
                    Does.Contain("shard/Resources/quat.webp"));

            string file = Full(root + "/archive.zip");
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
                foreach (string entry in new[] { "lod-meta.json", "shard/meta.json", "shard/core.webp", "shard/Resources/quat.webp" })
                    zip.CreateEntryFromFile(Path.Combine(loose, entry), entry);
            using var archive = new ZipStreamInput(file);
            Assert.DoesNotThrow(() => new StreamSourceInventory(archive, SourceCoordinates.Unspecified, default));
        }

        [Test]
        public void P3A_ZipBounded_LooseParity()
        {
            var loose = Full(root + "/loose");
            foreach (var compression in new[] { CompressionLevel.NoCompression, CompressionLevel.Optimal })
            {
                string file = Full(root + "/fixture-" + compression + ".zip");
                using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
                    foreach (string f in Directory.GetFiles(loose, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".meta")))
                        zip.CreateEntryFromFile(f, f.Substring(loose.Length + 1).Replace('\\', '/'), compression);
                using (var input = new ZipStreamInput(file))
                {
                    foreach (var rel in new[] { "lod-meta.json", "shard/meta.json", "shard/core.webp" })
                    {
                        using var bytes = input.Read(rel, LocalStreamSource.MaxCatalogBytes, default);
                        Assert.That(bytes.ToArray(), Is.EqualTo(File.ReadAllBytes(Path.Combine(loose, rel))));
                    }
                    Assert.Throws<InvalidDataException>(() => input.Read("shard/core.webp", 2, default).Dispose());
                    Assert.Throws<FormatException>(() => input.Read("../shard/core.webp", 512, default).Dispose());
                }
                File.Move(file, file + ".moved");
            }

            var bad = Full(root + "/bad.zip");
            using (var zip = ZipFile.Open(bad, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(loose, "lod-meta.json"), "lod-meta.json");
                zip.CreateEntryFromFile(Path.Combine(loose, "lod-meta.json"), "LOD-meta.json");
            }
            Assert.Throws<InvalidDataException>(() => new ZipStreamInput(bad).Dispose());
        }

        [UnityTest]
        public IEnumerator P3A_SceneLifecycle_NoImplicitRemote()
        {
            // A configured but unarmed URL must remain inert even if a normal Scene view exists.
            // Teardown has no remote data or publication to clean up; Previews are not scene state.
            var go = new GameObject("Unarmed P3 URL");
            try
            {
                var owner = go.AddComponent<GsplatStreamRenderer>();
                var so = new SerializedObject(owner);
                so.FindProperty("m_sourceKind").intValue = (int)StreamSourceKind.Url;
                so.FindProperty("m_url").stringValue = "http://127.0.0.1:1/lod-meta.json";
                so.ApplyModifiedPropertiesWithoutUndo();
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
                Assert.That(GsplatStreamPreviewService.Status(owner), Does.StartWith("No active preview"));
                GsplatStreamPreviewService.Stop(owner);
                so.FindProperty("m_url").stringValue = "http://127.0.0.1:2/lod-meta.json";
                so.ApplyModifiedPropertiesWithoutUndo();
                yield return null;
                Assert.That(GsplatStreamPreviewService.Status(owner), Is.EqualTo("Stopped"));
                Assert.That(owner.Status, Is.EqualTo(GsplatStreamStatus.Closed));
                Assert.Throws<InvalidOperationException>(() => owner.OpenAsync("unused").GetAwaiter().GetResult());
            }
            finally { Object.DestroyImmediate(go); }
        }

        [Test]
        public void P3A_SourceInspectorSeparatesAuthoringFromReadOnlyImportedOutput()
        {
            var descriptor = GsplatStreamCreateMenu.Create(root + "/loose");
            var path = AssetDatabase.GetAssetPath(descriptor);
            UnityEditor.Editor importerEditor = null, outputEditor = null;
            try
            {
                importerEditor = UnityEditor.Editor.CreateEditor(AssetImporter.GetAtPath(path));
                outputEditor = UnityEditor.Editor.CreateEditor(descriptor);
                Assert.That(importerEditor, Is.TypeOf<GsplatStreamAssetImporterEditor>());
                Assert.That(((GsplatStreamAssetImporterEditor)importerEditor).showImportedObject, Is.False,
                    "The disabled imported-object Inspector must not host authoring controls.");
                Assert.That(outputEditor, Is.TypeOf<GsplatStreamAssetEditor>());
                Assert.That(GsplatStreamDescriptor.Read(path).Embed, Is.False,
                    "Opening the source Inspector must not publish or modify the descriptor.");
            }
            finally
            {
                if (importerEditor) Object.DestroyImmediate(importerEditor);
                if (outputEditor) Object.DestroyImmediate(outputEditor);
            }
        }

        [Test]
        public void P3A_ExplicitSourceModesDoNotInterpretUnassignedOrInactiveFields()
        {
            var go = new GameObject("Explicit source fields");
            try
            {
                var owner = go.AddComponent<GsplatStreamRenderer>();
                using var so = new SerializedObject(owner);
                var kind = so.FindProperty("m_sourceKind");
                string localPath = Full(root + "/loose/lod-meta.json");
                const string url = "https://example.invalid/a/lod-meta.json";
                const string streaming = "b/lod-meta.json";
                so.FindProperty("m_localManifest").stringValue = localPath;
                so.FindProperty("m_url").stringValue = url;
                so.FindProperty("m_streamingAssetsManifest").stringValue = streaming;
                kind.intValue = 0;
                so.ApplyModifiedPropertiesWithoutUndo();
                var unassigned = owner.ConfiguredSource();
                Assert.That(unassigned.Kind, Is.EqualTo(StreamSourceKind.Unassigned));
                Assert.That(unassigned.Address, Is.Null);
                Assert.Throws<NotSupportedException>(() => StreamSourceFactory.Create(unassigned));

                foreach (var expected in new[]
                {
                    (Kind: StreamSourceKind.Asset, Id: 1, Address: (string)null),
                    (Kind: StreamSourceKind.Url, Id: 2, Address: url),
                    (Kind: StreamSourceKind.StreamingAssets, Id: 3, Address: streaming),
                    (Kind: StreamSourceKind.LocalPath, Id: 4, Address: localPath)
                })
                {
                    kind.intValue = expected.Id;
                    so.ApplyModifiedPropertiesWithoutUndo();
                    var current = owner.ConfiguredSource();
                    Assert.That((current.Kind, current.Address), Is.EqualTo((expected.Kind, expected.Address)));
                }

                // The same literal cannot silently route to a different transport.
                Assert.Throws<ArgumentException>(() => StreamSourceFactory.Create(new StreamSourceSpec(
                    StreamSourceKind.LocalPath, url, SourceCoordinates.RUB)));
                Assert.Throws<ArgumentException>(() => StreamSourceFactory.Create(new StreamSourceSpec(
                    StreamSourceKind.Url, localPath, SourceCoordinates.RUB)));
            }
            finally { Object.DestroyImmediate(go); }
        }


        static void Identity(GsplatStreamAsset asset, out string guid, out long fileId)
        {
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out guid, out fileId), Is.True);
            Assert.That(fileId, Is.Not.Zero);
        }

        static string Full(string path) => GsplatStreamDescriptor.AbsoluteAsset(path);

        internal static void WriteRaw(string path)
        {
            string dir = Full(path);
            Directory.CreateDirectory(Path.Combine(dir, "shard"));
            var book = string.Join(",", Enumerable.Repeat("0", 256));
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
    }
}
