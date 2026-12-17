// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Gsplat.Formats;
using Gsplat.Streaming;
using UnityEditor;

namespace Gsplat.Editor
{
    internal enum StreamPublishPhase { Published, Writing, Verified, Moved }

    internal readonly struct StreamPublishedFile
    {
        internal readonly string Name, Sha;
        internal readonly long Length;
        internal StreamPublishedFile(string name, long length, string sha)
        { Name = name; Length = length; Sha = sha; }
    }

    internal sealed class StreamGenerationRecord
    {
        internal readonly string Generation, Fingerprint, CatalogPath, CatalogSha;
        internal readonly long CatalogLength;
        internal readonly int Envelope, Layout;
        internal readonly StreamPublishedFile[] Files;

        internal StreamGenerationRecord(string generation, string fingerprint, string catalogPath = null,
            long length = 0, string sha = null, int envelope = 0, int layout = 0, StreamPublishedFile[] files = null)
        {
            Generation = generation; Fingerprint = fingerprint; CatalogPath = catalogPath; CatalogLength = length;
            CatalogSha = sha; Envelope = envelope; Layout = layout; Files = files ?? Array.Empty<StreamPublishedFile>();
        }

        internal StreamPublishedPin Pin(string dataset, SourceCoordinates coordinates) =>
            new(dataset, Generation, CatalogPath, CatalogLength, CatalogSha, Envelope, Layout, coordinates);
    }

    internal sealed class StreamPublishRecord
    {
        internal const string LegacyRoot = "Assets/Generated/UnitySplats/PublishRecords";
        internal const int MaxBytes = 16 * 1024 * 1024;
        static readonly UTF8Encoding Utf8 = new(false, true);
        internal readonly string Dataset;
        internal readonly StreamPublishPhase Phase;
        internal readonly StreamGenerationRecord Active, Pending;
        internal readonly StreamGenerationRecord[] Retired;

        internal StreamPublishRecord(string id, StreamPublishPhase phase, StreamGenerationRecord active,
            StreamGenerationRecord pending, StreamGenerationRecord[] retired = null)
        {
            Dataset = id; Phase = phase; Active = active; Pending = pending;
            Retired = retired ?? Array.Empty<StreamGenerationRecord>();
        }

        internal static string AssetPath(string dataset)
        {
            _ = BakedStreamIds.Hex(dataset, 16);
            return LegacyRoot + "/" + dataset + ".json";
        }

        internal static string JournalDirectory => Path.Combine(StreamPublicationGate.LocalRoot, "Transactions");

        internal static string JournalPath(string dataset)
        {
            _ = BakedStreamIds.Hex(dataset, 16);
            return Path.Combine(JournalDirectory, dataset + ".json");
        }

        internal static StreamPublishRecord Legacy(string id) => ReadFile(GsplatStreamDescriptor.AbsoluteAsset(AssetPath(id)), id);

        static StreamPublishRecord ReadFile(string path, string id, bool compact = false)
        {
            if (!File.Exists(path)) return null;
            LocalStreamSource.RejectReparsePoints(path);
            using var file = File.OpenRead(path);
            if (file.Length <= 0 || file.Length > MaxBytes) throw Bad("Invalid publish record byte count.");
            using var reader = new StreamReader(file, Utf8, false);
            return Decode(MiniJson.DeserializeBounded(reader.ReadToEnd(), 8, 1000000), id, compact);
        }

        internal static StreamPublishRecord Read(string id)
        {
            var path = AssetDatabase.GUIDToAssetPath(id);
            var committed = !string.IsNullOrEmpty(path) && path.EndsWith(".sogstream", StringComparison.OrdinalIgnoreCase)
                ? GsplatStreamDescriptor.Read(path).Publication : null;
            var legacy = Legacy(id);
            // A legacy sidecar stays authoritative until explicit migration verifies and retires it.
            // A descriptor/sidecar disagreement must never silently select one as the new owner.
            if (legacy != null)
            {
                if (committed != null && !legacy.SamePins(committed)) throw Bad("Legacy record disagrees with descriptor: " + path);
                return legacy;
            }
            var journal = ReadFile(JournalPath(id), id, true);
            if (journal == null) return committed;
            if (journal.Phase == StreamPublishPhase.Published) throw Bad("Unexpected committed Library journal.");
            // Interrupted immediately after the atomic descriptor switch: replay the same move
            // through Complete. Do not trust a journal from another Git checkout over its descriptor.
            if (committed?.Active?.Generation == journal.Pending?.Generation)
            {
                var expected = journal.AfterActivation();
                if (!expected.SamePins(committed)) throw Bad("Committed descriptor does not match the pending journal.");
            }
            else if (!(new StreamPublishRecord(id, StreamPublishPhase.Published, journal.Active, null, journal.Retired)).SamePins(committed))
                throw Bad("Pending journal no longer matches this descriptor. Inspect the local transaction before recovery.");
            return journal;
        }

