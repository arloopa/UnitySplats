// SPDX-License-Identifier: MIT

using System;
using Gsplat.Streaming;
using NUnit.Framework;
using UnityEngine;

namespace Gsplat.Tests
{
    public class SogStreamPageCodecTests
    {
        [Test]
        public void HeaderCodec_WritesExplicitLittleEndianGoldenBytes()
        {
            var header = new SogStreamPageHeader(1, 0x01020304, 0x11223344, 2, 3, true);
            var actual = new byte[SogStreamPageHeaderCodec.HeaderSize];

            SogStreamPageHeaderCodec.Write(header, actual);

            CollectionAssert.AreEqual(new byte[]
            {
                0x47, 0x53, 0x50, 0x47,
                0x01, 0x00, 0x00, 0x00,
                0x04, 0x03, 0x02, 0x01,
                0x44, 0x33, 0x22, 0x11,
                0x02, 0x00, 0x00, 0x00,
                0x03, 0x01,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0
            }, actual);
            Assert.That(SogStreamPageHeaderCodec.TryRead(actual, out SogStreamPageHeader decoded), Is.True);
            Assert.That(decoded.FileIndex, Is.EqualTo(header.FileIndex));
            Assert.That(decoded.PageInFile, Is.EqualTo(header.PageInFile));
            Assert.That(decoded.ValidCount, Is.EqualTo(header.ValidCount));
            Assert.That(decoded.ShDegree, Is.EqualTo(3));
            Assert.That(decoded.Antialiased, Is.True);
        }

        [TestCase(22)]
        [TestCase(31)]
        public void HeaderCodec_RejectsShortHeaders(int length)
        {
            Assert.That(SogStreamPageHeaderCodec.TryRead(new byte[length], out _), Is.False);
        }

        [Test]
        public void HeaderCodec_RejectsReservedBytesAndUnsupportedFields()
        {
            byte[] bytes = new byte[SogStreamPageHeaderCodec.HeaderSize];
            SogStreamPageHeaderCodec.Write(new SogStreamPageHeader(1, 1, 2, 3, 1, false), bytes);
            bytes[22] = 1;
            Assert.That(SogStreamPageHeaderCodec.TryRead(bytes, out _), Is.False);

            bytes[22] = 0;
            bytes[20] = 4;
            Assert.That(SogStreamPageHeaderCodec.TryRead(bytes, out _), Is.False);

            bytes[20] = 1;
            bytes[21] = 2;
            Assert.That(SogStreamPageHeaderCodec.TryRead(bytes, out _), Is.False);
        }

        [TestCase(1, 0, 56)]
        [TestCase(1, 1, 64)]
        [TestCase(1, 2, 80)]
        [TestCase(1, 3, 96)]
        [TestCase(4096, 0, 98336)]
        public void RequiredByteLength_UsesDocumentedLayout(int count, byte degree, int expected)
        {
            Assert.That(SogStreamRawPagePacker.RequiredByteLength(count, degree), Is.EqualTo(expected));
        }

