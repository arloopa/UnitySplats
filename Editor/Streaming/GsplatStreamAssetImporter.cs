// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Gsplat.Editor
{
    // Reimport cached failures: earlier imports could miss the root GUID or a probed palette.
    [ScriptedImporter(1, "sogstream")]
    internal sealed class GsplatStreamAssetImporter : ScriptedImporter
    {
        /// <summary>Imports one stable lightweight main object. Invalid sources remain inspectable and referenceable.</summary>
        /// <param name="ctx">The current Unity asset import context.</param>
        public override void OnImportAsset(AssetImportContext ctx)
        {
            var main = ScriptableObject.CreateInstance<GsplatStreamAsset>();
            main.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            string id = AssetDatabase.AssetPathToGUID(ctx.assetPath);
            SourceCoordinates coords = default;
            string error = null;
            int shards = 0;
            int degree = -1;
            bool mixed = false;
            Bounds? catalogBounds = null;
            StreamPublishedPin pin = default;
            var dependencies = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var descriptor = GsplatStreamDescriptor.Read(ctx.assetPath);
                coords = descriptor.Coordinates;
                if (descriptor.Embed && File.Exists(GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.AssetPath(id))))
                    Add(StreamPublishRecord.AssetPath(id));
                // A descriptor can arrive before its source and .meta on a fresh checkout.
                // Register the identity first: there is no pathname to watch until it resolves.
                if (descriptor.SourceGuid != id) ctx.DependsOnSourceAsset(new GUID(descriptor.SourceGuid));
                string source = descriptor.SourcePath();
                dependencies.Add(source);
                using var input = OpenInput(descriptor.Type, GsplatStreamDescriptor.AbsoluteAsset(source));
                var catalog = RawStreamPageSource.ParseManifest(RawStreamBytes.ReadText(input, "lod-meta.json",
                    LocalStreamSource.MaxCatalogBytes, CancellationToken.None), coords);
                coords = catalog.SourceCoordinates;
                catalogBounds = catalog.Root.Bounds;
                shards = catalog.Filenames.Length;
                string model = catalog.Model;
                var shardPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < catalog.Filenames.Length; ++i)
                {
                    string path = StreamLocation.Normalize(catalog.Filenames[i]);
                    if (!shardPaths.Add(path))
                        throw new InvalidDataException("Shard paths contain a case-insensitive alias.");
                    string directory = path.Substring(0, path.LastIndexOf('/') + 1);
                    Track(path);
                    var header = SogStreamShardHeader.Parse(RawStreamBytes.ReadText(input, path,
                        LocalStreamSource.MaxMetadataBytes, CancellationToken.None), catalog.Model);
                    RawStreamPageSource.ValidateShardCount(catalog, i, header.Count);
                    model ??= header.Model;
                    // A missing or corrupt palette aborts the probe below. Record its path first
                    // so restoring it retries import without a manual rebind.
                    foreach (var image in header.MeansFiles) Track(directory + image);
                    Track(directory + header.ScalesFile);
                    Track(directory + header.QuatsFile);
                    Track(directory + header.Sh0File);
                    foreach (var image in header.ShFiles) Track(directory + image);

                    // Legacy and some v2 descriptors omit bands. All shards share one profile,
                    // so probe at most one bounded palette during import, never on Inspector repaint.
                    if (degree < 0 && header.ShDegree < 0)
                    {
                        using var palette = input.Read(directory + StreamCatalog.NormalizeReference(header.ShFiles[0]),
                            LocalStreamSource.MaxImageBytes, CancellationToken.None);
                        RawStreamPageSource.ReadPaletteLayout(header, palette, palette.Length);
                    }
                    if (header.ShDegree >= 0)
                    {
                        mixed |= degree >= 0 && degree != header.ShDegree;
                        degree = header.ShDegree;
                    }
                }
                main.SetCatalogSummary(catalog, model);
                if (descriptor.Embed)
                {
                    // Import must not mutate the descriptor or depend on transient local transaction state.
                    var record = descriptor.Publication ?? StreamPublishRecord.Legacy(id);
                    if (record?.Phase == StreamPublishPhase.Published && record.Active != null)
                    {
                        pin = record.Active.Pin(id, coords);
                        pin.Validate();
                    }
                }
                void Track(string relative)
                {
                    relative = StreamLocation.Normalize(relative);
                    if (descriptor.Type == "loose")
                    {
                        string asset = source.Substring(0, source.LastIndexOf('/') + 1) + relative;
                        Add(asset);
                        LocalStreamSource.RejectReparsePoints(GsplatStreamDescriptor.AbsoluteAsset(asset));
                    }
                    else if (!((ZipStreamInput)input).Contains(relative))
                        throw new FileNotFoundException("Missing archive dependency: " + relative);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is FormatException ||
                ex is ArgumentException || ex is NotSupportedException || ex is UnauthorizedAccessException || ex is OverflowException)
            {
                error = ex.Message;
                ctx.LogImportWarning(error);
            }

            // This identifier never derives from the file name, source, or import success. Existing scenes
            // keep the same local fileID when a dependency is deleted, repaired, or moved with its .meta.
            var ordered = new string[dependencies.Count];
            dependencies.CopyTo(ordered);
            Array.Sort(ordered, StringComparer.Ordinal);
            main.SetImport(id, coords, error, shards, ordered, catalogBounds, mixed ? -1 : degree);
            if (error == null && pin.Generation != null) main.SetPin(pin);
            ctx.AddObjectToAsset("stream", main);
            ctx.SetMainObject(main);

            void Add(string path)
            {
                if (!dependencies.Add(path)) return;
                string dep = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (!string.IsNullOrEmpty(dep)) ctx.DependsOnSourceAsset(new GUID(dep));
                else ctx.DependsOnSourceAsset(path);
            }
        }

        internal static IRawStreamInput OpenInput(string sourceType, string absolute) => sourceType == "zip"
            ? new ZipStreamInput(absolute) : new LocalStreamSource(absolute);
    }

    internal sealed class StreamImportDependencies : AssetPostprocessor
    {
        static readonly HashSet<string> s_pending = new(StringComparer.Ordinal);

        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] old,
            bool didDomainReload)
        {
            if (BuildPipeline.isBuildingPlayer) return;
            // Existing GUID dependencies are handled by Unity. This delayed hook also detects a known
            // missing pathname that becomes real later, without re-entering import from this callback.
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entries in new[] { imported, deleted, moved, old })
                foreach (string path in entries)
                    if (!path.EndsWith(".sogstream", StringComparison.OrdinalIgnoreCase))
                        paths.Add(path);
            if (paths.Count == 0) return;
            foreach (string id in AssetDatabase.FindAssets("t:GsplatStreamAsset"))
            {
                var ownerPath = AssetDatabase.GUIDToAssetPath(id);
                var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(ownerPath);
                if (!asset) continue;
                foreach (var dependency in asset.ImportDependencies)
                    if (paths.Contains(dependency) && (asset.ImportError != null || !File.Exists(GsplatStreamDescriptor.AbsoluteAsset(dependency))))
                    {
                        s_pending.Add(id);
                        break;
                    }
            }
            EditorApplication.delayCall -= Process;
            EditorApplication.delayCall += Process;
        }

        static void Process()
        {
            var current = new List<string>(s_pending);
            s_pending.Clear();
            foreach (string id in current)
            {
                string path = AssetDatabase.GUIDToAssetPath(id);
                if (!string.IsNullOrEmpty(path))
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            }
        }
    }
}
