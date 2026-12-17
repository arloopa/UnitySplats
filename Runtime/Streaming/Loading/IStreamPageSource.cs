// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Gsplat.Streaming
{
    internal enum StreamReadKind : byte { RawFile, BakedBlock }
    internal enum StreamJobAffinity : byte { WorkerOnly, UnityMainThread }

    internal readonly struct StreamReadUnit : IEquatable<StreamReadUnit>, IComparable<StreamReadUnit>
    {
        internal readonly StreamReadKind Kind;
        internal readonly int Index;

        internal StreamReadUnit(StreamReadKind kind, int index)
        {
            if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
            Kind = kind;
            Index = index;
        }

        internal static StreamReadUnit Raw(int file) => new(StreamReadKind.RawFile, file);

        /// <summary>Compares the logical read kind and index, never a physical slot or path.</summary>
        public bool Equals(StreamReadUnit other) => Kind == other.Kind && Index == other.Index;
        public override bool Equals(object obj) => obj is StreamReadUnit other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Kind, Index);

        /// <summary>Provides stable diagnostic ordering independent of the order workers finish.</summary>
        public int CompareTo(StreamReadUnit other) => Kind == other.Kind ? Index.CompareTo(other.Index) : Kind.CompareTo(other.Kind);
        public override string ToString() => $"{Kind}[{Index}]";
    }

    internal readonly struct StreamDrawProfile
    {
        internal readonly byte ShDegree;
        internal readonly bool Antialiased;

        internal StreamDrawProfile(byte shDegree, bool antialiased)
        {
            ShDegree = shDegree;
            Antialiased = antialiased;
        }
    }

    internal sealed class StreamSourceOpen
    {
        internal readonly StreamCatalog Catalog;
        internal readonly StreamDrawProfile Profile;
        internal readonly IReadOnlyDictionary<StreamReadUnit, string> InitialFailures;

        internal StreamSourceOpen(StreamCatalog catalog, StreamDrawProfile profile,
            IReadOnlyDictionary<StreamReadUnit, string> initialFailures)
        {
            Catalog = catalog;
            Profile = profile;
            InitialFailures = initialFailures;
        }
    }

    /// <summary>Transport diagnostics shared by the two Unity-thread readers.</summary>
    internal interface IStreamReadRun : IStreamInputSource
    {
        /// <summary>Session-local transport for debug counters, never shared between sources.</summary>
        UriStreamSource Transport { get; }
    }

    /// <summary>Returns prepared logical pages to the one shared session; never reserves slots or touches the GPU.</summary>
    internal interface IStreamPageSource : IDisposable
    {
        /// <summary>WorkerOnly tasks never depend on another main-thread update to finish.</summary>
        StreamJobAffinity Affinity { get; }
        /// <summary>Opens and validates a bounded catalog/profile; cancellation does not transfer ownership.</summary>
        Task<StreamSourceOpen> OpenAsync(CancellationToken ct);
        /// <summary>Maps a catalog page to its read batch unit, without I/O after a successful open.</summary>
        StreamReadUnit ReadUnitFor(PageKey key);
        /// <summary>Returns the maximum charged scratch and prepared-page bytes for a positive bounded wave.</summary>
        long WaveBytes(int pageCapacity, int requestedPages);
        /// <summary>Returns one complete homogeneous batch, or faults without transferring any page.</summary>
        Task<PreparedStreamPage[]> ReadBatchAsync(StreamReadUnit unit, IReadOnlyList<PageKey> keys, CancellationToken ct);
        /// <summary>Idempotently aborts this source's outstanding main-thread network operation, if any.</summary>
        void AbortPendingOnMainThread();
    }
}