        [Test]
        public void RequiredByteLength_RejectsOverflowAndInvalidValues()
        {
            Assert.Throws<OverflowException>(() => SogStreamRawPagePacker.RequiredByteLength(int.MaxValue, 3));
            Assert.Throws<ArgumentOutOfRangeException>(() => SogStreamRawPagePacker.RequiredByteLength(0, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => SogStreamRawPagePacker.RequiredByteLength(1, 4));
        }

        [Test]
        public void ScaleQuantization_UsesLogDomainBoundariesAndEvenRounding()
        {
            Assert.That(SogStreamQuantization.EncodeSogLogScale(-30.0001f), Is.EqualTo(0));
            Assert.That(SogStreamQuantization.EncodeSogLogScale(-30f), Is.EqualTo(1));
            Assert.That(SogStreamQuantization.EncodeSogLogScale(-12f), Is.EqualTo(1));
            Assert.That(SogStreamQuantization.EncodeSogLogScale(9f), Is.EqualTo(255));
            Assert.That(SogStreamQuantization.EncodeSogLogScale(100f), Is.EqualTo(255));
            float tieAtOnePointFive = -12f + (0.5f * 21f / 254f);
            Assert.That(SogStreamQuantization.EncodeSogLogScale(tieAtOnePointFive), Is.EqualTo(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => SogStreamQuantization.EncodeSogLogScale(float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => SogStreamQuantization.EncodeSogLogScale(float.PositiveInfinity));
        }

        [Test]
        public void ShardHeader_ParsesBoundedV2FieldsAndManifestModelPrecedence()
        {
            string json = MakeShardJson("antialiased", 7);
            SogStreamShardHeader header = SogStreamShardHeader.Parse(json, "antialiased");

            Assert.That(SogStreamShardHeader.Parse(json, "3dgs").Antialiased, Is.False);
            Assert.That(SogStreamShardHeader.Parse(json, null).Antialiased, Is.True);
            Assert.That(header.Count, Is.EqualTo(7));
            Assert.That(header.ShDegree, Is.EqualTo(0));
            Assert.That(header.Antialiased, Is.True);
            Assert.That(header.MeansMin, Is.EqualTo(new Vector3(0, 1, 2)));
            Assert.That(header.MeansMax, Is.EqualTo(new Vector3(3, 4, 5)));
            Assert.That(header.ExpectedPagePointCount(0, 4), Is.EqualTo(4));
            Assert.That(header.ExpectedPagePointCount(1, 4), Is.EqualTo(3));
            Assert.Throws<FormatException>(() => header.ExpectedPagePointCount(2, 4));
            CollectionAssert.AreEqual(new[] { "lo.webp", "hi.webp" }, header.MeansFiles);
            Assert.That(header.ScalesFile, Is.EqualTo("scales.webp"));
            Assert.That(header.QuatsFile, Is.EqualTo("quats.webp"));
            Assert.That(header.Sh0File, Is.EqualTo("sh0.webp"));
            Assert.That(SogStreamShardHeader.ShDegreeFromCentroidWidth(0), Is.EqualTo(0));
        }

        [Test]
        public void ShardHeader_RejectsUnsupportedVersionModelAndExcessiveNesting()
        {
            Assert.Throws<NotSupportedException>(() => SogStreamShardHeader.Parse(MakeShardJson("3dgs", 1, 3), null));
            Assert.Throws<NotSupportedException>(() => SogStreamShardHeader.Parse(MakeShardJson("2dgs", 1), null));
            Assert.Throws<NotSupportedException>(() => SogStreamShardHeader.Parse(MakeShardJson("2dgs", 1), "3dgs"));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse(new string('[', 33) + new string(']', 33), null));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse("x" + new string(' ', 1_048_576), null));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.ShDegreeFromCentroidWidth(191));
        }

