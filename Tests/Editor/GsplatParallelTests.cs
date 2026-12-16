// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Collections.Concurrent;
using System.Threading;
using Gsplat.Formats;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    /// <summary>
    /// Verifies that the chunked parallel helpers keep per-element work identical to the serial
    /// path (bit-exact results), cover every index exactly once, and surface the first failure
    /// unwrapped.
    /// </summary>
    public class GsplatParallelTests
    {
        static readonly int k_DefaultBulkStageBytes = PlayCanvasPlyReader.BulkStageBytes;

        [TearDown]
        public void RestoreOptions()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 0;
            PlayCanvasPlyReader.BulkStageBytes = k_DefaultBulkStageBytes;
            EditorUtility.ClearProgressBar();
        }

        static float Element(int i) => (float)Math.Sin(i * 0.001) * i - (i % 977) * 0.5f;

        [Test]
        public void ForRange_SerialAndParallel_ProduceIdenticalOutput()
        {
            const int count = 200_003;
            const int chunk = 4096;
            var serial = new float[count];
            var parallel = new float[count];

            GsplatDecodeOptions.UseParallelDecode = false;
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++) serial[i] = Element(i);
            }, null, null, chunk);

            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++) parallel[i] = Element(i);
            }, null, null, chunk);

            Assert.AreEqual(serial, parallel);
        }

        [Test]
        public void ForRange_CoversEveryIndexExactlyOnce()
        {
            const int count = 50_001;
            const int chunk = 1000;
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            var seen = new int[count];
            // No NUnit calls inside the parallel body: the assertion framework is not
            // thread-safe, and 50k cross-thread asserts are both slow and deadlock-prone.
            GsplatParallel.ForRange(count, (start, end) =>
            {
                for (int i = start; i < end; i++)
                    System.Threading.Interlocked.Increment(ref seen[i]);
            }, null, null, chunk);
            for (int i = 0; i < count; i++)
                Assert.AreEqual(1, seen[i], $"index {i} covered {seen[i]} times");
        }

        [Test]
        public void ForRange_RethrowsFirstExceptionUnwrapped()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            var ex = Assert.Throws<InvalidOperationException>(() =>
                GsplatParallel.ForRange(100_000, (start, end) =>
                {
                    if (start == 20_000) throw new InvalidOperationException("boom");
                }, null, null, 1000));
            Assert.AreEqual("boom", ex.Message);
        }

        [Test]
        public void ForRange_SerialModeStillCoversRange()
        {
            GsplatDecodeOptions.UseParallelDecode = false;
            int calls = 0;
            GsplatParallel.ForRange(10, (start, end) =>
            {
                calls++;
                Assert.Less(start, end);
            });
            Assert.Greater(calls, 0);
        }

        [Test]
        public void Invoke_RunsAllActions_RethrowsUnwrapped()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            int done = 0;
            GsplatParallel.Invoke(() => System.Threading.Interlocked.Increment(ref done),
                                   () => System.Threading.Interlocked.Increment(ref done));
            Assert.AreEqual(2, done);

            var ex = Assert.Throws<InvalidOperationException>(() =>
                GsplatParallel.Invoke(() => { }, () => throw new InvalidOperationException("bang")));
            Assert.AreEqual("bang", ex.Message);
        }

        [Test]
        public void ResolveWorkerCount_RespectsOptions()
        {
            GsplatDecodeOptions.UseParallelDecode = false;
            Assert.AreEqual(1, GsplatParallel.MaxWorkers);

            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 5;
            Assert.AreEqual(5, GsplatParallel.MaxWorkers);

            GsplatDecodeOptions.MaxDecodeWorkers = 0;
            Assert.That(GsplatParallel.MaxWorkers, Is.InRange(1, 16));
        }

        // ------------------------------------------------------------- progress thread contract

        [Test]
        public void ForRange_ReportsProgressOnlyOnCallingThread()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            int callingThread = Thread.CurrentThread.ManagedThreadId;
            var progressThreads = new ConcurrentBag<int>();
            float last = -1f;
            int bodyCalls = 0;

            // Slow chunks so the calling thread polls progress several times mid-loop.
            GsplatParallel.ForRange(200, (start, end) =>
            {
                Thread.Sleep(2);
                Interlocked.Increment(ref bodyCalls);
            }, (info, value) =>
            {
                progressThreads.Add(Thread.CurrentThread.ManagedThreadId);
                last = value;
            }, "test", 1);

            Assert.AreEqual(200, bodyCalls);
            Assert.That(progressThreads, Is.Not.Empty);
            Assert.That(progressThreads, Is.All.EqualTo(callingThread));
            Assert.AreEqual(1f, last);
        }

        [Test]
        public void ForRange_ProgressFailureStopsWorkersBeforeThrowing()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            int bodyCalls = 0;

            var ex = Assert.Throws<InvalidOperationException>(() =>
                GsplatParallel.ForRange(400, (start, end) =>
                {
                    Thread.Sleep(5);
                    Interlocked.Increment(ref bodyCalls);
                }, (info, value) => throw new InvalidOperationException("progress failed"), "test", 1));
            Assert.AreEqual("progress failed", ex.Message);

            // ForRange waited for its workers: nothing may still be running once it has thrown.
            int afterThrow = Volatile.Read(ref bodyCalls);
            Thread.Sleep(100);
            Assert.AreEqual(afterThrow, Volatile.Read(ref bodyCalls));
            Assert.Less(afterThrow, 400, "the loop should stop early once progress fails");
        }

        [TestCase(GsplatFileFormat.Ply, CompressionMode.Spark)]
        [TestCase(GsplatFileFormat.Ply, CompressionMode.Uncompressed)]
        [TestCase(GsplatFileFormat.Spz, CompressionMode.Spark)]
        [TestCase(GsplatFileFormat.Spz, CompressionMode.Uncompressed)]
        public void RuntimeLoadReportsProgressOnlyOnCallingThread(GsplatFileFormat format, CompressionMode compression)
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            byte[] bytes = format == GsplatFileFormat.Ply
                ? GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(100_000, 3)
                : GsplatLargeSceneTests.Spz(100_000, 3, 5);
            int callingThread = Thread.CurrentThread.ManagedThreadId;
            int calls = 0, offThread = 0;

            GsplatAsset asset = GsplatRuntimeLoader.Load(bytes, format, compression, SourceCoordinates.Unspecified,
                (info, value) =>
                {
                    Interlocked.Increment(ref calls);
                    if (Thread.CurrentThread.ManagedThreadId != callingThread)
                        Interlocked.Increment(ref offThread);
                });
            try
            {
                Assert.AreEqual(100_000u, asset.SplatCount);
                Assert.Greater(calls, 0);
                Assert.AreEqual(0, offThread, "progress must run on the thread that called the loader");
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void SparkLoadFromDecodedReportsProgressOnlyOnCallingThread()
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            GsplatDecodedData data = PlayCanvasPlyReader.Read(GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(100_000, 3));
            int callingThread = Thread.CurrentThread.ManagedThreadId;
            int calls = 0, offThread = 0;

            var asset = ScriptableObject.CreateInstance<GsplatAssetSpark>();
            try
            {
                asset.LoadFromDecoded(data, (info, value) =>
                {
                    Interlocked.Increment(ref calls);
                    if (Thread.CurrentThread.ManagedThreadId != callingThread)
                        Interlocked.Increment(ref offThread);
                });
                Assert.AreEqual(100_000u, asset.SplatCount);
                Assert.Greater(calls, 0);
                Assert.AreEqual(0, offThread);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        /// <summary>
        /// The asset importer reports progress with EditorUtility.DisplayProgressBar, which throws
        /// off the main thread. Parallel decoding must keep working with such a callback.
        /// </summary>
        [TestCase(GsplatFileFormat.Ply)]
        [TestCase(GsplatFileFormat.Spz)]
        public void ParallelDecodeWorksWithEditorProgressBar(GsplatFileFormat format)
        {
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            byte[] bytes = format == GsplatFileFormat.Ply
                ? GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(100_000, 3)
                : GsplatLargeSceneTests.Spz(100_000, 3, 9);

            GsplatAsset asset = GsplatRuntimeLoader.Load(bytes, format, CompressionMode.Spark, SourceCoordinates.Unspecified,
                (info, value) => EditorUtility.DisplayProgressBar("Gsplat parallel test", info, value));
            try
            {
                Assert.AreEqual(100_000u, asset.SplatCount);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        // ---------------------------------------------------------- format decode bit-exactness

        [Test]
        public void StandardPlyMultiStageBulkDecodeIsBitExact()
        {
            // 20,003 SH 3 splats with a 64 KiB stage: about 80 stages, the last one partial.
            const int count = 20_003;
            byte[] ply = GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(count, 3);
            GsplatDecodedData scalar = PlayCanvasPlyReader.Read(PaddedStandardPly(count, 3));

            PlayCanvasPlyReader.BulkStageBytes = 64 * 1024;
            GsplatDecodeOptions.UseParallelDecode = false;
            GsplatDecodedData serialStaged = PlayCanvasPlyReader.Read(ply);
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            GsplatDecodedData parallelStaged = PlayCanvasPlyReader.Read(ply);
            PlayCanvasPlyReader.BulkStageBytes = 1; // one splat per stage
            GsplatDecodedData oneSplatStages = PlayCanvasPlyReader.Read(ply);

            AssertBitExact(scalar, serialStaged);
            AssertBitExact(scalar, parallelStaged);
            AssertBitExact(scalar, oneSplatStages);
        }

        [Test]
        public void StandardPlySerialAndParallelDecodeAreBitExact()
        {
            byte[] ply = GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(60_000, 3);

            GsplatDecodedData serial;
            GsplatDecodedData parallel;
            GsplatDecodeOptions.UseParallelDecode = false;
            serial = PlayCanvasPlyReader.Read(ply);
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            parallel = PlayCanvasPlyReader.Read(ply);

            AssertBitExact(serial, parallel);
        }

        [Test]
        public void StandardPlyBulkAndScalarPathsAreBitExact()
        {
            const int count = 20_000;
            // The all-float32 file takes the bulk fast path (in parallel); the same splat
            // values behind one extra non-float32 property take the scalar fallback. The two
            // must decode bit-identically.
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            GsplatDecodedData bulk = PlayCanvasPlyReader.Read(GsplatLargeSceneTests.SyntheticPlyStream.ToBytes(count, 3));
            GsplatDecodedData scalar = PlayCanvasPlyReader.Read(PaddedStandardPly(count, 3));

            AssertBitExact(bulk, scalar);
        }

        [Test]
        public void StandardPlyWithNonFloat32PropertyDecodesViaScalarPath()
        {
            // A float64 opacity keeps the file off the bulk fast path; the scalar loop must
            // still decode it, with the same RUB-to-RUF conversion as any standard PLY.
            GsplatDecodedData data = PlayCanvasPlyReader.Read(TwoSplatPlyWithDoubleOpacity());

            Assert.That(data.Count, Is.EqualTo(2));
            Assert.That(data.SHBands, Is.EqualTo(0));
            Assert.That(data.Antialiased, Is.EqualTo(false));
            Assert.That(data.Positions[0], Is.EqualTo(new Vector3(1f, 2f, -3f)));
            Assert.That(data.Colors[0], Is.EqualTo(new Vector4(0.25f, 0.5f, 0.75f, 0.5f)));
            Assert.That(data.Scales[0], Is.EqualTo(new Vector3(1f, 1f, 1f)));
            Assert.That(data.Rotations[0], Is.EqualTo(new Vector4(1f, 0f, 0f, 0f)));
            Assert.That(data.Bounds, Is.EqualTo(new Bounds(new Vector3(1f, 2f, -3f), Vector3.zero)));
        }

        [Test]
        public void SpzSerialAndParallelDecodeAreBitExact()
        {
            byte[] spz = GsplatLargeSceneTests.Spz(60_000, 3, 11);

            GsplatDecodedData serial;
            GsplatDecodedData parallel;
            GsplatDecodeOptions.UseParallelDecode = false;
            serial = PlayCanvasSpzReader.Read(spz);
            GsplatDecodeOptions.UseParallelDecode = true;
            GsplatDecodeOptions.MaxDecodeWorkers = 4;
            parallel = PlayCanvasSpzReader.Read(spz);

            AssertBitExact(serial, parallel);
        }

        static void AssertBitExact(GsplatDecodedData expected, GsplatDecodedData actual)
        {
            Assert.That(actual.Count, Is.EqualTo(expected.Count));
            Assert.That(actual.SHBands, Is.EqualTo(expected.SHBands));
            Assert.That(actual.Antialiased, Is.EqualTo(expected.Antialiased));
            Assert.That(actual.Bounds, Is.EqualTo(expected.Bounds));
            Assert.AreEqual(expected.Positions, actual.Positions);
            Assert.AreEqual(expected.Scales, actual.Scales);
            Assert.AreEqual(expected.Rotations, actual.Rotations);
            Assert.AreEqual(expected.Colors, actual.Colors);
            Assert.AreEqual(expected.SHs, actual.SHs);
        }

        /// <summary>
        /// The <see cref="GsplatLargeSceneTests.SyntheticPlyStream"/> layout plus one extra
        /// non-float32 property per splat, which keeps the file off the bulk fast path. Splats
        /// carry the same values, so the two files must decode bit-identically.
        /// </summary>
        static byte[] PaddedStandardPly(int count, int shDegree)
        {
            int shValues = ((shDegree + 1) * (shDegree + 1) - 1) * 3;
            int propertyCount = 6 + shValues + 8;
            var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
            header.Append($"element vertex {count}\n");
            header.Append("property float x\nproperty float y\nproperty float z\n");
            header.Append("property float f_dc_0\nproperty float f_dc_1\nproperty float f_dc_2\n");
            for (int i = 0; i < shValues; ++i)
                header.Append($"property float f_rest_{i}\n");
            header.Append("property float opacity\n");
            header.Append("property float scale_0\nproperty float scale_1\nproperty float scale_2\n");
            header.Append("property float rot_0\nproperty float rot_1\nproperty float rot_2\nproperty float rot_3\n");
            header.Append("property uchar pad\n");
            header.Append("end_header\n");

            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes(header.ToString()));
                for (int splat = 0; splat < count; ++splat)
                {
                    for (int property = 0; property < propertyCount; ++property)
                        writer.Write(GsplatLargeSceneTests.SyntheticPlyStream.Value(splat, property, shValues));
                    writer.Write((byte)(splat & 0xff));
                }
            }
            return output.ToArray();
        }

        /// <summary>A two-splat standard PLY whose opacity is float64, forcing the scalar path.</summary>
        static byte[] TwoSplatPlyWithDoubleOpacity()
        {
            var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
            header.Append("element vertex 2\n");
            header.Append("property float x\nproperty float y\nproperty float z\n");
            header.Append("property float f_dc_0\nproperty float f_dc_1\nproperty float f_dc_2\n");
            header.Append("property double opacity\n");
            header.Append("property float scale_0\nproperty float scale_1\nproperty float scale_2\n");
            header.Append("property float rot_0\nproperty float rot_1\nproperty float rot_2\nproperty float rot_3\n");
            header.Append("end_header\n");

            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes(header.ToString()));
                for (int i = 0; i < 2; ++i)
                {
                    writer.Write(1f); writer.Write(2f); writer.Write(3f);
                    writer.Write(0.25f); writer.Write(0.5f); writer.Write(0.75f);
                    writer.Write(0.0); // opacity, float64
                    writer.Write(0f); writer.Write(0f); writer.Write(0f);
                    writer.Write(1f); writer.Write(0f); writer.Write(0f); writer.Write(0f);
                }
            }
            return output.ToArray();
        }
    }
}