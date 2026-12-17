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
using UnityEngine.TestTools;

namespace Gsplat.Tests
{
    [Category("SogP3")]
    public sealed class StreamP3HarmonicsTests
    {
        // Lossless one-row palettes with 64 labels. Label 0 is black; label 1 alternates RGB
        // codebook indices (1,2,3), (3,1,2), (2,3,1). A loader ignoring labels cannot pass.
        static readonly string[] s_palettes =
        {
            null,
            "UklGRjQAAABXRUJQVlA4TCgAAAAvvwAAAB8gECDw36xjAggmaar9//KY/wA7vgtCAkJ3yv9pFkT0P5MZ",
            "UklGRjYAAABXRUJQVlA4TCkAAAAv/wEAAB8gECDw36xjAggmaar9//KY/wA7vgtk0jYxXMXTtD+i/0lzDQA=",
            "UklGRjoAAABXRUJQVlA4TC4AAAAvvwMAAB8gECDw36xjAggmaar9//KY/wA7vgtkAhb7lVJIPWWE8kb0PwGvETcB"
        };
        // The v1 range is [-1,1], not a codebook. Bytes 255, 0 and 192 quantize
        // to the same signed coefficients as the v2 fixture across all three packed bands.
        static readonly string[] s_legacyPalettes =
        {
            null,
            "UklGRjgAAABXRUJQVlA4TCwAAAAvvwAAAB8gECAosy5TIJBktvpoAgGC/yln5j/ArWWBkICQ/J9knwUR/c9kBg==",
            "UklGRjoAAABXRUJQVlA4TC4AAAAv/wEAAB8gECAosy5TIJBktvpoAgGC/yln5j/ArWUBYbZR/YEmc0z3j+h/slwD",
            "UklGRj4AAABXRUJQVlA4TDEAAAAvvwMAAB8gECAosy5TIJBktvpoAgGC/yln5j/ArWUBmYDFLm3Vc+shlDei/wk0nrgJAA=="
        };
        const string LabelOne = "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQGf0PRET/Aw==";
        const string Band1 = "bf2008f40b06413f";
        const string Band2 = "7f8140407f8181407f7f8140407f8100";
        const string Band3 = "21f47d21047d61087d5f08415f18421f";

        [UnityTest]
        public IEnumerator Sh1PublicationRetainsItsBand() => RoundTrip(1);

        [UnityTest]
        public IEnumerator Sh2PublicationRetainsBothBands() => RoundTrip(2);

        [UnityTest]
        public IEnumerator Sh3PublicationRetainsAllThreeBands() => RoundTrip(3);

        [UnityTest]
        public IEnumerator LegacySh0PublicationRequiresNoPalette() => RoundTrip(0, true);

        [UnityTest]
        public IEnumerator LegacySh1PublicationRetainsItsBand() => RoundTrip(1, true);

        [UnityTest]
        public IEnumerator LegacySh2PublicationRetainsBothBands() => RoundTrip(2, true);

        [UnityTest]
        public IEnumerator LegacySh3PublicationRetainsAllThreeBands() => RoundTrip(3, true);

        static IEnumerator RoundTrip(int degree, bool legacy = false)
        {
            string root = "Assets/GsplatP3Harmonics-" + Guid.NewGuid().ToString("N");
            string id = null;
            try
            {
                string raw = root + "/raw";
                WriteRawWithHarmonics(raw, degree, legacy);
                string full = GsplatStreamDescriptor.AbsoluteAsset(raw);
                string shard = Path.Combine(full, "shard");
                string[] harmonicImages = degree == 0 ? Array.Empty<string>() : new[] { "palette.webp", "labels.webp" };

                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var asset = GsplatStreamCreateMenu.Create(raw);
                Assert.That(asset.ImportedShDegree, Is.EqualTo(degree));
                Assert.That(asset.Levels.Length, Is.EqualTo(1));
                Assert.That(asset.Levels[0].Points, Is.EqualTo(1));
                Assert.That(asset.Levels[0].Leaves, Is.EqualTo(asset.LeafCount));
                Assert.That(asset.Levels[0].Shards, Is.EqualTo(1));
                id = asset.DatasetId;
                string path = AssetDatabase.GetAssetPath(asset);
                Assert.That(asset.ImportError, Is.Null.Or.Empty);
                foreach (string name in harmonicImages)
                    Assert.That(asset.ImportDependencies, Does.Contain(raw + "/shard/" + name));
                var descriptor = GsplatStreamDescriptor.Read(path);
                // Identity axes keep the golden coefficients independent of the project's coordinate default.
                new GsplatStreamDescriptor(descriptor.Type, descriptor.SourceGuid, SourceCoordinates.RUF, true).Write(path, true);
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return StreamP3FormatTests.Wait(publish);

                asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                using var source = new BakedStreamPageSource(asset.Pin, GsplatStreamPreviewService.NextUpdate);
                var open = source.OpenAsync(default);
                yield return StreamP3FormatTests.Wait(open);
                Assert.That(open.Result.Profile.ShDegree, Is.EqualTo(degree));
                var key = new PageKey(0, 0);
                var read = source.ReadBatchAsync(source.ReadUnitFor(key), new[] { key }, default);
                yield return StreamP3FormatTests.Wait(read);
                using var page = read.Result.Single();
                string expected = (degree >= 1 ? Band1 : "") + (degree >= 2 ? Band2 : "") + (degree >= 3 ? Band3 : "");
                Assert.That(BakedStreamIds.Hex(page.Writable.Slice(56)), Is.EqualTo(expected));
                Assert.That(page.Core[0].x >> 24, Is.EqualTo(legacy ? 128 : 255), "v1 logit versus v2 byte opacity");
                int stride = degree switch { 0 => 24, 1 => 32, 2 => 48, _ => 64 };
                Assert.That(source.WaveBytes(4096, 2) - source.WaveBytes(4096, 1), Is.EqualTo(32 + stride * 4096));

                string stage = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, publish.Result);
                byte[] catalog = File.ReadAllBytes(Path.Combine(stage, "catalog.bin"));
                var index = BakedStreamCatalogCodec.Read(catalog, id, publish.Result);
                Assert.That(BakedStreamCatalogCodec.Write(index), Is.EqualTo(catalog));
                // Directory and block digests do not replace structural checks. Neither a downgraded
                // profile nor a same-size payload with a disagreeing GSPG header may be accepted.
                byte[] block = File.ReadAllBytes(Path.Combine(stage, BakedStreamIds.BlockName(0)));
                byte[] invalid = (byte[])catalog.Clone();
                invalid[29] = (byte)(degree == 0 ? 1 : 0);
                Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(invalid, id, publish.Result));
                block[index.Pages[0].Offset + 20] = invalid[29];
                Assert.Throws<InvalidDataException>(() => BakedStreamBlockCodec.Verify(block, index, 0));

