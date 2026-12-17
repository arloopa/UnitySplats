# Streamed SOG quality and memory (Experimental)

For the selection algorithm, loading order and more context on these formulas, see [Streamed SOG LOD design and implementation](streamed-lod-design.md).

Under **Project Settings > Gsplat > Streamed SOG**, set the quality target separately from the shared memory limits:

| Setting | Default | What it controls |
| --- | ---: | --- |
| **Streamed LOD Target Splats** | 4,000,000 | Requested detail for one streamed scene, not a point limit for drawing its complete coarse coverage. |
| **Streamed CPU Budget (MiB)** | 352 | Shared accounted CPU memory for streamed sessions. This is a starting value, not a formula based on the point target. |
| **Streamed GPU Budget (MiB)** | 256 | Shared accounted GPU memory for streamed sessions, including fixed page pools, sort buffers, and slots needed during transitions. |

Enter positive whole MiB values (1 MiB = 1,048,576 bytes). Missing fields and non-positive values use their defaults; **Reset** restores all Gsplat settings to their defaults. Existing positive values are kept. Within each Play Mode or Player instance, streamed sessions share one account. Edit Mode Scene View previews use the same configured limits and scheduler in a **separate** shared account. Previews neither reserve capacity from nor borrow it from the Play account. The accounts cover streamed resources, not all Unity memory, and the limits do not scale automatically with device memory, platform, or target quality.

A target edit can reselect detail within a stream's existing allocation. A budget edit applies to new admissions after the corresponding domain’s previous reservations, retirement work, and wait queue have drained. To apply it to streams already open, close all streams or stop all previews in that domain; wait for outstanding resources to retire and any pending opens to clear before reopening. A reopen that is waiting only for the previous session to close can adopt the new limits at its first catalog preflight once that domain is idle; it does not require another reopen. Already allocated pools do not grow, shrink, or take capacity back from other sessions when the settings change.

## Estimate the GPU allocation before choosing a cap

These formulas are for streamed splats, not ordinary Spark assets. Let **P = 4,096** points per page, **S** be physical slots (including pages that must coexist during a transition), and **C** be sort capacity in points. Let **A** be the number of attribute bytes per physical point: **24 / 32 / 48 / 64** for SH0 / SH1 / SH2 / SH3.

| Sort path | Accounted GPU bytes |
| --- | --- |
| GPU radix | `A × P × S + 20 × C + 1,024 × ceil(C / 3,840) + 8,192` |
| CPU fallback | `(A + 12) × P × S`: the packed attributes plus three 4-byte order entries per physical point slot. |

For an **SH0** example at sort capacity **C = 4,000,000**, a densely packed cut without transition headroom needs at least **977 slots**. With GPU radix, the sort buffers and histogram take about **77.32 MiB**; adding the page data brings this example to **169 MiB** total (168.91 MiB). A cap of **256 MiB** leaves room for **1,905 slots** in the same GPU-only calculation, with no other stream using the account. This is more than one packed cut, but less than **2 × 977** slots for two completely disjoint packed cuts. It is not a guarantee that either cut, any particular swap, or four million points will fit in a real scene.

For the same `C`, assuming **75% page fill** and **40% extra headroom** above the 1,303 selected pages gives 1,825 physical slots (about **248.41 MiB**). At **50% fill**, even without transition headroom, 1,954 slots already cost about **260.51 MiB**. These are worked examples, not measurements or assumptions the scheduler makes about your data. The same densely packed 4M-point SH3 cut needs about **322 MiB** with GPU radix before handoff headroom, so it will not fit a 256 MiB cap at that point count.

For one raw stream, the CPU account reserves **64 MiB** for the catalog and `48 MiB + n × (32 + A × P)` for a bounded read/decode wave of up to eight pages (`n`). The account also allows `12 × P × S` bytes for resident centers on any CPU sort path. Only one sorter workspace is charged: `ThreadedCpu` uses `32 × C + 1 MiB`, `WebCooperativeCpu` uses `20 × C + 1,024`, and `WebNativeCpu` uses `H + 16 × C + 16 × min(C, 2 × L + floor(C/P))` bytes, where `H` is the native WASM context size and `L` is the number of required leaves. Native sorting borrows the resident centers; it does not allocate a second center array or a cooperative sorter. If the native workspace fails to allocate, the session releases that reservation and quotes the cooperative workspace against the same catalog. These are streamed-account bytes, not a bound on the browser's whole WASM heap. GPU radix keeps bounded cut descriptors instead of resident CPU centers and CPU sort scratch. Published baked sources quote their own block-read cost, not the raw wave formula.

### Read workspace

A run can extend the lifetime of input without changing the quoted pool. Raw reads cap simultaneous compressed inputs and decoded planes at the original largest group allowance (one maximum input plus the three maximum Core planes). The remaining scratch allowance stays reserved for other work. Count the allocated input capacity even for a short response. Check the next receive before starting it, then check the expanded image dimensions before allocating pixels.

Only when unused input capacity prevents continuation can the reader copy the valid prefix to an exact native buffer. Both peaks must fit: prior planes plus both inputs during the copy, then prior planes plus the compact input and the new output. The transport must have finished and the decoder must not yet hold a pointer. If either peak fails, discard optional completed groups and keep packing this wave normally. A completed input can move to the separately charged suspended set before the next read.