        internal StreamPublishRecord AfterActivation()
        {
            var retired = new List<StreamGenerationRecord>(Retired);
            if (Active != null) retired.Add(Active);
            return new StreamPublishRecord(Dataset, StreamPublishPhase.Published, Pending, null, retired.ToArray());
        }

        internal bool SamePins(StreamPublishRecord other)
        {
            if (other == null) return Phase == StreamPublishPhase.Published && Active == null && Retired.Length == 0;
            return Encode(true) == other.Encode(true);
        }

        internal static StreamPublishRecord Decode(object value, string id, bool compact)
        {
            var body = Parse(value, 6);
            if (Number(body, "schemaVersion") != 1 || String(body, "datasetId") != id ||
                !Enum.TryParse(String(body, "phase"), out StreamPublishPhase phase) || phase.ToString() != String(body, "phase"))
                throw Bad("Invalid publish record schema, owner, or phase.");
            var active = Generation(Required(body, "active"), id, false, compact);
            var pending = Generation(Required(body, "pending"), id, phase == StreamPublishPhase.Writing, compact);
            var list = Required(body, "retired") as List<object> ?? throw Bad("Invalid retired list.");
            var retired = new StreamGenerationRecord[list.Count];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (active != null) seen.Add(active.Generation);
            if (pending != null && !seen.Add(pending.Generation)) throw Bad("Publish record repeats a generation.");
            if (phase == StreamPublishPhase.Published ? pending != null : pending == null)
                throw Bad("Inconsistent publish transaction phase.");
            for (int i = 0; i < retired.Length; ++i)
            {
                var g = Generation(list[i], id, false, compact) ?? throw Bad("An owned retired record cannot be null.");
                if (!seen.Add(g.Generation)) throw Bad("Publish record repeats a generation.");
                retired[i] = g;
            }
            return new StreamPublishRecord(id, phase, active, pending, retired);
        }

        internal void Save()
        {
            if (Legacy(Dataset) != null) throw Bad("Migrate the legacy publish record before editing.");
            if (Phase != StreamPublishPhase.Published)
            {
                WriteAtomic(JournalPath(Dataset), Encode(true));
                return;
            }
            string owner = AssetDatabase.GUIDToAssetPath(Dataset);
            if (string.IsNullOrEmpty(owner)) throw Bad("Cannot write publication without its owning descriptor.");
            GsplatStreamDescriptor.Read(owner).WritePublication(owner, Active == null && Retired.Length == 0 ? null : this);
            ClearJournal(Dataset);
        }

        internal static void ClearJournal(string id)
        {
            string path = JournalPath(id);
            if (File.Exists(path)) { LocalStreamSource.RejectReparsePoints(path); File.Delete(path); }
        }

        internal string Encode(bool compact)
        {
            var text = new StringBuilder();
            text.Append("{\"schemaVersion\":1,\"datasetId\":").Append(Q(Dataset)).Append(",\"phase\":").Append(Q(Phase.ToString()));
            text.Append(",\"active\":"); Write(Active);
            text.Append(",\"pending\":"); Write(Pending);
            text.Append(",\"retired\":[");
            for (int i = 0; i < Retired.Length; ++i) { if (i > 0) text.Append(','); Write(Retired[i]); }
            text.Append("]}");
            return text.ToString();

            void Write(StreamGenerationRecord g)
            {
                if (g == null) { text.Append("null"); return; }
                text.Append("{\"generation\":").Append(Q(g.Generation)).Append(",\"fingerprintSha256\":").Append(Q(g.Fingerprint));
                if (g.CatalogPath != null)
                {
                    text.Append(",\"catalogPath\":").Append(Q(g.CatalogPath)).Append(",\"catalogLength\":").Append(N(g.CatalogLength));
                    text.Append(",\"catalogSha256\":").Append(Q(g.CatalogSha)).Append(",\"envelopeVersion\":").Append(N(g.Envelope));
                    text.Append(",\"pageLayoutVersion\":").Append(N(g.Layout));
                    if (compact) { text.Append('}'); return; }
                    text.Append(",\"files\":[");
                    for (int i = 0; i < g.Files.Length; ++i)
                    {
                        if (i > 0) text.Append(',');
                        var f = g.Files[i];
                        text.Append("{\"fileName\":").Append(Q(f.Name)).Append(",\"byteLength\":").Append(N(f.Length));
                        text.Append(",\"sha256\":").Append(Q(f.Sha)).Append('}');
                    }
                    text.Append(']');
                }
                text.Append('}');
            }
        }

