// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using Gsplat.Formats;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    /// <summary>
    /// Covers scenes above the former 16,776,960-splat dispatch limit and imports above the 4 GiB
    /// managed-array limit. Explicit tests allocate gigabytes and run only when selected.
    /// </summary>
    public class GsplatLargeSceneTests
    {
        const string k_LargeCategory = "LargeScene";

        // ---------------------------------------------------------------- dispatch and draw sizing

        [TestCase(0u)]
        [TestCase(1u)]
        [TestCase(256u)]
        [TestCase(16_776_960u)]
        [TestCase(16_776_961u)]
        [TestCase(33_332_207u)]
        [TestCase(251_654_400u)]
        [TestCase(4_000_000_000u)]
        public void DispatchGridCoversEveryThreadWithinTheGroupLimit(uint threads)
        {
            Vector2Int grid = GsplatUtils.DispatchGrid(threads, 256, out uint rowThreads);
            if (threads == 0)
            {
                Assert.That(grid, Is.EqualTo(Vector2Int.zero));
                return;
            }

            Assert.That(grid.x, Is.InRange(1, 65535));
            Assert.That(grid.y, Is.InRange(1, 65535));
            Assert.That(rowThreads, Is.EqualTo((uint)grid.x * 256));
            ulong launched = (ulong)grid.x * (ulong)grid.y * 256;
            Assert.That(launched, Is.GreaterThanOrEqualTo(threads));
            // Fewer than one spare group per row, plus the partial final group.
            Assert.That(launched - threads, Is.LessThan((ulong)grid.y * 256 + 256));
            if (threads <= 16_776_960u)
                Assert.That(grid.y, Is.EqualTo(1), "Launches that fit one row keep the 1D layout.");
        }

        [Test]
        public void InstanceCountIsExactAboveFloatPrecision()
        {
            // 33,332,353 is one past 260,409 instances of 128, but rounds down to 33,332,352 as a
            // float, so the former float math dropped the instance holding the last splat.
            const uint count = 33_332_353u;
            Assert.That(Mathf.CeilToInt(count / 128f), Is.EqualTo(260_409), "Former float math");
            Assert.That(GsplatUtils.InstanceCount(count, 128u), Is.EqualTo(260_410));
            Assert.That(GsplatUtils.InstanceCount(0u, 128u), Is.EqualTo(0));
            Assert.That(GsplatUtils.InstanceCount(128u, 128u), Is.EqualTo(1));
            Assert.That(GsplatUtils.InstanceCount(129u, 128u), Is.EqualTo(2));
        }

        // ---------------------------------------------------------------- streaming import

        [Test]
        public void StreamingStandardPlyImportMatchesDecodedImport(
            [Values(0, 1, 2, 3)] int shDegree, [Values] CompressionMode mode)
        {
            byte[] ply = SyntheticPlyStream.ToBytes(3_000, shDegree);
            AssertStreamingMatchesDecoded(
                GsplatRuntimeLoader.Load(ply, GsplatFileFormat.Ply, mode),
                PlayCanvasPlyReader.Read(ply), mode);
        }

        [Test]
        public void StreamingCompressedPlyImportMatchesDecodedImport(
            [Values(0, 3)] int shDegree, [Values] CompressionMode mode)
        {
            byte[] ply = CompressedPly(1_000, shDegree, 7);
            AssertStreamingMatchesDecoded(
                GsplatRuntimeLoader.Load(ply, GsplatFileFormat.Ply, mode),
                PlayCanvasPlyReader.Read(ply), mode);
        }

        [Test]
        public void StreamingSpzImportMatchesDecodedImport(
            [Values(0, 3)] int shDegree, [Values] CompressionMode mode)
        {
            byte[] spz = Spz(1_000, shDegree, 11);
            AssertStreamingMatchesDecoded(
                GsplatRuntimeLoader.Load(spz, GsplatFileFormat.Spz, mode),
                PlayCanvasSpzReader.Read(spz), mode);
        }

        [Test]
        public void UncompressedImportReportsTheArrayLimitBeforeAllocating()
        {
            // 24M splats at SH degree 3 need 4.0 GiB of SH floats in one array.
            using var stream = new SyntheticPlyStream(24_000_000, 3);
            var exception = Assert.Throws<NotSupportedException>(() =>
                GsplatRuntimeLoader.Load(stream, GsplatFileFormat.Ply, CompressionMode.Uncompressed));
            StringAssert.Contains("4 GiB", exception.Message);
            StringAssert.Contains("Spark", exception.Message);
        }

        [Test]
        public void DecodedDataReportsTheArrayLimitInsteadOfOutOfMemory()
        {
            var exception = Assert.Throws<NotSupportedException>(() => new GsplatDecodedData(24_000_000, 3));
            StringAssert.Contains("4 GiB", exception.Message);
        }

        // ---------------------------------------------------------------- large scenes (explicit)

        [Test, Explicit("Imports 33.3M SH degree 3 splats and sorts them on the GPU (about 4 GB RAM, 3 GB VRAM)."),
         Category(k_LargeCategory), Timeout(1_800_000)]
        public void Imports33MillionShDegree3SplatsAndSortsThemOnTheGpu()
        {
            const int count = 33_332_207;
            long before = GC.GetTotalMemory(true);
            var watch = Stopwatch.StartNew();
            GsplatAssetSpark asset;
            using (var stream = new SyntheticPlyStream(count, 3))
                asset = (GsplatAssetSpark)GsplatRuntimeLoader.Load(stream, GsplatFileFormat.Ply, CompressionMode.Spark);
            try
            {
                long retained = GC.GetTotalMemory(true) - before;
                Debug.Log($"[GsplatLargeScene] Imported {count:N0} SH3 splats in {watch.Elapsed.TotalSeconds:F1} s; " +
                          $"managed memory retained {retained / 1048576.0:N0} MB.");

                Assert.That(asset.SplatCount, Is.EqualTo((uint)count));
                Assert.That(asset.SHBands, Is.EqualTo(3));
                Assert.That(asset.PackedSH3.Length, Is.EqualTo(count * 4));
                foreach (int splat in new[] { 0, 1, 16_776_960, 16_777_217, 23_860_929, count - 1 })
                {
                    // PLY files are RUB; Unity is RUF, so Z flips.
                    var expected = new Vector3(SyntheticPlyStream.Value(splat, 0, 45),
                        SyntheticPlyStream.Value(splat, 1, 45), -SyntheticPlyStream.Value(splat, 2, 45));
                    Assert.That(Vector3.Distance(SparkPosition(asset.PackedSplats[splat]), expected),
                        Is.LessThan(0.02f), $"Splat {splat} position");
                }

                SortOnGpuAndVerify(asset);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test, Explicit("Sorts 17.8M splats on the GPU (about 1 GB VRAM)."), Category(k_LargeCategory), Timeout(1_800_000)]
        public void GpuSortCoversSplatsBeyondTheFormerDispatchLimit()
        {
            // Just above 65,535 groups of 256 threads, where the old 1D dispatches were rejected.
            const int count = 17_800_003;
            GsplatAssetSpark asset;
            using (var stream = new SyntheticPlyStream(count, 0))
                asset = (GsplatAssetSpark)GsplatRuntimeLoader.Load(stream, GsplatFileFormat.Ply, CompressionMode.Spark);
            try
            {
                SortOnGpuAndVerify(asset);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test, Explicit("Merges 17.5M sorted splats with the cross-renderer merge kernel."), Category(k_LargeCategory), Timeout(1_800_000)]
        public void CrossRendererMergeCoversMoreThan16MillionSplats()
        {
            ComputeShader shader = GsplatSettings.Instance.GlobalMaterial
                ? GsplatSettings.Instance.GlobalMaterial.MergeShader
                : null;
            if (!shader || !SystemInfo.supportsComputeShaders)
                Assert.Ignore("Cross-renderer merging needs compute shaders.");

            const int countA = 9_000_001;
            const int countB = 8_500_003;
            const int total = countA + countB;
            var depthsA = new float[countA];
            var ordersA = new uint[countA];
            for (int i = 0; i < countA; ++i)
            {
                depthsA[i] = i;
                ordersA[i] = (uint)i;
            }
            var depthsB = new float[countB];
            var ordersB = new uint[countB];
            for (int i = 0; i < countB; ++i)
            {
                depthsB[i] = i + 0.5f;
                ordersB[i] = (1u << 24) | (uint)i;
            }

            var target = GraphicsBuffer.Target.Structured;
            using var depthsABuffer = new GraphicsBuffer(target, countA, sizeof(float));
            using var ordersABuffer = new GraphicsBuffer(target, countA, sizeof(uint));
            using var depthsBBuffer = new GraphicsBuffer(target, countB, sizeof(float));
            using var ordersBBuffer = new GraphicsBuffer(target, countB, sizeof(uint));
            using var outputOrders = new GraphicsBuffer(target, total, sizeof(uint));
            using var outputDepths = new GraphicsBuffer(target, total, sizeof(float));
            depthsABuffer.SetData(depthsA);
            ordersABuffer.SetData(ordersA);
            depthsBBuffer.SetData(depthsB);
            ordersBBuffer.SetData(ordersB);

            int kernel = shader.FindKernel("MergeTwoWithDepth");
            shader.SetInt("_OffsetA", 0);
            shader.SetInt("_OffsetB", 0);
            shader.SetInt("_CountA", countA);
            shader.SetInt("_CountB", countB);
            shader.SetInt("_OutputOffset", 0);
            shader.SetBuffer(kernel, "_DepthsA", depthsABuffer);
            shader.SetBuffer(kernel, "_OrdersA", ordersABuffer);
            shader.SetBuffer(kernel, "_DepthsB", depthsBBuffer);
            shader.SetBuffer(kernel, "_OrdersB", ordersBBuffer);
            shader.SetBuffer(kernel, "_OutputOrders", outputOrders);
            shader.SetBuffer(kernel, "_OutputDepths", outputDepths);
            GsplatUtils.Dispatch1D(shader, kernel, total);

            var mergedDepths = new float[total];
            var mergedOrders = new uint[total];
            outputDepths.GetData(mergedDepths);
            outputOrders.GetData(mergedOrders);

            var seenA = new bool[countA];
            var seenB = new bool[countB];
            for (int i = 0; i < total; ++i)
            {
                if (i > 0 && mergedDepths[i] < mergedDepths[i - 1])
                    Assert.Fail($"Merged depth {i} ({mergedDepths[i]}) is below depth {i - 1} ({mergedDepths[i - 1]}).");
                uint order = mergedOrders[i];
                bool[] seen = (order >> 24) == 0 ? seenA : seenB;
                int local = (int)(order & 0x00FFFFFFu);
                if (local >= seen.Length || seen[local])
                    Assert.Fail($"Merged entry {i} repeats or invents order 0x{order:X8}.");
                seen[local] = true;
            }
        }

        // ---------------------------------------------------------------- helpers

        static void SortOnGpuAndVerify(GsplatAssetSpark asset)
        {
            var sortPass = new GsplatSortPass(GsplatSettings.Instance.ComputeShader);
            if (!sortPass.Valid)
                Assert.Ignore("GPU sorting needs wave intrinsics (Direct3D 12, Vulkan or Metal); this editor uses " +
                              $"{SystemInfo.graphicsDeviceType}.");

            uint count = asset.SplatCount;
            Debug.Log($"[GsplatLargeScene] Sorting {count:N0} splats on {SystemInfo.graphicsDeviceType}; " +
                      $"max GPU buffer {SystemInfo.maxGraphicsBufferSize / 1048576.0:N0} MB.");
            var resource = (GsplatResourceSpark)asset.CreateResource();
            var keys = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)count, sizeof(float));
            var order = new GraphicsBuffer(GraphicsBuffer.Target.Append, (int)count, sizeof(uint));
            var countArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, sizeof(uint));
            var support = GsplatSortPass.SupportResources.Load(count);
            // Skinning is disabled, but D3D12 still validates the depth kernel's declared skin buffers,
            // so bind placeholders the way GsplatRendererImpl.ComputeDepth does.
            var skinWeights = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, sizeof(uint) * 4 + sizeof(float) * 4);
            var skinReferenceRows = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 3, sizeof(float) * 4);
            var skinBoneRows = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, sizeof(float) * 4);
            GraphicsBuffer cutouts = null;
            var sorter = new TestSorterResource { OrderBuffer = order, InputKeys = keys };
            try
            {
                asset.UploadData(resource);

                // InitOrder appends every uncut splat, exactly as the renderer's GPU path does.
                cutouts = asset.UpdateCutoutsBuffer(null, Array.Empty<GsplatCutout.ShaderData>());
                asset.InitOrder(sorter, resource, false);
                GraphicsBuffer.CopyCount(order, countArgs, 0);
                var appended = new uint[1];
                countArgs.GetData(appended);
                Assert.That(appended[0], Is.EqualTo(count), "InitOrder must append every splat.");

                Matrix4x4 matrixMv = Matrix4x4.TRS(new Vector3(0.5f, -1f, 30f),
                    Quaternion.Euler(12f, 35f, 4f), Vector3.one);
                using (var cmd = new CommandBuffer { name = "GsplatLargeSceneSort" })
                {
                    ComputeShader depthShader = asset.GsplatMaterial.CalcDepthShader;
                    cmd.SetComputeIntParam(depthShader, "_GsplatSkinningEnabled", 0);
                    cmd.SetComputeBufferParam(depthShader, 0, "_GsplatSkinWeights", skinWeights);
                    cmd.SetComputeBufferParam(depthShader, 0, "_GsplatSkinReferenceRows", skinReferenceRows);
                    cmd.SetComputeBufferParam(depthShader, 0, "_GsplatSkinBoneRows", skinBoneRows);
                    asset.ComputeDepth(cmd, matrixMv, count, sorter, resource);
                    sortPass.Dispatch(cmd, new GsplatSortPass.Args
                    {
                        Count = count,
                        InputKeys = keys,
                        InputValues = order,
                        Resources = support
                    });
                    Graphics.ExecuteCommandBuffer(cmd);
                }

                var sortedKeys = new float[count];
                var sortedOrder = new uint[count];
                keys.GetData(sortedKeys);
                order.GetData(sortedOrder);

                var seen = new bool[count];
                for (int i = 0; i < count; ++i)
                {
                    if (i > 0 && sortedKeys[i] < sortedKeys[i - 1])
                        Assert.Fail($"Sorted depth {i} ({sortedKeys[i]}) is below depth {i - 1} ({sortedKeys[i - 1]}).");
                    uint id = sortedOrder[i];
                    if (id >= count || seen[id])
                        Assert.Fail($"Sorted entry {i} repeats or invents splat {id}.");
                    seen[id] = true;
                }

                for (int i = 0; i < count; i += 999_983)
                {
                    float expected = matrixMv.MultiplyPoint3x4(SparkPosition(asset.PackedSplats[sortedOrder[i]])).z;
                    Assert.That(sortedKeys[i], Is.EqualTo(expected).Within(1e-3f), $"Depth of sorted entry {i}");
                }
            }
            finally
            {
                cutouts?.Dispose();
                skinWeights.Dispose();
                skinReferenceRows.Dispose();
                skinBoneRows.Dispose();
                support.Dispose();
                countArgs.Dispose();
                order.Dispose();
                keys.Dispose();
                resource.Dispose();
            }
        }

        static Vector3 SparkPosition(uint4 word) => new(
            Mathf.HalfToFloat((ushort)(word.y & 0xffffu)),
            Mathf.HalfToFloat((ushort)(word.y >> 16)),
            Mathf.HalfToFloat((ushort)(word.z & 0xffffu)));

        static void AssertStreamingMatchesDecoded(GsplatAsset streamed, GsplatDecodedData decoded, CompressionMode mode)
        {
            GsplatAsset reference = mode == CompressionMode.Spark
                ? ScriptableObject.CreateInstance<GsplatAssetSpark>()
                : ScriptableObject.CreateInstance<GsplatAssetUncompressed>();
            try
            {
                reference.LoadFromDecoded(decoded);
                Assert.That(streamed.SplatCount, Is.EqualTo(reference.SplatCount));
                Assert.That(streamed.SHBands, Is.EqualTo(reference.SHBands));
                Assert.That(streamed.Antialiased, Is.EqualTo(reference.Antialiased));
                Assert.That(streamed.Bounds, Is.EqualTo(reference.Bounds));
                if (mode == CompressionMode.Spark)
                {
                    var a = (GsplatAssetSpark)streamed;
                    var b = (GsplatAssetSpark)reference;
                    Assert.That(a.PackedSplats, Is.EqualTo(b.PackedSplats));
                    Assert.That(a.PackedSH1, Is.EqualTo(b.PackedSH1));
                    Assert.That(a.PackedSH2, Is.EqualTo(b.PackedSH2));
                    Assert.That(a.PackedSH3, Is.EqualTo(b.PackedSH3));
                    Assert.That(a.PackedSH4, Is.EqualTo(b.PackedSH4));
                }
                else
                {
                    var a = (GsplatAssetUncompressed)streamed;
                    var b = (GsplatAssetUncompressed)reference;
                    Assert.That(a.Positions, Is.EqualTo(b.Positions));
                    Assert.That(a.Scales, Is.EqualTo(b.Scales));
                    Assert.That(a.Rotations, Is.EqualTo(b.Rotations));
                    Assert.That(a.Colors, Is.EqualTo(b.Colors));
                    Assert.That(a.SHs, Is.EqualTo(b.SHs));
                }
            }
            finally
            {
                Object.DestroyImmediate(streamed);
                Object.DestroyImmediate(reference);
            }
        }

        static readonly string[] k_ChunkProperties =
        {
            "min_x", "min_y", "min_z", "max_x", "max_y", "max_z",
            "min_scale_x", "min_scale_y", "min_scale_z", "max_scale_x", "max_scale_y", "max_scale_z",
            "min_r", "min_g", "min_b", "max_r", "max_g", "max_b"
        };

        /// <summary>A PlayCanvas compressed PLY with random packed values.</summary>
        static byte[] CompressedPly(int count, int shDegree, int seed)
        {
            int shProperties = ((shDegree + 1) * (shDegree + 1) - 1) * 3;
            int chunks = (count + 255) / 256;
            var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
            header.Append($"element chunk {chunks}\n");
            foreach (string name in k_ChunkProperties)
                header.Append($"property float {name}\n");
            header.Append($"element vertex {count}\n");
            foreach (string name in new[] { "packed_position", "packed_rotation", "packed_scale", "packed_color" })
                header.Append($"property uint {name}\n");
            if (shProperties > 0)
            {
                header.Append($"element sh {count}\n");
                for (int i = 0; i < shProperties; ++i)
                    header.Append($"property uchar f_rest_{i}\n");
            }
            header.Append("end_header\n");

            var random = new System.Random(seed);
            using var output = new MemoryStream();
            using (var writer = new BinaryWriter(output, Encoding.ASCII, true))
            {
                writer.Write(Encoding.ASCII.GetBytes(header.ToString()));
                for (int chunk = 0; chunk < chunks; ++chunk)
                {
                    foreach (float value in new[]
                             {
                                 -1f - chunk, -2f, -3f, 1f + chunk, 2f, 3f,
                                 -6f, -6f, -6f, -2f, -2f, -2f,
                                 0f, 0f, 0f, 1f, 1f, 1f
                             })
                        writer.Write(value);
                }
                for (int i = 0; i < count * 4; ++i)
                    writer.Write((uint)random.Next() ^ ((uint)random.Next() << 16));
                var sh = new byte[count * shProperties];
                random.NextBytes(sh);
                writer.Write(sh);
            }
            return output.ToArray();
        }

        /// <summary>A gzip-wrapped SPZ v2 file with random attribute bytes. Shared with GsplatParallelTests.</summary>
        internal static byte[] Spz(int count, int shDegree, int seed)
        {
            int shBytes = ((shDegree + 1) * (shDegree + 1) - 1) * 3;
            var random = new System.Random(seed);
            using var raw = new MemoryStream();
            using (var writer = new BinaryWriter(raw, Encoding.ASCII, true))
            {
                writer.Write(0x5053474eu); // "NGSP"
                writer.Write(2u);
                writer.Write((uint)count);
                writer.Write((byte)shDegree);
                writer.Write((byte)12); // fractional bits
                writer.Write((byte)1); // flags: antialiased
                writer.Write((byte)0);
                // positions (9), alphas (1), colors (3), scales (3), rotations (3), SH
                var attributes = new byte[count * (9 + 1 + 3 + 3 + 3 + shBytes)];
                random.NextBytes(attributes);
                writer.Write(attributes);
            }

            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, true))
                raw.WriteTo(gzip);
            return output.ToArray();
        }

        sealed class TestSorterResource : ISorterResource
        {
            public GraphicsBuffer OrderBuffer { get; set; }
            public GraphicsBuffer InputKeys { get; set; }
            public bool Initialized { get; set; }
            public void Dispose() { }
        }

        /// <summary>
        /// A seekable, read-only standard binary PLY whose splats are generated on demand, so tests
        /// can import tens of millions of splats without a multi-gigabyte file or byte array.
        /// Shared with GsplatParallelTests.
        /// </summary>
        internal sealed class SyntheticPlyStream : Stream
        {
            static readonly string[] k_Leading = { "x", "y", "z", "f_dc_0", "f_dc_1", "f_dc_2" };
            static readonly string[] k_Trailing =
                { "opacity", "scale_0", "scale_1", "scale_2", "rot_0", "rot_1", "rot_2", "rot_3" };

            readonly byte[] m_header;
            readonly int m_count;
            readonly int m_shValues;
            readonly int m_propertyCount;
            readonly int m_recordBytes;
            readonly byte[] m_record;
            long m_recordIndex = -1;
            long m_position;

            public SyntheticPlyStream(int count, int shDegree)
            {
                m_count = count;
                m_shValues = ((shDegree + 1) * (shDegree + 1) - 1) * 3;
                m_propertyCount = k_Leading.Length + m_shValues + k_Trailing.Length;
                m_recordBytes = m_propertyCount * sizeof(float);
                m_record = new byte[m_recordBytes];

                var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
                header.Append($"element vertex {count}\n");
                foreach (string name in k_Leading)
                    header.Append($"property float {name}\n");
                for (int i = 0; i < m_shValues; ++i)
                    header.Append($"property float f_rest_{i}\n");
                foreach (string name in k_Trailing)
                    header.Append($"property float {name}\n");
                header.Append("end_header\n");
                m_header = Encoding.ASCII.GetBytes(header.ToString());
            }

            public static byte[] ToBytes(int count, int shDegree)
            {
                using var source = new SyntheticPlyStream(count, shDegree);
                using var output = new MemoryStream();
                source.CopyTo(output);
                return output.ToArray();
            }

            /// <summary>Well-formed values: positions in a 20-unit cube, small scales, mixed opacity.</summary>
            public static float Value(int splat, int property, int shValues)
            {
                uint h = (uint)splat * 0x9E3779B1u + (uint)property * 0x85EBCA77u;
                h ^= h >> 16;
                h *= 0x7feb352du;
                h ^= h >> 15;
                h *= 0x846ca68bu;
                h ^= h >> 16;
                float unit = (h >> 8) * (1f / 16777216f);
                if (property < 3) return unit * 20f - 10f; // position
                if (property < 6) return unit * 2f - 1f; // DC
                int p = property - 6;
                if (p < shValues) return unit - 0.5f; // higher-order SH
                p -= shValues;
                if (p == 0) return unit * 6f - 2f; // opacity logit
                if (p < 4) return unit * 3f - 6f; // log scale
                return p == 4 ? 1f + unit : unit - 0.5f; // rotation with a dominant w
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => m_header.Length + (long)m_count * m_recordBytes;

            public override long Position
            {
                get => m_position;
                set => m_position = value;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int total = 0;
                while (count > 0 && m_position < Length)
                {
                    int copied;
                    if (m_position < m_header.Length)
                    {
                        copied = (int)Math.Min(count, m_header.Length - m_position);
                        Buffer.BlockCopy(m_header, (int)m_position, buffer, offset, copied);
                    }
                    else
                    {
                        long data = m_position - m_header.Length;
                        long record = data / m_recordBytes;
                        int within = (int)(data % m_recordBytes);
                        if (record != m_recordIndex)
                            FillRecord(record);
                        copied = Math.Min(count, m_recordBytes - within);
                        Buffer.BlockCopy(m_record, within, buffer, offset, copied);
                    }
                    m_position += copied;
                    offset += copied;
                    count -= copied;
                    total += copied;
                }
                return total;
            }

            void FillRecord(long record)
            {
                m_recordIndex = record;
                for (int property = 0; property < m_propertyCount; ++property)
                {
                    int bits = BitConverter.SingleToInt32Bits(Value((int)record, property, m_shValues));
                    int at = property * 4;
                    m_record[at] = (byte)bits;
                    m_record[at + 1] = (byte)(bits >> 8);
                    m_record[at + 2] = (byte)(bits >> 16);
                    m_record[at + 3] = (byte)(bits >> 24);
                }
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                m_position = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => m_position + offset,
                    _ => Length + offset
                };
                return m_position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
