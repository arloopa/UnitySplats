// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;

namespace Gsplat.Editor
{
    internal static class GsplatStreamInventory
    {
        internal sealed class Owned
        {
            internal readonly string Id, Directory;
            internal readonly StreamGenerationRecord Generation;
            internal readonly bool Orphan, Pending;
            internal Owned(string id, string path, StreamGenerationRecord generation, bool orphan, bool pending = false)
            { Id = id; Directory = path; Generation = generation; Orphan = orphan; Pending = pending; }
            internal bool Missing;
            internal long Bytes;
        }

        // A receipt only says that these exact payload and source bytes were verified in this
        // build. Never cache scene references or an asset's validity: both pins can still differ.
        internal sealed class BuildVerification
        {
            readonly HashSet<(StreamPublishedPin pin, string fingerprint, string path, string guid,
                string type, SourceCoordinates coordinates)> m_verified = new();

            internal void VerifyContent(string dataset, GsplatStreamAsset asset, StreamGenerationRecord active,
                GsplatStreamDescriptor descriptor, string source)
            {
                var key = (asset.Pin, active.Fingerprint, source, descriptor.SourceGuid, descriptor.Type, descriptor.Coordinates);
                // Legacy sidecars carry their own file inventory; the compact pin does not
                // authenticate that list, so it must be checked even for a repeated generation.
                bool compact = active.Files.Length == 0;
                if (compact && m_verified.Contains(key)) return;

                string directory = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, dataset, active.Generation);
                var index = StreamPublicationVerifier.ReadVerifiedDirectory(directory, dataset, active);
                if (index.Catalog.SourceCoordinates != asset.SourceCoordinates)
                    throw new InvalidDataException("Asset axes do not match the frozen catalog.");
                StreamPublicationVerifier.CheckSource(descriptor, source, active.Fingerprint, CancellationToken.None);
                if (compact) m_verified.Add(key);
            }
        }

        internal static void ValidateBuild() => ValidateBuild(new BuildVerification());

        internal static void ValidateBuild(BuildVerification verification)
        {
            if (StreamPublicationGate.Writing)
                throw new InvalidOperationException("Wait for the active Bake/Publish to finish.");
            string root = StreamPublicationGate.PublishedRoot;
            string legacyStaging = Path.Combine(StreamPublicationGate.ProjectRoot, ".UnitySplatsStaging");
            if (Directory.Exists(legacyStaging) && Directories(legacyStaging).Any(d => Directory.EnumerateFileSystemEntries(d).Any()))
                throw new InvalidDataException("Legacy staging is not empty. Recover it with the previous package before building: " + legacyStaging);
            string staging = StreamPublicationGate.StagingRoot;
            if (Directory.Exists(staging))
                foreach (string owner in Directory.EnumerateFileSystemEntries(staging))
                {
                    LocalStreamSource.RejectReparsePoints(owner);
                    _ = BakedStreamIds.Hex(Path.GetFileName(owner), 16);
                    if (!Directory.Exists(owner) || Directory.EnumerateFileSystemEntries(owner).Any())
                        throw new InvalidDataException("Pending or unknown staging inventory. Recover it explicitly: " + owner);
                }
            var records = ReadRecords();
            foreach (var record in records)
            {
                string origin = DescribeBuildSource(record.Dataset, (record.Pending ?? record.Active)?.CatalogPath);
                if (record.Phase != StreamPublishPhase.Published || record.Active == null)
                    throw new InvalidDataException($"PublicationPending ({record.Phase}). {origin}. Complete or recover the publication before building.");
                if (record.Retired.Length != 0)
                    throw new InvalidDataException($"Retired publication remains. {origin}. Review the cleanup window.");
                try { CheckOwner(record.Dataset, null, verification); }
                catch (Exception ex) when (IsInventoryError(ex))
                {
                    throw new InvalidDataException($"{origin}. {ex.Message}", ex);
                }
            }
            if (!Directory.Exists(root))
            {
                if (records.Length != 0) throw new InvalidDataException("Generated publications are missing.");
                return;
            }
            LocalStreamSource.RejectReparsePoints(root);
            var byOwner = records.ToDictionary(r => r.Dataset, StringComparer.Ordinal);
            foreach (var directory in Directories(root))
            {
                string dataset = Path.GetFileName(directory);
                _ = BakedStreamIds.Hex(dataset, 16);
                if (!byOwner.TryGetValue(dataset, out var record))
                    throw new InvalidDataException($"Unknown or orphaned deployment: '{directory}'. {DescribeBuildSource(dataset)}. Restore the original descriptor and .meta, or review this output directory.");
                foreach (var gen in Directories(directory))
                    if (Path.GetFileName(gen) != record.Active.Generation)
                        throw new InvalidDataException($"Retired, stale, or unknown deployment: '{gen}'. {DescribeBuildSource(dataset, record.Active.CatalogPath)}.");
            }
        }

