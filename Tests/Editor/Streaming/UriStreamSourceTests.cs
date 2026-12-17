// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.IO;
using System.Threading;
using Gsplat.Editor;
using Gsplat.Streaming;
using UnityEditor;
using UnityEngine.TestTools;
using NUnit.Framework;

namespace Gsplat.Tests
{
    public sealed class UriStreamSourceTests
    {
        // Lossless WebP: two independent RGBA samples, one with RGB greater than alpha. Rendering a browser
        // image could look identical after premultiplication, yet its bytes would no longer be usable attributes.
        const string Rgba2x1 = "UklGRioAAABXRUJQVlA4TB0AAAAvAQAAEA+gIG0Dxr+XdsftVUAfAn+g/7gJMqL/AQA=";

        [Test]
        public void WebSource_LiteralShardUrlsStayUnderSelectedManifest()
        {
            var manifest = StreamLocation.StreamingAssets("https://viewer.example/deploy/StreamingAssets/", "street/lod-meta.json");
            Assert.That(manifest.AbsoluteUri, Is.EqualTo("https://viewer.example/deploy/StreamingAssets/street/lod-meta.json"));
            var signed = new Uri(manifest.AbsoluteUri + "?manifest_token=demo");
            var resolved = UriStreamSource.ResolveResource(signed, "left side/一级/meta.json");
            Assert.That(resolved.AbsoluteUri, Is.EqualTo("https://viewer.example/deploy/StreamingAssets/street/left%20side/%E4%B8%80%E7%BA%A7/meta.json"));
            Assert.That(resolved.Query, Is.Empty, "Manifest-only credentials must not leak to shard requests.");
            foreach (string escape in new[] { "../meta.json", "/meta.json", "https://other.example/x", "p/%2e%2e/x", "p/x?token", @"p\x" })
                Assert.Throws<FormatException>(() => UriStreamSource.ResolveResource(manifest, escape), escape);
            foreach (string entry in new[] { "file:///tmp/lod-meta.json", "https://a:p@x/lod-meta.json", "https://x/sub/meta.json", "https://x/lod-meta.json#other" })
                Assert.Throws<ArgumentException>(() => StreamLocation.ExplicitUrl(entry), entry);
        }

        [Test]
        public void WebSource_RejectsOversizeChunkBeforeCopyEvenWithNoContentLength()
        {
            using var response = new UriStreamSource.Payload(5);
            Assert.That(response.Append(new byte[] { 0xef, 0xbb }, 2), Is.True);
            Assert.That(response.Append(new byte[] { 0xbf, (byte)'o', (byte)'k' }, 3), Is.True);
            Assert.That(response.DecodeUtf8(), Is.EqualTo("ok"));
            Assert.That(response.Append(new byte[] { 9 }, 1), Is.False);
            Assert.That(response.Length, Is.EqualTo(5));
            Assert.That(response.Exceeded, Is.True);

            using var declared = new UriStreamSource.Payload(5);
            declared.Announce(ulong.MaxValue);
            Assert.That(declared.Append(new byte[] { 4 }, 1), Is.False);
            Assert.That(declared.Length, Is.Zero);
        }

        [Test]
        public void WebSource_IncrementalWebpKeepsRawRgbaAndTransfersOnlyOnce()
        {
            var src = Convert.FromBase64String(Rgba2x1);
            using var payload = new UriStreamSource.Payload(src.Length);
            Assert.That(payload.Append(src, src.Length), Is.True);
            using var decoder = new UriStreamSource.IncrementalRgba(payload);
            Assert.Throws<InvalidOperationException>(() => decoder.TakeImage());
            Assert.That(decoder.Advance(), Is.True);
            using var image = decoder.TakeImage();
            Assert.That(image.Width, Is.EqualTo(2));
            Assert.That(image.Height, Is.EqualTo(1));
            var expected = new byte[] { 202, 93, 17, 63, 42, 177, 240, 255 };
            for (int i = 0; i < expected.Length; ++i)
                Assert.That(image.Bytes[i], Is.EqualTo(expected[i]), $"channel byte {i}");
            Assert.Throws<InvalidOperationException>(() => decoder.TakeImage());
        }

        [Test]
        public void WebSource_TruncatedWebpCannotYieldPartialAttributes()
        {
            var bytes = Convert.FromBase64String(Rgba2x1);
            using var payload = new UriStreamSource.Payload(bytes.Length);
            Assert.That(payload.Append(bytes, bytes.Length / 2), Is.True);
            Assert.Throws<InvalidDataException>(() =>
            {
                using var decoder = new UriStreamSource.IncrementalRgba(payload);
                decoder.Advance();
            });
        }

        [TestCase(20, 16, 4, 16, true)]
        [TestCase(19, 16, 4, 12, false)] // Copy peak exceeds budget.
        [TestCase(20, 16, 4, 17, false)] // Decode peak exceeds budget.
        [TestCase(20, 16, 4, 4, false)]  // Original input fits.
        [TestCase(20, 16, 0, 16, false)]
        public void CompactOnlyWhenBothPeaksFit(long available, int capacity, int length, long output, bool expected)
        {
            Assert.That(UriStreamSource.CanCompact(available, capacity, length, output), Is.EqualTo(expected));
        }