                using var input = new LocalStreamSource(Path.Combine(full, "lod-meta.json"));
                var inventory = new StreamSourceInventory(input, SourceCoordinates.RUF, default);
                foreach (string name in harmonicImages)
                {
                    string image = Path.Combine(shard, name);
                    byte[] bytes = File.ReadAllBytes(image);
                    var changed = (byte[])bytes.Clone();
                    changed[changed.Length - 1] ^= 1;
                    File.WriteAllBytes(image, changed);
                    try { Assert.Throws<InvalidDataException>(() => inventory.Recheck(input, default)); }
                    finally { File.WriteAllBytes(image, bytes); }
                }
            }
            finally
            {
                if (id != null) StreamP3FormatTests.Cleanup(root, id);
                else AssetDatabase.DeleteAsset(root);
            }
        }

        internal static void WriteRawWithHarmonics(string assetDirectory, int degree, bool legacy)
        {
            StreamP3AssetEditorTests.WriteRaw(assetDirectory);
            string shard = Path.Combine(GsplatStreamDescriptor.AbsoluteAsset(assetDirectory), "shard");
            if (degree == 0 && !legacy) return;
            WriteSourceProfile(Path.Combine(shard, "meta.json"), degree, legacy);
            if (degree == 0) return;
            string palette = (legacy ? s_legacyPalettes : s_palettes)[degree];
            File.WriteAllBytes(Path.Combine(shard, "palette.webp"), Convert.FromBase64String(palette));
            File.WriteAllBytes(Path.Combine(shard, "labels.webp"), Convert.FromBase64String(LabelOne));
        }

        static void WriteSourceProfile(string meta, int degree, bool legacy)
        {
            if (legacy)
            {
                // Version was optional in v1; trapping this as malformed v2 would exclude genuine
                // old exports. Zero logit gives 50% opacity, not v2's direct byte opacity.
                string json = "{\"means\":{\"shape\":[1,3],\"mins\":[0,0,-1],\"maxs\":[0,0,-1]," +
                    "\"files\":[\"core.webp\",\"core.webp\"]},\"scales\":{\"mins\":[0,0,0],\"maxs\":[0,0,0]," +
                    "\"files\":[\"core.webp\"]},\"quats\":{\"files\":[\"quat.webp\"]}," +
                    "\"sh0\":{\"mins\":[0,0,0,0],\"maxs\":[0,0,0,0],\"files\":[\"core.webp\"]}";
                if (degree > 0)
                {
                    int coefficients = degree * (degree + 2);
                    json += ",\"shN\":{\"shape\":[64," + coefficients +
                        ",3],\"mins\":-1,\"maxs\":1,\"files\":[\"palette.webp\",\"labels.webp\"]}";
                }
                File.WriteAllText(meta, json + "}");
                return;
            }

            string book = "0,1,-1,0.5," + string.Join(",", Enumerable.Repeat("0", 252));
            string core = File.ReadAllText(meta);
            // Some v2 encoders omit bands. The SH2 case must resolve from the compressed palette
            // header and acquire the same frozen profile as an explicitly declared shard.
            string bands = degree == 2 ? "" : ",\"bands\":" + degree;
            File.WriteAllText(meta, core.Substring(0, core.Length - 1) + ",\"shN\":{\"count\":64" + bands +
                ",\"codebook\":[" + book + "],\"files\":[\"palette.webp\",\"labels.webp\"]}}");
        }
    }
}
