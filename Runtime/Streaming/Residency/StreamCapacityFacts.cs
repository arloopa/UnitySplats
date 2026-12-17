// SPDX-License-Identifier: MIT

using System;

namespace Gsplat.Streaming
{
    internal readonly struct BudgetFacts
    {
        internal readonly long CpuLimit, GpuLimit, CpuUsed, GpuUsed, Epoch;

        internal BudgetFacts(long cpuLimit, long gpuLimit, long cpuUsed, long gpuUsed, long epoch = 0)
        {
            if (cpuLimit < 0 || gpuLimit < 0 || cpuUsed < 0 || cpuUsed > cpuLimit ||
                gpuUsed < 0 || gpuUsed > gpuLimit || epoch < 0)
                throw new ArgumentOutOfRangeException(nameof(cpuUsed), "Budget usage must fit both independent limits.");
            CpuLimit = cpuLimit; GpuLimit = gpuLimit; CpuUsed = cpuUsed; GpuUsed = gpuUsed; Epoch = epoch;
        }
    }

    // One workspace is constructed per session. Do not combine independently chosen backend flags.
    // Native players (including mobile) fall back to a managed worker. Web players
    // without native workers advance the same sort across main-thread updates.
    internal enum StreamOrderBackend { ThreadedCpu, WebCooperativeCpu, WebNativeCpu, GpuRadix }

    internal static class StreamOrderBackendNames
    {
        // Acceptance polling can run every frame. Avoid boxing the enum for diagnostics.
        internal static string DiagnosticName(this StreamOrderBackend backend) => backend switch
        {
            StreamOrderBackend.ThreadedCpu => nameof(StreamOrderBackend.ThreadedCpu),
            StreamOrderBackend.WebCooperativeCpu => nameof(StreamOrderBackend.WebCooperativeCpu),
            StreamOrderBackend.WebNativeCpu => nameof(StreamOrderBackend.WebNativeCpu),
            StreamOrderBackend.GpuRadix => nameof(StreamOrderBackend.GpuRadix),
            _ => throw new System.ArgumentOutOfRangeException(nameof(backend))
        };
    }

    internal enum CapacityKind { Impossible, Wait, Partial, Full }
    internal enum CapacityBasis { FloorOnly, NoViewFloorHeadroom, InitialDirect }
    internal enum CapacityBlockKind { None, Coverage, PointIndex, SortPoints, PhysicalSlots, SingleBuffer, Cpu, Gpu }

    internal readonly struct CapacityBlock
    {
        internal readonly CapacityBlockKind Kind;
        internal readonly long Needed, Available;
        internal readonly int AffectedLeaves;
        internal readonly string Unit;

        internal CapacityBlock(CapacityBlockKind kind, long needed, long available, string unit, int leaves)
        {
            Kind = kind; Needed = needed; Available = available; Unit = unit; AffectedLeaves = leaves;
        }

        public override string ToString() => Kind == CapacityBlockKind.None ? "None"
            : $"{Kind}: needed {Needed} {Unit}, available {Available} {Unit}; scope {AffectedLeaves} required leaves";
    }

    // Only C governs sorting; S includes both endpoints of a handoff and slots pinned by old draws.
    // Neither S nor P*K is a user quality target. Once allocated, a session never silently grows these.
    internal readonly struct SessionCaps
    {
        internal readonly int SortPoints, TerminalPages, PhysicalSlots, PageSize;

        internal SessionCaps(int sortPoints, int terminalPages, int physicalSlots, int pageSize)
        {
            if (sortPoints <= 0 || terminalPages <= 0 || physicalSlots < terminalPages || pageSize <= 0 ||
                sortPoints > (long)pageSize * terminalPages || (long)pageSize * physicalSlots > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(sortPoints), "Invalid sort/terminal/physical capacities.");
            SortPoints = sortPoints; TerminalPages = terminalPages; PhysicalSlots = physicalSlots; PageSize = pageSize;
        }
    }

    internal readonly struct CapacityQuote
    {
        internal readonly CapacityKind Kind;
        internal readonly CapacityBasis Basis;
        internal readonly SessionCaps Caps;
        internal readonly CapacityBlock Reason;
        internal readonly long CpuBytes, GpuBytes, WaveBytes;
        internal readonly int QuotedDirectPages;
        internal readonly ulong CutSignature;

        internal CapacityQuote(CapacityKind kind, CapacityBasis basis, SessionCaps caps, CapacityBlock reason,
            long cpuBytes, long gpuBytes, long waveBytes, int directPages = 0, ulong cutSignature = 0)
        {
            Kind = kind; Basis = basis; Caps = caps; Reason = reason;
            CpuBytes = cpuBytes; GpuBytes = gpuBytes; WaveBytes = waveBytes;
            QuotedDirectPages = directPages; CutSignature = cutSignature;
        }

        internal CapacityQuote With(CapacityKind kind, CapacityBasis basis, CapacityBlock reason = default,
            int directPages = 0, ulong cutSignature = 0) =>
            new(kind, basis, Caps, reason, CpuBytes, GpuBytes, WaveBytes, directPages, cutSignature);
    }
}
