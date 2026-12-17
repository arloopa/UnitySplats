# Changelog

All notable changes to UnitySplats are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- Experimental Streamed SOG LOD for Unity 6 URP RenderGraph. It accepts a version 1 LOD manifest with unpacked SOG v1/v2 shards at SH0–SH3, with ZIP input in the Editor. Native support is limited to eligible Direct3D 11/12, Vulkan and Metal devices. Web players require WebGPU. XR, other render pipelines, and cross-renderer streamed transparency sorting are not supported.
- Create lightweight stream descriptors, preview raw data in Scene View, and explicitly bake, publish, or remove embedded output. The Inspector shows source bounds, SH degree and per-level counts. Local and CI builds use the same publication checks.
- Set the TARGET point count applied to each stream and shared CPU/GPU caps (defaults: 4,000,000 points, 352 MiB CPU, 256 MiB GPU). The scheduler establishes coarse coverage before refining nearby regions; it can skip intermediate levels. The renderer reports readiness, coverage, quality and capacity limits.
- Stream from a local path, StreamingAssets, or an HTTP(S) manifest, or play published blocks. Native readers prepare pages on a worker. Web readers share a bounded main-thread preparation allowance. The scheduler reuses validated input across read batches when the memory budget and demand allow it. Raw read reordering is bounded by distance and fairness; define `GSPLAT_LOD_DISABLE_RAW_REORDERING` to keep the original order.
- Display streamed splats with GPU radix sorting where available, asynchronous CPU sorting on native platforms, and optional WebGPU native workers or cooperative sorting on Web. Scene View supports bounds picking and fitting existing Box Colliders. Live point-size and SH controls change drawing without reopening the stream.

## [2.3.0] - 2026-12-16

### Added

- PLY, SOG and SPZ files now decode on all CPU cores, in Editor imports and in `GsplatRuntimeLoader`. SOG images decode concurrently, and Spark packing (GLB and the buffered reader APIs) and `GsplatDecodedData.Validate` run in parallel as well. On an 8-core, 16-thread CPU, PLY and SOG files loaded about 5–7× faster and SPZ files about 3–5× faster. The decoded splats are bit-identical to single-threaded decoding. Contributed by clock-worked in #6.
- `GsplatDecodeOptions.UseParallelDecode` (default `true`) switches parallel decoding off, and `GsplatDecodeOptions.MaxDecodeWorkers` caps the worker count (default `0`: one less than the logical core count, at most 16). WebGL players always decode on one thread.

### Changed

- Standard PLY files whose vertex properties are all 32-bit floats are read in 64 MB blocks of whole splats instead of one value at a time, and each block is decoded before the next is read, so memory stays at one block for any file size. Files with other property types keep the previous reader.
- Progress callbacks still run only on the thread that called the loader, also when decoding uses worker threads, so callbacks that use main-thread-only APIs such as `EditorUtility.DisplayProgressBar` or UI keep working.
- Standard PLY bounds are now computed from the exact minimum and maximum, like SOG and SPZ, so they can differ from earlier versions in the last bit. Splat data is unchanged.

## [2.2.0] - 2026-12-07

### Added

- Clear import and load errors that name the size, the limit and what to change when a scene cannot fit, instead of a bare `OutOfMemoryException` or a rejected GPU dispatch. They cover Unity's 4 GiB per-array limit, the device's maximum GPU buffer size and the GPU sort's 251,654,400-splat capacity.

### Changed

- PLY (standard and compressed), SPZ and SOG files now import and load one splat at a time, straight into the final Spark or Uncompressed asset, without a full-precision intermediate copy of the whole file. Spark imports at SH degree 3 now peak at about 56 bytes per splat instead of about 236. GLB keeps the previous path; the GLB container's 4 GB limit keeps it below the per-array limit. The public `GsplatDecodedData` reader APIs are unchanged.
- Standard and compressed PLY files are read through a 1 MB buffer instead of one stream read per value, and standard PLY import no longer builds a property-name string for every spherical-harmonic value. A 33M-splat SH degree 3 import took about 20% less time.

