// SPZ decoding derives from nianticlabs/spz and the PlayCanvas SPZ parser; MIT license.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using UnityEngine;

namespace Gsplat.Formats
{
    public static class PlayCanvasSpzReader
    {
        public static GsplatDecodedData Read(byte[] bytes,
            SourceCoordinates sourceCoordinates = SourceCoordinates.RUB,
            ProgressCallback progress = null)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            using var stream = new MemoryStream(bytes, writable: false);
            return Read(stream, sourceCoordinates, progress);
        }

        public static GsplatDecodedData Read(Stream stream,
            SourceCoordinates sourceCoordinates = SourceCoordinates.RUB,
            ProgressCallback progress = null)
        {
            var sink = new GsplatDecodedDataSink();
            Read(stream, sourceCoordinates, progress, sink);
            return sink.Result;
        }

        /// <summary>Decodes an SPZ into <paramref name="sink"/>, one splat at a time.</summary>
        internal static void Read(Stream stream, SourceCoordinates sourceCoordinates,
            ProgressCallback progress, IGsplatDecodeSink sink)
        {
            if (sink == null) throw new ArgumentNullException(nameof(sink));
            SpzData source = SpzLoader.Load(stream);
            SpzHeader header = source.Header;
            if (header.ShDegree > 4)
                throw new NotSupportedException($"SPZ SH degree {header.ShDegree} exceeds the supported maximum of 4.");

            int count = checked((int)header.NumPoints);
            int shCoefficients = SpzLoader.ShDim(header.ShDegree);
            sink.Begin(count, header.ShDegree, (header.Flags & 1) != 0);

            bool float16Positions = header.Version == 1;
            bool smallestThreeRotation = header.Version >= 3;
            var transform = new CoordinateTransform(source, sourceCoordinates);
            Vector3 boundsMin = Vector3.positiveInfinity;
            Vector3 boundsMax = Vector3.negativeInfinity;

            // Decodes [start, end) using the caller's scratch array. The per-splat math is the
            // same whether chunks run in order on the calling thread or across workers, so the
            // decoded output is bit-identical either way. Note: in parallel mode the progress
            // callback runs on worker threads (see GsplatDecodeOptions).
            void DecodeRange(int start, int end, Vector3[] shValues, ref Vector3 rangeMin, ref Vector3 rangeMax)
            {
                for (int i = start; i < end; i++)
                {
                    Vector3 rawPosition = float16Positions
                        ? SpzLoader.DecodePositionFloat16(source.Positions, i)
                        : SpzLoader.DecodePosition(source.Positions, i, header.FractionalBits);
                    Vector3 position = transform.Position(rawPosition);
                    rangeMin = Vector3.Min(rangeMin, position);
                    rangeMax = Vector3.Max(rangeMax, position);

                    Vector3 logScale = SpzLoader.DecodeScaleLog(source.Scales, i);
                    var scale = new Vector3(Mathf.Exp(logScale.x), Mathf.Exp(logScale.y), Mathf.Exp(logScale.z));

                    Quaternion rotation = SpzLoader.DecodeRotation(source.Rotations, i, smallestThreeRotation);
                    rotation = transform.Rotation(rotation);
                    Vector4 rotationWxyz = new Vector4(
                        rotation.w, rotation.x, rotation.y, rotation.z).normalized;

                    Vector3 dc = SpzLoader.DecodeColor(source.Colors, i);
                    var color = new Vector4(dc.x, dc.y, dc.z, SpzLoader.DecodeAlphaLinear(source.Alphas, i));
                    sink.SetSplat(i, position, scale, rotationWxyz, color);

                    if (shCoefficients > 0)
                    {
                        for (int coefficient = 0; coefficient < shCoefficients; coefficient++)
                        {
                            int offset = (i * shCoefficients + coefficient) * 3;
                            shValues[coefficient] = new Vector3(
                                SpzLoader.UnquantizeSH(source.SH, offset),
                                SpzLoader.UnquantizeSH(source.SH, offset + 1),
                                SpzLoader.UnquantizeSH(source.SH, offset + 2));
                        }
                        transform.SH(shValues, 0, header.ShDegree);
                        sink.SetSH(i, shValues);
                    }

                    if ((i & 0x3fff) == 0) progress?.Invoke("Decoding SPZ splats", i / (float)Math.Max(1, count));
                }
            }

            if (sink.SupportsParallelWrites && GsplatParallel.MaxWorkers > 1)
            {
                // Chunks are independent: each writes distinct splat indices and accumulates its
                // own bounds, merged here. Min/max are exact operations, so the merged bounds are
                // identical to the serial accumulation regardless of chunk order.
                object boundsLock = new object();
                GsplatParallel.ForRange(count, (start, end) =>
                {
                    Vector3 chunkMin = Vector3.positiveInfinity;
                    Vector3 chunkMax = Vector3.negativeInfinity;
                    DecodeRange(start, end, new Vector3[shCoefficients], ref chunkMin, ref chunkMax);
                    lock (boundsLock)
                    {
                        boundsMin = Vector3.Min(boundsMin, chunkMin);
                        boundsMax = Vector3.Max(boundsMax, chunkMax);
                    }
                });
            }
            else
            {
                DecodeRange(0, count, new Vector3[shCoefficients], ref boundsMin, ref boundsMax);
            }

            sink.End(count > 0
                ? new Bounds((boundsMin + boundsMax) * 0.5f, boundsMax - boundsMin)
                : new Bounds(Vector3.zero, Vector3.zero));
            progress?.Invoke("Decoding SPZ splats", 1f);
        }

