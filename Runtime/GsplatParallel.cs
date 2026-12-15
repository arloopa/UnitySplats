// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Gsplat
{
    /// <summary>
    /// Chunked data-parallel helpers used by the decoders and packers. Work is split into
    /// contiguous ranges so per-element code stays identical to the serial version (results are
    /// bit-exact); only the iteration order across chunks changes. Worker counts come from
    /// <see cref="GsplatDecodeOptions"/>; a count of 1 (or a single chunk) runs the plain serial
    /// loop.
    /// </summary>
    internal static class GsplatParallel
    {
        public const int DefaultChunkSize = 16384;

        /// <summary>Worker count for this decode, or 1 when decoding must stay serial.</summary>
        internal static int MaxWorkers => GsplatDecodeOptions.ResolveWorkerCount();

        /// <summary>
        /// Runs <paramref name="body"/>(start, end) over [0, count) in chunks. Exceptions are
        /// rethrown unwrapped (first one wins). Progress is reported after each chunk.
        /// </summary>
        internal static void ForRange(int count, Action<int, int> body,
            ProgressCallback progress = null, string progressLabel = null, int chunkSize = DefaultChunkSize)
        {
            if (count <= 0) return;
            if (chunkSize <= 0) chunkSize = DefaultChunkSize;
            int chunks = (count + chunkSize - 1) / chunkSize;
            int workers = MaxWorkers;
            if (chunks == 1 || workers <= 1)
            {
                for (int start = 0; start < count; start += chunkSize)
                {
                    int end = Math.Min(count, start + chunkSize);
                    body(start, end);
                    progress?.Invoke(progressLabel, end / (float)count);
                }
                return;
            }

            int done = 0;
            try
            {
                Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = workers }, chunk =>
                {
                    int start = chunk * chunkSize;
                    int end = Math.Min(count, start + chunkSize);
                    body(start, end);
                    if (progress != null)
                    {
                        int completed = Interlocked.Add(ref done, end - start);
                        progress(progressLabel, completed / (float)count);
                    }
                });
            }
            catch (AggregateException aggregate)
            {
                ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
            }
        }

        /// <summary>
        /// Runs independent actions concurrently when parallel decoding is enabled, rethrowing
        /// the first failure unwrapped; otherwise runs them in order.
        /// </summary>
        internal static void Invoke(params Action[] actions)
        {
            if (actions == null || actions.Length == 0) return;
            if (MaxWorkers <= 1)
            {
                foreach (Action action in actions) action();
                return;
            }
            try
            {
                Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = MaxWorkers }, actions);
            }
            catch (AggregateException aggregate)
            {
                ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
            }
        }
    }
}