### Fixed

- Fixed `OutOfMemoryException` in `GsplatDecodedData` when importing large files with SH (above about 23.9M splats at SH degree 3, or 14.9M at SH degree 4), whatever the free memory. The decoder kept all SH coefficients in one array, and Unity cannot allocate a single array of 4 GiB or more. Converting the file to SPZ did not help.
- Fixed `Thread group count is above the maximum allowed limit` and missing splats above 16,776,960 splats, either in one renderer or across renderers merged by cross-renderer sorting. Depth, order-initialization, sort-setup, copy and merge passes launched one thread group per 256 splats on a single axis, and graphics APIs allow at most 65,535 groups per axis. They now use a 2D grid of groups.
- Fixed the final instance of splats not being drawn for some splat counts above 16,777,216, where the draw call's instance count lost precision in float arithmetic.

## [2.1.2] - 2026-11-30

### Fixed

- Fixed compilation on Unity 6000.6, which rejects the obsolete `Object.GetInstanceID()` that the Web sort timing log used as a resource label (`CS0619`, introduced in 2.1.0). The log now labels each sort resource with its own counter, so WebGPU order-buffer resources no longer all report `resource=0`.
- Removed Unity 6000.6 deprecation warnings by using the `FindObjectsByType` overload without `FindObjectsSortMode` on 6000.6 and newer. Earlier Unity versions keep the previous overload, and results are still unsorted.

### Fixed

- The CPU fallback sorter (WebGPU, WebGL, Direct3D 11, OpenGL) no longer re-sorts every frame while the camera, renderer transform, splat count and selection are unchanged. With the default **Sort Mode** `Always`, Web players previously spent a full main-thread sort on every frame even with a static camera.
- The CPU fallback sort evaluates each splat's view depth once and moves keys with their IDs, instead of recomputing depths from randomly ordered centers in all four radix passes. The sorted order is unchanged and the sort is about 4× faster in a 1M-splat benchmark. It uses 7 more bytes of temporary CPU memory per splat.

## [2.1.0] - 2026-11-18

### Added

