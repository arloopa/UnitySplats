// Copyright (c) 2026 Yize Wu
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using UnityEngine;

namespace Gsplat
{
    /// <summary>
    /// Canonical, renderer-independent Gaussian splat data decoded into Unity coordinates.
    /// Rotations use WXYZ component order. Colors contain raw degree-zero SH coefficients
    /// in RGB and activated opacity in A. SH coefficients are stored coefficient-major for
    /// each splat: <c>SHs[splat * coefficientCount + coefficient]</c>.
    /// </summary>
    public sealed class GsplatDecodedData
    {
        public int Count;
        public byte SHBands;
        public bool Antialiased;
        public Vector3[] Positions;
        public Vector3[] Scales;
        public Vector4[] Rotations;
        public Vector4[] Colors;
        public Vector3[] SHs;
        public Bounds Bounds;

        /// <summary>
        /// Allocates all canonical arrays for <paramref name="count"/> splats.
        /// </summary>
        public GsplatDecodedData(int count, byte shBands, bool antialiased = false)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count), "Splat count cannot be negative.");
            if (shBands > 4)
                throw new ArgumentOutOfRangeException(nameof(shBands), "SH band count must be between 0 and 4.");

            long shCount = (long)count * GsplatUtils.SHBandsToCoefficientCount(shBands);
            GsplatUtils.EnsureManagedArrayFits(shCount, 12,
                $"Decoded SH data for {count:N0} splats at SH degree {shBands}",
                "Load the file with GsplatRuntimeLoader or the importer, which pack PLY, SPZ and SOG " +
                "splats without this intermediate copy.");

            Count = count;
            SHBands = shBands;
            Antialiased = antialiased;
            Positions = new Vector3[count];
            Scales = new Vector3[count];
            Rotations = new Vector4[count];
            Colors = new Vector4[count];
            SHs = shCount == 0 ? Array.Empty<Vector3>() : new Vector3[shCount];
            Bounds = new Bounds(Vector3.zero, Vector3.zero);
        }

        /// <summary>
        /// Verifies array shape and canonical value invariants before data is handed to an asset.
        /// </summary>
        public void Validate()
        {
            if (Count < 0)
                throw new InvalidDataException("Decoded splat count cannot be negative.");
            if (SHBands > 4)
                throw new InvalidDataException("Decoded SH band count must be between 0 and 4.");

            ValidateLength(Positions, Count, nameof(Positions));
            ValidateLength(Scales, Count, nameof(Scales));
            ValidateLength(Rotations, Count, nameof(Rotations));
            ValidateLength(Colors, Count, nameof(Colors));

            int expectedShCount;
            try
            {
                expectedShCount = checked(Count * GsplatUtils.SHBandsToCoefficientCount(SHBands));
            }
            catch (OverflowException exception)
            {
                throw new InvalidDataException("Decoded SH array length exceeds the supported range.", exception);
            }
            ValidateLength(SHs, expectedShCount, nameof(SHs));

            // Chunked ranges check every element exactly once with the same pure predicate, so
            // valid data produces the same result as the serial loop. On invalid data the
            // reported element may differ (the first failing chunk wins instead of the lowest
            // failing index).
            GsplatParallel.ForRange(Count, (start, end) =>
            {
                for (int i = start; i < end; ++i)
                    ValidateSplat(i, Positions[i], Scales[i], Rotations[i], Colors[i]);
            });

            GsplatParallel.ForRange(SHs.Length, (start, end) =>
            {
                for (int i = start; i < end; ++i)
                    ValidateSHCoefficient(i, SHs[i]);
            });

            ValidateBounds(Bounds);
        }

        // Per-element checks shared with the streaming import sinks, so both paths accept and
        // reject exactly the same data with the same messages.
        internal static void ValidateSplat(int index, Vector3 position, Vector3 scale, Vector4 rotation,
            Vector4 color)
        {
            if (!IsFinite(position))
                throw new InvalidDataException($"Decoded position {index} contains a non-finite value.");
            if (!IsFinite(scale) || scale.x < 0f || scale.y < 0f || scale.z < 0f)
                throw new InvalidDataException($"Decoded linear scale {index} must be finite and non-negative.");
            if (!IsFinite(rotation) || rotation.sqrMagnitude <= 1e-20f)
                throw new InvalidDataException($"Decoded WXYZ rotation {index} is invalid.");
            if (!IsFinite(color) || color.w < 0f || color.w > 1f)
                throw new InvalidDataException(
                    $"Decoded DC/opacity value {index} must be finite with activated alpha in [0, 1].");
        }

        /// <param name="flatIndex">The coefficient's index in <see cref="SHs"/>.</param>
        internal static void ValidateSHCoefficient(long flatIndex, Vector3 coefficient)
        {
            if (!IsFinite(coefficient))
                throw new InvalidDataException($"Decoded SH coefficient {flatIndex} contains a non-finite value.");
        }

        internal static void ValidateBounds(Bounds bounds)
        {
            if (!IsFinite(bounds.center) || !IsFinite(bounds.extents) ||
                bounds.extents.x < 0f || bounds.extents.y < 0f || bounds.extents.z < 0f)
                throw new InvalidDataException("Decoded bounds are invalid.");
        }

        static void ValidateLength<T>(T[] values, int expected, string name)
        {
            if (values == null)
                throw new InvalidDataException($"Decoded {name} array is null.");
            if (values.Length != expected)
                throw new InvalidDataException(
                    $"Decoded {name} array has length {values.Length}; expected {expected}.");
        }

        static bool IsFinite(Vector3 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);
        }

        static bool IsFinite(Vector4 value)
        {
            return IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z) && IsFinite(value.w);
        }

        static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