        [Test]
        public void RawV2CenterStage_DecodesImagePairToUnityFloatCenters()
        {
            byte[] lowPixels = { 0, 0, 0, 255 };
            byte[] highPixels = { 0, 0, 0, 255 };
            var low = new SogStreamRgbaImage(lowPixels, 1, 1, false);
            var high = new SogStreamRgbaImage(highPixels, 1, 1, true);
            var key = new PageKey(5, 0);
            byte[] page = new byte[SogStreamRawPagePacker.RequiredByteLength(1, 0)];
            SogStreamRawPagePacker.WritePageHeader(key, 1, 0, false, page);

            SogStreamRawPagePacker.PackSogCenters(low, high,
                new Vector3(Mathf.Log(2), Mathf.Log(3), Mathf.Log(4)),
                new Vector3(Mathf.Log(2), Mathf.Log(3), Mathf.Log(4)),
                SourceCoordinates.RUB, key, 1, 1, page);

            Assert.That(ReadSingle(page, 32), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(ReadSingle(page, 36), Is.EqualTo(2f).Within(1e-5f));
            Assert.That(ReadSingle(page, 40), Is.EqualTo(-3f).Within(1e-5f));
        }

        [TestCase(255)]
        [TestCase(256)]
        [TestCase(4096)]
        public void RawV2CoreMatchesScalarBytesAcrossLookupBoundary(int count)
        {
            var attributes = new byte[count * 4];
            var rotations = new byte[count * 4];
            var scales = new float[256];
            var colors = new float[256];
            for (int i = 0; i < 256; ++i)
            {
                scales[i] = i / 4f - 32f;
                colors[i] = (i - 128) / 32f;
            }
            for (int i = 0; i < count; ++i)
            {
                attributes[i * 4] = (byte)(i & 255);
                attributes[i * 4 + 1] = (byte)(255 - (i & 255));
                attributes[i * 4 + 2] = (byte)((i * 17) & 255);
                attributes[i * 4 + 3] = (byte)(i % 251);
                rotations[i * 4] = rotations[i * 4 + 1] = rotations[i * 4 + 2] = 128;
                rotations[i * 4 + 3] = 252;
            }
            var image = new SogStreamRgbaImage(attributes, count, 1, false);
            var rotation = new SogStreamRgbaImage(rotations, count, 1, false);
            var key = new PageKey(0, 0);
            var page = new byte[SogStreamRawPagePacker.RequiredByteLength(count, 0)];
            SogStreamRawPagePacker.WritePageHeader(key, count, 0, true, page);
            SogStreamRawPagePacker.PackSogCore(image, rotation, image, scales, colors,
                SourceCoordinates.RUF, key, count, count, page);

            for (int i = 0; i < count; ++i)
            {
                int offset = SogStreamPageHeaderCodec.HeaderSize + count * 12 + i * SogStreamRawPagePacker.CoreStride;
                for (int channel = 0; channel < 3; ++channel)
                {
                    byte index = attributes[i * 4 + channel];
                    Assert.AreEqual(SogStreamQuantization.EncodeDcColor(colors[index]), page[offset + channel]);
                    Assert.AreEqual(SogStreamQuantization.EncodeSogLogScale(scales[index]), page[offset + 8 + channel]);
                }
                Assert.AreEqual(attributes[i * 4 + 3], page[offset + 3]);
            }
        }

        [Test]
        public void RawV2CoreStage_PreservesActivatedAlphaAndZeroesReservedBytes()
        {
            byte[] imagePixels = { 128, 128, 128, 252 };
            var image = new SogStreamRgbaImage(imagePixels, 1, 1, false);
            var codebook = new float[256];
            Array.Fill(codebook, -31f);
            var colorbook = new float[256];
            var key = new PageKey(0, 0);
            byte[] page = new byte[SogStreamRawPagePacker.RequiredByteLength(1, 0)];
            SogStreamRawPagePacker.WritePageHeader(key, 1, 0, true, page);

            SogStreamRawPagePacker.PackSogCore(image, image, image, codebook, colorbook,
                SourceCoordinates.RUB, key, 1, 1, page);

            int core = 44;
            Assert.That(page[core], Is.EqualTo(128));
            Assert.That(page[core + 1], Is.EqualTo(128));
            Assert.That(page[core + 2], Is.EqualTo(128));
            Assert.That(page[core + 3], Is.EqualTo(252));
            Assert.That(page[core + 7], Is.Zero);
            Assert.That(page[core + 8], Is.Zero);
            Assert.That(page[core + 9], Is.Zero);
            Assert.That(page[core + 10], Is.Zero);
            Assert.That(page[core + 11], Is.Zero);
        }

        [Test]
        public void RawV2ShStage_PacksBandOneFromCentroidPalette()
        {
            byte[] centroids = new byte[192 * 1 * 4];
            byte[] labels = { 0, 0, 0, 0 };
            var centroidImage = new SogStreamRgbaImage(centroids, 192, 1, false);
            var labelImage = new SogStreamRgbaImage(labels, 1, 1, false);
            var codebook = new float[256];
            var key = new PageKey(0, 0);
            byte[] page = new byte[SogStreamRawPagePacker.RequiredByteLength(1, 1)];
            SogStreamRawPagePacker.WritePageHeader(key, 1, 1, false, page);

            SogStreamRawPagePacker.PackSogSh(centroidImage, labelImage, codebook,
                SourceCoordinates.RUB, key, 1, 1, page);

            for (int i = 56; i < page.Length; i++)
                Assert.That(page[i], Is.Zero);
        }

        [TestCase(1, 192)]
        [TestCase(2, 512)]
        [TestCase(3, 960)]
        public void ShardHeader_ResolvesBandedAndLegacyPaletteMetadata(int degree, int width)
        {
            string codebook = "[" + string.Join(",", new int[256]) + "]";
            string common = MakeShardJson("antialiased", 4).TrimEnd('}');
            string json = common + "},\"shN\":{\"files\":[\"palette.webp\",\"labels.webp\"],\"codebook\":" + codebook;
            var header = SogStreamShardHeader.Parse(json + ",\"count\":65,\"bands\":" + degree + "}}", null);
            Assert.That(header.ShDegree, Is.EqualTo(degree));
            Assert.Throws<FormatException>(() => header.ResolvePalette(width, 1));
            Assert.Throws<FormatException>(() => header.ResolvePalette(width == 192 ? 960 : 192, 2));
            header.ResolvePalette(width, 2);
            Assert.That(header.PaletteCount, Is.EqualTo(65));
            var old = SogStreamShardHeader.Parse(json + "}}", null);
            Assert.That(old.ShDegree, Is.EqualTo(-1));
            old.ResolvePalette(width, 2);
            Assert.That(old.ShDegree, Is.EqualTo(degree));
            Assert.That(old.PaletteCount, Is.EqualTo(128));
            Assert.Throws<FormatException>(() => old.ResolvePalette(width, 1025));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse(json + ",\"bands\":4}}", null));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse(json + ",\"count\":65537}}", null));
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void ShPalette_DecodesNonzeroChannelsAcrossRowsAndRejectsTailPadding(int degree)
        {
            int basis = degree * (degree + 2);
            int width = basis * 64;
            // Entry 258 exercises the high label byte, a nonzero column, and an out-of-page source index.
            var rgba = new byte[width * 5 * 4];
            for (int k = 0; k < basis; ++k)
                for (int ch = 0; ch < 3; ++ch)
                    rgba[(width * 4 + basis * 2 + k) * 4 + ch] = (byte)(1 + k * 3 + ch);
            var labels = new byte[] { 0, 0, 0, 255, 2, 1, 0, 255 };
            var codebook = new float[256];
            for (int i = 0; i < codebook.Length; ++i) codebook[i] = i / 48f;
            var key = new PageKey(0, 1);
            var page = new byte[SogStreamRawPagePacker.RequiredByteLength(1, (byte)degree)];
            SogStreamRawPagePacker.WritePageHeader(key, 1, (byte)degree, false, page);
            var expected = (byte[])page.Clone();
            SogStreamRawPagePacker.PackSh(key, 1, 1, (uint index, Span<float> coefficients) =>
            {
                Assert.That(index, Is.EqualTo(1u));
                for (int k = 0; k < basis; ++k)
                {
                    int band = k < 3 ? 1 : k < 8 ? 2 : 3;
                    float sign = GsplatUtils.ShSign(SourceCoordinates.RUB, band, k - (band * band - 1));
                    for (int ch = 0; ch < 3; ++ch)
                        coefficients[k * 3 + ch] = sign * codebook[1 + k * 3 + ch];
                }
            }, expected);
            void Decode(int entries) => SogStreamRawPagePacker.PackSogSh(new SogStreamRgbaImage(rgba, width, 5, false),
                new SogStreamRgbaImage(labels, 2, 1, false), codebook, SourceCoordinates.RUB, key, 1, 1, page, entries);
            Decode(259);
            CollectionAssert.AreEqual(expected, page);
            Assert.Throws<FormatException>(() => Decode(258));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LegacyShard_UsesMeansShapePerChannelRangesLogitAndSharedShRange(bool explicitVersion)
        {
            string json = "{" + (explicitVersion ? "\"version\":1," : "") +
                "\"antialias\":true,\"means\":{\"shape\":[4,3],\"mins\":[0,0,0],\"maxs\":[1,1,1],\"files\":[\"low\",\"high\"]}," +
                "\"scales\":{\"mins\":[0,-3,-7],\"maxs\":[8,-1,-3],\"files\":[\"scale\"]},\"quats\":{\"files\":[\"rot\"]}," +
                "\"sh0\":{\"mins\":[-1,-2,-3,-4],\"maxs\":[1,2,3,4],\"files\":[\"dc\"]}," +
                "\"shN\":{\"mins\":[-1],\"maxs\":2,\"files\":[\"palette\",\"index\"]}}";
            var header = SogStreamShardHeader.Parse(json, null);
            Assert.That(header.Count, Is.EqualTo(4));
            Assert.That(header.Version, Is.EqualTo(1));
            Assert.That(header.Antialiased, Is.True);
            Assert.That(SogStreamShardHeader.Parse(json, "3dgs").Antialiased, Is.False, "Explicit catalog model wins.");
            Assert.That(header.ShDegree, Is.EqualTo(-1));
            header.ResolvePalette(960, 1);
            Assert.That(header.ShDegree, Is.EqualTo(3));
            Assert.That(header.ShCodebook[0], Is.EqualTo(-1));
            Assert.That(header.ShCodebook[170], Is.EqualTo(1).Within(1e-6f));
            Assert.That(header.ShCodebook[255], Is.EqualTo(2));

            var attributes = new SogStreamRgbaImage(new byte[] { 255, 128, 0, 255 }, 1, 1, false);
            var rotation = new SogStreamRgbaImage(new byte[] { 128, 128, 128, 252 }, 1, 1, false);
            var page = new byte[SogStreamRawPagePacker.RequiredByteLength(1, 3)];
            var key = new PageKey(0, 0);
            SogStreamRawPagePacker.WritePageHeader(key, 1, 3, true, page);
            SogStreamRawPagePacker.PackSogCore(attributes, rotation, attributes, header.ScaleCodebook,
                header.Sh0Codebook, SourceCoordinates.RUB, key, 1, 1, page, header.Legacy);
            Assert.That(page[44], Is.EqualTo(SogStreamQuantization.EncodeDcColor(1f)));
            Assert.That(page[45], Is.EqualTo(SogStreamQuantization.EncodeDcColor(Mathf.Lerp(-2f, 2f, 128 / 255f))));
            Assert.That(page[46], Is.EqualTo(SogStreamQuantization.EncodeDcColor(-3f)));
            Assert.That(page[47], Is.EqualTo(250), "V1 alpha is sigmoid(4), not the stored byte 255.");
            Assert.That(page[52], Is.EqualTo(SogStreamQuantization.EncodeSogLogScale(8f)));
            Assert.That(page[53], Is.EqualTo(SogStreamQuantization.EncodeSogLogScale(Mathf.Lerp(-3f, -1f, 128 / 255f))));
            Assert.That(page[54], Is.EqualTo(SogStreamQuantization.EncodeSogLogScale(-7f)));
            Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse(json.Replace("[4,3]", "[]"), null));
        }