        internal static string DescribeBuildSource(string dataset, string catalogPath = null)
        {
            if (string.IsNullOrEmpty(dataset)) return "Descriptor identity unavailable";
            string path = AssetDatabase.GUIDToAssetPath(dataset);
            // Unity can still return a path after deletion during the same Editor session.
            string owner = string.IsNullOrEmpty(path) ? "<missing>" :
                File.Exists(Path.Combine(StreamPublicationGate.ProjectRoot, path)) ? path : $"{path} (<missing>)";
            string output = string.IsNullOrEmpty(catalogPath)
                ? $"Assets/StreamingAssets/UnitySplats/{dataset}"
                : "Assets/StreamingAssets/" + catalogPath;
            return $"Descriptor '{owner}' (GUID {dataset}), expected output '{output}'";
        }

        static bool IsInventoryError(Exception ex) =>
            ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
            ex is FormatException || ex is ArgumentException || ex is OverflowException;

        internal static void CheckOwner(string dataset, GsplatStreamAsset asset, BuildVerification verification)
        {
            var descriptor = StreamPublicationVerifier.Descriptor(dataset, out string assetPath, out string source);
            asset = asset ? asset : AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(assetPath);
            var record = StreamPublishRecord.Read(dataset);
            if (record?.Phase != StreamPublishPhase.Published || record.Active == null)
                throw new InvalidDataException("UnpublishedAsset or unfinished publication: " + assetPath);
            var active = record.Active;
            if (!asset || asset.DatasetId != dataset || asset.Generation != active.Generation ||
                asset.CatalogRelativePath != active.CatalogPath || asset.CatalogLength != active.CatalogLength ||
                asset.CatalogSha256 != active.CatalogSha || asset.EnvelopeVersion != active.Envelope ||
                asset.PageLayoutVersion != active.Layout || asset.ImportError != null)
                throw new InvalidDataException("Stale or invalid published asset pin: " + assetPath);
            verification.VerifyContent(dataset, asset, active, descriptor, source);
        }

