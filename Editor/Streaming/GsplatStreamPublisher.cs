// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;

namespace Gsplat.Editor
{
    internal static class GsplatStreamPublisher
    {
        internal static async Task<string> PublishAsync(string dataset, CancellationToken ct,
            Action<StreamPublishPhase> transferObserver = null, StreamPublishProgress progress = null)
        {
            using var gate = StreamPublicationGate.BeginWrite();
            using var preview = await GsplatStreamPreviewService.PauseForPublish(dataset, ct);
            var descriptor = StreamPublicationVerifier.Descriptor(dataset, out string assetPath, out string source);
            progress?.Report(StreamPublishStep.Fingerprinting);
            await StreamPublicationMigration.MigrateOneAsync(dataset, ct, preparingRebake: true);
            var old = StreamPublishRecord.Read(dataset);
            if (old != null && old.Phase != StreamPublishPhase.Published)
                throw new InvalidDataException("PublicationPending: validate and complete the recorded transaction, or inspect owned cleanup.");
            using var raw = GsplatStreamAssetImporter.OpenInput(descriptor.Type, source);
            var snapshot = await Task.Run(() => new StreamSourceInventory(raw, descriptor.Coordinates, ct), ct);
            ct.ThrowIfCancellationRequested();
            string fingerprint = BakedStreamIds.Hex(snapshot.Fingerprint);
            if (old?.Active?.Fingerprint == fingerprint)
            {
                progress?.Report(StreamPublishStep.Verifying);
                string existing = DirectoryOf(old.Active);
                await Task.Run(() => StreamPublicationVerifier.ReadVerifiedDirectory(existing, dataset, old.Active, ct), ct);
                progress?.BeginCommit();
                ct.ThrowIfCancellationRequested();
                progress?.Report(StreamPublishStep.Reimporting);
                ReimportAndCheck(assetPath, old.Active, dataset);
                return old.Active.Generation;
            }

            string generation = Guid.NewGuid().ToString("N");
            string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, dataset, generation);
            string output = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, dataset, generation);
            var pending = new StreamGenerationRecord(generation, fingerprint);
            bool writing = false;
            try
            {
                Save(StreamPublishPhase.Writing, pending);
                progress?.Report(StreamPublishStep.Baking);
                StreamPublicationGate.EnsureDirectories(stage);
                var index = await Task.Run(() => GsplatStreamBaker.Bake(stage, dataset, generation, snapshot, raw, ct, progress), ct);
                progress?.Report(StreamPublishStep.Verifying);
                pending = await Task.Run(() => DescribeStage(stage, dataset, index, fingerprint, ct), ct);
                ct.ThrowIfCancellationRequested();
                CheckSameDescriptor();
                await Task.Run(() => snapshot.Recheck(raw, ct), ct);
                progress?.BeginCommit();
                ct.ThrowIfCancellationRequested();
                Save(StreamPublishPhase.Verified, pending);
                StreamPublicationGate.EnsureDirectories(Path.GetDirectoryName(output));
                if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Publication destination already exists.");
                // Both roots are beneath this project on one volume. Move cannot overwrite the old active
                // bytes; one durable record names the exact pending directory after a Unity/domain restart.
                Directory.Move(stage, output);
                _ = await Task.Run(() => StreamPublicationVerifier.ReadVerifiedDirectory(output, dataset, pending));
                Save(StreamPublishPhase.Moved, pending);
                CheckSameDescriptor();
                // A new archive handle detects pathname replacements, not just mutations of the already
                // opened file. No further publishing step trusts only the old handle or editor timestamp.
                await Task.Run(() => StreamPublicationVerifier.CheckSource(descriptor, source, fingerprint, CancellationToken.None));
                progress?.Report(StreamPublishStep.Reimporting);
                return Activate(old, pending, assetPath, dataset, transferObserver);
            }
            catch (Exception failure) when (writing)
            {
                // Source edits, decoder errors and cancellation all leave an unverified stage. It
                // cannot be completed; retaining Writing here would block every subsequent retry.
                try { GsplatStreamInventory.IsolateWriting(dataset, generation, failure is OperationCanceledException); }
                catch (Exception isolation)
                {
                    throw new IOException($"Bake failed: {failure.Message}. Could not isolate '{stage}': {isolation.Message}. " +
                        "Inspect Tools/UnitySplats/Streamed SOG Cleanup before retrying.", new AggregateException(failure, isolation));
                }
                throw;
            }