The active workspace quote is unchanged. Suspended inputs increase accounted CPU bytes only while held. Measure native allocations, codec overhead and browser heap high-water separately. A heap that has grown may stay large after its allocations are freed. See [ownership and handoff](streamed-lod-design.md#shards-pages-and-waves).

Unfilled pages, old and new page sets, in-flight or retiring slots, other sessions, and hardware/API limits can change what the runtime can allocate. WebGPU buffer/binding limits and CPU or browser heap constraints still apply. The renderer quotes against the selected backend and the actual catalog; changing the cap does not force a sorting backend.

On each target desktop or WebGPU device, test the same representative route with the intended browser/build and freshly opened streams. Compare complete coarse coverage, committed point count, capacity diagnostics, and frame-time spikes. A lower manual target can reduce refinement work but cannot make an oversized full coarse cut fit. These settings do not add any mobile, browser, or graphics API support on their own.

## How the shared CPU allowance works

The public controls remain target splats, CPU MiB and GPU MiB. Each domain has one StreamBudget. A live session pays for its catalog, active wave, fixed pool and ordering resources. The suspended set is optional and fully reclaimable. Its entries have no GPU leases. Use bytes in all calculations and round up only when choosing an integer MiB setting.

1. Price required coverage and waiting admissions against the full domain limits using PlanningFacts, which excludes reclaimable CPU allocations. A request that cannot fit even after reclamation leaves the suspended set intact. A feasible mandatory reservation evicts suspended inputs before taking additional CPU space.
2. For optional pool expansion, protect up to **32 MiB** when Raw is present or **8 MiB** for published blocks alone. The guard is the smaller of that amount and the positive part of CPU budget minus 320 MiB. 320 MiB preserves the previous layout allowance at the new default. It is not a minimum for opening. If the guard would prevent the only initial direct handoff, retry without it.
3. The guard reserves no memory. Each switch can use free CPU plus the current suspended charge, up to **128 MiB** per domain. This is four times the active Raw plane and input bound. Crossing 64 MiB needs no setting or pool resize. For example, 96 MiB of spare CPU permits 96 MiB of charged inputs. A larger pool may absorb a CPU increase before the cache can use it. The combined block payload charges stay within 8 MiB even alongside Raw.
4. Charge decoded plane lengths, conservative header and lookup costs, or a verified block’s allocated capacity and bookkeeping. A fixed 64-entry registry reuses containers and charges 64 KiB while nonempty. The managed table exists even when empty. Switching exchanges ownership before checking net space. Incoming data replaces active space already paid for by the wave.
5. Expire lost demand first. Under pressure reclaim from the largest holder, breaking ties in favor of replacing the requesting stream’s own entries, then by least recent suspension. Block pressure chooses block victims only. Input turnover does not wake the required admission queue. If one candidate cannot fit, discard that candidate and keep the scheduled read order.

## Shared preparation time

Each Play or Preview domain owns a StreamPreparationBudget for cooperative readers. Play uses the Unity frame number. Preview uses its editor update tick. Web Raw Core, Centers and SH steps, Baked 64 KiB SHA steps and page copies share a 1 ms soft threshold. Each step runs to completion. A separate ceiling of 24 steps protects against coarse clocks. Deferred readers queue in order and withdraw on completion, error or cancellation.

Native URI sessions run preparation on workers. Local Path already runs the entire read on a worker. Neither consumes this allowance. The previous 1.5 ms non-Web hash threshold remains available to explicitly budgeted cooperative callers. It does not throttle native worker hashing.

The stopwatch measures synchronous preparation. Network waits, incremental WebP slices, sorting and GPU submission are separate. Browser frame cadence can affect cooperative throughput, including when the browser delivers 120 updates per second. The library does not infer spare CPU time from the measured frame interval or change the application frame target.

## Editor source verification

Opening a published Asset in the Editor checks the original source before fetching the catalog. A single producer reads the manifest, headers and images, including ZIP CRC checks. On machines with spare CPU budget, up to four slots overlap image hashing with reading. Slots are limited by logical processors minus two, clamped to 1–4. The first fits the catalog reservation. Each additional slot reserves up to 8 MiB of image bytes plus 64 KiB of hash scratch from unused CPU capacity. With little spare memory the verifier runs serially. It never evicts suspended inputs to add workers.

Play and Preview share a verification gate. Workers never seek the same archive or update inventory keys. All digests must complete before the sorted fingerprint is compared. Errors and cancellation drain the workers before returning memory. File timestamps or import hashes alone cannot prove that content is unchanged. Players only need the published data and still check catalog and block integrity.

## Checking the current layout

Expand **Shared memory estimates** in Project Settings. In the active renderer’s **Memory** foldout, compare domain usage with the session breakdown. **Check current configuration** replays the planner using the current view, backend, device limits and competing required reservations. It does not open files, modify settings or rebuild pools. Run it again after a turn. Preview and Play have independent totals.

- **Coverage or shared wait.** A partial floor indicates an individual constraint. A waiting stream may fit alone once other reservations retire. Check the reported reason before increasing a budget.
- **CPU pressure.** Active group drops can repeat decoding even with ample suspension space. Smaller shards or published data may help. Repeated evictions or denials followed by returns can increase reads and decoding. Free CPU or test a larger CPU total. The check tries larger layouts only on request and reports a candidate only if C, K and S are preserved with space for the observed peak plus the largest candidate. It cannot guarantee future hits.
- **GPU pressure.** Page padding, SH attributes, old and new pages during handoff and order storage can limit quality below the point target. Check device buffer limits and CPU costs too. Try a lower target, fewer simultaneous streams, or more GPU budget where supported. If the stored SH planes are the bottleneck, export the source with fewer SH bands and reopen or rebake it. Lowering the renderer's SH Degree only changes shading and does not shrink its pool. Unused GPU space cannot fund CPU inputs.
- **Validation.** Enable Show Debug Log before opening. Compare the same view path with identical layouts, count successful response bytes separately from network transfer, and measure first draw, coverage, turns and heap high-water on the target device. A larger WASM heap can remain committed after eviction.
