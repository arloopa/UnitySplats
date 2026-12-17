// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Editor;
using Gsplat.Formats;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;

namespace Gsplat.Tests
{
    [Category("SogP3")]
    public sealed class StreamP3FormatTests
    {
        const string Id = "000102030405060708090a0b0c0d0e0f";
        const string Gen = "101112131415161718191a1b1c1d1e1f";

        [Test]
        public void P3B_GoldenIndexBlocksAndBounds()
        {
            byte[] goldenHeader = Bytes("4753424c010000004000000001000000" + Id + Gen +
                "02000000380000000000000000000000");
            Span<byte> header = stackalloc byte[64];
            BakedStreamBlockCodec.WriteHeader(header, Id, Gen, 2, 120);
            Assert.That(header.ToArray(), Is.EqualTo(goldenHeader));

            byte[] page = Bytes("4753504701000000000000000000000001000000000000000000000000000000" +
                "0000803f00000040000040400102030405060708090a0b0c");
            var block = (byte[])goldenHeader.Concat(page).ToArray();
            block[48] = 0;
            byte[] catalogue = GoldenCatalog();
            var index = BakedStreamCatalogCodec.Read(catalogue, Id, Gen);
            Assert.That(BakedStreamCatalogCodec.Write(index), Is.EqualTo(catalogue));
            Assert.That(index.Find(new PageKey(0, 0)).Bytes, Is.EqualTo(56));
            Assert.That(index.Catalog.Leaves[0].Bounds.center.z, Is.EqualTo(3f));
            BakedStreamBlockCodec.Verify(block, index, 0);

            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(catalogue, Gen, Id));
            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(catalogue.AsSpan(0, catalogue.Length - 1), Id, Gen));
            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(catalogue.Concat(new byte[1]).ToArray(), Id, Gen));
            var invalid = (byte[])catalogue.Clone();
            invalid[159] = 1;
            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(invalid, Id, Gen));
            invalid = (byte[])catalogue.Clone();
            invalid[catalogue.Length - 8] = 63;
            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Read(invalid, Id, Gen));
            block[60] = 1;
            Assert.Throws<InvalidDataException>(() => BakedStreamBlockCodec.Verify(block, index, 0));
            Assert.That(SogStreamRawPagePacker.RequiredByteLength(4096, 0), Is.EqualTo(98336));
            Assert.That(SogStreamRawPagePacker.RequiredByteLength(1, 0), Is.EqualTo(56));
            CrossPageFixture();
        }

        static void CrossPageFixture()
        {
            var catalog = StreamCatalog.Parse("{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[-1,-1,-3],\"max\":[1,1,-2]},\"children\":[" +
                "{\"bound\":{\"min\":[-1,-1,-3],\"max\":[0,1,-2]},\"lods\":{\"0\":{\"file\":0,\"offset\":0,\"count\":4095}}}," +
                "{\"bound\":{\"min\":[0,-1,-3],\"max\":[1,1,-2]},\"lods\":{\"0\":{\"file\":0,\"offset\":4095,\"count\":2}}}]}}");
            var spans = StreamPageSpan.Split(new StreamCutMember(2, 0, 1, 1, 0, 4095, 2), 4096).ToArray();
            Assert.That(spans.Select(s => s.Start), Is.EqualTo(new[] { 4095, 0 }));
            var blocks = new BakedBlockRow[2];
            var pages = new BakedPageRow[2];
            var bytes = new byte[2][];
            using var sha = System.Security.Cryptography.SHA256.Create();
            for (int i = 0; i < bytes.Length; ++i)
            {
                var key = new PageKey(0, (uint)i);
                int valid = i == 0 ? 4096 : 1;
                int n = i == 0 ? 98336 : 56;
                byte[] data = bytes[i] = new byte[64 + n];
                BakedStreamBlockCodec.WriteHeader(data, Id, Gen, i, data.Length);
                SogStreamRawPagePacker.WritePageHeader(key, valid, 0, false, data.AsSpan(64));
                for (int j = 96; j < data.Length; ++j) data[j] = (byte)((i + 1) ^ j);
                pages[i] = new BakedPageRow(key, i, 64, n);
                blocks[i] = new BakedBlockRow(data.Length, i, 1, sha.ComputeHash(data));
            }
            var original = new BakedStreamIndex(Id, Gen, new byte[32], catalog,
                new StreamDrawProfile(0, false), new[] { 4097 }, blocks, pages);
            var frozen = BakedStreamCatalogCodec.Read(BakedStreamCatalogCodec.Write(original), Id, Gen);
            Assert.That(frozen.Find(spans[0].Key).Block, Is.EqualTo(0));
            Assert.That(frozen.Find(spans[1].Key).Block, Is.EqualTo(1));
            for (int i = 0; i < bytes.Length; ++i) BakedStreamBlockCodec.Verify(bytes[i], frozen, i);
            bytes[1][bytes[1].Length - 1] ^= 0x01;
            Assert.That(sha.ComputeHash(bytes[1]), Is.Not.EqualTo(frozen.Blocks[1].Sha));
            Assert.That(sha.ComputeHash(bytes[0]), Is.EqualTo(frozen.Blocks[0].Sha),
                "Damage in one block does not alter the healthy block of the very same file.");
        }

        static string ReverseLeaves(int firstOffset) =>
            "{\"lodLevels\":1,\"filenames\":[\"fineL/meta.json\"],\"tree\":{" +
            "\"bound\":{\"min\":[-1,-1,-3],\"max\":[1,1,-1]},\"children\":[" +
            "{\"bound\":{\"min\":[-1,-1,-3],\"max\":[0,1,-1]},\"lods\":{\"0\":{\"file\":0,\"offset\":" + firstOffset + ",\"count\":1}}}," +
            "{\"bound\":{\"min\":[0,-1,-3],\"max\":[1,1,-1]},\"lods\":{\"0\":{\"file\":0,\"offset\":0,\"count\":1}}}]}}";

        [UnityTest]
        public IEnumerator P3B_ReverseContiguousLeafOrderSurvivesBakeAndOpen()
        {
            string root = "Assets/GsplatReverse-" + Guid.NewGuid().ToString("N");
            string id = null;
            try
            {
                string raw = root + "/raw";
                string manifest = LocalStreamSchedulingTests.WriteData(GsplatStreamDescriptor.AbsoluteAsset(raw));
                File.WriteAllText(manifest, ReverseLeaves(1));
                using (var local = new LocalRawPageSource(new LocalStreamSource(manifest), SourceCoordinates.RUF))
                {
                    var opened = local.OpenAsync(default);
                    yield return Wait(opened);
                    Check(opened.Result.Catalog);
                }

                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var asset = GsplatStreamCreateMenu.Create(raw);
                id = asset.DatasetId;
                string path = AssetDatabase.GetAssetPath(asset);
                var d = GsplatStreamDescriptor.Read(path);
                new GsplatStreamDescriptor(d.Type, d.SourceGuid, SourceCoordinates.RUF, true).Write(path, true);
                yield return Wait(GsplatStreamPublisher.PublishAsync(id, default));
                asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                using var baked = new BakedStreamPageSource(asset.Pin, GsplatStreamPreviewService.NextUpdate);
                baked.BindBudget(new StreamBudget());
                var reopened = baked.OpenAsync(default);
                yield return Wait(reopened);
                Check(reopened.Result.Catalog);
            }
            finally
            {
                if (id != null) Cleanup(root, id);
                else AssetDatabase.DeleteAsset(root);
            }

            static void Check(StreamCatalog catalog)
            {
                var floor = PlayCanvasLodSelector.BuildFloor(catalog, 4096);
                Assert.That(floor.Members.Single().Count, Is.EqualTo(2));
                Assert.That(floor.IsFullyPublished(floor.Members), Is.True);
                Assert.That(catalog.Leaves.Select(l => l.Lods[0].Offset), Is.EqualTo(new[] { 1, 0 }));
            }
        }

        [Test]
        public void P3B_SamePageGapIsLegalButCannotBeHiddenInsideAnAggregate()
        {
            var catalog = StreamCatalog.Parse(ReverseLeaves(2));
            int bytes = SogStreamRawPagePacker.RequiredByteLength(3, 0);
            int head = BakedStreamBlockCodec.HeaderBytes;
            var block = new BakedBlockRow(head + bytes, 0, 1, new byte[32]);
            var page = new BakedPageRow(new PageKey(0, 0), 0, head, bytes);
            BakedStreamIndex Index(StreamCatalog c) => new(Id, Gen, new byte[32], c,
                new StreamDrawProfile(0, false), new[] { 3 }, new[] { block }, new[] { page });

            var frozen = BakedStreamCatalogCodec.Read(BakedStreamCatalogCodec.Write(Index(catalog)), Id, Gen);
            var floor = PlayCanvasLodSelector.BuildFloor(frozen.Catalog, 4096);
            Assert.That(floor.Members.Length, Is.EqualTo(2));
            Assert.That(floor.Cost.PageRefs.Count, Is.EqualTo(1));

            // Forge a single [0,3) node with the right endpoints but an unused middle point.
            var forged = StreamCatalog.Parse(ReverseLeaves(1));
            forged.Leaves[0].Lods[0] = new StreamLodRange(0, 2, 1);
            var node = forged.Nodes[forged.Root.Children.Single()];
            node.PointCount = 3;
            node.LodRange = new StreamLodRange(0, 0, 3);
            Assert.Throws<InvalidDataException>(() => BakedStreamCatalogCodec.Write(Index(forged)));
        }

        [UnityTest]
        public IEnumerator P3B_ReadAndCancelScopedToBlock()
        {
            string root = "Assets/GsplatP3Format-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(GsplatStreamDescriptor.AbsoluteAsset(root));
            StreamP3AssetEditorTests.WriteRaw(root + "/raw");
            string full = GsplatStreamDescriptor.AbsoluteAsset(root + "/raw");
            Directory.CreateDirectory(Path.Combine(full, "second"));
            foreach (var f in Directory.GetFiles(Path.Combine(full, "shard"))) File.Copy(f, Path.Combine(full, "second", Path.GetFileName(f)));
            string manifest = Path.Combine(full, "lod-meta.json");
            File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"shard/meta.json\"", "\"shard/meta.json\",\"second/meta.json\""));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var asset = GsplatStreamCreateMenu.Create(root + "/raw");
            string id = asset.DatasetId, path = AssetDatabase.GetAssetPath(asset);
            var d = GsplatStreamDescriptor.Read(path);
            new GsplatStreamDescriptor(d.Type, d.SourceGuid, d.Coordinates, true).Write(path, true);
            string generation = null;
            try
            {
                var publish = GsplatStreamPublisher.PublishAsync(id, default);
                yield return Wait(publish);
                generation = publish.Result;
                asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                var source = new BakedStreamPageSource(asset.Pin, GsplatStreamPreviewService.NextUpdate);
                source.BindBudget(new StreamBudget());
                using (source)
                {
                    var opened = source.OpenAsync(default);
                    yield return Wait(opened);
                    Assert.That(opened.Result.Catalog.Filenames.Length, Is.EqualTo(2));
                    var damaged = new PageKey(0, 0);
                    var healthy = new PageKey(1, 0);
                    var badUnit = source.ReadUnitFor(damaged);
                    var goodUnit = source.ReadUnitFor(healthy);
                    Assert.That(badUnit, Is.Not.EqualTo(goodUnit));
                    string output = StreamPublicationGate.DirectoryOf(StreamPublicationGate.PublishedRoot, id, generation);
                    string file = Path.Combine(output, BakedStreamIds.BlockName(badUnit.Index));
                    var bytes = File.ReadAllBytes(file);
                    bytes[bytes.Length - 1] ^= 1;
                    File.WriteAllBytes(file, bytes);
                    for (int attempt = 0; attempt < 2; ++attempt)
                    {
                        var failed = source.ReadBatchAsync(badUnit, new[] { damaged }, default);
                        yield return Complete(failed);
                        Assert.That(failed.Exception?.GetBaseException().Message, Does.Contain("SHA-256"));
                    }
                    source.BeginWave(goodUnit, true, source.WaveBytes(4096, 1));
                    var success = source.ReadBatchAsync(goodUnit, new[] { healthy }, default);
                    yield return Wait(success);
                    Assert.That(success.Result.Single().Key, Is.EqualTo(healthy));
                    foreach (var p in success.Result) p.Dispose();

                    long attempts = source.Transport.Attempts;
                    StreamInputTests.PauseAndResume(source, goodUnit);
                    source.BeginWave(goodUnit, false, source.WaveBytes(4096, 1));
                    var reuse = source.ReadBatchAsync(goodUnit, new[] { healthy }, default);
                    yield return Wait(reuse);
                    foreach (var p in reuse.Result) p.Dispose();
                    Assert.That(source.Transport.Attempts, Is.EqualTo(attempts));
                    Assert.That(source.Transport.LastPreparationThread, Is.Positive);
                    Assert.That(source.Transport.LastPreparationThread, Is.Not.EqualTo(System.Threading.Thread.CurrentThread.ManagedThreadId));
                    Assert.That(source.Transport.BlockChecks, Is.EqualTo(1));
                    Assert.That(source.Transport.Reuses, Is.EqualTo(1));

                    using var ct = new CancellationTokenSource();
                    var canceled = source.ReadBatchAsync(goodUnit, new[] { healthy }, ct.Token);
                    ct.Cancel();
                    source.AbortPendingOnMainThread();
                    yield return Complete(canceled);
                    if (canceled.Status == TaskStatus.RanToCompletion)
                        foreach (var p in canceled.Result) p.Dispose();
                    Assert.That(canceled.IsCanceled, Is.True);
                    Assert.That(StreamPublicationGate.Borrowed(id, generation), Is.True);
                }
                Assert.That(StreamPublicationGate.Borrowed(id, generation), Is.False);
            }
            finally { Cleanup(root, id); }
        }

        internal static IEnumerator Complete(Task task)
        {
            var end = DateTime.UtcNow.AddSeconds(30);
            while (!task.IsCompleted && DateTime.UtcNow < end) yield return null;
            Assert.That(task.IsCompleted, Is.True, "Unity editor source didn't terminate within 30 seconds.");
        }

        internal static IEnumerator Wait(Task task)
        {
            yield return Complete(task);
            task.GetAwaiter().GetResult();
        }

        internal static void Cleanup(string root, string id)
        {
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.DeleteAsset("Assets/StreamingAssets/UnitySplats/" + id);
            AssetDatabase.DeleteAsset(StreamPublishRecord.AssetPath(id));
            AssetDatabase.DeleteAsset(root);
        }

        static byte[] GoldenCatalog()
        {
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream);
            byte[] head = Bytes("4753434c01000000a000000001000000001000000100000001000000");
            w.Write(head);
            w.Write((byte)SourceCoordinates.RUB); w.Write(new byte[3]);
            w.Write(Bytes(Id + Gen)); w.Write(new byte[32]);
            foreach (int value in new[] { 1, 1, 2, 1, 1, 0, 0, 248 }) w.Write(value);
            w.Write(new byte[32]);
            int body = (int)stream.Position;
            w.Write(0);
            w.Write(6); w.Write(Bytes("6d2e6a736f6e")); w.Write(1);
            WriteBounds(); w.Write(0); w.Write(0); w.Write(1);
            w.Write(-1); w.Write(-1); w.Write(0); w.Write(1); w.Write(0); WriteBounds();
            w.Write(-1); w.Write(0); w.Write(0); w.Write(1); w.Write(1);
            w.Write(0); w.Write(0); w.Write(0); w.Write(1); w.Write(1); WriteBounds();
            w.Write(0); w.Write(0); w.Write(1); w.Write(0);
            w.Write(120); w.Write(120); w.Write(0); w.Write(0); w.Write(1); w.Write(new byte[32]);
            foreach (int v in new[] { 0, 0, 0, 64, 56 }) w.Write(v);
            int length = checked((int)stream.Length - body);
            stream.Position = 124; w.Write(length);
            return stream.ToArray();

            void WriteBounds()
            {
                foreach (float n in new[] { 1f, 2f, 3f, 4f, 5f, 6f }) w.Write(n);
            }
        }

        static byte[] Bytes(string hex) => Enumerable.Range(0, hex.Length / 2)
            .Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();
    }
}