            string DirectoryOf(StreamGenerationRecord g) =>
                StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, dataset, g.Generation);

            void Save(StreamPublishPhase phase, StreamGenerationRecord current)
            {
                StreamPublicationGate.CheckBuilding();
                new StreamPublishRecord(dataset, phase, old?.Active, current, old?.Retired).Save();
                // Follow the durable journal, not the attempted transition: a failed Verified
                // write still needs isolation, but a fault after it must remain recoverable.
                writing = phase == StreamPublishPhase.Writing;
                transferObserver?.Invoke(phase);
            }

            void CheckSameDescriptor()
            {
                var current = StreamPublicationVerifier.Descriptor(dataset, out string owner, out string rawPath);
                if (owner != assetPath || rawPath != source || current.SourceGuid != descriptor.SourceGuid ||
                    current.Type != descriptor.Type || current.Coordinates != descriptor.Coordinates)
                    throw new InvalidDataException("Source or descriptor changed while baking.");
            }
        }

        internal static async Task<string> CompleteAsync(string id, CancellationToken ct, StreamPublishProgress progress = null)
        {
            using var gate = StreamPublicationGate.BeginWrite();
            using var preview = await GsplatStreamPreviewService.PauseForPublish(id, ct);
            var descriptor = StreamPublicationVerifier.Descriptor(id, out string assetPath, out string source);
            if (StreamPublishRecord.Legacy(id) != null) throw new InvalidDataException("Recover unfinished legacy publication using the previous package before migrating.");
            var record = StreamPublishRecord.Read(id);
            if (record == null || record.Pending == null || record.Phase == StreamPublishPhase.Writing)
                throw new InvalidDataException("No independently verified partial publication is available.");
            var pending = record.Pending;
            string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, id, pending.Generation);
            string dest = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, pending.Generation);
            progress?.Report(StreamPublishStep.Verifying);
            bool staging = Directory.Exists(stage), moved = Directory.Exists(dest);
            if (staging == moved) throw new InvalidDataException("Recovery requires exactly one owned staging or moved generation.");
            _ = await Task.Run(() => StreamPublicationVerifier.ReadVerifiedDirectory(staging ? stage : dest, id, pending, ct), ct);
            await Task.Run(() => StreamPublicationVerifier.CheckSource(descriptor, source, pending.Fingerprint, ct), ct);
            progress?.BeginCommit();
            ct.ThrowIfCancellationRequested();
            if (staging)
            {
                StreamPublicationGate.EnsureDirectories(Path.GetDirectoryName(dest));
                Directory.Move(stage, dest);
            }
            new StreamPublishRecord(id, StreamPublishPhase.Moved, record.Active, pending, record.Retired).Save();
            progress?.Report(StreamPublishStep.Reimporting);
            return Activate(record, pending, assetPath, id, null);
        }

        static string Activate(StreamPublishRecord old, StreamGenerationRecord pending, string assetPath, string dataset,
            Action<StreamPublishPhase> observer)
        {
            StreamPublicationGate.CheckBuilding();
            var retired = new List<StreamGenerationRecord>(old?.Retired ?? Array.Empty<StreamGenerationRecord>());
            if (old?.Active != null) retired.Add(old.Active);
            // A fault at reimport must not let Build pair a new active record with a stale asset pin.
            // Leave the transaction recoverable with its old active generation accounted and protected.
            var newRecord = new StreamPublishRecord(dataset, StreamPublishPhase.Published, pending, null, retired.ToArray());
            newRecord.Save();
            try
            {
                observer?.Invoke(StreamPublishPhase.Published);
                ReimportAndCheck(assetPath, pending, dataset);
            }
            catch
            {
                GsplatStreamDescriptor.Read(assetPath).WritePublication(assetPath, old?.Active != null
                    ? new StreamPublishRecord(dataset, StreamPublishPhase.Published, old.Active, null, old.Retired) : null);
                new StreamPublishRecord(dataset, StreamPublishPhase.Moved, old?.Active, pending, old?.Retired).Save();
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
                throw;
            }
            return pending.Generation;
        }

        static StreamGenerationRecord DescribeStage(string directory, string dataset, BakedStreamIndex index, string fingerprint, CancellationToken ct)
        {
            string path = Path.Combine(directory, "catalog.bin");
            long length = new FileInfo(path).Length;
            string sha = BakedStreamIds.Hex(BakedStreamHash.FileDigest(path));
            var list = new List<StreamPublishedFile> { new("catalog.bin", length, sha) };
            for (int i = 0; i < index.Blocks.Length; ++i)
                list.Add(new StreamPublishedFile(BakedStreamIds.BlockName(i), index.Blocks[i].StoredBytes,
                    BakedStreamIds.Hex(index.Blocks[i].Sha)));
            list.Sort((a,b) => string.CompareOrdinal(a.Name, b.Name));
            var record = new StreamGenerationRecord(index.Generation, fingerprint, BakedStreamIds.CatalogPath(dataset, index.Generation),
                length, sha, 1, 1, list.ToArray());
            _ = StreamPublicationVerifier.ReadVerifiedDirectory(directory, dataset, record, ct);
            return record;
        }

        static void ReimportAndCheck(string path, StreamGenerationRecord expected, string dataset)
        {
            var before = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            bool identifiable = before && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(before, out _, out long _);
            long localId = 0;
            if (identifiable) AssetDatabase.TryGetGUIDAndLocalFileIdentifier(before, out _, out localId);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var after = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            if (!after || after.Generation != expected.Generation || after.CatalogSha256 != expected.CatalogSha ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(after, out string id, out long identifier) ||
                id != dataset || identifiable && localId != identifier)
                throw new InvalidDataException("Publication reimport failed or descriptor identity changed.");
        }
    }
}
