// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;

namespace Gsplat.Streaming
{
    /// <summary>Monotonic session counters and bounded timing samples, independent of which cameras draw.</summary>
    internal sealed class LocalStreamDiagnostics
    {
        static readonly double TimestampToMs = 1000.0 / Stopwatch.Frequency;
        const double IntervalMs = 1000;
        double m_nextReport;
        int m_reportHash;
        bool m_reported;

        internal long CatalogReads, RequestStarts, RequestedPages, Uploaded, SortStarts, Publishes, StaleSorts,
            RingWaits, PressureEvictions;
        internal double MaxPrepareMs, MaxUploadMs, MaxSortMs, MaxOrderWaitMs;
        internal string OpenBasis;
        internal int QuotedDirectPages;
        internal long BlockedRuns, RecentRereads, EvictionOverwrites;
        internal readonly long[] ReadChoices = new long[(int)StreamReadChoice.PreferRaw + 1];
        // A bounded history gives a lower bound on pressure rereads without retaining a catalog-sized map.
        const int History = 64;
        PageKey?[] m_evicted;
        int m_nextEviction;

        internal void RememberEviction(PageKey key)
        {
            m_evicted ??= new PageKey?[History];
            if (m_evicted[m_nextEviction].HasValue) ++EvictionOverwrites;
            m_evicted[m_nextEviction] = key;
            m_nextEviction = (m_nextEviction + 1) % History;
        }

        internal void RecordDispatch(StreamReadChoice choice, PageKey[] keys, StreamReadIntent original,
            long view, long target, long commit, long ticket, LodView camera)
        {
            ++ReadChoices[(int)choice];
            if (m_evicted != null)
                foreach (var key in keys)
                    for (int i = 0; i < History; ++i)
                        if (m_evicted[i] is PageKey prior && prior.Equals(key))
                        {
                            ++RecentRereads;
                            m_evicted[i] = null;
                            break;
                        }
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            Decisions[CompletedReads % History] = (choice, original, keys[0], view, target, commit, ticket,
                camera.CameraPosition, camera.CameraForward, Now);
#endif
        }

        internal long Count(StreamReadChoice choice) => ReadChoices[(int)choice];

#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
        // Keep replay data bounded and session-local. Counts are cumulative so a debugger can
        // compare adjacent waves without allocating strings or capturing signed URLs.
        internal readonly (StreamReadUnit Unit, int Pages, bool More, int Uploaded, long Bytes, long Decodes,
            long Hits, long Drops)[] Reads = new (StreamReadUnit, int, bool, int, long, long, long, long)[History];
        internal readonly (StreamReadChoice Choice, StreamReadIntent Original, PageKey Head, long View,
            long Target, long Commit, long Ticket, UnityEngine.Vector3 Position, UnityEngine.Vector3 Forward,
            double Started)[] Decisions = new (StreamReadChoice, StreamReadIntent, PageKey, long, long, long,
                long, UnityEngine.Vector3, UnityEngine.Vector3, double)[History];
        internal readonly (long DecodeTicks, double Finished)[] Timings = new (long, double)[History];
        internal long CompletedReads;

        internal void RecordRead(StreamReadUnit unit, int pages, bool more, int uploaded, UriStreamSource source)
        {
            Timings[CompletedReads % History] = (source.DecodeTicks, Now);
            Reads[CompletedReads++ % Reads.Length] = (unit, pages, more, uploaded, source.ResponseBytes - source.OpenBytes,
                source.Decodes, source.Reuses, source.BudgetDrops);
        }
#endif

        internal static double Now => Stopwatch.GetTimestamp() * TimestampToMs;

        internal void RecordPrepare(double elapsed) => MaxPrepareMs = Math.Max(MaxPrepareMs, elapsed);
        internal void RecordSort(double elapsed) => MaxSortMs = Math.Max(MaxSortMs, elapsed);
        internal void RecordOrderWait(double elapsed) => MaxOrderWaitMs = Math.Max(MaxOrderWaitMs, elapsed);

        internal void RecordUpload(int count, double elapsed)
        {
            Uploaded += count;
            MaxUploadMs = Math.Max(MaxUploadMs, elapsed);
        }

        internal bool CanReport(int stateHash)
        {
            double now = Now;
            if (m_reported && (m_reportHash == stateHash || now < m_nextReport))
                return false;
            m_reported = true;
            m_reportHash = stateHash;
            m_nextReport = now + IntervalMs;
            return true;
        }
    }
}