        static float ReadSingle(byte[] bytes, int offset)
        {
            int bits = (int)SogStreamPageHeaderCodec.ReadUInt32(bytes, offset);
            return BitConverter.Int32BitsToSingle(bits);
        }

        [Test]
        public void HeaderCache_ReusesOnlyIdenticalMetadataAndKeepsPaletteResolutionLocal()
        {
            var cache = new RawStreamHeaderCache();
            SogStreamShardHeader Read(string text, string model = null, int file = 0)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                using var payload = new UriStreamSource.Payload(bytes.Length + 10);
                Assert.That(payload.Append(bytes, bytes.Length), Is.True);
                return cache.Read(file, model, payload.Bytes, payload.Length);
            }

            string json = MakeShardJson("3dgs", 4);
            string withSh = json.Substring(0, json.Length - 1) +
                ",\"shN\":{\"files\":[\"palette.webp\",\"labels.webp\"],\"codebook\":[" +
                string.Join(",", new int[256]) + "]}}";
            var first = Read(withSh);
            first.ResolvePalette(192, 1);
            var second = Read(withSh);
            Assert.That(second.ScaleCodebook, Is.SameAs(first.ScaleCodebook));
            Assert.That(second.ShDegree, Is.EqualTo(-1));
            Assert.That(second.PaletteCount, Is.Zero);
            second.ResolvePalette(512, 2);
            Assert.That(first.ShDegree, Is.EqualTo(1));
            Assert.That(first.PaletteCount, Is.EqualTo(64));