        internal static void WriteAtomic(string path, string json)
        {
            StreamPublicationGate.EnsureDirectories(Path.GetDirectoryName(path));
            if (File.Exists(path)) LocalStreamSource.RejectReparsePoints(path);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = Utf8.GetBytes(json);
            if (bytes.Length > MaxBytes) throw Bad("Publish inventory exceeds the V1 byte limit.");
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes); fs.Flush(true);
                }
                // Record replacement and payload transfer are separate operations. Never truncate a
                // journal in place: on shutdown Build must see either the old or the new durable state.
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }

        }

        static StreamGenerationRecord Generation(object value, string dataset, bool partial, bool compact)
        {
            if (value == null) return null;
            var o = Parse(value, partial ? 2 : compact ? 7 : 8);
            string gen = String(o, "generation"), fingerprint = String(o, "fingerprintSha256");
            _ = BakedStreamIds.Hex(gen, 16); _ = BakedStreamIds.Hex(fingerprint, 32);
            if (partial) return new StreamGenerationRecord(gen, fingerprint);
            string catalog = String(o, "catalogPath"), sha = String(o, "catalogSha256");
            long len = Number(o, "catalogLength");
            if (catalog != BakedStreamIds.CatalogPath(dataset, gen) || len < BakedStreamCatalogCodec.Head ||
                len > BakedStreamCatalogCodec.MaxBytes || Number(o, "envelopeVersion") != 1 || Number(o, "pageLayoutVersion") != 1)
                throw Bad("Invalid published catalog pin.");
            _ = BakedStreamIds.Hex(sha, 32);
            if (compact) return new StreamGenerationRecord(gen, fingerprint, catalog, len, sha, 1, 1);
            var list = Required(o, "files") as List<object> ?? throw Bad("Missing generation inventory.");
            if (list.Count < 2 || list.Count > 100001) throw Bad("Invalid generation file count.");
            var files = new StreamPublishedFile[list.Count];
            string previous = null;
            bool sawCatalog = false;
            for (int i = 0; i < files.Length; ++i)
            {
                var info = Parse(list[i], 3);
                string file = String(info, "fileName"), digest = String(info, "sha256");
                _ = BakedStreamIds.Hex(digest, 32);
                long bytes = Number(info, "byteLength");
                if (previous != null && string.CompareOrdinal(previous, file) >= 0 ||
                    file != Path.GetFileName(file) || file.IndexOfAny(new[]{'\\','/',':'}) >= 0)
                    throw Bad("Unordered or unsafe generation file name.");
                if (file == "catalog.bin")
                {
                    if (sha != digest || len != bytes) throw Bad("Catalog inventory does not match the current pin.");
                    sawCatalog = true;
                }
                else if (!file.StartsWith("block_", StringComparison.Ordinal) || !file.EndsWith(".bin", StringComparison.Ordinal) ||
                    !int.TryParse(file.Substring(6, file.Length - 10), NumberStyles.None, CultureInfo.InvariantCulture, out int block) ||
                    file != BakedStreamIds.BlockName(block) || bytes <= 64 || bytes > BakedStreamBlockCodec.MaxBytes)
                    throw Bad("Unexpected generation inventory entry.");
                files[i] = new StreamPublishedFile(file, bytes, digest);
                previous = file;
            }
            if (!sawCatalog) throw Bad("Missing catalog inventory row.");
            return new StreamGenerationRecord(gen, fingerprint, catalog, len, sha, 1, 1, files);
        }

        static Dictionary<string, object> Parse(object value, int fields) =>
            value is Dictionary<string, object> data && data.Count == fields ? data : throw Bad("Unexpected publish record fields.");
        static object Required(Dictionary<string, object> o, string key) =>
            o.TryGetValue(key, out object v) ? v : throw Bad("Missing publish record " + key);
        static long Number(Dictionary<string, object> o, string key) =>
            Required(o, key) is long n ? n : throw Bad("Expected integer " + key);
        static string String(Dictionary<string, object> o, string key) =>
            Required(o, key) is string s ? s : throw Bad("Expected string " + key);
        static string Q(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        static string N(long n) => n.ToString(CultureInfo.InvariantCulture);
        static InvalidDataException Bad(string message) => new(message);
    }
}
