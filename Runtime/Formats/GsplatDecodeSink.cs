// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using UnityEngine;

namespace Gsplat
{
    /// <summary>
    /// Receives decoded splats from a format reader one at a time. Readers that write through a
    /// sink let the destination asset pack each splat straight into its final storage, instead of
    /// first holding the whole file in a full-precision <see cref="GsplatDecodedData"/> copy
    /// (about 236 bytes per splat at SH degree 3, with SH alone in a single array).
    /// </summary>
    internal interface IGsplatDecodeSink
    {
        /// <summary>
        /// True when <see cref="SetSplat"/> and <see cref="SetSH"/> tolerate concurrent calls for
        /// distinct indices, so a reader may decode splat ranges on several workers. Sinks that
        /// share mutable scratch between splats must leave this false.
        /// </summary>
        bool SupportsParallelWrites { get; }

        /// <summary>Called once, before any splat, with the file's splat count and SH layout.</summary>
        void Begin(int count, byte shBands, bool antialiased);

        /// <summary>
        /// Stores one splat in Unity coordinates: linear scale, normalized WXYZ rotation, and
        /// raw degree-zero SH in RGB with activated opacity in A.
        /// </summary>
        void SetSplat(int index, Vector3 position, Vector3 scale, Vector4 rotation, Vector4 color);

        /// <summary>
        /// Stores one splat's higher-order SH coefficients, coefficient-major and already in Unity
        /// coordinates. Called only when <c>shBands</c> is above zero; the span holds exactly
        /// <see cref="GsplatUtils.SHBandsToCoefficientCount"/> entries.
        /// </summary>
        void SetSH(int index, ReadOnlySpan<Vector3> coefficients);

        /// <summary>Called once after every splat has been stored.</summary>
        void End(Bounds bounds);
    }

    /// <summary>Collects a reader's output into <see cref="GsplatDecodedData"/> for the public reader APIs.</summary>
    internal sealed class GsplatDecodedDataSink : IGsplatDecodeSink
    {
        int m_coefficientCount;

        public bool SupportsParallelWrites => true;

        public GsplatDecodedData Result { get; private set; }

        public void Begin(int count, byte shBands, bool antialiased)
        {
            Result = new GsplatDecodedData(count, shBands, antialiased);
            m_coefficientCount = GsplatUtils.SHBandsToCoefficientCount(shBands);
        }

        public void SetSplat(int index, Vector3 position, Vector3 scale, Vector4 rotation, Vector4 color)
        {
            Result.Positions[index] = position;
            Result.Scales[index] = scale;
            Result.Rotations[index] = rotation;
            Result.Colors[index] = color;
        }

        public void SetSH(int index, ReadOnlySpan<Vector3> coefficients) =>
            coefficients.CopyTo(Result.SHs.AsSpan(index * m_coefficientCount, m_coefficientCount));

        public void End(Bounds bounds) => Result.Bounds = bounds;
    }

    /// <summary>
    /// Fallback for asset types without a streaming sink: buffers the whole file, then calls
    /// <see cref="GsplatAsset.LoadFromDecoded"/>.
    /// </summary>
    internal sealed class GsplatBufferedDecodeSink : IGsplatDecodeSink
    {
        readonly GsplatAsset m_asset;
        readonly ProgressCallback m_progress;
        readonly GsplatDecodedDataSink m_buffer = new();

        public bool SupportsParallelWrites => m_buffer.SupportsParallelWrites;

        public GsplatBufferedDecodeSink(GsplatAsset asset, ProgressCallback progress)
        {
            m_asset = asset;
            m_progress = progress;
        }

        public void Begin(int count, byte shBands, bool antialiased) => m_buffer.Begin(count, shBands, antialiased);

        public void SetSplat(int index, Vector3 position, Vector3 scale, Vector4 rotation, Vector4 color) =>
            m_buffer.SetSplat(index, position, scale, rotation, color);

        public void SetSH(int index, ReadOnlySpan<Vector3> coefficients) => m_buffer.SetSH(index, coefficients);

        public void End(Bounds bounds)
        {
            m_buffer.End(bounds);
            m_progress?.Invoke("Packing Unity splat asset", 0f);
            m_asset.LoadFromDecoded(m_buffer.Result, m_progress);
        }
    }
}