            Assert.That(Read(json).Count, Is.EqualTo(4));
            Assert.That(Read(MakeShardJson("3dgs", 7)).Count, Is.EqualTo(7));
            Assert.That(Read(json, "antialiased").Antialiased, Is.True);
            Assert.Throws<FormatException>(() => Read("!" + json.Substring(1)));
            var original = Read(json);
            for (int i = 1; i <= 4; ++i) Read(json, file: i);
            Assert.That(Read(json).ScaleCodebook, Is.Not.SameAs(original.ScaleCodebook));
            string large = json.PadRight(RawStreamHeaderCache.MaxEntryBytes + 1);
            Assert.That(Read(large).ScaleCodebook, Is.Not.SameAs(Read(large).ScaleCodebook));
        }

        [Test]
        public void Codebook_ParsePreservesExponentAndIndexedErrors()
        {
            string json = MakeShardJson("3dgs", 4);
            string ReplaceSecond(string value) => json.Replace("\"codebook\":[0,0,", "\"codebook\":[0," + value + ",");
            Assert.That(SogStreamShardHeader.Parse(ReplaceSecond("-2.5e-1"), null).ScaleCodebook[1], Is.EqualTo(-0.25f));
            var error = Assert.Throws<FormatException>(() => SogStreamShardHeader.Parse(ReplaceSecond("true"), null));
            Assert.That(error.Message, Does.Contain("scales.codebook[1]"));
        }

        static string MakeShardJson(string model, int count, int version = 2)
        {
            string[] values = new string[256];
            Array.Fill(values, "0");
            string codebook = "[" + string.Join(",", values) + "]";
            return "{\"version\":" + version + ",\"count\":" + count + ",\"model\":\"" + model + "\"," +
                   "\"means\":{\"mins\":[0,1,2],\"maxs\":[3,4,5],\"files\":[\"lo.webp\",\"hi.webp\"]}," +
                   "\"scales\":{\"files\":[\"scales.webp\"],\"codebook\":" + codebook + "}," +
                   "\"quats\":{\"files\":[\"quats.webp\"]}," +
                   "\"sh0\":{\"files\":[\"sh0.webp\"],\"codebook\":" + codebook + "}}";
        }
    }
}