        [UnityTest]
        public IEnumerator WebRaw_Sh0ReusesOnlyBasePlanes() => CompareWebRaw(0, false);

        [UnityTest]
        public IEnumerator WebRaw_Sh1MatchesLocalPackedPage() => CompareWebRaw(1, false);

        [UnityTest]
        public IEnumerator WebRaw_LegacySh3MatchesLocalPackedPage() => CompareWebRaw(3, true);

        [UnityTest]
        public IEnumerator WebRaw_V2Sh3MatchesLocalPackedPage() => CompareWebRaw(3, false);

        [UnityTest]
        public IEnumerator WebRaw_NoBandsProbesCentroidWithoutExpandingTheShard() => CompareWebRaw(2, false);

        [UnityTest]
        public IEnumerator WorkerRaw_Sh3AndResumedWaveMatchLocal() => CompareWebRaw(3, false, true);

        [UnityTest]
        public IEnumerator WorkerRaw_ShortTailMatchesLocal() => CompareWebRaw(0, false, true);

        [Test]
        public void AndroidBlockKeepsTheApkAndCatalogDirectory()
        {
            const string root = "jar:file:///data/app/example/base.apk!/assets/a%20b/";
            var catalog = new Uri(root + "catalog.bin");
            Assert.That(UriStreamSource.ResolveResource(catalog, "block_000001.bin").AbsoluteUri,
                Is.EqualTo(root + "block_000001.bin"));
            Assert.Throws<FormatException>(() => UriStreamSource.ResolveResource(catalog, "../escape"));
        }

