// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Gsplat.Streaming
{
    /// <summary>Quotes one immutable packed page layout without touching a camera, a lease, or a GPU resource.</summary>
    internal static class StreamCapacityPlanner
    {
        internal const int MaxWavePages = 8;
        const long DecodeScratch = 48L * 1024 * 1024;

        // Preserve the headroom outside the original largest group (scales, quats, sh0 and one
        // compressed input). Spare page slots are never additional decode storage.
        internal static long RawBufferLimit(long waveBudget)
        {
            const long originalPeak = LocalStreamSource.MaxImageBytes + 3L * LocalStreamSource.MaxRgbaBytes;
            return waveBudget >= DecodeScratch ? originalPeak : 0;
        }

        internal static long DecodeWaveBytes(int pageSize, int pages) => DecodeWaveBytes(pageSize, pages, 0);

        internal static long DecodeWaveBytes(int pageSize, int pages, byte degree)
        {
            if (pageSize <= 0 || pages < 1 || pages > MaxWavePages)
                throw new ArgumentOutOfRangeException(nameof(pages));
            // LocalStreamSource bounds the expanded WebP and input shard. Prepared pages coexist
            // with that scratch until upload; no second shared-budget reservation is permitted.
            long page = SogStreamPageHeaderCodec.HeaderSize + (long)SogStreamRawPagePacker.PointStride(degree) * pageSize;
            return checked(DecodeScratch + pages * page);
        }

        readonly struct Limits
        {
            internal readonly long Cpu, Gpu, SingleBuffer;
            internal readonly int SortPoints, Slots, Leaves;
            internal readonly StreamOrderBackend OrderBackend;
            internal readonly int NativeWebContextBytes;
            internal readonly byte ShDegree;
            internal readonly Func<int, int, long> WaveBytes;

            internal Limits(long cpu, long gpu, long singleBuffer, int sortPoints, int slots, int leaves,
                StreamOrderBackend orderBackend, Func<int, int, long> waveBytes, int nativeWebContextBytes, byte shDegree)
            {
                Cpu = cpu; Gpu = gpu; SingleBuffer = singleBuffer; SortPoints = sortPoints; Slots = slots;
                Leaves = leaves; OrderBackend = orderBackend; NativeWebContextBytes = nativeWebContextBytes;
                WaveBytes = waveBytes; ShDegree = shDegree;
            }

            internal CapacityQuote Refuse(CapacityBlockKind kind, long need, long have, string unit) =>
                new(CapacityKind.Impossible, CapacityBasis.FloorOnly, default,
                    new CapacityBlock(kind, need, have, unit, Leaves), 0, 0, 0);
        }

        static CapacityQuote Measure(long c, int k, int s, int p, in Limits limit)
        {
            if (c <= 0 || c > limit.SortPoints)
                return limit.Refuse(CapacityBlockKind.SortPoints, Math.Max(c, 1), limit.SortPoints, "points");
            if (k < 1 || s < k || c > (long)k * p)
                return limit.Refuse(CapacityBlockKind.PhysicalSlots, Math.Max(k, (c - 1) / p + 1), s, "pages");
            if (s > limit.Slots)
                return limit.Refuse(CapacityBlockKind.PhysicalSlots, s, limit.Slots, "pages");
            long physical = checked((long)p * s);
            if (physical > int.MaxValue)
                return limit.Refuse(CapacityBlockKind.PointIndex, physical, int.MaxValue, "points");
            long plane = checked(physical * GsplatStreamRendererImpl.LargestPlaneStride(limit.ShDegree));
            if (plane > limit.SingleBuffer)
                return limit.Refuse(CapacityBlockKind.SingleBuffer, plane, limit.SingleBuffer, "bytes");
            // Each adapter prepays a whole wave with the pool. Raw keeps its existing decoder charge;
            // baked byte readers can supply a smaller bounded model without changing pool selection.
            int wavePages = Math.Min(s, MaxWavePages);
            long wave = limit.WaveBytes?.Invoke(p, wavePages) ?? DecodeWaveBytes(p, wavePages, limit.ShDegree);
            if (wave <= 0) throw new ArgumentOutOfRangeException(nameof(limit), "Wave reservation must be positive.");
            long gpu, cpu;
            if (limit.OrderBackend == StreamOrderBackend.GpuRadix)
            {
                // Unlike the CPU publication ring, the GPU cache holds only the selected C indices
                // per camera role. Charge the radix scratch and immutable cut spans up front;
                // no CPU center mirror is allocated and capacity failure cannot select CPU sorting.
                gpu = checked(physical * SogStreamRawPagePacker.PointStride(limit.ShDegree) + GsplatStreamGpuOrder.OutputBytes((int)c) +
                    GsplatStreamGpuOrder.WorkspaceBytes((int)c));
                cpu = checked(wave + GsplatStreamGpuOrder.CpuDescriptorsBytes((int)c, p, limit.Leaves,
                    GsplatStreamRendererImpl.MaxGpuRetainedCuts));
            }
            else
            {
                // All CPU paths keep one page-center mirror and the same three GPU order buffers.
                // Native Web borrows those centers; only its exact radix context and page spans
                // replace the cooperative workspace, rather than paying for both or copying centers again.
                gpu = GsplatStreamRendererImpl.GetGpuBytes(p, s, limit.ShDegree);
                long workspace = limit.OrderBackend switch
                {
                    StreamOrderBackend.WebNativeCpu => WebNativeStreamOrder.WorkspaceBytes((int)c, p, limit.Leaves,
                        limit.NativeWebContextBytes),
                    StreamOrderBackend.WebCooperativeCpu => WebStreamCpuOrder.WorkspaceBytes((int)c),
                    _ => StreamCpuOrder.WorkspaceBytes((int)c)
                };
                // Higher-band color is a draw attribute. CPU depth sorting still mirrors only float3 centers.
                cpu = checked(physical * 12L + workspace + wave);
            }
            if (gpu > limit.Gpu) return limit.Refuse(CapacityBlockKind.Gpu, gpu, limit.Gpu, "bytes");
            if (cpu > limit.Cpu) return limit.Refuse(CapacityBlockKind.Cpu, cpu, limit.Cpu, "bytes");
            return new CapacityQuote(CapacityKind.Full, CapacityBasis.FloorOnly,
                new SessionCaps((int)c, k, s, p), default, cpu, gpu, wave);
        }

        // Compatibility for established pure tests; the actual session describes precisely one backend.
        internal static CapacityQuote Quote(StreamCatalog catalog, CoverageFloor floor, int targetSplats,
            IReadOnlyList<LodView> views, long maxGraphicsBufferBytes, BudgetFacts budget, long catalogBytes,
            int maxSortPoints = int.MaxValue, bool allowHeadroom = true, int maxPhysicalSlots = int.MaxValue,
            bool webTimeSlicedSort = false, bool gpuWaveSort = false, Func<int, int, long> waveBytes = null) =>
            Quote(catalog, floor, targetSplats, views, maxGraphicsBufferBytes, budget, catalogBytes,
                gpuWaveSort ? StreamOrderBackend.GpuRadix :
                webTimeSlicedSort ? StreamOrderBackend.WebCooperativeCpu : StreamOrderBackend.ThreadedCpu,
                maxSortPoints, allowHeadroom, maxPhysicalSlots, waveBytes);

        /// <summary>Prices a fixed session pool and one guaranteed decode wave. This is not a declaration
        /// that a splat was uploaded, that a camera exists, or that the user's quality target is reachable.</summary>
        /// <param name="catalog">Normalized source; the floor and candidate views must use its coordinate frame.</param>
        /// <param name="floor">Full manifest coverage facts built for this catalog and page size.</param>
        /// <param name="targetSplats">Positive quality request, never a reason to truncate the full coarse floor.</param>
        /// <param name="views">Initial applicable views, or null/empty for a camera-independent one-hop quote.</param>
        /// <param name="maxGraphicsBufferBytes">Maximum bytes for one physical plane, not total device memory.</param>
        /// <param name="budget">Snapshot of this application's shared accounts; no bytes are acquired here.</param>
        /// <param name="catalogBytes">CPU bytes already billed for this source, included in budget.CpuUsed.</param>
        /// <param name="maxSortPoints">Independent hard point limit; zero means no safe sort workspace.</param>
        /// <param name="allowHeadroom">False when other outstanding openers must get necessary resources first.</param>
        /// <param name="maxPhysicalSlots">Independent hard bound on slots including old and borrowed mappings.</param>
        /// <param name="orderBackend">The one workspace planned for this pool; a fallback needs a fresh quote.</param>
        /// <param name="waveBytes">Positive monotone bounded byte charge; null keeps existing raw decode accounting.</param>
        /// <param name="nativeWebContextBytes">Positive WASM context size reported by the native plugin, required only for native Web.</param>
        /// <param name="inputHeadroom">CPU bytes protected only during optional layout growth. Zero disables the guard.</param>
        /// <param name="shDegree">Verified stream degree (0–3); higher bands add physical planes, not sort keys.</param>
        /// <returns>Full/Partial quotes can be committed; Wait reports a feasible necessary package blocked by
        /// other live leases; Impossible cannot buy any safe package. CPU bytes exclude the existing catalog.</returns>
        /// <exception cref="ArgumentException">Input capacities, charged bytes, catalog or view facts are invalid.</exception>
        internal static CapacityQuote Quote(StreamCatalog catalog, CoverageFloor floor, int targetSplats,
            IReadOnlyList<LodView> views, long maxGraphicsBufferBytes, BudgetFacts budget, long catalogBytes,
            StreamOrderBackend orderBackend, int maxSortPoints = int.MaxValue, bool allowHeadroom = true,
            int maxPhysicalSlots = int.MaxValue, Func<int, int, long> waveBytes = null,
            int nativeWebContextBytes = 0, byte shDegree = 0, long inputHeadroom = 0)
        {
            if (shDegree > 3) throw new ArgumentOutOfRangeException(nameof(shDegree));
            if ((uint)orderBackend > (uint)StreamOrderBackend.GpuRadix)
                throw new ArgumentOutOfRangeException(nameof(orderBackend));
            if (nativeWebContextBytes < 0 || orderBackend == StreamOrderBackend.WebNativeCpu && nativeWebContextBytes == 0)
                throw new ArgumentOutOfRangeException(nameof(nativeWebContextBytes),
                    "Native workspace must use the verified plugin context size.");
            if (catalog == null || floor == null) throw new ArgumentNullException(catalog == null ? nameof(catalog) : nameof(floor));
            if (!ReferenceEquals(floor.Catalog, catalog))
                throw new ArgumentException("The capacity floor belongs to another catalog.", nameof(floor));
            if (targetSplats < 1 || maxSortPoints < 0 || maxPhysicalSlots < 0 || catalogBytes < 0 || catalogBytes > budget.CpuUsed ||
                floor.PageSize <= 0 || maxGraphicsBufferBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(targetSplats), "Invalid quality, hardware or charged catalog facts.");

            // Evaluate the same package against two accounts. 'Alone' retains this catalog, not other
            // sessions. A temporary shortfall must wait, never permanently shrink a newly opened pool.
            var alone = new Limits(budget.CpuLimit - catalogBytes, budget.GpuLimit, maxGraphicsBufferBytes,
                maxSortPoints, maxPhysicalSlots, floor.RequiredLeaves, orderBackend, waveBytes, nativeWebContextBytes, shDegree);
            var now = new Limits(budget.CpuLimit - budget.CpuUsed, budget.GpuLimit - budget.GpuUsed,
                maxGraphicsBufferBytes, maxSortPoints, maxPhysicalSlots, floor.RequiredLeaves, orderBackend, waveBytes, nativeWebContextBytes, shDegree);
            int p = floor.PageSize, pages = floor.Cost.PageRefs.Count;
            long points = floor.PointSum;
            if (pages == 0 || points == 0)
                return alone.Refuse(CapacityBlockKind.Coverage, floor.RequiredLeaves, 0, "leaves");

            CapacityQuote hardFloor = Measure(points, pages, pages, p, alone);
            if (hardFloor.Kind == CapacityKind.Impossible)
            {
                CapacityQuote partial = BestPartial(floor, alone);
                if (partial.Kind == CapacityKind.Impossible) return partial;
                var caps = partial.Caps;
                CapacityQuote live = Measure(caps.SortPoints, caps.TerminalPages, caps.PhysicalSlots, p, now);
                return live.Kind == CapacityKind.Impossible
                    ? partial.With(CapacityKind.Wait, CapacityBasis.FloorOnly, live.Reason)
                    : partial.With(CapacityKind.Partial, CapacityBasis.FloorOnly, hardFloor.Reason);
            }

            CapacityQuote baseline = Measure(points, pages, pages, p, now);
            if (baseline.Kind == CapacityKind.Impossible)
                return hardFloor.With(CapacityKind.Wait, CapacityBasis.FloorOnly, baseline.Reason);
            if (!floor.IsComplete)
            {
                int covered = 0;
                foreach (var m in floor.Members)
                    covered += floor.RequiredPrefix[m.LeafEnd] - floor.RequiredPrefix[m.LeafStart];
                return baseline.With(CapacityKind.Partial, CapacityBasis.FloorOnly,
                    new CapacityBlock(CapacityBlockKind.Coverage, floor.RequiredLeaves, covered,
                        "leaves", floor.RequiredLeaves - covered));
            }

            bool initialView = views != null && views.Count != 0;
            // The oldest affordable necessary packages take priority over optional headroom.
            if (points > targetSplats || !allowHeadroom)
                return baseline.With(CapacityKind.Full, initialView ? CapacityBasis.FloorOnly :
                    CapacityBasis.NoViewFloorHeadroom);
            // Optional input may reduce speculative expansion only. Full coverage, partial
            // fallback and admission of a parked session were priced against the hard limits.
            var unguarded = now;
            if (inputHeadroom > 0)
                now = new Limits(Math.Max(baseline.CpuBytes, now.Cpu - inputHeadroom), now.Gpu,
                    maxGraphicsBufferBytes, maxSortPoints, maxPhysicalSlots, floor.RequiredLeaves,
                    orderBackend, waveBytes, nativeWebContextBytes, shDegree);
            long maxLeafPoints = 0;
            foreach (StreamLeaf leaf in catalog.Leaves)
            {
                int largest = 0;
                foreach (StreamLodRange lod in leaf.Lods)
                    if (lod.IsPresent) largest = Math.Max(largest, lod.Count);
                maxLeafPoints = checked(maxLeafPoints + largest);
            }
            long want = Math.Min(maxLeafPoints, Math.Max(points, (long)targetSplats));
            if (!initialView) return QuoteNoView(catalog, floor, want, baseline, now);
            var selected = QuoteView(catalog, floor, targetSplats, views, want, baseline, now);
            // A cache is useless if the only reachable initial handoff no longer fits.
            // Retry without the guard only when it could have stranded us at the floor.
            return selected.Basis == CapacityBasis.FloorOnly && now.Cpu < unguarded.Cpu && want > points
                ? QuoteView(catalog, floor, targetSplats, views, want, baseline, unguarded)
                : selected;
        }

        static CapacityQuote BestPartial(CoverageFloor floor, Limits hard)
        {
            int p = floor.PageSize, pages = floor.Cost.PageRefs.Count;
            // Even if no complete member fits, a positive layout has distinct semantics from an
            // impossible device. S2 must still refuse any incomplete member and keep the full denominator.
            CapacityQuote best = Measure(1, 1, 1, p, hard);
            if (best.Kind == CapacityKind.Impossible) return best;
            int slots = Largest(0, pages, s => Measure(Math.Min(Math.Min(floor.PointSum, hard.SortPoints),
                (long)p * s), s, s, p, hard).Kind == CapacityKind.Full);
            if (slots > 0)
                best = Measure(Math.Min(Math.Min(floor.PointSum, hard.SortPoints), (long)p * slots), slots, slots, p, hard);

            // Many sparse, independent shards can cost one slot each but only one sort point.
            // Charging P*S sort points would reject such complete members prematurely.
            long points = 0;
            var used = new HashSet<PageKey>();
            var add = new List<PageKey>();
            foreach (var m in floor.Members)
            {
                add.Clear();
                foreach (StreamPageSpan span in StreamPageSpan.Split(m, p))
                    if (!used.Contains(span.Key)) add.Add(span.Key);
                int count = checked(used.Count + add.Count);
                CapacityQuote q = Measure(checked(points + m.Count), count, count, p, hard);
                if (q.Kind != CapacityKind.Full) continue;
                foreach (var key in add) used.Add(key);
                points += m.Count;
                if (count > best.Caps.PhysicalSlots ||
                    (count == best.Caps.PhysicalSlots && points > best.Caps.SortPoints)) best = q;
            }
            return best;
        }

        static CapacityQuote QuoteNoView(StreamCatalog catalog, CoverageFloor floor, long want,
            CapacityQuote baseline, Limits live)
        {
            var refs = floor.Cost.PageRefs;
            int p = floor.PageSize, pages = refs.Count, maxNew = 0, maxKeys = pages;
            int floorPoints = baseline.Caps.SortPoints;
            long maxPoints = floorPoints;
            foreach (var parent in floor.Members)
            {
                if (!PlayCanvasLodSelector.TryGetRefinement(catalog, parent, out var children)) continue;
                var cost = PlayCanvasLodSelector.GetCost(children, p);
                long after = checked(floor.PointSum - parent.Count + cost.Points);
                if (after > want) continue;
                int added = 0, removed = 0;
                foreach (var key in cost.PageRefs.Keys)
                    if (!refs.ContainsKey(key)) ++added;
                foreach (StreamPageSpan span in StreamPageSpan.Split(parent, p))
                    if (refs[span.Key] == 1 && !cost.PageRefs.ContainsKey(span.Key)) ++removed;
                maxNew = Math.Max(maxNew, added);
                maxKeys = Math.Max(maxKeys, checked(pages - removed + added));
                maxPoints = Math.Max(maxPoints, after);
            }
            // No virtual camera and no fictitious desired cut: buy bounded one-hop space first,
            // then sort capacity, only from headroom left after reserving the entire floor package.
            int upper = (int)Math.Min(int.MaxValue, (long)pages + maxNew);
            int s = Largest(pages, upper, n => Measure(floorPoints, Math.Min(maxKeys, n), n, p, live).Kind == CapacityKind.Full);
            int k = Math.Min(maxKeys, s);
            int top = (int)Math.Min(Math.Min(maxPoints, (long)k * p), int.MaxValue);
            int c = Largest(floorPoints, top, n => Measure(n, k, s, p, live).Kind == CapacityKind.Full);
            return Measure(c, k, s, p, live).With(CapacityKind.Full, CapacityBasis.NoViewFloorHeadroom);
        }

        static CapacityQuote QuoteView(StreamCatalog catalog, CoverageFloor floor, int target,
            IReadOnlyList<LodView> views, long want, CapacityQuote baseline, Limits live)
        {
            var trace = new List<TargetPrefix>();
            PlayCanvasLodSelector.SelectTarget(catalog, views, floor, target, want, int.MaxValue, trace);
            if (trace.Count <= 1) return baseline;
            // Prefix maxima encode the FIRST point/page breach, even if a subsequent child
            // contains fewer points or shares more keys. Replaying the last nominally fitting
            // cut would skip a mandatory stop; checking adjacent overlaps misses direct handoffs.
            var pointHigh = new long[trace.Count];
            var pageHigh = new int[trace.Count];
            for (int i = 0; i < trace.Count; ++i)
            {
                pointHigh[i] = Math.Max(i == 0 ? 0 : pointHigh[i - 1], trace[i].Points);
                pageHigh[i] = Math.Max(i == 0 ? 0 : pageHigh[i - 1], trace[i].Pages);
            }
            long previousC = -1;
            int previousK = -1;
            for (int i = trace.Count; i >= 0; --i)
            {
                bool ideal = i == trace.Count;
                int k = pageHigh[ideal ? i - 1 : i];
                long c = Math.Min(ideal ? want : pointHigh[i], (long)floor.PageSize * k);
                if (c == previousC && k == previousK) continue;
                previousC = c; previousK = k;
                int actual = Largest(0, trace.Count - 1, n => pointHigh[n] <= c && pageHigh[n] <= k);
                if (actual == 0) continue;
                int direct = trace[actual].BootPages;
                var proposed = Measure(c, k, Math.Max(k, direct), floor.PageSize, live);
                if (proposed.Kind != CapacityKind.Full) continue;

                // Verify the one winning pair against the production selector, not against the
                // prefix we hoped to buy. Identical point/key maxima cannot force a shallower cut.
                var selected = PlayCanvasLodSelector.SelectTarget(catalog, views, floor, target, c, k);
                int verified = floor.Cost.PageRefs.Count;
                foreach (var key in selected.Cost.PageRefs.Keys)
                    if (!floor.Cost.PageRefs.ContainsKey(key)) ++verified;
                if (verified != direct || selected.Cost.Points != trace[actual].Points ||
                    selected.Cost.PageRefs.Count != trace[actual].Pages)
                    throw new InvalidOperationException("Capacity trace disagrees with the production TARGET selection.");
                return proposed.With(CapacityKind.Full, CapacityBasis.InitialDirect, default, verified,
                    Signature(selected.DesiredMembers));
            }
            // This is a promise about coarse layout only. Do not introduce a path search to make
            // an otherwise unreachable fine cut appear affordable under the same fixed C/K.
            return baseline;
        }

        // A stable diagnostic value, never a scheduling key or a substitute for comparing ownership.
        internal static ulong Signature(IReadOnlyList<StreamCutMember> members)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;
                foreach (var m in members)
                {
                    hash = (hash ^ (uint)m.Node) * 1099511628211UL;
                    hash = (hash ^ (uint)m.Lod) * 1099511628211UL;
                    hash = (hash ^ (uint)m.File) * 1099511628211UL;
                    hash = (hash ^ (uint)m.Offset) * 1099511628211UL;
                    hash = (hash ^ (uint)m.Count) * 1099511628211UL;
                }
                return hash;
            }
        }

        // The caller established that 'lo' is feasible (zero is a sentinel in the partial search).
        static int Largest(int lo, int hi, Func<int, bool> fits)
        {
            while (lo < hi)
            {
                int middle = lo + (int)(((long)hi - lo + 1) / 2);
                if (fits(middle)) lo = middle;
                else hi = middle - 1;
            }
            return lo;
        }
    }
}
