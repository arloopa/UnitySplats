// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Streaming;
using UnityEditor;

namespace Gsplat.Editor
{
    internal static class GsplatStreamUnpublish
    {
        internal static string OutputPath(string id) => "Assets/StreamingAssets/UnitySplats/" + id;

        internal static async Task RemoveAsync(string path, StreamPublishRecord confirmed, CancellationToken ct,
            StreamPublishProgress progress = null)
        {
            if (confirmed?.Phase != StreamPublishPhase.Published || confirmed.Active == null)
                throw new InvalidOperationException("Only a committed publication can be removed.");
            string id = confirmed.Dataset;
            string output = OutputPath(id);
            string directory = GsplatStreamDescriptor.AbsoluteAsset(output);
            using var gate = StreamPublicationGate.BeginWrite();
            using var preview = await GsplatStreamPreviewService.PauseForPublish(id, ct);
            CheckOwner();
            progress?.Report(StreamPublishStep.Verifying);
            var before = await Task.Run(() =>
            {
                var snapshot = Snapshot(directory, confirmed);
                foreach (var generation in Generations(confirmed))
                {
                    ct.ThrowIfCancellationRequested();
                    string physical = Path.Combine(directory, generation.Generation);
                    if (snapshot.ContainsKey(physical))
                        StreamPublicationVerifier.ReadVerifiedDirectory(physical, id, generation, ct);
                }
                return snapshot;
            }, ct);

            CheckOwner();
            // Verification touches every baked block, so it runs off the UI thread. Recheck the
            // inventory immediately before Trash to catch additions or file changes during that wait.
            // A source fingerprint check is intentionally not needed: stale publications can be removed.
            var current = Snapshot(directory, confirmed);
            if (before.Count != current.Count || before.Any(row => !current.TryGetValue(row.Key, out var now) || now != row.Value))
                throw new InvalidDataException("The publication changed during verification. Nothing was removed; try again.");
            progress?.BeginCommit();
            ct.ThrowIfCancellationRequested();
            if (current.ContainsKey(directory) && !AssetDatabase.MoveAssetToTrash(output))
                throw new IOException("Unity could not move the verified publication to Trash: " + output);
            if (Attributes(directory).HasValue || Attributes(directory + ".meta").HasValue)
                throw new IOException("Deployment removal did not finish. The publication record was retained: " + output);

            // Move the one fully verified owner folder before clearing its pin. If Unity exits
            // between those steps, Build still rejects the missing output and a retry can clear
            // the pin only when both the folder and its .meta are absent.
            GsplatStreamDescriptor.Read(path).WritePublication(path, null);
            progress?.Report(StreamPublishStep.Reimporting);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            if (!asset || asset.DatasetId != id || asset.HasPublishedPin)
                throw new InvalidDataException("Publication removed, but descriptor reimport did not refresh its pin: " + path);

            void CheckOwner()
            {
                StreamPublicationGate.CheckBuilding();
                if (EditorApplication.isPlayingOrWillChangePlaymode ||
                    AssetDatabase.GUIDToAssetPath(id) != path ||
                    AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets) != id ||
                    !AssetDatabase.IsOpenForEdit(path) ||
                    new FileInfo(GsplatStreamDescriptor.AbsoluteAsset(path)).IsReadOnly ||
                    StreamPublishRecord.Legacy(id) != null ||
                    !confirmed.SamePins(StreamPublishRecord.Read(id)))
                    throw new InvalidOperationException("The descriptor or its publication changed, is read-only, or needs legacy migration. Nothing was removed.");
                if (Generations(confirmed).Any(g => StreamPublicationGate.Borrowed(id, g.Generation)))
                    throw new InvalidOperationException("The publication is still in use. Close its using sessions and try again.");
            }
        }

        static IEnumerable<StreamGenerationRecord> Generations(StreamPublishRecord record) =>
            record.Retired.Prepend(record.Active);

        static Dictionary<string, (long Bytes, DateTime Modified)> Snapshot(string directory, StreamPublishRecord record)
        {
            var snapshot = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
            if (!Attributes(directory).HasValue)
            {
                if (Attributes(directory + ".meta").HasValue)
                    throw new InvalidDataException("Deployment folder is missing but its .meta is still present: " + directory);
                return snapshot;
            }

            LocalStreamSource.RejectReparsePoints(directory);
            var known = new HashSet<string>(Generations(record).Select(g => g.Generation), StringComparer.Ordinal);
            AddDirectory(directory);
            if (Attributes(directory + ".meta").HasValue) AddFile(directory + ".meta");
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                string name = Path.GetFileName(entry);
                if (known.Contains(name) && Directory.Exists(entry))
                {
                    AddDirectory(entry);
                    foreach (string file in Directory.EnumerateFileSystemEntries(entry)) AddFile(file);
                }
                else if (name.EndsWith(".meta", StringComparison.Ordinal) &&
                    known.Contains(name.Substring(0, name.Length - 5)) &&
                    Directory.Exists(entry.Substring(0, entry.Length - 5)))
                    AddFile(entry);
                else throw new InvalidDataException("Unknown entry in this deployment; nothing was removed: " + entry);
            }
            return snapshot;

            void AddDirectory(string path)
            {
                LocalStreamSource.RejectReparsePoints(path);
                if (!Directory.Exists(path)) throw new InvalidDataException("Expected a deployment directory: " + path);
                snapshot.Add(path, (-1, Directory.GetLastWriteTimeUtc(path)));
            }

            void AddFile(string path)
            {
                LocalStreamSource.RejectReparsePoints(path);
                if (Directory.Exists(path)) throw new InvalidDataException("Unexpected directory in deployment: " + path);
                var file = new FileInfo(path);
                snapshot.Add(path, (file.Length, file.LastWriteTimeUtc));
            }
        }

        static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
    }
}
