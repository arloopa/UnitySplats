// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal sealed class GsplatStreamDescriptor
    {
        internal const int Schema = 2;
        internal const int Limit = 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new(false, true);
        internal readonly string Type, SourceGuid;
        internal readonly SourceCoordinates Coordinates;
        internal readonly bool Embed;
        internal StreamPublishRecord Publication { get; private set; }

        internal GsplatStreamDescriptor(string type, string guid, SourceCoordinates coordinates, bool embed)
        {
            if (type != "loose" && type != "zip") throw new FormatException("Unknown descriptor source type.");
            if (!Guid.TryParseExact(guid, "N", out var id) || id == Guid.Empty ||
                !string.Equals(id.ToString("N"), guid, StringComparison.Ordinal))
                throw new FormatException("Descriptor sourceGuid must be a lowercase Unity GUID.");
            if (!Enum.IsDefined(typeof(SourceCoordinates), coordinates))
                throw new FormatException("Unknown streamed source axis.");
            Type = type;
            SourceGuid = guid;
            Coordinates = coordinates;
            Embed = embed;
        }

        internal static string AssetsRoot => Path.GetFullPath(Application.dataPath);

        internal static string AbsoluteAsset(string assetPath)
        {
            if (assetPath == null || !assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                throw new InvalidDataException("A streamed Editor source must be a regular file under Assets.");
            return StreamLocation.UnderDirectory(AssetsRoot, assetPath.Substring(7));
        }

        internal string SourcePath()
        {
            string path = AssetDatabase.GUIDToAssetPath(SourceGuid);
            if (string.IsNullOrEmpty(path))
                throw new FileNotFoundException("Missing source GUID. Restore the original .meta, or explicitly Rebind the source.");
            if (Type == "loose" && Path.GetFileName(path) != "lod-meta.json" ||
                Type == "zip" && !string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The bound source no longer has the expected filename.");
            _ = AbsoluteAsset(path);
            return path;
        }

        internal static GsplatStreamDescriptor Read(string assetPath)
        {
            string full = AbsoluteAsset(assetPath);
            LocalStreamSource.RejectReparsePoints(full);
            using var file = File.OpenRead(full);
            if (file.Length <= 0 || file.Length > Limit) throw new InvalidDataException("Descriptor must be 1–1 MiB.");
            using var read = new StreamReader(file, Utf8, false, 4096, leaveOpen: true);
            string json = read.ReadToEnd();
            if (file.Length > Limit) throw new InvalidDataException("Descriptor exceeded 1 MiB while reading.");
            if (json.Length > 0 && json[0] == '\ufeff') json = json.Substring(1);
            if (MiniJson.DeserializeBounded(json, 12, 65536) is not Dictionary<string, object> data ||
                !data.TryGetValue("schemaVersion", out var v) || v is not long version || (version != 1 && version != Schema) || data.Count != (version == 1 ? 5 : 6) ||
                !data.TryGetValue("sourceType", out var t) || t is not string type ||
                !data.TryGetValue("sourceGuid", out var g) || g is not string guid ||
                !data.TryGetValue("sourceCoordinates", out var c) || c is not long coords ||
                coords < int.MinValue || coords > int.MaxValue ||
                !data.TryGetValue("embed", out var e) || e is not bool embed)
                throw new FormatException("Invalid or unsupported streamed descriptor schema.");
            var result = new GsplatStreamDescriptor(type, guid, (SourceCoordinates)(int)coords, embed);
            if (version == Schema)
            {
                if (!data.TryGetValue("publication", out var value)) throw new FormatException("Missing descriptor publication.");
                if (value != null)
                {
                    if (value is not Dictionary<string, object> body || !body.TryGetValue("datasetId", out var key) || key is not string owner)
                        throw new FormatException("Missing publication owner.");
                    _ = BakedStreamIds.Hex(owner, 16);
                    var record = StreamPublishRecord.Decode(value, owner, true);
                    if (record.Phase != StreamPublishPhase.Published || record.Active == null)
                        throw new FormatException("Only committed publication pins belong in a descriptor.");
                    // Copying the descriptor gives the copy a new .meta GUID. Copied pins never
                    // authorize opening or cleaning the original owner's deployment.
                    if (owner == AssetDatabase.AssetPathToGUID(assetPath)) result.Publication = record;
                }
            }
            return result;
        }

        internal void Write(string path, bool existing = false)
        {
            // Rebind and Embed are authoring edits, not permission to discard a previous generation.
            WriteFile(path, existing ? Read(path).Publication : null, existing);
        }

        internal void WritePublication(string path, StreamPublishRecord value) => WriteFile(path, value, true);

        void WriteFile(string path, StreamPublishRecord value, bool existing)
        {
            string full = AbsoluteAsset(path);
            if (value != null && value.Dataset != AssetDatabase.AssetPathToGUID(path))
                throw new InvalidDataException("Cannot transfer a publication across descriptor GUIDs.");
            string publication = value?.Encode(true) ?? "null";
            string json = FormattableString.Invariant($"{{\n  \"schemaVersion\": {Schema},\n  \"sourceType\": \"{Type}\",\n  \"sourceGuid\": \"{SourceGuid}\",\n  \"sourceCoordinates\": {(int)Coordinates},\n  \"embed\": {(Embed ? "true" : "false")},\n  \"publication\": {publication}\n}}\n");
            if (Utf8.GetByteCount(json) > Limit) throw new InvalidDataException("Too many retained generations; clean verified older publications first.");
            if (existing)
            {
                LocalStreamSource.RejectReparsePoints(full);
                if (!File.Exists(full)) throw new FileNotFoundException("Descriptor moved during publication.", full);
                StreamPublishRecord.WriteAtomic(full, json);
            }
            else
            {
                LocalStreamSource.RejectReparsePoints(Path.GetDirectoryName(full));
                using var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(fs, Utf8);
                writer.Write(json);
            }
        }
    }
}
