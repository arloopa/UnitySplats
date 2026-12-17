// SPDX-License-Identifier: MIT

using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Gsplat
{
    /// <summary>Capability and lifetime requirements for the streamed WebGPU buffer backend.</summary>
    internal static class GsplatWebGpuStreamBackend
    {
        // Unity 6000.3 reports buffer allocation size, not storage binding size. WebGPU's
        // portable limit guarantees at least 128 MiB per binding. Use the smaller limit
        // until the Unity device binding limit can replace this conservative Web-only cap.
        internal const long PortableStorageBindingBytes = 128L * 1024 * 1024;

        /// <summary>Gets the maximum size for one complete storage plane, not a total pool budget.</summary>
        /// <param name="nativeLimit">Unity's device allocation limit in bytes; nonpositive means unavailable.</param>
        /// <returns>The portable per-binding cap clamped to the device's allocation limit, or zero.</returns>
        internal static long GetStoragePlaneLimit(long nativeLimit) =>
            Math.Max(0, Math.Min(nativeLimit, PortableStorageBindingBytes));

        /// <summary>Rejects a Web backend that cannot render and retire immutable streamed cut snapshots safely.</summary>
        /// <param name="shDegree">The source's verified highest spherical-harmonic band, from zero to three.</param>
        /// <param name="orderedBuffer">Whether the renderer supplies its own explicit draw order.</param>
        /// <exception cref="NotSupportedException">An applicable WebGPU feature, buffer limit or pipeline prerequisite is absent.</exception>
        internal static void Validate(int shDegree, bool orderedBuffer)
        {
            string reason = GetUnsupportedReason(SystemInfo.graphicsDeviceType, SystemInfo.graphicsShaderLevel,
                SystemInfo.maxComputeBufferInputsVertex, SystemInfo.supportsInstancing,
                SystemInfo.supportsAsyncGPUReadback, SystemInfo.maxGraphicsBufferSize, shDegree, orderedBuffer);
            if (reason != null) throw new NotSupportedException(reason);
        }

        internal static string GetUnsupportedReason(GraphicsDeviceType device, int shaderLevel, int vertexBindings,
            bool instancing, bool asyncReadback, long nativeLimit, int shDegree, bool orderedBuffer)
        {
            if (device != GraphicsDeviceType.WebGPU)
                return $"Streamed SOG on Web requires WebGPU; the active graphics API is {device}.";
            if ((uint)shDegree > 3) return "WebGPU streamed SOG supports SH degrees 0 through 3.";
            if (!orderedBuffer) return "WebGPU streamed SOG requires an explicit order buffer.";
            if (shaderLevel < 45 || !instancing)
                return "WebGPU streamed SOG requires shader model 4.5 and procedural mesh instancing.";
            int required = GsplatStreamRendererImpl.VertexBindingCount(shDegree, orderedBuffer);
            if (vertexBindings < required)
                return $"WebGPU streamed SH{shDegree} needs {required} vertex-stage storage buffers; this device exposes {vertexBindings}.";
            if (GetStoragePlaneLimit(nativeLimit) == 0)
                return "WebGPU did not expose a usable storage-buffer size limit for streamed SOG.";
            // Unity 6000.3 WebGPU has no async compute. Even when supportsGraphicsFence is true,
            // its AsyncQueueSynchronisation fence cannot be polled on this backend; no fake fence
            // or elapsed-frame count may stand in for a GPU-completed readback.
            if (!asyncReadback)
                return "WebGPU streamed SOG needs asynchronous GPU readback to retire submitted cuts safely.";
            return null;
        }
    }

    /// <summary>One-shot completion using an already retired order entry. Introduced for WebGPU,
    /// also used by native devices on which Unity does not expose a pollable fence.</summary>
    internal sealed class WebGpuStreamReadback
    {
        internal enum State { NotRequested, Pending, Completed, Failed }

        internal State Status { get; private set; }
        internal string Failure { get; private set; }

        /// <summary>Requests one aligned word after the last submitted graphics work for this snapshot.</summary>
        /// <param name="orderedSnapshot">
        /// An initialized order buffer. The caller must prevent any new graph borrow, wait for all
        /// prior borrows to submit or discard, and keep this buffer alive until completion.
        /// </param>
        /// <remarks>
        /// Call on the main PlayerLoop. A repeated call is a no-op, including after an error;
        /// a failed copy is not GPU completion and cannot authorize slot or order reuse.
        /// </remarks>
        internal void Begin(GraphicsBuffer orderedSnapshot)
        {
            if (Status != State.NotRequested) return;
            if (orderedSnapshot == null || !orderedSnapshot.IsValid() || orderedSnapshot.stride != sizeof(uint))
            {
                Fail("A valid 4-byte order buffer is required for GPU retirement.");
                return;
            }

            Status = State.Pending;
            try
            {
                // No CPU reads the ID itself. The successful copy is a queue milestone ordered
                // after the snapshot's last draw. A callback latches success beyond the single
                // frame during which Unity exposes the resulting readback data.
                AsyncGPUReadback.Request(orderedSnapshot, sizeof(uint), 0, OnReadback);
            }
            catch (Exception e) when (e is InvalidOperationException || e is ArgumentException || e is NotSupportedException)
            {
                Fail($"Stream order retirement could not request GPU completion: {e.Message}");
            }
        }

        void OnReadback(AsyncGPUReadbackRequest request)
        {
            if (request.hasError)
                Fail("Stream order retirement failed during GPU readback; device loss or a driver error may have occurred.");
            else
                Status = State.Completed;
        }

        void Fail(string message)
        {
            Failure = message;
            Status = State.Failed;
        }
    }
}