- Opt-in native pthread CPU sorting for Unity 6000+ WebGPU. An internal request cap is limited by Unity's available precreated workers; it is not a public worker-count setting and does not increase Unity's allocation. The existing main-thread sorter remains the fallback when native sorting is unavailable. ([#3](https://github.com/arloopa/UnitySplats/pull/3), thanks @RuyeRuye)
- Opt-in CPU sort optimization for fully uploaded static uncompressed/Spark sources: octree visibility selection followed by one global near-exact/far-bucket view-depth sort. The previous completed order remains drawable while the next job runs. When multiple compatible cameras share a renderer, frustum culling is disabled and the complete source-ID set is used.
- `Near Exact Distance` (default 40 world units) controls the exact/far split. Nearby selected points use full 32-bit depth keys; far points use the high 18 bits of the sortable depth key. Setting the distance to `0` sorts all selected points exactly without disabling culling.
- Opt-in `Show Debug Log` timing summaries for CPU sorting and uploads, including selected-point count, exact near-point count, job age and view-depth-axis change.

### Changed

- WebGPU CPU draw order now uses a StructuredBuffer and can upload only the visible prefix, directly from native output when native sorting is active. Splat data remains in sampled textures. This storage choice applies even with the new features disabled; WebGL retains its RGBA8 order texture.

### Fixed

- WebGPU devices that report no vertex-stage storage buffers (for example in WebGPU compatibility mode) keep the RGBA8 order texture instead of the new order StructuredBuffer, so splats still render there.
- Player builds for graphics APIs other than WebGPU now strip the WebGPU-only `GSPLAT_ORDER_BUFFER` shader variants, restoring the previous `Gsplat/Standard` variant count and shader build time on those platforms.
- The Editor test assembly references `Unity.Mathematics` and the Unity Test Framework explicitly, so the package tests compile again.

## [2.0.0] - 2026-10-21

### Added

- Merged proxy-mesh and volume relighting into one root-level **Gaussian Relighting** component with a **Volume** (default) / **Proxy Mesh** mode selector. The existing proxy binding remains as a hidden compatibility backend and is not removed from old scenes.
- Added the proxy-free **Volume** mode, which derives a two-sided surfel normal from each Gaussian's thinnest rotated axis, automatically combines up to four affecting directional/point/spot lights, and estimates soft self-occlusion through a renderer-local opacity field. Local lights use Unity-style inverse-square and range attenuation; an optional single-light override supports focused comparisons.
- Added a rebuildable opacity-field inspector and editor tests for the unified lighting component. Existing proxy-mesh Gaussian Relighting remains available through Proxy Mesh mode and as a disabled-controller fallback.

### Fixed

- Fixed Volume relighting re-scanning every splat and allocating a new opacity volume on every frame when its opacity field could not be built (for example an asset without CPU-side splat data or a non-finite splat center). A failed build is now kept until its inputs change, and lighting continues without self-occlusion instead of turning off.
- Reduced Volume relighting memory: the opacity field is built in native scratch memory that is freed immediately (previously up to 18 MB of managed garbage per rebuild), smoothing runs in place, and renderers that draw the same asset with the same field settings share one 3D texture.
- Reduced Volume relighting GPU cost: lights that do not reach a splat no longer march its shadow ray, the march stops once a ray is fully occluded, opacity texels decode without a per-sample `log()`, and per-renderer constants are computed on the CPU. Devices without R8 3D-texture support fall back to lighting without self-occlusion.

## [1.2.0] - 2026-08-18

### Fixed

- Fixed incorrect splat compositing on Direct3D 11 when a large camera-depth range caused nearby splats to collide in the former 16-bit CPU sort. The fallback now preserves full 32-bit float depth order.
- Fixed Direct3D 11 Scene views consuming an order sorted from the Main camera. The CPU fallback now follows the active Scene/Game viewport and discards in-flight results when the selected viewport changes.
- Matched the GPU sort's stable handling of equal view depths in the CPU fallback, preventing localized ordering artifacts at camera angles where SPARK half-float centers produce tied depth keys.

## [1.1.0] - 2026-07-22

### Added

- Added Scene-view selection of `GsplatRenderer` GameObjects through transformed splat bounds without requiring a collider.
- Added multi-object editing to the renderer inspector, including mixed values and batch `BoxCollider` fitting.
- Added cross-renderer sorting controls and compatibility guidance to `Project Settings > Gsplat`.
- Added hover tooltips for every editable `GsplatRenderer` inspector control.

### Changed

- Enabled cross-renderer per-splat sorting by default for compatible Spark renderers; existing project settings migrate once while preserving subsequent manual changes.

## [1.0.1] - 2026-07-22

### Fixed

- Fixed Unity 6.5 compilation by replacing deprecated 32-bit `GetInstanceID()` cache keys with direct Unity object references, compatible with Unity's 64-bit `EntityId` transition.

### Documentation

- Added an OpenUPM installation option that lets Unity resolve the declared Unity.WebP dependency automatically.

## [1.0.0] - 2026-07-22

### Added

- Added PlayCanvas standard/compressed PLY, SOG v1/v2, SPZ v1-v4, and Gaussian-splat GLB decoding.
- Added editor import and runtime byte/stream loading with automatic coordinate conversion.
- Added asynchronous CPU sorting for D3D11, OpenGL Core, and OpenGL ES 3.1 while retaining GPU radix sorting on supported D3D12, Vulkan, and Metal devices.
- Added a texture-backed OpenGL draw path for devices that report zero vertex-stage storage-buffer slots, preventing `Gsplat/Standard` GLSL link failures on affected GLES drivers.
- Added Unity 6 URP RenderGraph and compatibility-mode integration.
- Added 3DGS antialiasing opacity compensation and corrected degree-4 spherical-harmonic evaluation.
- Added SPZ coordinate-system extension parsing, including rotated Adobe coordinate frames.
- Added exact per-renderer active source ranges, including async-upload prefix safety and mapped CPU/GPU sorting. Explicit ranges bypass compute cutouts until cleared.
- Added Project-to-Hierarchy and Project-to-Scene drag-and-drop creation of configured `GsplatRenderer` GameObjects.
- Set Project-to-Hierarchy and Project-to-Scene drag-created splats to 180 degrees local Z rotation.
- Added an experimental WebGL 2 renderer using sampled splat/order textures and main-thread CPU sorting, with no compute or structured-buffer allocation.
- Added optional global depth sorting across multiple `GsplatRenderer` instances. Global sorting supports Spark compression and falls back to per-renderer sorting when its compatibility requirements are not met. ([upstream #28](https://github.com/wuyize25/gsplat-unity/pull/28))
- Added runtime PLY loading from byte arrays. ([upstream #34](https://github.com/wuyize25/gsplat-unity/pull/34))
- Added automatic `BoxCollider` fitting from imported splat bounds, with an inspector action for manual refitting.
- Added a per-file Gaussian-splat GLB importer override and `Assets > UnitySplats > Choose GLB Importer...` so UnitySplats can coexist with general-purpose GLB importers.
- Added an optional Package Manager sample demonstrating runtime PLY byte loading and asset cleanup.

### Changed

- Rebranded the package as UnitySplats and changed its Unity Package Manager identifier from `wu.yize.gsplat` to `com.arloopa.unitysplats`.
- Changed the OpenGL packed-data fallback to RGBA8 byte textures so Mali devices that reject sampled `R32_UInt` textures can render.
- Enabled the texture-backed draw path on every OpenGL ES device because some Honor/Mali drivers advertise vertex SSBO slots but still reject Unity's generated buffer bindings.
- Enabled `GammaToLinear` by default and added a one-time serialized migration that preserves later manual changes.

### Fixed

- Hardened mobile portability with 256-thread compute kernels, non-subnormal mesh instance IDs, and cross-API-safe structured-buffer layouts.
- Made asynchronous GPU uploads resource-owned and cancellation-safe, and fixed renderer/global-buffer release paths.
- Prevented global-merge buffer aliasing for four or more renderers and preserved layer, queue, and packed-index constraints through automatic fallback.
- Released partially created GPU resources when runtime capability checks fail.
- Added compatibility decoding for logarithmic GLB scales emitted by `splat-transform` 2.6.0 and older while preserving strict `KHR_gaussian_splatting` validation for current exporters.
- Fixed PLY header parsing to count only vertex element properties, including files exported by Apple's ml-sharp. ([upstream #33](https://github.com/wuyize25/gsplat-unity/pull/33))
- Fixed URP compilation on Unity 6000.4 and newer, where the legacy `ScriptableRenderPass.Execute` override was removed in favor of RenderGraph.
- Fixed Project-to-Hierarchy drag-and-drop on Unity 6000.4 and newer by using the 64-bit `EntityId` handler instead of the obsolete 32-bit `InstanceID` delegate.

[unreleased]: https://github.com/arloopa/UnitySplats/compare/v2.3.0...HEAD
[2.3.0]: https://github.com/arloopa/UnitySplats/compare/v2.2.0...v2.3.0
[2.2.0]: https://github.com/arloopa/UnitySplats/compare/v2.1.2...v2.2.0
[2.1.2]: https://github.com/arloopa/UnitySplats/compare/v2.1.1...v2.1.2
[2.1.1]: https://github.com/arloopa/UnitySplats/compare/v2.1.0...v2.1.1
[2.1.0]: https://github.com/arloopa/UnitySplats/compare/v2.0.0...v2.1.0
[2.0.0]: https://github.com/arloopa/UnitySplats/compare/v1.2.0...v2.0.0
[1.2.0]: https://github.com/arloopa/UnitySplats/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/arloopa/UnitySplats/compare/v1.0.1...v1.1.0
[1.0.1]: https://github.com/arloopa/UnitySplats/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/arloopa/UnitySplats/releases/tag/v1.0.0
