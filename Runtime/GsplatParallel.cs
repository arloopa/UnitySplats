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

        // How often the calling thread reports progress while workers run a parallel range.
        const int k_ProgressIntervalMs = 50;

        /// <summary>Worker count for this decode, or 1 when decoding must stay serial.</summary>
        internal static int MaxWorkers => GsplatDecodeOptions.ResolveWorkerCount();

        /// <summary>
        /// Runs <paramref name="body"/>(start, end) over [0, count) in chunks, on thread-pool
        /// workers when <paramref name="allowParallel"/> is true and parallel decoding is enabled.
        /// Exceptions are rethrown unwrapped (first one wins).
        /// <para>
        /// <paramref name="progress"/> is only ever invoked on the calling thread, as in the serial
        /// path: callers such as the asset importer pass callbacks that must run on Unity's main
        /// thread (<c>EditorUtility.DisplayProgressBar</c>). Workers only count completed
        /// elements; the calling thread polls that count while it waits.
        /// </para>
        /// </summary>
        internal static void ForRange(int count, Action<int, int> body,
            ProgressCallback progress = null, string progressLabel = null, int chunkSize = DefaultChunkSize,
            bool allowParallel = true)
        {
            if (count <= 0) return;
            if (chunkSize <= 0) chunkSize = DefaultChunkSize;
            int chunks = (int)(((long)count + chunkSize - 1) / chunkSize);
            int workers = allowParallel ? MaxWorkers : 1;
            if (chunks == 1 || workers <= 1)
            {
                for (int start = 0; start < count; start += chunkSize)
                {
                    int end = (int)Math.Min(count, (long)start + chunkSize);
                    body(start, end);
                    progress?.Invoke(progressLabel, end / (float)count);
                }
                return;
            }

            var options = new ParallelOptions { MaxDegreeOfParallelism = workers };
            if (progress == null)
            {
                // No progress to report: the calling thread joins the loop as one of the workers.
                try
                {
                    Parallel.For(0, chunks, options, chunk =>
                    {
                        int start = chunk * chunkSize;
                        body(start, (int)Math.Min(count, (long)start + chunkSize));
                    });
                }
                catch (AggregateException aggregate)
                {
                    ExceptionDispatchInfo.Capture(aggregate.Flatten().InnerExceptions[0]).Throw();
                }
                return;
            }

            int completed = 0;
            int stopRequested = 0;
            Task loop = Task.Run(() => Parallel.For(0, chunks, options, (chunk, state) =>
            {
                if (Volatile.Read(ref stopRequested) != 0)
                {
                    state.Stop();
                    return;
                }
                int start = chunk * chunkSize;
                int end = (int)Math.Min(count, (long)start + chunkSize);
                body(start, end);
                Interlocked.Add(ref completed, end - start);
            }));

            while (!WaitQuietly(loop, k_ProgressIntervalMs))
            {
                try
                {
                    progress(progressLabel, Volatile.Read(ref completed) / (float)count);
                }
                catch
                {
                    // Never return while workers may still be writing: stop them, wait, then
                    // surface the callback's exception.
                    Volatile.Write(ref stopRequested, 1);
                    WaitQuietly(loop, Timeout.Infinite);
                    throw;
                }
            }

            if (loop.Exception != null)
                ExceptionDispatchInfo.Capture(loop.Exception.Flatten().InnerExceptions[0]).Throw();
            progress(progressLabel, 1f);
        }

        // Waits for the task without throwing; a faulted task counts as finished.
        static bool WaitQuietly(Task task, int milliseconds)
        {
            try
            {
                return task.Wait(milliseconds);
            }
            catch (AggregateException)
            {
                return true;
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