        static IEnumerator CompareWebRaw(int degree, bool legacy, bool worker = false)
        {
            string root = "Assets/GsplatWebRaw-" + Guid.NewGuid().ToString("N");
            try
            {
                if (degree == 0)
                    LocalStreamSchedulingTests.WriteData(GsplatStreamDescriptor.AbsoluteAsset(root), wideFine: true);
                else
                    StreamP3HarmonicsTests.WriteRawWithHarmonics(root, degree, legacy);
                string path = Path.Combine(GsplatStreamDescriptor.AbsoluteAsset(root), "lod-meta.json");
                var key = new PageKey(0, 0);
                using var local = new LocalRawPageSource(new LocalStreamSource(path), SourceCoordinates.RUF);
                var localOpen = local.OpenAsync(default);
                yield return StreamP3FormatTests.Wait(localOpen);
                local.BeginWave(local.ReadUnitFor(key), true, local.WaveBytes(4096, 1));
                var localRead = local.ReadBatchAsync(local.ReadUnitFor(key), new[] { key }, default);
                yield return StreamP3FormatTests.Wait(localRead);
                using var localPage = localRead.Result[0];
                // A file URI exercises the Unity request/incremental decoder without relying on the network.
                // This verifies byte parity, not browser transport or device shader capability.
                using var web = new UriRawPageSource(new UriStreamSource(new Uri(path),
                    GsplatStreamPreviewService.NextUpdate), SourceCoordinates.RUF);
                if (worker)
                {
                    web.Transport.BindPreparation(new StreamPreparationBudget());
                    Assert.That(web.Transport.PrepareOnWorker, Is.True);
                    Assert.That(web.Transport.Preparation, Is.Null);
                }
                var webOpen = web.OpenAsync(default);
                yield return StreamP3FormatTests.Wait(webOpen);
                Assert.That(webOpen.Result.Profile.ShDegree, Is.EqualTo(degree));
                var unit = web.ReadUnitFor(key);
                long budget = web.WaveBytes(4096, 1);
                web.BeginWave(unit, true, budget);
                var webRead = web.ReadBatchAsync(web.ReadUnitFor(key), new[] { key }, default);
                yield return StreamP3FormatTests.Wait(webRead);
                using var webPage = webRead.Result[0];
                Assert.That(web.Transport.ReusableRaw(StreamCapacityPlanner.RawBufferLimit(budget)), Is.EqualTo(unit));
                Assert.That(web.Transport.ReusableRaw(0), Is.Null);
                CollectionAssert.AreEqual(localPage.Writable.ToArray(), webPage.Writable.ToArray());
                Assert.That(webPage.Sh1.IsCreated, Is.EqualTo(degree >= 1));
                Assert.That(webPage.Sh2.IsCreated, Is.EqualTo(degree >= 2));
                Assert.That(webPage.Sh3.IsCreated, Is.EqualTo(degree == 3));

                if (worker)
                {
                    Assert.That(web.Transport.LastPreparationThread, Is.Positive);
                    Assert.That(web.Transport.LastPreparationThread, Is.Not.EqualTo(Thread.CurrentThread.ManagedThreadId));
                }
                long attempts = web.Transport.Attempts;
                long localDecodes = local.Reader.Decodes;
                StreamInputTests.PauseAndResume(web, unit);
                StreamInputTests.PauseAndResume(local, unit);
                local.BeginWave(unit, false, budget);
                web.BeginWave(unit, false, budget);
                // The wide SH0 fixture ends with two valid points on a different physical page.
                var second = degree == 0 ? new PageKey(0, 1) : key;
                var reference = local.ReadBatchAsync(unit, new[] { second }, default);
                yield return StreamP3FormatTests.Wait(reference);
                using var expected = reference.Result[0];
                Assert.That(local.Reader.Decodes, Is.EqualTo(localDecodes));
                Assert.That(local.Reader.Reuses, Is.EqualTo(1));
                Assert.That(local.Active.Verified, Is.Null);
                var hit = web.ReadBatchAsync(unit, new[] { second }, default);
                yield return StreamP3FormatTests.Wait(hit);
                using var packed = hit.Result[0];
                CollectionAssert.AreEqual(expected.Writable.ToArray(), packed.Writable.ToArray());
                if (degree == 0) Assert.That(packed.Count, Is.EqualTo(2));
                Assert.That(web.Transport.Attempts, Is.EqualTo(attempts));
                int planes = degree == 0 ? 5 : 7;
                Assert.That(web.Transport.Decodes, Is.EqualTo(planes));

                Assert.That(web.Transport.ReusableRaw(long.MaxValue), Is.Null);
                // The final borrow must release even when no following BeginWave is issued.
                var again = web.ReadBatchAsync(unit, new[] { key }, default);
                yield return StreamP3FormatTests.Wait(again);
                using var fresh = again.Result[0];
                Assert.That(web.Transport.Decodes, Is.EqualTo(2 * planes));
                CollectionAssert.AreEqual(localPage.Writable.ToArray(), fresh.Writable.ToArray());

                if (degree != 0) yield break;
                // With no optional retention budget, a valid source must still complete in groups.
                web.BeginWave(unit, true, 0);
                var fallback = web.ReadBatchAsync(unit, new[] { key }, default);
                yield return StreamP3FormatTests.Wait(fallback);
                using var fallbackPage = fallback.Result[0];
                CollectionAssert.AreEqual(localPage.Writable.ToArray(), fallbackPage.Writable.ToArray());
                Assert.That(web.Transport.BudgetDrops, Is.EqualTo(1));
                Assert.That(web.Transport.RejectedPeak, Is.GreaterThan(web.Transport.RejectedLimit));
                Assert.That(web.Transport.ReusableRaw(long.MaxValue), Is.Null);

                web.BeginWave(unit, true, budget);
                var pending = web.ReadBatchAsync(unit, new[] { key }, default);
                yield return StreamP3FormatTests.Wait(pending);
                pending.Result[0].Dispose();
                web.BeginWave(unit, true, budget);
                var canceled = web.ReadBatchAsync(unit, new[] { key }, new CancellationToken(true));
                while (!canceled.IsCompleted) yield return null;
                Assert.That(canceled.IsCanceled, Is.True);
                long before = web.Transport.Attempts;
                web.BeginWave(unit, false, budget);
                var reopened = web.ReadBatchAsync(unit, new[] { key }, default);
                yield return StreamP3FormatTests.Wait(reopened);
                reopened.Result[0].Dispose();
                Assert.That(web.Transport.Attempts, Is.GreaterThan(before));
            }
            finally
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.DeleteAsset(root);
            }
        }

        [UnityTest]
        public IEnumerator WebSource_SequentialTransfersKeepIndependentNativePayloads()
        {
            string path = Path.GetTempFileName();
            try
            {
                var uri = new Uri(path);
                var source = new UriStreamSource(uri, GsplatStreamPreviewService.NextUpdate);
                var bytes = new byte[65537];
                bytes[0] = 12;
                bytes[65536] = 34;
                File.WriteAllBytes(path, bytes);
                var first = source.FetchAsync(uri, bytes.Length, default);
                yield return StreamP3FormatTests.Wait(first);
                using var held = first.Result;

                File.WriteAllBytes(path, new byte[] { 99 });
                var second = source.FetchAsync(uri, 1, default);
                yield return StreamP3FormatTests.Wait(second);
                using var small = second.Result;
                Assert.That(small.Length, Is.EqualTo(1));
                Assert.That(small.Bytes[0], Is.EqualTo(99));
                Assert.That(held.Length, Is.EqualTo(bytes.Length));
                Assert.That(held.Bytes[0], Is.EqualTo(12));
                Assert.That(held.Bytes[65536], Is.EqualTo(34));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void WebSource_PreCancelledCatalogDoesNotStartARequest()
        {
            // .invalid is deliberately unresolvable. This must finish synchronously as canceled, not rely on a
            // network error or wait for an Editor/Player frame. No test networking permission is required.
            var source = new UriStreamSource(StreamLocation.ExplicitUrl("https://example.invalid/lod-meta.json"), null);
            var operation = source.ReadCatalogAsync(new CancellationToken(true));
            Assert.That(operation.IsCanceled, Is.True);
        }
    }
}
