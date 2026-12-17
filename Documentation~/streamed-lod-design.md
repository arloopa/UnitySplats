# Streamed SOG LOD: design and implementation (Experimental)

This is the maintainer guide for `GsplatStreamRenderer`. For settings, examples and sizing formulas, see [Streamed SOG quality and memory](streamed-lod-budget.md). The stream renderer is a separate URP RenderGraph path, not a mode of `GsplatRenderer` or `GsplatRuntimeLoader`.

## Input and publication

- The input is a version 1 (including implicit v1) PlayCanvas-style `lod-meta.json` plus its referenced **3D SOG v1 or v2 shards (SH0 to SH3)**. These are two independent version numbers. A runtime raw source is a local manifest on supported native platforms, a manifest path relative to StreamingAssets, or an HTTP(S) manifest. A ZIP with a root manifest is an **Editor import/preview** input, not a raw Player ZIP source. See [current limitations](#current-limitations) for other formats and profiles.
- The Editor creates a lightweight `.sogstream` descriptor that references the source by GUID. Scene View can preview the raw source without baking. **Bake & Publish** is explicit: it writes a binary catalog and verified page blocks under `Assets/StreamingAssets/UnitySplats/<descriptor GUID>/<generation>`, and pins the generation in the descriptor. The baked Asset path avoids decoding source WebP images at runtime; it can be larger on disk, and network performance depends on which blocks are fetched.
- The build callbacks validate the package-managed StreamingAssets namespace before copy/pack, even if a generation is not referenced by a build scene. They also validate Asset-mode components in processed scenes, including inactive and instantiated prefab objects. Invalid output fails both local and CI builds; nothing is baked automatically. This is not a search through every prefab, Addressables entry, or separately built bundle. Unpublishing preserves source files and descriptor/scene identity. A rebake of changed content can leave retired generations that must be removed through Streamed SOG Cleanup before building. Keep the original source and its metadata available to the Editor and CI for source verification.

## Shards, pages and waves

The design combines [PlayCanvas hierarchical coverage selection](https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree.js) with a bounded page pool inspired by [Spark](https://github.com/sparkjsdev/spark/blob/9e7ecaffec8122bbec2904223dd92854be8e44a2/src/SplatPager.ts). The read scheduler, ownership transfers and capacity checks below are Unity-specific adaptations. A SOG file can span many pages. Unity keeps file access, memory ownership and draw submission separate so a small visible interval does not keep its entire file resident.

| Term | Responsibility and lifetime |
| --- | --- |
| Shard | A raw metadata file and its attribute images. Decoding a WebP produces a whole plane even for one requested interval. |
| Block | A published read unit containing indexed packed pages. The pinned catalog fixes the generation, length and SHA-256. |
| Page and slot | A PageKey identifies a file and page number. A versioned slot holds its resident data. Claims can share a page. Recycle a slot only after all users retire. |
| Wave | One admitted batch of up to eight distinct pages from one read unit. The scheduler freezes keys, acquires slots and checks each mapping again at upload. |
| Suspended input | A complete decoded shard or a verified block with another runnable claim. The domain charges it to its session and can discard it between uses. |
| Read transaction | A consecutive run of waves borrowing the same verified input in one session. It ends when the next wave does not take over at the completion update. It never reserves future pages. |
| Coverage transaction | A set of old and replacement members that must switch together to avoid holes or overlap. It can require several files and outlive any one read. |
| Cut and order | The committed intervals determine which points participate. The backend sorts and draws those points independently of file and page boundaries. |
| Shared budget | The runtime accounts for concurrent sessions against CPU and GPU caps. Each session owns its buffers. Sharing a budget does not share mutable source images. |

### Upstream choices and Unity ownership

| Reference | What carries over | What Unity changes and why |
| --- | --- | --- |
| [SuperSplat Viewer](https://github.com/playcanvas/supersplat-viewer/blob/1f3e986b3278fb66b089d174df0319e42405ed14/src/viewer.ts) and [PlayCanvas instance](https://github.com/playcanvas/engine/blob/659b933a830589ac7a0e428b7c2f510706e63403/src/scene/gsplat-unified/gsplat-octree-instance.js) | View-dependent detail, update thresholds, facing penalties and prioritized coarse coverage | Unity ranks missing page claims and checks the old and new coverage together. A turn can change priority even when the previous file is cheap to reuse. |
| [PlayCanvas octree](https://github.com/playcanvas/engine/blob/659b933a830589ac7a0e428b7c2f510706e63403/src/scene/gsplat-unified/gsplat-octree.js) | Many leaf intervals can refer to one file. PlayCanvas counts file references and delays releasing unreferenced files. | A page owns its packed data after upload. Keeping one interval drawable does not pin a whole decoded shard. Multiple consumers of a PageKey share the same slot. |
| [Spark pager](https://github.com/sparkjsdev/spark/blob/9e7ecaffec8122bbec2904223dd92854be8e44a2/src/SplatPager.ts) | Finite page storage, priorities and recency for replacement | Unity uses 4,096-point pages, versioned slots, coverage handoffs and draw retirement. Raw SOG requires decoding image planes that can feed many pages. Published files group pages into verified blocks. |

Page residency bounds GPU waste for sparse intervals and lets both sources use one selection and submission path. It costs page packing, slot tracking and some overlap during transitions. Retaining decoded inputs can avoid repeated work when file order interleaves, at the cost of CPU memory. File residency may still be cheaper when almost every point in a file remains visible. The limits below are Unity policy, independent of the reference viewers' cache sizes.

### Switching inputs

1. Finish the previous job, validate its generation and claims, then upload independently owned pages. A failed, incomplete or discarded input cannot enter the suspended set.
2. During the existing scan of admitted work, mark units with runnable missing pages. Choose the next wave and secure its slots first. No prefetch or speculative page fill is needed.
3. On the main thread, StreamBudget.Exchange expires unmarked entries. Continuing A borrows the active container. Switching A → B removes a suspended B first, freeing its charge. Suspend A only when still needed and affordable. Hand B or an empty container to the next worker. The exchange moves references without copying plane data or block bytes.
4. For A → B → A, a surviving A avoids a second read and decode. A later wave can prepare pages 40–47 after pages 0–7 without touching intervening pages. Pressure, an idle dispatch, lost demand, failed validation or closure can end reuse. There is no once-per-file guarantee over a whole session.
5. On close, release suspended inputs immediately and join the active worker before disposing its bytes. Keys combine a unique session identity with the read unit. Reopening a URL or publication cannot inherit another generation’s data. Shared describes the budget and eviction order. Payloads stay private to each session.

Raw StreamingAssets and URL use the same transport policy in Editor and player. Explicit Local Path keeps its native file reader and worker. Both retain a validated header and complete decoded RGBA planes, releasing the decoder and compressed input. Grouped fallback still finishes the current wave when the [active workspace](streamed-lod-budget.md#read-workspace) cannot retain all planes. Offline baking stays independent. A published source can reuse a SHA-256 and layout-verified native block. Every use checks page mappings and copies into independent output pages.

### Bounded Raw read order

The scheduler first chooses the highest ranked runnable claim. By default, a verified Raw input may win up to two consecutive departures from that ranking. The alternative must be in the same tier and within 1.15 times the original facing-weighted distance. Both distances are squared internally. At zero only a second zero qualifies. Initial coverage also requires the same LOD. The bound applies to the head of the wave. Additional pages still come from existing runnable claims on that unit.

The original ranking wins on a target change, a different winning leaf after a camera change, a compound fallback, coverage repair or the oldest-first turn. If the alternative batch cannot fit the available and recyclable slots, selection returns to the original winner before reclaiming slots. Only successful starts advance the counters. This limits consecutive deviations without imposing a time bound on individual groups. Local Path follows the same Raw preference. Baked blocks keep their order. The input budget, page identity, coverage plan and draw order are unchanged.

Define `GSPLAT_LOD_DISABLE_RAW_REORDERING` to restore the original order. This leaves input reuse enabled. For an A/B comparison, use the same camera path and budgets. Enable **Show Debug Log** before opening each stream. Check `rawReordering` in the summary. Test a cold start, steady refinement, rapid turns and a return to previous views. Measure time to first draw and near detail as well as total completion. This experiment can save input reads while delaying individual replacements. Keep the default if the trade-off is unfavorable.

- `eligible` counts baseline decisions that could have favored the retained unit. It is a local opportunity count, not a prediction of a reordered run. `prefer` counts actual departures and `same` counts ordinary same-unit selections outside protected turns.
- `missing`, `distance`, `limit`, `fair`, `repair`, `changed` and `capacity` describe why a dispatch kept normal order. `blocked` counts insufficient slots after selection. Reuse can also end without a dispatch.
- `preparation` reports Worker or Cooperative independently of `sortBackend`. URI counters accumulate over the session. `fetchMs` includes polling and retry delays. `workerWaitMs` measures dispatch to the worker. `unityWaitMs` measures the return to Unity for Raw image requests. `budgetDeferrals` counts rejected preparation steps. These counters describe selected stages and do not sum to end-to-end load time.
- `decodeMs` sums active incremental decoder calls, excluding frame yields. `rejectedBytes` gives the largest observed rejected input-plus-planes demand and its working limit. A repeated fallback with a reopened shard produces one diagnostic warning per session.
- `pressureRereads` counts new requests for recently evicted pages. Only the last 64 evictions are tracked. `evictionOverwrites` exposes lost history. Opening the same file to prepare a different page does not itself count as a page reread.

### HTTP freshness

The bounded Web fetch uses the browser default. A fresh response may bypass the origin entirely. For content updated at a stable URL, configure revalidation with a validator on every mutable file. Prefer an atomic manifest switch to a versioned directory and keep the previous directory available to active readers. Relative file names do not inherit a manifest query string. Raw in-place replacement during an open session is unsupported. Reopen on version changes. HTTP cache hits can still require decoding when a new read transaction starts.

## The scheduler, from manifest to draw

1. **Normalize and prove coverage.** `StreamCatalog` validates the manifest, constructs logical LOD members, and assigns stable leaf intervals. `CoverageFloor` fixes the required leaf set independently of the viewport. A **cut** chooses non-overlapping members covering that set; one member can cover multiple leaves. A **page** is a physical source-file interval of 4,096 point slots. Two members can reference the same page without owning the same points. Page padding is never drawn.
2. **Select detail.** `PlayCanvasLodSelector` computes a deterministic switch order. The perspective metric uses nearest AABB distance, a behind-camera penalty and a narrow-FOV correction; orthographic selection uses projected AABB height. The reference distances start at 5 with a multiplier of 3, so 5/15/45 are reference transition distances, not fixed world-space bands. The point target chooses a prefix of the switch order, subject to page and sort limits. See [what TARGET and LIMIT mean](#what-target-and-limit-mean) for why the point target does not remove coarse coverage.
3. **Quote the pool.** `StreamCapacityPlanner` sizes a fixed pool for the actual catalog and backend, under shared CPU/GPU byte caps. Track valid **sort capacity C**, distinct **terminal pages K**, and peak **physical slots S** separately. A replacement may need old and new pages alive together. Price the actual direct transaction including shared pages and outstanding claims; a chain of cheaper adjacent levels does not prove that the direct swap fits. The pool does not resize while the session is open.
4. **Load the floor, then refine.** Coarse full-scene coverage is the priority. When coverage and capacity allow, the scheduler can read a nearby target directly (for example LOD 3 to LOD 0) without I/O for the intermediate levels. Detail is re-ranked for the latest view, so newly nearby work can pass earlier distant work. Of successful independent detail admissions, one opportunity in four goes to oldest eligible work; waiting for I/O or rejecting an impossible quote does not consume it. In-flight work is not interrupted just because a nearer request appears. If the complete floor cannot fit or a source fails, report incomplete coverage instead of silently changing the denominator.
5. **Publish an ordered cut.** `LocalStreamSession` and `StreamCoverage` keep the old cover until the replacement is ready for an atomic handoff. GPU radix uses the package's existing kernels where available, over the valid point spans. CPU sorters run on workers or advance across main-thread updates. The last complete order can remain visible while the next view is sorted. GPU readers, CPU jobs and graph captures retain page and order ownership until retirement is confirmed. Do not reclaim a slot simply because a logical member was replaced.

The camera drives LOD selection, not object enablement alone. Play uses an eligible primary Game camera (preferring MainCamera); without one, opening can still make the catalog/pool ready. Edit Mode uses the eligible Scene View camera, with its own ledger; it does not draw into the Edit Mode Game view. Other eligible cameras use the committed cut, with camera-specific ordering on the GPU path and shared primary order on CPU. See [current limitations](#current-limitations) for cross-renderer transparency.

### Common scheduling loop

The following describes one live session. Play and Preview use separate ledgers. Reading, choosing a cut and publishing a draw proceed at different rates. A completed download is not yet a visible replacement.

```text
open and validate -> reserve pool -> cover required leaves -> refine from current view
                                              ^                       |
                                              |                       v
                       keep old cover <- check handoff <- build claims for missing pages
                               |                                      |
                               |                           choose one runnable unit
                               |                                      |
                               |                     resume or fetch -> prepare wave
                               |                                      |
                               +--- publish when ready <- upload valid pages
```

1. **Open.** The source adapter normalizes the catalog. An Asset pins a published generation. In the Editor, source verification overlaps image digests with a single archive or directory reader. A Player has no original-source check. All Asset readers validate the pinned catalog. The session checks device capabilities, builds the coverage floor and reserves the pool before admitting page reads.
2. **Refresh demand.** The primary camera drives the desired cut. Until full coarse coverage, the floor remains the target. The renderer may show partial progress earlier. Once the floor is complete, each selection starts from the floor and applies the most valuable allowed changes. Camera motion can change the ranking without changing the page contents. The target is a plan, not a draw list.
3. **Group replacements.** Overlapping old and new leaf intervals form one atomic handoff. Disjoint groups may finish independently. Reusing a page does not require the groups to switch together. Retain an unchanged group's claims and waiting age. Price the peak overlap and use the existing fallback plan if the direct handoff cannot fit.
4. **Choose a read.** Skip resident pages and unavailable units. Rank runnable work, protect repairs and fairness turns, then apply the [bounded Raw preference](#bounded-raw-read-order) when eligible. Collect at most eight missing pages from the chosen input, possibly fewer if capacity is tight. A session has one wave in flight. Multiple renderers can each have a wave, so both memory and main-thread time need domain accounting.
5. **Pay for the input once when possible.** Continue the active input, resume a suspended one, or fetch it. Raw reuses decoded planes. Baked reuses a verified block. A suspended input needs runnable demand and spare CPU capacity. It can be reclaimed to meet mandatory allocations. A later miss may fetch it again. This lifetime is independent of the HTTP cache and of the uploaded pages.
6. **Prepare and upload.** A wave builds independent page payloads. The [shared preparation allowance](streamed-lod-budget.md#shared-preparation-time) can advance more than one small step in an update. The session checks slot ownership before upload. Only valid source intervals participate in the cut. For example, two leaves using different intervals of page 7 share one resident page even if they finish in different waves.
7. **Publish and retire.** Recheck coverage and slot generations. Keep the previous cover while a replacement is incomplete. The [sort backend](#sorting-and-publication-ownership) determines when the next order is ready. A busy order ring can delay a completed CPU job without restarting it. Release slots only after claims, workers and graphics references retire. Closing a session cancels new work and drains existing borrows before returning the reservation.

### Source and platform differences

Resolve three decisions independently. The source selects a transport. Managed threading support selects where CPU preparation runs. Graphics capabilities select the order backend. A device can use a worker to prepare a page and the GPU to sort it. Switching to a published Asset changes the bytes on disk and the preparation work, while the same page ownership rules apply.

| Runtime | Raw URI and published Asset transport | Raw preparation | Published Asset preparation | Order when GPU radix is unavailable |
| --- | --- | --- | --- | --- |
| Editor and desktop players | Bounded UnityWebRequest, including local StreamingAssets | Serial worker | Worker SHA and page copies | ThreadedCpu |
| Android Vulkan | Same request path, including APK jar URIs | Serial worker | Worker SHA and page copies | ThreadedCpu |
| iOS Metal | Same request path | Serial worker | Worker SHA and page copies | ThreadedCpu |
| WebGPU | Bounded browser Fetch | Incremental decoder and cooperative packing | Cooperative SHA and page copies | WebNativeCpu or WebCooperativeCpu |

These are selection rules. Mobile support still depends on the device checks below. Local Path uses a filesystem worker for the entire read on native targets and is unavailable on Web. The Editor verifies published source identity before opening an Asset. Scene preview can use a separate editor input.

#### Transport and preparation ownership

UriStreamSource handles both StreamingAssets and HTTP(S). Unity owns request creation, polling and abort on its main thread. A completed payload holds native bytes with a valid length distinct from capacity. The browser implementation uses a bounded BYOB reader because the Unity 6000.3 Web request loader can allocate a response buffer and retain overflow chunks before the download handler enforces its limit. Browser HTTP caching uses the default policy. Keep any future authorization policy above both transports and preserve origin, redirect and byte limits.

Each session lends a single wave to the reader. A worker can build the Raw catalog and coarse floor, returning to Unity for shard requests. Attribute decoding observes cancellation between native slices. A worker continues immediately across slices. Web yields between them. Core, centers and optional SH use separate plane groups so a completed group can be released under pressure. A warm input supplies multiple page intervals without transferring the original files again. Baked checks the catalog and validates a new block before copying any page. A verified block skips repeat hashing. Copies let the draw outlive the block.

The outer URI task may still depend on Unity callbacks. Shutdown aborts requests and drains work asynchronously. Never join that task on the main thread. Keep the input, lease, page claims and budget charged through completion. Only the session rechecks the generation, uploads and publishes.

#### Relationship to single-file decoding in 2.3

The same GsplatDecodeOptions.ThreadingAvailable capability controls managed worker eligibility. One worker processes a wave serially even when UseParallelDecode is false. MaxDecodeWorkers controls internal parallel loops in the format decoders. It does not limit the number of streaming sessions. A Web sort worker cannot run arbitrary C# decode tasks.

The single-file reader can resolve groups of compressed images together and parallelize independent images or point ranges. Streaming retains native planes selectively, reads one image at a time and writes only requested pages. Holding another group of compressed buffers and decoder outputs could displace reusable inputs. A 4,096-point page also fits inside one default 16,384-point parallel range. Streaming therefore keeps its existing page codec and avoids nested parallel loops. The Editor baker uses that codec too. The published format is unchanged.

#### Inspector metadata

The Editor stores a compact summary at import. It sums nonempty leaf intervals per level using 64-bit counters, excluding aggregate parent nodes. Each contributing leaf counts once per level. A shard shared by several leaves counts once in that row and can appear again in another row. Percentages use all source levels as the denominator. The sum describes the source catalog, not a simultaneous draw or the minimum coverage cut. Bounds use the converted root in Unity local space. Selecting an asset reads the summary without opening its source or published blocks. The summary is excluded from players.

#### Draw controls

Each session updates its appearance independently. The render pass writes a per-draw property block, including for previously committed orders. Appearance changes do not invalidate the current cut, change sort cadence, reallocate slots or trigger a new wave. Raw, Local Path, published Asset and Scene View preview use the same controls.

| Control | Default | Draw behavior |
| --- | --- | --- |
| Splat Downscale Factor | 0 | Multiply the projected corner coordinates by 1 minus the factor clamped to 0–1. Non-finite input restores full size. At 1 the geometry collapses while streaming and sorting remain active. |
| SH Degree | 3 | Clamp the requested maximum to 0 through the source degree. For example, SH1 data draws at SH1 with a request of 3. A request of 0 keeps the base color only. |

The Inspector shares the ordinary renderer’s SH slider. The active Play or preview session supplies the maximum. Without a resolved session, the Editor uses the degree recorded during descriptor import or falls back to 3 when unknown. For missing band declarations, the descriptor importer inspects at most one compressed palette without decoding its pixels. Raw sources resolve their profile at open time. Displaying a lower maximum leaves the serialized request intact until the user edits the slider.

Shrinking splats can reduce fragment coverage at the cost of gaps. The actual improvement depends on the view and device. Source degree determines the storage stride, shader variant, bindings, upload size and budget for the whole session. The shader tests the draw degree before computing the view direction and loading directional coefficients. Packed readers stop at the last requested band. Uncompressed readers keep the original stride and load only the requested prefix. This preserves the ability to increase the degree again without reloading the asset. Driver optimizations determine actual GPU memory traffic.

#### SOG v2 Core packing

The source stores one byte per channel as an index into a 256-entry floating-point codebook. Each point needs three scale and three DC color conversions. For pages with at least 256 valid points the shared packer quantizes both codebooks once per page, then copies indexed bytes. A full 4,096-point page therefore needs 512 conversions instead of 24,576. Validation still covers unused codebook entries. The same scalar functions preserve rounding, clamping and the special zero-scale encoding.

Two stack-local tables use 512 bytes while packing. They borrow no extra input lifetime and cannot leak values across shards, waves or sessions. The cutoff conservatively amortizes construction on partial pages. Smaller tails use direct conversion. SOG v1 keeps per-axis interpolation. Quaternion encoding, opacity, centers and higher-order SH remain unchanged. This applies to URI and Local Path reads on supported platforms and to Editor baking. Published block playback copies the existing bytes.

Page packing stays serial within a wave. In Editor trials, splitting resident pages into two ranges with GsplatParallel reduced packing time on an idle CPU. Cold reads had to dispatch each plane group separately. That increased managed allocation events and slowed some multi-session workloads under CPU contention. A threaded sort also competes for the same cores. Keeping one execution path preserves early group release and avoids creating parallel work for every batch.

For diagnosis, separate time to first draw, time to complete coarse coverage and time to the first desired replacement. Compare source payload counters at the same progress point. A page upload count alone cannot tell whether the nearest leaf has changed. See [profiling](#profiling-streamed-loads) and [capacity checks](streamed-lod-budget.md#checking-the-current-layout).

## Why fixed pages instead of file draws or compaction?

The source file is an I/O and encoding unit, the LOD member is a coverage unit, and the page is a residency unit. Keeping these separate lets the scheduler replace one region without repacking the points that stay visible or tying their lifetime to a whole source file.

| Layout | Benefit | Trade-off for streamed LOD |
| --- | --- | --- |
| One renderer per source file | Simple ownership and reuse of the ordinary renderer. | A shard can contain ranges from multiple regions. If residency follows the whole file, changing one region can keep unrelated points resident. Independently drawn and sorted files also cannot interleave their splats in depth where they overlap. |
| One tightly packed array of the active cut | High buffer occupancy and direct indexing. | Keeping a changing cut contiguous can move unchanged attributes or require rebuilding a second layout. Incremental compaction can reduce copies, but must still update references and preserve the old layout until GPU consumers finish. |
| **Fixed page slots plus an order buffer** | Keep unchanged pages in place; upload only newly needed pages. Sort valid points across the committed cut of one stream, using physical point indices rather than drawing each file or page separately. | Partly used pages still cost a full slot, and attribute lookup is indirect. Old and new pages may need to coexist during a switch, so capacity must account for the transition as well as the final cut. |

For example, if two LOD members reference disjoint ranges on one page, swapping one member does not move the other's points or let the scheduler reclaim their shared page. The new order references only the valid spans in the committed cut; padding is never drawn. Page slots stay stable while referenced and are reused only after their consumers retire.

We trade some memory occupancy for less attribute movement during camera motion and a transition cost the planner can quote before admission. The current page size of 4,096 slots is an engineering choice: smaller pages reduce unused slots but increase page bookkeeping, while larger pages amortize that bookkeeping but require coarser allocations and uploads. It is not an upstream requirement or a measured optimum. Raw SOG paging also does not imply page-sized WebP transfers or decodes. See [the budget guide](streamed-lod-budget.md) for how page slots and sort capacity are accounted separately.

## Upstream references and design choices

PlayCanvas is the reference for **the input format and detail selection**. Spark 2.0 is a reference for **view-driven streaming and separating quality from residency**. Neither specifies UnitySplats' admission, buffer ownership, or draw policy.

| Decision | Upstream reference | UnitySplats policy and reason |
| --- | --- | --- |
| Spatial data and units of work | [PlayCanvas Streamed SOG](https://developer.playcanvas.com/user-manual/gaussian-splatting/formats/streamed-sog/) indexes prebuilt LOD ranges in SOG shards. [Spark 2.0](https://sparkjs.dev/docs/new-features-2.0/) stores a hierarchy of splats in RAD and fetches chunks needed to resolve that tree. | **Format reuse; custom paging.** Read PlayCanvas shard ranges and split them into fixed pages. A logical replacement can cover several leaves or share a page with another member. No RAD tree traversal or RAD format support is implied. |
| Camera metric and detail allocation | PlayCanvas exposes [LOD base distance, multiplier and range](https://api.playcanvas.com/engine/classes/GSplatComponent.html#lodBaseDistance). Its [v2.24.3 octree instance](https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree-instance.js) and [budget balancer](https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-budget-balancer.js) are the algorithm references. | **Adapted.** Reuse the perspective metric, 5/3 reference settings and TARGET switch ordering; use Unity's own orthographic metric. The point target is applied per stream, not balanced by a scene-wide solver across renderers. |
| Loading order | PlayCanvas favors coarse-to-fine refinement within a request tier. Spark prioritizes chunks that improve the current view. | **Hybrid.** Require whole-scene coarse coverage before detail; then prioritize nearby replacements across LOD levels. See [how the image sharpens](#how-the-image-sharpens-during-loading). |
| Point target versus memory | [Spark's renderer settings](https://sparkjs.dev/docs/spark-renderer/) distinguish `lodSplatCount` from `maxPagedSplats`; its pager shares a fixed GPU pool across instances. [SuperSplat Viewer](https://developer.playcanvas.com/user-manual/supersplat/streaming/) supplies the 4M desktop quality starting point. | **Borrowed distinction; custom sizing.** Independent shared CPU/GPU byte caps account for per-session pools; neither caps nor physical buffers are copied from Spark. Quote the actual old/new coexistence, page packing, SH payload and backend scratch. |
| Display and readiness | PlayCanvas [`frame:ready`](https://api.playcanvas.com/engine/classes/GSplatComponentSystem.html#EVENT_FRAMEREADY) reports order freshness and pending resources for a camera/layer. | **Custom lifecycle.** Keep the previous committed cover until a replacement can be published; retire memory only after its consumers finish. Report opening, first draw submission, coarse coverage, and current-cut settlement separately. None means that every finer level has been downloaded. |

### How the image sharpens during loading

- **PlayCanvas v2.24.3: spread refinement across the view.** The [file queue](https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree-instance.js#L890-L918) gives empty regions priority over refinements. Within a request tier it admits coarser LODs before finer ones, then nearer files before farther files at the same LOD. That tends to make the view sharpen more evenly, one level at a time. This is a priority rule, not a barrier that waits for every file in a level to finish: [downloads can overlap](https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree.js#L660-L706), and it only orders files the current view requests.
- **Spark 2.0: resolve the current view first.** [RAD starts with coarse root splats](https://sparkjs.dev/docs/new-features-2.0/), then fetches chunks that best improve detail from the current viewpoint. Nearby detail often wins, but distance is not the sole criterion: view direction and projected size also matter. Different branches of the tree can refine to different depths without waiting for the view to reach a common LOD.
- **UnitySplats: whole-scene coverage first, then nearby detail across LOD levels.** Prioritize the coarse cut even outside the current view. Once it is complete, use the PlayCanvas-style selector to decide the desired cut, then rank feasible replacements by the latest view rather than by file LOD. For example, after covering the scene at LOD 3, the region next to the camera can jump straight to LOD 0 while a farther region's LOD 2 is still queued. If the camera turns, newly nearby work can pass pending distant work, but does not interrupt reads already in flight. The periodic oldest-eligible admission keeps lower-priority work moving.

### What TARGET and LIMIT mean

In [PlayCanvas](https://api.playcanvas.com/engine/classes/GSplatParams.html#splatBudgetMode), both modes use a point budget but answer different questions:

- **TARGET:** How should available points be spent? The distance profile sets relative priority; the solver tries to use the budget to improve detail. A distant scene may still be refined if there is room.
- **LIMIT:** How much of the detail requested by distance can we afford? Start from the distance-selected detail; coarsen only if that request is over budget. A distant scene requesting 1M points can stay at 1M under a 4M limit.

**UnitySplats implements TARGET only.** We chose it for the first implementation so a single quality setting can distribute detail without tuning distance thresholds per asset. The chosen cut can underfill because upgrades are discrete or constrained by capacity. If the required coarse cover exceeds the point target, keep that cover when the hard memory and backend limits allow it. Reducing a TARGET value does not switch to LIMIT or lower the mandatory floor. See the [budget guide](streamed-lod-budget.md) for sizing and capacity diagnostics.

## GPU data and editing tools

The streamed shader variant differs from ordinary packed Spark: the order buffer contains **physical slot point indices**, looking up a float3 center and an independent 12-byte core (`RGBA8`, low 24 bits of octahedral axis-angle, and three log-scale bytes). Scale byte zero is a sentinel; bytes 1 to 255 cover the log interval. The decoder yields XYZW and the covariance helpers require WXYZ. The layout is written by `SogStreamPageCodec.cs` and consumed by `GsplatSpark.hlsl`; update the codec, shader, tests and format compatibility together.

The catalog root provides full local bounds, so the Scene View bounds proxy and explicit BoxCollider fit do not change as pages are evicted or refined. Bounds picking is not per-Gaussian collision. Build support and sorting backends are listed separately from ordinary splats in the [README](../README.md#platform-and-graphics-api-support).

## Sorting and publication ownership

The session chooses a backend by capability. Android Vulkan and iOS Metal are eligible for the same selection as other supported native targets. The device must also meet the streamed rendering requirements below.

| Diagnostic name | Selection and execution |
| --- | --- |
| `GpuRadix` | Preferred when both wave radix and the stream seed kernel are supported. |
| `ThreadedCpu` | Non-Web fallback, including the Editor. A managed background task performs the sort. Earlier logs called this `CpuFallback`. |
| `WebNativeCpu` | Web fallback with enabled and available native workers. |
| `WebCooperativeCpu` | Web fallback when workers are unavailable or disabled. The main thread advances a bounded number of operations per update. |

Ordinary files use source indices in a stable asset. Streamed orders address reusable slots, including partially filled pages. For example, an ID can still be in bounds after its slot has been repurposed. That is why slot generation checks belong to the streaming session. The ordinary Web native buffer upload has no per-ID slot scan.

Both renderers reuse the wave radix pass where supported. The Web native backend shares the worker and radix implementation. Streamed jobs supply physical spans for an exact sort. Ordinary spatial selection can use a near-exact/far-bucket hybrid. The threaded CPU fallback reuses the hybrid sorter on compact centers and maps the result back to physical IDs. The Web cooperative fallback advances its own radix passes across frames.

One CPU job per session borrows the page mapping and, where needed, center slices. They stay frozen through cancellation acknowledgement and order-buffer waits. Before publication the session rechecks the committed baseline, camera and layer, input ranges, coverage and slot generations. All CPU backends sort the full committed candidate. Translation updates the draw matrix and world bounds without replacing the order. A turn can publish an ownership-valid older completion at the current placement; a new sort uses the actual depth-axis difference. Future filtered inputs must also revalidate visibility membership, even for translation. A separate planning workspace handles a changed target, so a late completion cannot overwrite the live plan. Pricing reuses scratch against an immutable committed cut. New transaction endpoints, snapshots and growing collections can still allocate.

| Path | Validation at publication |
| --- | --- |
| GPU radix | Check physical ranges before submitting descriptors. There is no CPU array of sorted IDs to rescan. |
| `ThreadedCpu`, `WebCooperativeCpu`, `WebNativeCpu` | Publish through the same range check. Only the current, successful, uncancelled sort can borrow the order. |
| Independent ID arrays | Validate every ID because the renderer has no record of how these arrays were built. |

The `ThreadedCpu` backend uses the exact mode of the shared hybrid sorter. It maps compact indices back to physical IDs. Cooperative radix carries physical IDs through each pass. Both expose their original center slices. Native radix exposes its frozen span table and additionally verifies ownership of the native output. The session lends this input to the renderer only for the synchronous publication attempt. A busy ring keeps the work item alive for another attempt.

The renderer checks the accumulated length against the result, the native cumulative offsets where present, and each range against the uploaded slot and valid page length. Disjoint runs may share a slot, retained once per snapshot. This reuses GPU range validation without a second span list or a new per-point buffer. The order upload still scales with sorted point count.

All three sorters must preserve the input permutation. Define `GSPLAT_LOD_VALIDATE_CPU_ORDER` in validation builds to verify the exact ID set using a temporary bitset. Exclude this additional scan from timing runs. Future visibility filtering belongs before sorting. Publication must use the frozen visible ranges. A visibility check for the consuming camera is separate from slot validity and full-cut coverage.

The Web cooperative fallback still advances at most 65,536 operations per session update. Gathering and output take two operations per point, and four radix passes take another eight. With N input points, an uninterrupted sort therefore needs at least `ceil(10 × N / 65536)` updates. Range validation only changes the publication step. A long wait before publication can come from this sort even with a fast upload.

## Profiling streamed loads

One admitted read batch per session supplies up to eight pages from one source unit. The page size, PlayCanvas-style detail priority, oldest-eligible turns, and whole-group claims are unchanged. The planner reuses its unfiltered transactions when checking ready pages. Source failures filter new reads separately so already uploaded pages remain usable. Snapshots keep independent slot lists until retirement.

| Unity Profiler marker under `Gsplat.Stream` | What to inspect |
| --- | --- |
| `RefreshGroups`, `Plan`, `RetainOnly`, `AdmitGroups`, `ReadyCut` | Layout changes, group ownership and allocation spikes around a new cut |
| `TryStartWave`, `ReceiveChunk`, `MatchHeader`, `ParseHeader` | Read dispatch, UnityWebRequest chunk copies, raw metadata comparisons and cache misses |
| `DecodeWebP`, `PackCore`, `PackCenters`, `PackSH` | Active incremental decode and packing work on the URL and StreamingAssets path |
| `HashChunk`, `CopyPage`, `UploadWave` | Baked hash input and hashing, page copies, and main-thread upload submission |
| `OfferGpuCut`, `BuildCpuOrder`, `PublishCpuOrder` | Preparing GPU span descriptors or starting and publishing a CPU order |
| `ValidateOrder`, `AcquireOrder`, `UploadOrder`, `CaptureOrder` | Validation, ring acquisition, SetData and snapshot retention inside CPU publication |

These samples measure synchronous work. Wall time between requests includes frame waits and network delays. In the Editor, StreamingAssets uses the same incremental scheduling as URLs. Its bounded UnityWebRequest handler reuses one 64 KiB managed input per transport and copies valid chunks into independently owned native payloads. Web players retain the bounded browser transport. The baked reader uses separate 64 KiB hash scratch and a fresh SHA-256 state per payload.

The session restarts TARGET from the floor on every selection and reuses the event heap, node flags and page counters. Live selection alternates two session lists. Only the current target is borrowed, and a matching selection retains it. Ready candidates that escape planning have their own member list. A CPU sort can retain that list through commit without copying it again. Replanning compares both ordered endpoints of each overlap group with the previous plan and keeps only exact matches. This avoids reconstructing pending groups while other leaves finish loading. No group held by a claim or fairness queue is rewritten. Measure `SelectTarget` and `Plan` separately during steady loading and camera turns. New endpoints and workspace growth can still allocate.

Separate from the complete input containers, each raw metadata FIFO retains up to four parsed headers with at most 16 KiB of source bytes each. It compares the exact bytes, file index and manifest model before reuse and rechecks the catalog count. Palette layout is resolved on a per-read copy. Valid larger headers bypass reuse. A continued or resumed read can skip fetching the metadata entirely. Header matching on a new fetch remains independent of the read transaction.

With debug logging enabled before opening the source, openFetch and bodyFetch show transport attempts and successful payload bytes for opening and subsequent reads. Retries and observable failure bytes are recorded separately. The Editor and GSPLAT_LOD_ACCEPTANCE builds keep the last 64 completed waves for inspection and report overwrittenReads on wraparound. Payload size measures application bytes, not wire traffic. Compare with the browser Network panel. decodes counts completed images, blockChecks counts verified blocks and reuse counts waves borrowing prior input. budgetDrops counts fallback decisions. peakBuffers is the peak of tracked input and image bytes (or a baked block), excluding prepared pages and codec internals. compactBytes counts effective bytes copied to reclaim unused input capacity.

The debug summary reports domain input bytes and ceiling (inputShared), session bytes and peak, stores, resumes, capacity evictions, mandatory reclaims, expired demand and denied admissions. pressureRequests counts returns to the most recently lost unit and can undercount interleaved losses. A resume is a container transfer. It does not imply a specific number of HTTP transactions saved. Use [memory checks](streamed-lod-budget.md#checking-the-current-layout) to separate active workspace pressure from suspension pressure.

## Interpreting progress

`OpenAsync` completion is catalog/pool readiness, not visible content. `GetProgress()` distinguishes first draw **submitted** (not presented), complete coarse coverage, and whether the **current** TARGET cut is committed or blocked. A settled cut can change on the next camera move, and it does not mean every region arrived at LOD 0. Inspect selected versus committed counts, blocked capacity reason, and the actual sort backend before tuning thresholds. For Web tests, compare cold-cache bytes and first/near-detail timings; whole-folder size alone does not predict either.

## Current limitations

| Area | Experimental implementation |
| --- | --- |
| Manifest and lighting data | A leaf-based LOD manifest v1 with 3D SOG v1 or v2 shards (SH0 to SH3). A stream uses one consistent SH degree and antialiasing mode for its fixed pool. Manifests with no version field use the legacy v1 interpretation. The optional environment declaration is not drawn; coverage is measured over the spatial tree only. An unknown manifest schema and 2DGS remain unsupported. SOG v3 is not yet supported by either the streamed path or the standalone SOG reader. |
| Render pipeline | URP RenderGraph only. Built-in, HDRP, and URP Compatibility Mode have no streamed draw path. |
| Graphics API and device | Windows D3D11/D3D12, desktop Vulkan Editor, and compatible WebGPU are the tested scope listed in the README. The explicit native list is Direct3D 11, Direct3D 12, Vulkan, and Metal. Opening a stream on one of these APIs checks compute, shader model 4.5, instancing, vertex storage bindings, buffer sizes, and usable fence/readback retirement. These checks do not run in per-frame selection, ordering, or drawing. Metal and Android Vulkan have not been verified on-device for streamed rendering. OpenGL Core and OpenGL ES are not adapted for the streamed path. GPU radix additionally needs compatible wave kernels; otherwise order generation falls back to CPU. WebGL 2 is not a streaming fallback. |
| XR | XR stereo is not currently supported; stereo cameras are excluded from streamed selection and drawing. Ordinary XR support does not verify this separate stream path. |
| Alpha sorting | Sorting is global within one stream's active cut, not across stream sessions or between ordinary and streamed renderers. Ordinary Global Sort still merges eligible ordinary renderers only. Interleaved transparent geometry from separate draws can blend incorrectly. |
| Ordinary feature parity | The streamed variant does not support ordinary skinning, cutouts, or relighting. Catalog bounds, Scene View bounds picking and explicit BoxCollider fitting are shared where applicable. |
| Packaged files | Baked data under StreamingAssets is included regardless of scene references and must pass strict validation. Unpublish unused output rather than relying on scene-reference stripping. |

## Possible extensions

These are design directions, not implemented features or release commitments.

| Area | Extension and acceptance boundary |
| --- | --- |
| LIMIT selection | Add a distance-first policy before admission and coarsen only when that policy exceeds the configured point ceiling. Reuse coverage, direct replacement and retirement checks. Specify what happens if the required coarse cut itself exceeds the limit before exposing the mode. Test both idle budgets that must remain underfilled and overloaded views that must coarsen. |
| Render pipelines | Keep catalog, selection and paging independent of the render pipeline. For Built-in, HDRP and URP Compatibility Mode, add pipeline-specific draw insertion, camera ordering and completion/retirement hooks. Verify camera stacking or compositing where applicable and Player behavior; a backend appearing in the native API list is not pipeline support. |
| XR stereo | Select one conservative cut across both eyes and account for it once. Add stereo projection and eye routing, share order only where the eyes' depth orders agree, and retain resources until both eyes finish. Validate supported stereo modes on hardware, including coverage and transparent overlap when turning. |
| SOG v3 and standalone decoding | The [current SOG v3 spec](https://developer.playcanvas.com/user-manual/gaussian-splatting/formats/sog/) changes rotation and opacity encoding, permits opacity above one, and expands SH bands and palette indices. The [current upstream Streamed SOG spec](https://developer.playcanvas.com/user-manual/gaussian-splatting/formats/streamed-sog/) still uses **manifest v1**, now with v2 or v3 shards. Share versioned metadata, validation and attribute decoding between the standalone SOG importer/runtime loader and the raw/bake stream readers. Keep whole-asset and bounded page I/O separate. Before claiming v3 support, define how packed formats and shaders represent the new opacity and SH range, how optional data is handled, and whether the bake layout needs a new version. Test the same v3 data through standalone, raw and baked paths, retaining v1/v2 compatibility. |
| Pre-sort frustum filtering | Consider conservative LOD-node visibility shared by the streamed CPU and GPU ordering paths, without changing the committed cut or page residency. |
