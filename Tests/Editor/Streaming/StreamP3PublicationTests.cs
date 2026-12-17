// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.IO;
using System.Linq;
using Gsplat.Editor;
using Gsplat.Formats;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace Gsplat.Tests
{
    [Category("SogP3")]
    public sealed class StreamP3PublicationTests
    {
        static (string Root, string Asset, string Id) Fixture()
        {
            string root = "Assets/GsplatP3Publish-" + Guid.NewGuid().ToString("N");
            StreamP3AssetEditorTests.WriteRaw(root + "/raw");
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var descriptor = GsplatStreamCreateMenu.Create(root + "/raw");
            string path = AssetDatabase.GetAssetPath(descriptor);
            var old = GsplatStreamDescriptor.Read(path);
            new GsplatStreamDescriptor(old.Type, old.SourceGuid, old.Coordinates, true).Write(path, true);
            return (root, path, descriptor.DatasetId);
        }

        [UnityTest]
        public IEnumerator P3C_UnpublishRemovesActiveAndRetiredAndKeepsDescriptorIdentity()
        {
            var (root, path, id) = Fixture();
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                string raw = GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json");
                File.AppendAllText(raw, "\n");
                var second = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(second);

                var before = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(before, out string guid, out long localId), Is.True);
                var record = StreamPublishRecord.Read(id);
                Assert.That(record.Retired.Select(g => g.Generation), Is.EqualTo(new[] { first.Result }));
                string output = GsplatStreamDescriptor.AbsoluteAsset(GsplatStreamUnpublish.OutputPath(id));
                Assert.That(Directory.Exists(output), Is.True);

                // A stale source is still removable; only the baked bytes establish output ownership.
                File.AppendAllText(raw, "\n");
                var remove = GsplatStreamUnpublish.RemoveAsync(path, record, default);
                yield return StreamP3FormatTests.Wait(remove);
                Assert.That(Directory.Exists(output) || File.Exists(output + ".meta"), Is.False);
                Assert.That(File.Exists(raw), Is.True);
                var descriptor = GsplatStreamDescriptor.Read(path);
                Assert.That(descriptor.Embed, Is.True, "Unpublish should not make the user re-enable Embed to publish again.");
                Assert.That(descriptor.Publication, Is.Null);
                var after = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                Assert.That(after.HasPublishedPin, Is.False);
                Assert.That(after.ImportError, Is.Null);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(after, out string current, out long actual), Is.True);
                Assert.That((current, actual), Is.EqualTo((guid, localId)));
                GsplatStreamInventory.ValidateBuild(); // No orphan output remains; scene references are checked separately.
                var republish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(republish);
                Assert.That(republish.Result, Is.Not.EqualTo(second.Result));
                GsplatStreamInventory.ValidateBuild();
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_UnpublishLeavesBorrowedUnknownAndCorruptOutputUntouched()
        {
            var (root, path, id) = Fixture();
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);
                var record = StreamPublishRecord.Read(id);
                string output = GsplatStreamDescriptor.AbsoluteAsset(GsplatStreamUnpublish.OutputPath(id));
                string extra = Path.Combine(output, "user-data.txt");
                using (StreamPublicationGate.Borrow(id, publish.Result))
                {
                    var borrowed = GsplatStreamUnpublish.RemoveAsync(path, record, default);
                    yield return StreamP3FormatTests.Complete(borrowed);
                    Assert.That(borrowed.Exception?.GetBaseException().Message, Does.Contain("still in use"));
                }
                File.WriteAllText(extra, "must survive");
                try
                {
                    var unknown = GsplatStreamUnpublish.RemoveAsync(path, record, default);
                    yield return StreamP3FormatTests.Complete(unknown);
                    Assert.That(unknown.Exception?.GetBaseException().Message, Does.Contain("Unknown entry"));
                    Assert.That(File.ReadAllText(extra), Is.EqualTo("must survive"));
                }
                finally { File.Delete(extra); }

                string catalog = GsplatStreamDescriptor.AbsoluteAsset("Assets/StreamingAssets/" + record.Active.CatalogPath);
                byte[] original = File.ReadAllBytes(catalog);
                byte[] corrupt = (byte[])original.Clone();
                corrupt[0] ^= 1;
                File.WriteAllBytes(catalog, corrupt);
                try
                {
                    var failed = GsplatStreamUnpublish.RemoveAsync(path, record, default);
                    yield return StreamP3FormatTests.Complete(failed);
                    Assert.That(failed.Exception?.GetBaseException().Message, Does.Contain("SHA-256"));
                    Assert.That(File.ReadAllBytes(catalog), Is.EqualTo(corrupt));
                    Assert.That(StreamPublishRecord.Read(id).SamePins(record), Is.True);
                }
                finally { File.WriteAllBytes(catalog, original); }

                using var canceled = new System.Threading.CancellationTokenSource();
                canceled.Cancel();
                var remove = GsplatStreamUnpublish.RemoveAsync(path, record, canceled.Token);
                yield return StreamP3FormatTests.Complete(remove);
                Assert.That(remove.IsCanceled, Is.True);
                Assert.That(File.Exists(catalog), Is.True);
                Assert.That(StreamPublishRecord.Read(id).SamePins(record), Is.True);
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_UnpublishCanForgetOutputAlreadyMovedToTrash()
        {
            var (root, path, id) = Fixture();
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);
                var record = StreamPublishRecord.Read(id);
                Assert.That(AssetDatabase.MoveAssetToTrash(GsplatStreamUnpublish.OutputPath(id)), Is.True);
                Assert.That(StreamPublishRecord.Read(id).SamePins(record), Is.True);
                var retry = GsplatStreamUnpublish.RemoveAsync(path, record, default);
                yield return StreamP3FormatTests.Wait(retry);
                Assert.That(StreamPublishRecord.Read(id), Is.Null);
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).HasPublishedPin, Is.False);
                GsplatStreamInventory.ValidateBuild();
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_BuildErrorsIdentifyDescriptorCatalogAndOrphan()
        {
            var (root, path, id) = Fixture();
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);
                var callback = new GsplatStreamBuildChecks();
                var active = StreamPublishRecord.Read(id).Active;
                var descriptor = GsplatStreamDescriptor.Read(path);
                string expectedCatalog = "Assets/StreamingAssets/" + active.CatalogPath;
                var options = ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate;
                new GsplatStreamDescriptor(descriptor.Type, descriptor.SourceGuid, descriptor.Coordinates, false).Write(path, true);
                AssetDatabase.ImportAsset(path, options);

                var disabled = Assert.Throws<BuildFailedException>(() => callback.OnPreprocessBuild(null)).Message;
                Assert.That(disabled, Does.Contain(path).And.Contain(expectedCatalog).And.Contain("Enable Embed"));

                descriptor.Write(path, true);
                AssetDatabase.ImportAsset(path, options);
                string catalog = GsplatStreamDescriptor.AbsoluteAsset(expectedCatalog);
                string held = GsplatStreamDescriptor.AbsoluteAsset(root + "/held-catalog.bin");
                File.Move(catalog, held);
                try
                {
                    var missing = Assert.Throws<BuildFailedException>(() => callback.OnPreprocessBuild(null)).Message;
                    Assert.That(missing, Does.Contain(path).And.Contain(expectedCatalog));
                }
                finally { File.Move(held, catalog); }

                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                var orphan = Assert.Throws<BuildFailedException>(() => callback.OnPreprocessBuild(null)).Message;
                Assert.That(orphan, Does.Contain("Unknown or orphaned deployment").And.Contain(id).And.Contain("<missing>"));
                Assert.That(File.Exists(catalog), Is.True, "Validating a build must never remove orphan output.");
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_RepeatedSceneReferencesReuseOnlyThisBuildsVerifiedGeneration()
        {
            var (root, path, id) = Fixture();
            var scene = EditorSceneManager.NewPreviewScene();
            GsplatStreamAsset stale = null;
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);
                var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                for (int i = 0; i < 2; ++i)
                {
                    var go = new GameObject("Repeated reference " + i);
                    go.SetActive(false);
                    SceneManager.MoveGameObjectToScene(go, scene);
                    var renderer = new SerializedObject(go.AddComponent<GsplatStreamRenderer>());
                    renderer.FindProperty("m_sourceKind").intValue = (int)StreamSourceKind.Asset;
                    renderer.FindProperty("m_streamAsset").objectReferenceValue = asset;
                    renderer.ApplyModifiedPropertiesWithoutUndo();
                }

                var verified = new GsplatStreamInventory.BuildVerification();
                GsplatStreamInventory.ValidateBuild(verified);
                string directory = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, publish.Result);
                string block = Path.Combine(directory, BakedStreamIds.BlockName(0));
                // The file stays unchanged but cannot be reopened: success proves actual I/O
                // was avoided, rather than merely incrementing a cache-hit diagnostic.
                using (File.Open(block, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    GsplatStreamBuildChecks.ValidateScene(scene, verified);
                    Assert.Throws<BuildFailedException>(() => GsplatStreamBuildChecks.ValidateScene(scene));
                }

                stale = UnityEngine.Object.Instantiate(asset);
                var pin = new SerializedObject(stale);
                pin.FindProperty("m_catalogLength").longValue = asset.CatalogLength + 1;
                pin.ApplyModifiedPropertiesWithoutUndo();
                Assert.That(Assert.Throws<InvalidDataException>(() =>
                    GsplatStreamInventory.CheckOwner(id, stale, verified)).Message, Does.Contain("published asset pin"));

                // Same paths, same descriptor pin, same file length. A new preflight must
                // hash again; a timestamp-only check or cross-build receipt would accept this.
                byte[] bytes = File.ReadAllBytes(block);
                bytes[0] ^= 1;
                File.WriteAllBytes(block, bytes);
                try
                {
                    var callback = new GsplatStreamBuildChecks();
                    Assert.That(Assert.Throws<BuildFailedException>(() => callback.OnPreprocessBuild(null)).Message,
                        Does.Contain(path).And.Contain("SHA-256"));
                }
                finally
                {
                    bytes[0] ^= 1;
                    File.WriteAllBytes(block, bytes);
                }
                GsplatStreamBuildChecks.ValidateScene(scene);
            }
            finally
            {
                if (stale) UnityEngine.Object.DestroyImmediate(stale);
                EditorSceneManager.ClosePreviewScene(scene);
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [Test]
        public void P3C_SceneErrorIdentifiesUnpublishedDescriptorAndHierarchy()
        {
            var (root, path, id) = Fixture();
            var priorScenes = EditorSceneManager.GetSceneManagerSetup();
            // A fresh batch Editor starts with an untitled scene and cannot add a scene beside it.
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                var parent = new GameObject("BuildProof");
                SceneManager.MoveGameObjectToScene(parent, scene);
                var child = new GameObject("Splat");
                SceneManager.MoveGameObjectToScene(child, scene);
                child.transform.SetParent(parent.transform);
                var renderer = child.AddComponent<GsplatStreamRenderer>();
                var serialized = new SerializedObject(renderer);
                serialized.FindProperty("m_sourceKind").intValue = (int)StreamSourceKind.Asset;
                var reference = serialized.FindProperty("m_streamAsset");
                reference.objectReferenceValue = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                serialized.ApplyModifiedPropertiesWithoutUndo();
                string scenePath = root + "/build-proof.unity";
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);

                var unpublished = Assert.Throws<BuildFailedException>(() => GsplatStreamBuildChecks.ValidateScene(scene)).Message;
                Assert.That(unpublished, Does.Contain(scenePath).And.Contain("BuildProof/Splat").And.Contain(path).And.Contain("Bake & Publish"));

                serialized.Update();
                reference.objectReferenceValue = null;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var missing = Assert.Throws<BuildFailedException>(() => GsplatStreamBuildChecks.ValidateScene(scene)).Message;
                Assert.That(missing, Does.Contain(scenePath).And.Contain("BuildProof/Splat").And.Contain("Missing Stream Asset reference"));
            }
            finally
            {
                if (priorScenes.Length != 0 && priorScenes.All(prior => !string.IsNullOrEmpty(prior.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(priorScenes);
                else
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [UnityTest]
        public IEnumerator P3C_PublishFailureLeavesOldActive()
        {
            var (root, path, id) = Fixture();
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                string initial = first.Result;
                var again = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(again);
                Assert.That(again.Result, Is.EqualTo(initial), "Identical source content must not produce a second copy.");
                string manifest = GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json");
                File.AppendAllText(manifest, "\n");
                var before = StreamPublishRecord.Read(id);
                var attempted = GsplatStreamPublisher.PublishAsync(id, default, phase =>
                {
                    if (phase == StreamPublishPhase.Moved) throw new InvalidOperationException("injected moved fault");
                });
                yield return StreamP3FormatTests.Complete(attempted);
                Assert.That(attempted.IsFaulted, Is.True);
                var pending = StreamPublishRecord.Read(id);
                Assert.That(pending.Phase, Is.EqualTo(StreamPublishPhase.Moved));
                Assert.That(pending.Active.Generation, Is.EqualTo(before.Active.Generation));
                Assert.That(pending.Pending.Generation, Is.Not.EqualTo(initial));
                Assert.Throws<InvalidDataException>(GsplatStreamInventory.ValidateBuild);
                string original = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, initial);
                Assert.That(File.Exists(Path.Combine(original, "catalog.bin")), Is.True);

                var recover = GsplatStreamPublisher.CompleteAsync(id, default);
                yield return StreamP3FormatTests.Wait(recover);
                var imported = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                Assert.That(imported.Generation, Is.EqualTo(recover.Result));
                var retired = GsplatStreamInventory.OwnedTrash().Single(g => g.Id == id);
                using (StreamPublicationGate.Borrow(id, initial))
                    Assert.Throws<InvalidOperationException>(() => GsplatStreamInventory.Trash(retired));
                Assert.That(Directory.Exists(original), Is.True);
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_InventoryBuildAndOwnedTrash()
        {
            var (root, path, id) = Fixture();
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                GsplatStreamInventory.ValidateBuild();
                Assert.That(GsplatStreamInventory.OwnedTrash().Any(item => item.Id == id), Is.False,
                    "A valid publication is not an orphan merely because no scene currently references it.");

                var published = StreamPublishRecord.Read(id).Active;
                string directory = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, first.Result);
                string extra = Path.Combine(directory, "unowned.bin");
                File.WriteAllBytes(extra, new byte[] { 1, 2, 3 });
                Assert.Throws<InvalidDataException>(GsplatStreamInventory.ValidateBuild);
                Assert.That(File.Exists(extra), Is.True, "Build rejection must never clean up.");
                File.Delete(extra);
                string manifest = GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json");
                File.AppendAllText(manifest, " ");
                Assert.Throws<InvalidDataException>(GsplatStreamInventory.ValidateBuild);
                var second = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(second);
                Assert.That(second.Result, Is.Not.EqualTo(first.Result));
                Assert.Throws<InvalidDataException>(GsplatStreamInventory.ValidateBuild);
                var owned = GsplatStreamInventory.OwnedTrash().Single(g => g.Id == id);
                Assert.That(owned.Generation.Generation, Is.EqualTo(published.Generation));
                GsplatStreamInventory.Trash(owned);
                Assert.That(Directory.Exists(directory), Is.False);
                Assert.That(File.Exists(manifest), Is.True);
                GsplatStreamInventory.ValidateBuild();
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).Generation, Is.EqualTo(second.Result));
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_EmbeddedPinIsPortableButNotTransferable()
        {
            var (root, path, id) = Fixture();
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);
                var first = GsplatStreamDescriptor.Read(path).Publication;
                Assert.That(first.Active.Generation, Is.EqualTo(publish.Result));
                Assert.That(first.Active.Files, Is.Empty, "The catalog, not the authoring asset, lists the blocks.");
                Assert.That(File.Exists(StreamPublishRecord.JournalPath(id)), Is.False);
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.AssetPath(id))), Is.False);
                string copy = root + "/copy.sogstream";
                Assert.That(AssetDatabase.CopyAsset(path, copy), Is.True);
                AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(copy).HasPublishedPin, Is.False);
                Assert.That(GsplatStreamDescriptor.Read(copy).Publication, Is.Null);
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).Generation, Is.EqualTo(first.Active.Generation));
                GsplatStreamInventory.ValidateBuild();
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_WritingFaultIsolatedWithoutLosingActiveOrBlockingRetry()
        {
            var (root, path, id) = Fixture();
            string holding = Path.Combine(StreamPublicationGate.LocalRoot, "Recovered", id);
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                string manifest = GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json");
                File.AppendAllText(manifest, "\n");
                var before = StreamPublishRecord.Read(id);
                var failed = GsplatStreamPublisher.PublishAsync(id, default, phase =>
                {
                    // This entry is rechecked after the blocks have actually been written.
                    if (phase == StreamPublishPhase.Writing) File.AppendAllText(manifest, "\n");
                });
                yield return StreamP3FormatTests.Complete(failed);
                Assert.That(failed.Exception?.GetBaseException().Message, Does.Contain("Source changed during bake"));
                Assert.That(Directory.GetFiles(holding, "catalog.bin", SearchOption.AllDirectories), Has.Length.EqualTo(1));
                Assert.That(File.Exists(StreamPublishRecord.JournalPath(id)), Is.False);
                Assert.That(StreamPublishRecord.Read(id).SamePins(before), Is.True);
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).Generation, Is.EqualTo(first.Result));
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset("Assets/StreamingAssets/" + before.Active.CatalogPath)), Is.True);
                var retry = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(retry);
                Assert.That(retry.Result, Is.Not.EqualTo(first.Result));
                GsplatStreamInventory.Trash(GsplatStreamInventory.OwnedTrash().Single(r => r.Id == id));
                GsplatStreamInventory.ValidateBuild();
            }
            finally
            {
                if (Directory.Exists(holding)) Directory.Delete(holding, true); // Only this fixture's new descriptor GUID.
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [Test]
        public void P3C_InterruptedWritingCannotForgetFilesOnFailedIsolation()
        {
            var (root, _, id) = Fixture();
            string generation = Guid.NewGuid().ToString("N");
            string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, id, generation);
            string holding = StreamPublicationGate.DirectoryOf(Path.Combine(StreamPublicationGate.LocalRoot, "Recovered"), id, generation);
            try
            {
                var pending = new StreamGenerationRecord(generation, new string('a', 64));
                new StreamPublishRecord(id, StreamPublishPhase.Writing, null, pending).Save();
                Directory.CreateDirectory(stage);
                File.WriteAllText(Path.Combine(stage, "unknown.bin"), "preserve me");
                Directory.CreateDirectory(holding);
                File.WriteAllText(Path.Combine(holding, "occupied"), "do not overwrite");
                var entry = GsplatStreamInventory.OwnedTrash().Single(row => row.Id == id);
                Assert.Throws<IOException>(() => GsplatStreamInventory.Trash(entry));
                Assert.That(StreamPublishRecord.Read(id).Phase, Is.EqualTo(StreamPublishPhase.Writing));
                Assert.That(File.ReadAllText(Path.Combine(holding, "occupied")), Is.EqualTo("do not overwrite"));
                Assert.That(File.Exists(Path.Combine(stage, "unknown.bin")), Is.True);

                File.Delete(Path.Combine(holding, "occupied"));
                Directory.Delete(holding);
                GsplatStreamInventory.Trash(entry);
                Assert.That(File.ReadAllText(Path.Combine(holding, "unknown.bin")), Is.EqualTo("preserve me"));
                Assert.That(StreamPublishRecord.Read(id), Is.Null);
                Assert.That(Directory.Exists(stage), Is.False);
                GsplatStreamInventory.ValidateBuild();
            }
            finally
            {
                // Both paths are per-fixture GUIDs, not user publication directories.
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                if (Directory.Exists(holding)) Directory.Delete(holding, true);
                StreamPublishRecord.ClearJournal(id);
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [UnityTest]
        public IEnumerator P3C_AbandonFirstMoveLeavesNoOrphanDeployment()
        {
            var (root, _, id) = Fixture();
            try
            {
                var failed = GsplatStreamPublisher.PublishAsync(id, default, phase =>
                {
                    if (phase == StreamPublishPhase.Moved) throw new IOException("injected moved fault");
                });
                yield return StreamP3FormatTests.Complete(failed);
                Assert.That(failed.Exception?.GetBaseException().Message, Does.Contain("injected moved fault"));
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                GsplatStreamInventory.Trash(GsplatStreamInventory.OwnedTrash().Single(row => row.Id == id));
                string folder = GsplatStreamDescriptor.AbsoluteAsset(GsplatStreamUnpublish.OutputPath(id));
                Assert.That(Directory.Exists(folder) || File.Exists(folder + ".meta"), Is.False);
                Assert.That(StreamPublishRecord.Read(id), Is.Null);
                GsplatStreamInventory.ValidateBuild();
            }
            finally
            {
                StreamPublishRecord.ClearJournal(id);
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [UnityTest]
        public IEnumerator P3C_AbandonCannotTrashAlreadyActivatedPendingGeneration()
        {
            var (root, _, id) = Fixture();
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                var active = StreamPublishRecord.Read(id).Active;
                // Simulate interruption after the descriptor switch but before journal deletion.
                new StreamPublishRecord(id, StreamPublishPhase.Moved, null, active).Save();
                var entry = GsplatStreamInventory.OwnedTrash().Single(row => row.Id == id);
                Assert.Throws<InvalidOperationException>(() => GsplatStreamInventory.Trash(entry));
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset("Assets/StreamingAssets/" + active.CatalogPath)), Is.True);
                var complete = GsplatStreamPublisher.CompleteAsync(id, default);
                yield return StreamP3FormatTests.Wait(complete);
                Assert.That(complete.Result, Is.EqualTo(first.Result));
                GsplatStreamInventory.ValidateBuild();
            }
            finally
            {
                StreamPublishRecord.ClearJournal(id);
                StreamP3FormatTests.Cleanup(root, id);
            }
        }

        [UnityTest]
        public IEnumerator P3C_PrecommitCancellationDoesNotChangePriorPublication()
        {
            var (root, path, id) = Fixture();
            using var cancel = new System.Threading.CancellationTokenSource();
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                File.AppendAllText(GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json"), "\n");
                var attempt = GsplatStreamPublisher.PublishAsync(id, cancel.Token, phase =>
                {
                    if (phase == StreamPublishPhase.Writing) cancel.Cancel();
                });
                yield return StreamP3FormatTests.Complete(attempt);
                Assert.That(attempt.IsCanceled, Is.True);
                Assert.That(StreamPublishRecord.Read(id).Active.Generation, Is.EqualTo(first.Result));
                Assert.That(AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path).Generation, Is.EqualTo(first.Result));
                Assert.That(File.Exists(StreamPublishRecord.JournalPath(id)), Is.False);
                var next = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(next);
                var row = GsplatStreamInventory.OwnedTrash().Single(r => r.Id == id);
                // Simulate an interruption after filesystem Trash but before the authoring write.
                Assert.That(AssetDatabase.MoveAssetToTrash("Assets/StreamingAssets/UnitySplats/" + id + "/" + row.Generation.Generation));
                row = GsplatStreamInventory.OwnedTrash().Single(r => r.Id == id);
                Assert.That(row.Missing, Is.True);
                GsplatStreamInventory.Trash(row);
                GsplatStreamInventory.ValidateBuild();
            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }

        [UnityTest]
        public IEnumerator P3C_LegacyMigrationVerifiesBeforeRetiringAndDoesNotRebake()
        {
            var (root, path, id) = Fixture();
            string sidecar = StreamPublishRecord.AssetPath(id);
            try
            {
                var first = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(first);
                var descriptor = GsplatStreamDescriptor.Read(path);
                var pin = descriptor.Publication.Active;
                string dir = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, pin.Generation);
                var index = StreamPublicationVerifier.ReadIndex(dir, id, pin, default);
                var rows = index.Blocks.Select((b,i) => new StreamPublishedFile(Gsplat.Formats.BakedStreamIds.BlockName(i),
                    b.StoredBytes, Gsplat.Formats.BakedStreamIds.Hex(b.Sha))).Concat(new[] { new StreamPublishedFile("catalog.bin",
                    pin.CatalogLength, pin.CatalogSha) }).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                var legacy = new StreamPublishRecord(id, StreamPublishPhase.Published,
                    new StreamGenerationRecord(pin.Generation,pin.Fingerprint,pin.CatalogPath,pin.CatalogLength,pin.CatalogSha,1,1,rows),null);
                StreamPublishRecord.WriteAtomic(GsplatStreamDescriptor.AbsoluteAsset(sidecar), legacy.Encode(false));
                descriptor.WritePublication(path, null);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                string catalog = Path.Combine(dir, "catalog.bin");
                var stamp = File.GetLastWriteTimeUtc(catalog);
                var main = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                Assert.That(main.Generation, Is.EqualTo(first.Result));
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(main, out _, out long local);
                string extra = Path.Combine(dir, "unowned.txt");
                File.WriteAllText(extra, "keep");
                var failure = StreamPublicationMigration.MigrateOneAsync(id, default);
                yield return StreamP3FormatTests.Complete(failure);
                Assert.That(failure.IsFaulted, Is.True);
                Assert.That(GsplatStreamDescriptor.Read(path).Publication, Is.Null);
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset(sidecar)), Is.True);
                File.Delete(extra);
                var migration = StreamPublicationMigration.MigrateOneAsync(id, default);
                yield return StreamP3FormatTests.Wait(migration);
                main = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(main, out string guid, out long after), Is.True);
                Assert.That(guid, Is.EqualTo(id)); Assert.That(after, Is.EqualTo(local));
                Assert.That(GsplatStreamDescriptor.Read(path).Publication.Active.Generation, Is.EqualTo(first.Result));
                Assert.That(File.GetLastWriteTimeUtc(catalog), Is.EqualTo(stamp));
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset(sidecar)), Is.False);
                GsplatStreamInventory.ValidateBuild();
                // Stale source is not grounds for discarding the last good receipt. Strict migration
                // must fail, while an explicit Bake may retain the authenticated old pin as provenance.
                StreamPublishRecord.WriteAtomic(GsplatStreamDescriptor.AbsoluteAsset(sidecar), legacy.Encode(false));
                GsplatStreamDescriptor.Read(path).WritePublication(path, null);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                File.AppendAllText(GsplatStreamDescriptor.AbsoluteAsset(root + "/raw/lod-meta.json"), "\n");
                var stale = StreamPublicationMigration.MigrateOneAsync(id, default);
                yield return StreamP3FormatTests.Complete(stale);
                Assert.That(stale.IsFaulted && File.Exists(GsplatStreamDescriptor.AbsoluteAsset(sidecar)), Is.True);
                var rebake = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(rebake);
                Assert.That(rebake.Result, Is.Not.EqualTo(first.Result));
                Assert.That(GsplatStreamDescriptor.Read(path).Publication.Retired.Single().Generation, Is.EqualTo(first.Result));
                Assert.That(File.Exists(GsplatStreamDescriptor.AbsoluteAsset(sidecar)), Is.False);

            }
            finally { StreamP3FormatTests.Cleanup(root, id); }
        }
    }
}