        // Converts the storage coordinate system described by SPZ_ADOBE_coordinate_system
        // (or the caller's fallback when the extension is absent) into Unity RUF. The
        // rotated SPZ family needs a quarter-turn about X in addition to sign flips; SH
        // coefficients use the same analytic matrices as the upstream SPZ implementation.
        internal readonly struct CoordinateTransform
        {
            const float Sqrt1_2 = 0.7071067811865476f;
            const float Sqrt2 = 1.4142135623730951f;
            const float Sqrt3 = 1.7320508075688772f;
            const float Sqrt5 = 2.23606797749979f;
            const float Sqrt7 = 2.6457513105737893f;
            const float Sqrt14 = 3.7416573867739413f;
            const float Sqrt15 = 3.872983346207417f;
            const float Sqrt35 = 5.916079783099616f;
            const float Sqrt3Over8 = 0.6123724356957945f;
            const float Sqrt5Over8 = 0.7905694150420949f;

            readonly SourceCoordinates flipSource;
            readonly bool rotatedFamily;
            readonly float px;
            readonly float py;
            readonly float pz;
            readonly float qx;
            readonly float qy;
            readonly float qz;

            public CoordinateTransform(SpzData data, SourceCoordinates fallback)
            {
                if (!Enum.IsDefined(typeof(SourceCoordinates), fallback))
                    throw new ArgumentOutOfRangeException(nameof(fallback), fallback,
                        "Unknown source coordinate system.");

                SpzCoordinateSystem source = data.StorageCoordinates ??
                    (SpzCoordinateSystem)(uint)fallback;
                if (source == SpzCoordinateSystem.Unspecified)
                    source = SpzCoordinateSystem.RUB;
                if (source < SpzCoordinateSystem.LDB || source > SpzCoordinateSystem.RBU)
                    throw new InvalidDataException($"SPZ coordinate system {source} is not supported.");

                int value = (int)source;
                rotatedFamily = value > (int)SpzCoordinateSystem.RUF;
                if (rotatedFamily) value -= 8;
                flipSource = (SourceCoordinates)value;

                (px, py, pz) = GsplatUtils.AxisSigns(flipSource);
                qx = py * pz;
                qy = px * pz;
                qz = px * py;
            }

            public Vector3 Position(Vector3 value)
            {
                float x = px * value.x;
                float y = py * value.y;
                float z = pz * value.z;
                // Rotated family -> standard family: flips first, then R_x(-pi/2).
                return rotatedFamily ? new Vector3(x, z, -y) : new Vector3(x, y, z);
            }

            public Quaternion Rotation(Quaternion value)
            {
                float x = qx * value.x;
                float y = qy * value.y;
                float z = qz * value.z;
                float w = value.w;
                if (!rotatedFamily) return new Quaternion(x, y, z, w);

                // Left-multiply by the R_x(-pi/2) quaternion after the inner flip.
                return new Quaternion(
                    Sqrt1_2 * (-w + x),
                    Sqrt1_2 * (y + z),
                    Sqrt1_2 * (-y + z),
                    Sqrt1_2 * (w + x));
            }

            public void SH(Vector3[] values, int offset, int degree)
            {
                int coefficient = 0;
                for (int band = 1; band <= degree; band++)
                {
                    SHBand(values, offset + coefficient, band);
                    int bandSize = 2 * band + 1;
                    coefficient += bandSize;
                }
            }

            public void SHBand(Vector3[] values, int offset, int band)
            {
                int bandSize = 2 * band + 1;
                for (int k = 0; k < bandSize; k++)
                    values[offset + k] *= GsplatUtils.ShSign(flipSource, band, k);

                if (rotatedFamily)
                    RotateMinusPiHalfAboutX(values, offset, band);
            }

            static void RotateMinusPiHalfAboutX(Vector3[] p, int o, int band)
            {
                switch (band)
                {
                    case 1:
                    {
                        Vector3 s0 = p[o], s1 = p[o + 1], s2 = p[o + 2];
                        p[o] = -s1;
                        p[o + 1] = s0;
                        p[o + 2] = s2;
                        break;
                    }
                    case 2:
                    {
                        Vector3 s0 = p[o], s1 = p[o + 1], s2 = p[o + 2];
                        Vector3 s3 = p[o + 3], s4 = p[o + 4];
                        p[o] = -s3;
                        p[o + 1] = -s1;
                        p[o + 2] = -0.5f * s2 - (Sqrt3 * 0.5f) * s4;
                        p[o + 3] = s0;
                        p[o + 4] = -(Sqrt3 * 0.5f) * s2 + 0.5f * s4;
                        break;
                    }
                    case 3:
                    {
                        Vector3 s0 = p[o], s1 = p[o + 1], s2 = p[o + 2];
                        Vector3 s3 = p[o + 3], s4 = p[o + 4], s5 = p[o + 5], s6 = p[o + 6];
                        p[o] = Sqrt5Over8 * s3 - Sqrt3Over8 * s5;
                        p[o + 1] = -s1;
                        p[o + 2] = Sqrt3Over8 * s3 + Sqrt5Over8 * s5;
                        p[o + 3] = -Sqrt5Over8 * s0 - Sqrt3Over8 * s2;
                        p[o + 4] = -0.25f * s4 - (Sqrt15 * 0.25f) * s6;
                        p[o + 5] = Sqrt3Over8 * s0 - Sqrt5Over8 * s2;
                        p[o + 6] = -(Sqrt15 * 0.25f) * s4 + 0.25f * s6;
                        break;
                    }
                    case 4:
                    {
                        Vector3 s0 = p[o], s1 = p[o + 1], s2 = p[o + 2];
                        Vector3 s3 = p[o + 3], s4 = p[o + 4], s5 = p[o + 5];
                        Vector3 s6 = p[o + 6], s7 = p[o + 7], s8 = p[o + 8];
                        p[o] = (Sqrt14 * 0.25f) * s5 - (Sqrt2 * 0.25f) * s7;
                        p[o + 1] = -0.75f * s1 + (Sqrt7 * 0.25f) * s3;
                        p[o + 2] = (Sqrt2 * 0.25f) * s5 + (Sqrt14 * 0.25f) * s7;
                        p[o + 3] = (Sqrt7 * 0.25f) * s1 + 0.75f * s3;
                        p[o + 4] = (3f / 8f) * s4 + (Sqrt5 * 0.25f) * s6 + (Sqrt35 / 8f) * s8;
                        p[o + 5] = -(Sqrt14 * 0.25f) * s0 - (Sqrt2 * 0.25f) * s2;
                        p[o + 6] = (Sqrt5 * 0.25f) * s4 + 0.5f * s6 - (Sqrt7 * 0.25f) * s8;
                        p[o + 7] = (Sqrt2 * 0.25f) * s0 - (Sqrt14 * 0.25f) * s2;
                        p[o + 8] = (Sqrt35 / 8f) * s4 - (Sqrt7 * 0.25f) * s6 + 0.125f * s8;
                        break;
                    }
                }
            }
        }
    }
}
