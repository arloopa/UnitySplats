// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Gsplat.Streaming
{
    // One account per Play or Preview domain. Unity resumes awaitables in callback order,
    // so a deferred reader keeps its place even if another reader resumes first next frame.
    internal sealed class StreamPreparationBudget
    {
        internal readonly struct Step : IDisposable
        {
            readonly StreamPreparationBudget m_budget;
            readonly long m_start;

            internal Step(StreamPreparationBudget budget)
            {
                m_budget = budget;
                m_start = budget == null ? 0 : Stopwatch.GetTimestamp();
            }

            /// <inheritdoc/>
            public void Dispose() => m_budget?.Charge(Stopwatch.GetTimestamp() - m_start);
        }

        internal static readonly long TicksPerFrame = Math.Max(1, Stopwatch.Frequency / 1000);
        const int MaxSteps = 24; // One full eight-page SH wave, even on a coarse timer.
        readonly List<object> m_waiters = new();
        long m_used;
        int m_frame, m_steps;

#if UNITY_EDITOR
        // Scene views can repaint less often than the preview update pump.
        internal int PreviewFrame { get; private set; }
        internal void AdvancePreview() => ++PreviewFrame;
#endif

        internal bool TryBegin(object owner, int frame, bool hashing = false)
        {
            if (m_frame != frame)
            {
                m_frame = frame;
                m_used = 0;
                m_steps = 0;
            }

            long limit = TicksPerFrame;
#if !UNITY_WEBGL || UNITY_EDITOR
            // Native players already copied a wave without inter-page waits. At 1 ms the
            // SHA path regressed in D3D12 replay. Only hash admission gets the extra half
            // millisecond; every source still charges the same elapsed time and step count.
            if (hashing) limit += TicksPerFrame / 2;
#endif
            if (m_used >= limit || m_steps >= MaxSteps ||
                m_waiters.Count != 0 && !ReferenceEquals(m_waiters[0], owner))
            {
                if (!m_waiters.Contains(owner)) m_waiters.Add(owner);
                return false;
            }
            if (m_waiters.Count != 0) m_waiters.RemoveAt(0);
            ++m_steps;
            return true;
        }

        // Preparation steps are synchronous and indivisible. Charge overshoot to this frame only.
        internal void Charge(long ticks) => m_used += Math.Max(0, ticks);

        internal void Withdraw(object owner) => m_waiters.Remove(owner);
    }
}
