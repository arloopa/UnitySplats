// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;

namespace Gsplat
{
    /// <summary>
    /// Controls CPU parallelism used by the format decoders (SOG, PLY, SPZ) and the Spark
    /// packer. Parallel and serial decoding produce bit-identical output; only the iteration
    /// order across chunks changes.
    /// </summary>
    public static class GsplatDecodeOptions
    {
        /// <summary>
        /// When true (the default), decoders split independent work — WebP image decoding and
        /// per-splat decoding/packing — across thread-pool workers. Set to false to force serial
        /// decoding, for example on devices where CPU contention with the render thread matters
        /// more than load time. Platforms without real threading (WebGL players) always decode
        /// serially regardless of this setting.
        /// </summary>
        public static bool UseParallelDecode = true;

        /// <summary>
        /// Upper bound for the number of decode workers. 0 (the default) picks
        /// min(ProcessorCount - 1, 16) with a minimum of 1, leaving headroom for Unity's main
        /// and render threads. Values below 1 are clamped to 1.
        /// </summary>
        public static int MaxDecodeWorkers = 0;

        /// <summary>False on platforms where managed threading is unavailable (WebGL players).</summary>
        internal static bool ThreadingAvailable
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return false;
#else
                return true;
#endif
            }
        }

        /// <summary>Worker count to use for one decode, or 1 when decoding must stay serial.</summary>
        internal static int ResolveWorkerCount()
        {
            if (!UseParallelDecode || !ThreadingAvailable)
                return 1;
            int configured = MaxDecodeWorkers;
            if (configured > 0)
                return configured;
            int cores;
            try
            {
                cores = Environment.ProcessorCount;
            }
            catch
            {
                cores = 1;
            }
            return Math.Clamp(cores - 1, 1, 16);
        }
    }
}