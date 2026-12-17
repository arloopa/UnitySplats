// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    public class StreamCatalogTests
    {
        [Test]
        public void SummaryCountsEachLeafRangeAndDistinctShardsPerLevel()
        {
            const string path = "Packages/UnitySplats/Tests/Editor/Fixtures/playbot-lod-meta.json";
            var catalog = StreamCatalog.Parse(File.ReadAllText(path));
            var asset = ScriptableObject.CreateInstance<GsplatStreamAsset>();
            try
            {
                asset.SetCatalogSummary(catalog, "3dgs");
                Assert.That(asset.Levels.Length, Is.EqualTo(7));
                Assert.That(asset.LeafCount, Is.EqualTo(2));
                Assert.That(asset.Levels[0].Points, Is.EqualTo(500000));
                Assert.That(asset.Levels[0].Leaves, Is.EqualTo(2));
                Assert.That(asset.Levels[0].Shards, Is.EqualTo(1));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void ParsesRealPlayCanvasFixtureAndPreservesDfsLeafRanges()
        {
            string path = Path.GetFullPath("Packages/UnitySplats/Tests/Editor/Fixtures/playbot-lod-meta.json");
            StreamCatalog catalog = StreamCatalog.Parse(File.ReadAllText(path));

            Assert.That(catalog.Version, Is.EqualTo(1));
            Assert.That(catalog.LodLevels, Is.EqualTo(7));
            Assert.That(catalog.Filenames, Has.Length.EqualTo(7));
            Assert.That(catalog.Environment, Is.Null);
            Assert.That(catalog.Model, Is.Null);
            Assert.That(catalog.Root.Level, Is.EqualTo(-1));
            Assert.That(catalog.Root.LeafStart, Is.Zero);
            Assert.That(catalog.Root.LeafCount, Is.EqualTo(2));
            Assert.That(catalog.Leaves, Has.Count.EqualTo(2));
            Assert.That(catalog.Leaves[0].Lods[0].Offset, Is.Zero);
            Assert.That(catalog.Leaves[1].Lods[0].Offset, Is.EqualTo(248155));
            Assert.That(catalog.Root.Bounds.min.z, Is.EqualTo(-1.042389f).Within(1e-6f));
            Assert.That(catalog.Root.Bounds.max.z, Is.EqualTo(1.039343f).Within(1e-6f));

            StreamNode[] leaves = catalog.Nodes.Where(node => node.IsLeaf && node.Level == 0).ToArray();
            Assert.That(leaves, Has.Length.EqualTo(2));
            Assert.That(leaves[0].LeafStart, Is.Zero);
            Assert.That(leaves[1].LeafStart, Is.EqualTo(1));
            Assert.That(leaves[0].LodRange.FileIndex, Is.EqualTo(0));
            Assert.That(leaves[0].LodRange.Offset, Is.Zero);
            Assert.That(leaves[0].PointCount, Is.EqualTo(248155));
            Assert.That(leaves[1].LodRange.FileIndex, Is.EqualTo(0));
            Assert.That(leaves[1].LodRange.Offset, Is.EqualTo(248155));
            Assert.That(leaves[1].LodRange.EndExclusive, Is.EqualTo(500000));
            Assert.DoesNotThrow(() => catalog.ValidateFileSplatCount(0, 500000));
            Assert.Throws<FormatException>(() => catalog.ValidateFileSplatCount(0, 499999));
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.ValidateFileSplatCount(7, 1));
        }

        [Test]
        public void AggregatesContiguousChildRangesIntoDrawableParentLods()
        {
            const string json = "{\"lodLevels\":2,\"filenames\":[\"shard/meta.json\"],\"count\":6,\"counts\":[4,2],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[2,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{" +
                "\"0\":{\"file\":0,\"offset\":0,\"count\":2},\"1\":{\"file\":0,\"offset\":4,\"count\":1}}}," +
                "{\"bound\":{\"min\":[1,0,0],\"max\":[2,1,1]},\"lods\":{" +
                "\"0\":{\"file\":0,\"offset\":2,\"count\":2},\"1\":{\"file\":0,\"offset\":5,\"count\":1}}}]}}";
            StreamCatalog catalog = StreamCatalog.Parse(json);

            StreamNode coarse = catalog.Nodes[catalog.Root.Children.Single()];
            Assert.That(coarse.Level, Is.EqualTo(1));
            Assert.That(coarse.PointCount, Is.EqualTo(2));
            Assert.That(coarse.LodRange.Offset, Is.EqualTo(4));
            Assert.That(coarse.LodRange.EndExclusive, Is.EqualTo(6));
            Assert.That(coarse.LeafStart, Is.Zero);
            Assert.That(coarse.LeafCount, Is.EqualTo(2));

            StreamNode fine = catalog.Nodes[coarse.Children.Single()];
            Assert.That(fine.Level, Is.Zero);
            Assert.That(fine.PointCount, Is.EqualTo(4));
            Assert.That(fine.LodRange.Offset, Is.Zero);
            Assert.That(fine.LodRange.EndExclusive, Is.EqualTo(4));
            Assert.That(fine.ParentIndex, Is.EqualTo(coarse.Index));
            Assert.That(catalog.Nodes.Select(node => node.Index), Is.EqualTo(Enumerable.Range(0, catalog.Nodes.Count)));
        }

        [Test]
        public void AllowsLargeLeafRangesBecauseAggregationThresholdOnlyAppliesToBranches()
        {
            const string json = "{\"lodLevels\":1,\"filenames\":[\"large/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"count\":5000}}}}";
            StreamCatalog catalog = StreamCatalog.Parse(json);

            StreamNode leaf = catalog.Nodes[catalog.Root.Children.Single()];
            Assert.That(leaf.Level, Is.Zero);
            Assert.That(leaf.PointCount, Is.EqualTo(5000));
            Assert.That(leaf.LodRange.Count, Is.EqualTo(5000));
        }

        [Test]
        public void SplitsParentThatCannotAdoptNonContiguousFileRanges()
        {
            const string json = "{\"lodLevels\":1,\"filenames\":[\"a/meta.json\",\"b/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[2,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"count\":2}}}," +
                "{\"bound\":{\"min\":[1,0,0],\"max\":[2,1,1]},\"lods\":{\"0\":{\"file\":1,\"count\":3}}}]}}";
            StreamCatalog catalog = StreamCatalog.Parse(json);

            Assert.That(catalog.Root.Children, Has.Length.EqualTo(2));
            Assert.That(catalog.Root.Children.Select(index => catalog.Nodes[index].PointCount), Is.EqualTo(new[] { 2, 3 }));
            Assert.That(catalog.Root.Children.All(index => catalog.Nodes[index].Level == 0), Is.True);
        }

        [Test]
        public void DoesNotAggregateALevelThatCoversOnlyOneChild()
        {
            const string json = "{\"lodLevels\":2,\"filenames\":[\"fine/meta.json\",\"coarse/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[2,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{" +
                "\"0\":{\"file\":0,\"count\":2},\"1\":{\"file\":1,\"count\":1}}}," +
                "{\"bound\":{\"min\":[1,0,0],\"max\":[2,1,1]},\"lods\":{\"0\":{\"file\":0,\"offset\":2,\"count\":2}}}]}}";
            StreamCatalog catalog = StreamCatalog.Parse(json);

            var cut = catalog.Root.Children.Select(index => catalog.Nodes[index]).ToArray();
            Assert.That(cut.Select(node => node.Level), Is.EqualTo(new[] { 1, 0 }));
            Assert.That(cut.Select(node => node.LeafStart), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(cut.Select(node => node.LeafCount), Is.EqualTo(new[] { 1, 1 }));
            Assert.That(catalog.Nodes.Skip(1).All(node => node.LodRange.IsPresent), Is.True);
        }

        [TestCase("../escape/meta.json")]
        [TestCase("/absolute/meta.json")]
        [TestCase("https://example.test/meta.json")]
        [TestCase("a\\b\\meta.json")]
        [TestCase("a//meta.json")]
        public void RejectsUnsafeOrAmbiguousResourceReferences(string reference)
        {
            Assert.Throws<FormatException>(() => StreamCatalog.NormalizeReference(reference));
        }

        [TestCase("{\"version\":2,\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{}}")]
        [TestCase("{\"hierarchical\":true,\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{}}")]
        [TestCase("{\"lodLevels\":1,\"filenames\":[\"a/meta.json\",\"A/meta.json\"],\"tree\":{}}")]
        [TestCase("{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"offset\":2147483647,\"count\":1}}}}")]
        [TestCase("{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"count\":3}}},\"model\":\"2dgs\"}")]
        [TestCase("{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"counts\":[2],\"tree\":{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"count\":3}}}}")]
        public void RejectsUnsupportedOrMalformedCatalogs(string json)
        {
            Assert.Catch<Exception>(() => StreamCatalog.Parse(json));
        }

        [Test]
        public void RejectsOverlappingSourceIntervals()
        {
            const string json = "{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[2,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{\"0\":{\"file\":0,\"offset\":0,\"count\":3}}}," +
                "{\"bound\":{\"min\":[1,0,0],\"max\":[2,1,1]},\"lods\":{\"0\":{\"file\":0,\"offset\":2,\"count\":2}}}]}}";

            Assert.Throws<FormatException>(() => StreamCatalog.Parse(json));
        }

        [Test]
        public void RawDecodeLimitAppliesToEachFileEndNotTheSceneOrRangeLength()
        {
            const int limit = LocalStreamSource.MaxRgbaBytes / 4;
            string Manifest(int offset) => "{\"lodLevels\":2,\"filenames\":[\"fine/meta.json\",\"coarse/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"lods\":{" +
                "\"0\":{\"file\":0,\"offset\":" + offset + ",\"count\":1},\"1\":{\"file\":1,\"count\":" + limit + "}}}}";

            var catalog = RawStreamPageSource.ParseManifest(Manifest(limit - 1), SourceCoordinates.RUF);
            Assert.That(catalog.RequiredFilePoints(0), Is.EqualTo(limit));
            Assert.DoesNotThrow(() => RawStreamPageSource.ValidateShardCount(catalog, 0, limit));
            Assert.Throws<FormatException>(() => RawStreamPageSource.ValidateShardCount(catalog, 0, limit - 1));
            Assert.Throws<FormatException>(() => RawStreamPageSource.ValidateShardCount(catalog, 0, limit + 1));

            // Even an unprobed fine range must be representable before the coarse page map is built.
            var error = Assert.Throws<FormatException>(() =>
                RawStreamPageSource.ParseManifest(Manifest(limit), SourceCoordinates.RUF));
            Assert.That(error.Message, Does.Contain("fine/meta.json").And.Contain("RGBA decode limit"));
        }

        [Test]
        public void BadRawHeaderIsScopedToItsFileAndFailedOpenReportsTheFirstCause()
        {
            string folder = Path.Combine(Path.GetTempPath(), "GsplatRawProbe-" + Guid.NewGuid().ToString("N"));
            try
            {
                string path = LocalStreamSchedulingTests.WriteData(folder);
                string invalid = Path.Combine(folder, "coarseL", "meta.json");
                string oversized = File.ReadAllText(invalid).Replace("\"count\":1", "\"count\":" + int.MaxValue);
                File.WriteAllText(invalid, oversized);
                using (var source = new LocalRawPageSource(new LocalStreamSource(path), SourceCoordinates.RUF))
                {
                    var opened = source.OpenAsync(default).GetAwaiter().GetResult();
                    Assert.That(opened.InitialFailures.Count, Is.EqualTo(1));
                    Assert.That(opened.InitialFailures[StreamReadUnit.Raw(2)], Does.Contain("RGBA decode limit"));
                }

                foreach (string shard in new[] { "coarseR", "fineL", "fineR" })
                    File.WriteAllText(Path.Combine(folder, shard, "meta.json"), oversized);
                using var broken = new LocalRawPageSource(new LocalStreamSource(path), SourceCoordinates.RUF);
                var error = Assert.Throws<InvalidDataException>(() => broken.OpenAsync(default).GetAwaiter().GetResult());
                Assert.That(error.Message, Does.Contain("coarseL/meta.json").And.Contain("RGBA decode limit"));
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Test]
        public void RejectsBoundsThatOverflowOnlyWhenCombiningChildren()
        {
            const string json = "{\"lodLevels\":1,\"filenames\":[\"a/meta.json\"],\"tree\":{" +
                "\"bound\":{\"min\":[0,0,0],\"max\":[1,1,1]},\"children\":[" +
                "{\"bound\":{\"min\":[-3e38,0,0],\"max\":[0,1,1]},\"lods\":{\"0\":{\"file\":0,\"count\":1}}}," +
                "{\"bound\":{\"min\":[0,0,0],\"max\":[3e38,1,1]},\"lods\":{\"0\":{\"file\":0,\"offset\":1,\"count\":1}}}]}}";
            Assert.That(() => StreamCatalog.Parse(json), Throws.TypeOf<FormatException>().With.Message.Contains("finite Unity bounds"));
        }

        [Test]
        public void RejectsTooDeepJsonBeforeRecursiveParsing()
        {
            string nested = new string('[', 600) + "0" + new string(']', 600);
            Assert.That(() => StreamCatalog.Parse(nested), Throws.TypeOf<FormatException>().With.Message.Contains("nesting limit"));
        }
    }
}
