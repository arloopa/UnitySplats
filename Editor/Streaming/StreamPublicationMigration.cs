// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Streaming;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal static class StreamPublicationMigration
    {
        const string LegacyRecovery = "Legacy publication is incomplete. Keep its JSON, staging and deployment directories. With the previous package use Complete Publication (Verified/Moved) or its verified Cleanup, then retry migration.";

        // This synchronous entry is intentional for -batchmode -executeMethod ... -quit.
        // Inspector publishes use the asynchronous path so verifying large blocks doesn't freeze UI.
        [MenuItem("Tools/UnitySplats/Migrate Legacy Publish Records")]
        public static void MigrateAll()
        {
            using var gate = StreamPublicationGate.BeginWrite();
            EditorApplication.LockReloadAssemblies();
            try
            {
                string dir = GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.LegacyRoot);
                if (!Directory.Exists(dir)) return;
                LocalStreamSource.RejectReparsePoints(dir);
                foreach (string path in Directory.GetFiles(dir, "*.json"))
                {
                    string id = Path.GetFileNameWithoutExtension(path);
                    using var operation = new Migration(id);
                    operation.Verify(default);
                    operation.Apply();
                    Debug.Log("Migrated UnitySplats publication without rebaking: " + id);
                }
            }
            finally { EditorApplication.UnlockReloadAssemblies(); }
        }

        internal static async Task MigrateOneAsync(string id, CancellationToken ct, bool preparingRebake = false)
        {
            if (!File.Exists(GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.AssetPath(id)))) return;
            using var operation = new Migration(id);
            await Task.Run(() => operation.Verify(ct, preparingRebake), ct);
            ct.ThrowIfCancellationRequested();
            operation.Apply();
        }

        sealed class Migration : IDisposable
        {
            readonly string id, path, source;
            readonly StreamPublishRecord legacy;
            readonly GsplatStreamDescriptor descriptor;
            readonly long fileId;
            readonly string publishedRoot;
            readonly IDisposable lease;

            internal Migration(string id)
            {
                this.id = id;
                legacy = StreamPublishRecord.Legacy(id);
                if (legacy?.Phase != StreamPublishPhase.Published || legacy.Active == null)
                    throw new InvalidDataException(LegacyRecovery);
                if (File.Exists(StreamPublishRecord.JournalPath(id))) throw new InvalidDataException("Resolve the existing local transaction before migrating.");
                descriptor = StreamPublicationVerifier.Descriptor(id, out path, out source);
                if (descriptor.Publication != null && !legacy.SamePins(descriptor.Publication))
                    throw new InvalidDataException("The descriptor already pins different publication data: " + path);
                var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                if (!asset || asset.ImportError != null || asset.Generation != legacy.Active.Generation ||
                    asset.CatalogSha256 != legacy.Active.CatalogSha || asset.CatalogLength != legacy.Active.CatalogLength ||
                    asset.CatalogRelativePath != legacy.Active.CatalogPath ||
                    !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out fileId) || guid != id)
                    throw new InvalidDataException("Legacy imported pin or descriptor identity does not agree with its record. Reimport and inspect: " + path);
                publishedRoot = StreamPublicationGate.PublishedRoot;
                lease = StreamPublicationGate.Borrow(id, legacy.Active.Generation);
            }

            internal void Verify(CancellationToken ct, bool preparingRebake = false)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                Check(legacy.Active);
                foreach (var g in legacy.Retired) Check(g);
                // Refuse to remove the last independent inventory if the deployed root also contains
                // an unaccounted generation. Neither migration nor recovery should guess who owns it.
                foreach (string entry in Directory.EnumerateFileSystemEntries(Path.Combine(publishedRoot, id)))
                {
                    LocalStreamSource.RejectReparsePoints(entry);
                    string name = Path.GetFileName(entry);
                    if (!(Directory.Exists(entry) && seen.Contains(name)) &&
                        !(File.Exists(entry) && name.EndsWith(".meta", StringComparison.Ordinal) && seen.Contains(name.Substring(0, name.Length - 5))))
                        throw new InvalidDataException("Unexpected entry next to a legacy generation: " + entry);
                }
                // A user explicitly rebaking changed source still owns their old verified payload.
                // Preserve that *old* fingerprint; validation will reject it until the new bake succeeds.
                if (!preparingRebake) StreamPublicationVerifier.CheckSource(descriptor, source, legacy.Active.Fingerprint, ct);

                void Check(StreamGenerationRecord g)
                {
                    string dir = StreamPublicationGate.DirectoryOf(publishedRoot, id, g.Generation);
                    _ = StreamPublicationVerifier.ReadVerifiedDirectory(dir, id, g, ct);
                    seen.Add(g.Generation);
                }
            }

            internal void Apply()
            {
                var current = StreamPublicationVerifier.Descriptor(id, out string samePath, out string sameSource);
                if (path != samePath || source != sameSource || current.SourceGuid != descriptor.SourceGuid ||
                    current.Coordinates != descriptor.Coordinates || current.Type != descriptor.Type ||
                    (current.Publication != null && !legacy.SamePins(current.Publication)) ||
                    StreamPublishRecord.Legacy(id)?.Encode(false) != legacy.Encode(false))
                    throw new InvalidDataException("Legacy inputs changed during migration; no receipt was removed.");
                string asset = StreamPublishRecord.AssetPath(id);
                if (!AssetDatabase.IsOpenForEdit(path) || !AssetDatabase.IsOpenForEdit(asset))
                    throw new IOException("Check out the descriptor and legacy JSON before migration.");
                string backup = Path.Combine(StreamPublicationGate.LocalRoot, "LegacyBackup", id, Guid.NewGuid().ToString("N"));
                StreamPublicationGate.EnsureDirectories(backup);
                string original = GsplatStreamDescriptor.AbsoluteAsset(asset);
                File.Copy(original, Path.Combine(backup, id + ".json"));
                if (File.Exists(original + ".meta")) File.Copy(original + ".meta", Path.Combine(backup, id + ".json.meta"));
                File.Copy(GsplatStreamDescriptor.AbsoluteAsset(path), Path.Combine(backup, "original.sogstream"));
                current.WritePublication(path, legacy);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var migrated = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                if (!legacy.SamePins(GsplatStreamDescriptor.Read(path).Publication) || !migrated || migrated.ImportError != null ||
                    migrated.Generation != legacy.Active.Generation || migrated.CatalogSha256 != legacy.Active.CatalogSha ||
                    !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(migrated, out string guid, out long local) || guid != id || local != fileId)
                    throw new IOException("Migrated pin failed reimport. Original legacy receipt retained: " + asset);
                if (!AssetDatabase.MoveAssetToTrash(asset)) throw new IOException("Verified descriptor, but cannot retire legacy receipt: " + asset);
                for (string dir = StreamPublishRecord.LegacyRoot; dir != "Assets/Generated"; dir = dir.Substring(0, dir.LastIndexOf('/')))
                {
                    string full = GsplatStreamDescriptor.AbsoluteAsset(dir);
                    LocalStreamSource.RejectReparsePoints(full);
                    if (Directory.GetFileSystemEntries(full).Length != 0 || !AssetDatabase.MoveAssetToTrash(dir)) break;
                }
            }

            public void Dispose() => lease?.Dispose();
        }
    }
}