        internal static Owned[] OwnedTrash()
        {
            var list = new List<Owned>();
            foreach (var r in ReadRecords())
            {
                if (r.Phase != StreamPublishPhase.Published)
                {
                    // An interrupted Writing stage is never trashable. It may only be isolated
                    // intact in Library, and only if no corresponding deployment exists.
                    var pending = r.Pending;
                    if (pending == null) continue;
                    string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, r.Dataset, pending.Generation);
                    string output = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, r.Dataset, pending.Generation);
                    bool staged = Directory.Exists(stage), moved = Directory.Exists(output);
                    if (pending.CatalogSha != null ? staged != moved : !moved && !File.Exists(output) && !File.Exists(stage))
                        list.Add(new Owned(r.Dataset, moved ? output : stage, pending, false, true) { Bytes = pending.CatalogSha == null ? 0L : pending.CatalogLength +
                            StreamPublicationVerifier.ReadIndex(moved ? output : stage, r.Dataset, pending, CancellationToken.None).Blocks.Sum(b => (long)b.StoredBytes) });
                    continue;
                }
                bool orphan = string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(r.Dataset));
                foreach (var previous in r.Retired) Add(previous);
                if (orphan && r.Active != null) Add(r.Active);

                void Add(StreamGenerationRecord g)
                {
                    var path = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, r.Dataset, g.Generation);
                    bool missing = !Directory.Exists(path);
                    long bytes = missing ? 0 : g.CatalogLength +
                        StreamPublicationVerifier.ReadIndex(path, r.Dataset, g, CancellationToken.None).Blocks.Sum(b => (long)b.StoredBytes);
                    list.Add(new Owned(r.Dataset, path, g, orphan) { Missing = missing, Bytes = bytes });
                }
            }
            return list.ToArray();
        }

        internal static void Trash(Owned owned)
        {
            using var writer = StreamPublicationGate.BeginWrite();
            if (StreamPublishRecord.Legacy(owned.Id) != null) throw new InvalidOperationException("Migrate or recover the legacy publication before cleanup.");
            var record = StreamPublishRecord.Read(owned.Id);
            if (owned.Pending)
            {
                AbandonPending(record, owned);
                return;
            }
            if (record == null || record.Phase != StreamPublishPhase.Published ||
                StreamPublicationGate.Borrowed(owned.Id, owned.Generation.Generation))
                throw new InvalidOperationException("The selected generation is borrowed or its record changed.");
            bool orphan = string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(owned.Id));
            if (orphan != owned.Orphan)
                throw new InvalidOperationException("Descriptor ownership changed since the inventory was listed.");
            var still = Array.Find(record.Retired, p => p.Generation == owned.Generation.Generation);
            bool isActive = record.Active?.Generation == owned.Generation.Generation;
            if (orphan && isActive) still = record.Active;
            if (still == null || still.CatalogSha != owned.Generation.CatalogSha || isActive && !orphan)
                throw new InvalidOperationException("This is not a trusted retired or orphaned generation.");
            string path = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, owned.Id, still.Generation);
            if (owned.Directory != path) throw new InvalidOperationException("Generation path changed since listing.");
            if (owned.Missing)
            {
                // If Unity moved the folder to Trash but the descriptor write was interrupted,
                // remove only the stale retired *reference*. Never delete an object now occupying
                // that path and never forget the active version.
                string parent = Path.GetDirectoryName(path);
                LocalStreamSource.RejectReparsePoints(parent);
                if (still == record.Active || Directory.EnumerateFileSystemEntries(parent).Any(entry =>
                    string.Equals(entry, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(entry, path + ".meta", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Retired generation is not absent. Refresh the cleanup inventory.");
                new StreamPublishRecord(owned.Id, StreamPublishPhase.Published, record.Active, null,
                    record.Retired.Where(g => g.Generation != still.Generation).ToArray()).Save();
                return;
            }
            _ = StreamPublicationVerifier.ReadVerifiedDirectory(path, owned.Id, still);
            string assetPath = "Assets/StreamingAssets/UnitySplats/" + owned.Id + "/" + still.Generation;
            if (!AssetDatabase.MoveAssetToTrash(assetPath))
                throw new IOException("Unity could not move the verified generation to its Trash.");
            var rest = record.Retired.Where(g => g.Generation != still.Generation).ToArray();
            var active = isActive ? null : record.Active;
            if (active == null && rest.Length == 0)
            {
                TrashEmptyOwner(owned.Id);
                StreamPublishRecord.ClearJournal(owned.Id);
            }
            else new StreamPublishRecord(owned.Id, StreamPublishPhase.Published, active, null, rest).Save();
        }

        static void TrashEmptyOwner(string id)
        {
            // The strict build inventory also rejects an empty, unclaimed GUID folder. Never
            // remove a sibling that appeared while the selected generation was being verified.
            string folder = GsplatStreamUnpublish.OutputPath(id);
            string absolute = GsplatStreamDescriptor.AbsoluteAsset(folder);
            if (!Directory.Exists(absolute)) return;
            LocalStreamSource.RejectReparsePoints(absolute);
            if (!Directory.EnumerateFileSystemEntries(absolute).Any() && !AssetDatabase.MoveAssetToTrash(folder))
                throw new IOException("Unity could not move the empty deployment folder to Trash: " + folder);
        }

        internal static void IsolateWriting(string id, string generation, bool canceled = false)
        {
            var record = StreamPublishRecord.Read(id);
            string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, id, generation);
            string output = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, generation);
            if (record?.Phase != StreamPublishPhase.Writing || record.Pending?.Generation != generation ||
                StreamPublicationGate.Borrowed(id, generation) || File.Exists(stage) || File.Exists(output) || Directory.Exists(output))
                throw new InvalidDataException("The interrupted bake changed or has deployed output. Refresh the cleanup inventory.");

            // Writing has no authenticated file list. Preserve even unknown files, without
            // traversing them, and keep the journal if the move fails. The old pin never changed.
            if (Directory.Exists(stage))
            {
                LocalStreamSource.RejectReparsePoints(stage);
                string root = Path.Combine(StreamPublicationGate.LocalRoot, canceled ? "Canceled" : "Recovered");
                string holding = StreamPublicationGate.DirectoryOf(root, id, generation);
                StreamPublicationGate.EnsureDirectories(Path.GetDirectoryName(holding));
                Directory.Move(stage, holding);
            }
            StreamPublishRecord.ClearJournal(id);
        }

        static void AbandonPending(StreamPublishRecord record, Owned owned)
        {
            var p = record?.Pending;
            if (p == null || record.Phase == StreamPublishPhase.Published || p.Generation != owned.Generation.Generation ||
                p.CatalogSha != owned.Generation.CatalogSha || StreamPublicationGate.Borrowed(owned.Id, p.Generation))
                throw new InvalidOperationException("This pending generation changed or is still borrowed.");
            string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.StagingRoot, owned.Id, p.Generation);
            string output = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, owned.Id, p.Generation);
            bool staged = Directory.Exists(stage), moved = Directory.Exists(output);
            if (p.CatalogSha == null)
            {
                if (owned.Directory != stage) throw new InvalidDataException("The staging path changed since listing.");
                IsolateWriting(owned.Id, p.Generation);
                return;
            }
            else
            {
                if (staged == moved || owned.Directory != (moved ? output : stage))
                    throw new InvalidDataException("The pending publication moved unexpectedly. Refresh the inventory.");
                // A crash between switching the descriptor and clearing its journal leaves a
                // valid pending record too. Only Complete may finish that already active switch.
                string descriptorPath = AssetDatabase.GUIDToAssetPath(owned.Id);
                if (!string.IsNullOrEmpty(descriptorPath) &&
                    GsplatStreamDescriptor.Read(descriptorPath).Publication?.Active?.Generation == p.Generation)
                    throw new InvalidOperationException("This generation is already active. Complete Publication instead.");
                _ = StreamPublicationVerifier.ReadVerifiedDirectory(owned.Directory, owned.Id, p);
                if (moved)
                {
                    string path = "Assets/StreamingAssets/UnitySplats/" + owned.Id + "/" + p.Generation;
                    if (!AssetDatabase.MoveAssetToTrash(path)) throw new IOException("Unity could not Trash the verified pending generation.");
                }
                else
                {
                    string hold = StreamPublicationGate.DirectoryOf(Path.Combine(StreamPublicationGate.LocalRoot, "Recovered"), owned.Id, p.Generation);
                    StreamPublicationGate.EnsureDirectories(Path.GetDirectoryName(hold));
                    Directory.Move(stage, hold);
                    UnityEngine.Debug.Log("Moved verified staged publication to holding (not deleted): " + hold);
                }
            }
            if (record.Active == null && record.Retired.Length == 0)
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                if (moved) TrashEmptyOwner(owned.Id);
                StreamPublishRecord.ClearJournal(owned.Id);
            }
            else new StreamPublishRecord(owned.Id, StreamPublishPhase.Published, record.Active, null, record.Retired).Save();
            string owner = AssetDatabase.GUIDToAssetPath(owned.Id);
            if (!string.IsNullOrEmpty(owner)) AssetDatabase.ImportAsset(owner, ImportAssetOptions.ForceUpdate);
        }

        static StreamPublishRecord[] ReadRecords()
        {
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string id in AssetDatabase.FindAssets("t:GsplatStreamAsset")) ids.Add(id);
            Collect(StreamPublishRecord.JournalDirectory, false);
            Collect(GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.LegacyRoot), true);
            // Attach the descriptor identity before a malformed journal or manifest can abort the scan.
            return ids.Select(Read).Where(r => r != null).ToArray();

            StreamPublishRecord Read(string id)
            {
                try { return StreamPublishRecord.Read(id); }
                catch (Exception ex) when (IsInventoryError(ex))
                {
                    throw new InvalidDataException($"{DescribeBuildSource(id)}. Cannot read publication metadata: {ex.Message}", ex);
                }
            }

            void Collect(string dir, bool asset)
            {
                if (!Directory.Exists(dir)) return;
                LocalStreamSource.RejectReparsePoints(dir);
                foreach (string path in Directory.EnumerateFileSystemEntries(dir))
                {
                    LocalStreamSource.RejectReparsePoints(path);
                    string name = Path.GetFileName(path);
                    if (asset && name.EndsWith(".json.meta", StringComparison.Ordinal) && File.Exists(path.Substring(0, path.Length - 5))) continue;
                    if (!File.Exists(path) || !name.EndsWith(".json", StringComparison.Ordinal))
                        throw new InvalidDataException("Unknown publication inventory entry: " + path);
                    string id = name.Substring(0, name.Length - 5);
                    _ = BakedStreamIds.Hex(id, 16);
                    ids.Add(id);
                }
            }
        }

        static IEnumerable<string> Directories(string root)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                LocalStreamSource.RejectReparsePoints(path);
                if (Directory.Exists(path)) yield return path;
                else if (!path.EndsWith(".meta", StringComparison.Ordinal) || !Directory.Exists(path.Substring(0, path.Length - 5)))
                    throw new InvalidDataException("Unexpected file in managed inventory: " + path);
            }
        }
    }
}
