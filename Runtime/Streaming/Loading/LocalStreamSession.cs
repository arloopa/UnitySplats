// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
#if GSPLAT_ENABLE_URP
using UnityEngine.Rendering.Universal;
#endif

namespace Gsplat.Streaming
{
    /// <summary>Unity-thread owner of one catalog, fixed pool, read wave and CPU order workspace.</summary>
    internal sealed partial class LocalStreamSession
    {
        internal const int PageCapacity = 4096;
        internal const long CatalogReservation = 64L * 1024 * 1024;
        internal const int MaxCoalescedPages = 8;
        const double SelectionPeriod = 0.10;
        const float QuickTurnDegrees = 4f;

        static long s_nextGeneration;
        readonly long m_generation;
        readonly GsplatStreamRenderer m_owner;
        readonly StreamSourceSpec m_spec;
        readonly CancellationTokenSource m_cancel;
        readonly Task m_precedingClose;
        readonly TaskCompletionSource<bool> m_opened = NewCompletion();
        readonly TaskCompletionSource<bool> m_closed = NewCompletion();
        readonly Dictionary<PageKey, ResidentPage> m_pages = new();
        readonly SortedDictionary<StreamReadUnit, string> m_failedUnits = new();
        readonly LodView[] m_views = new LodView[1];
        readonly StreamTransitionClaims m_claims = new();
        readonly HashSet<PageKey> m_committedKeys = new();
        readonly LocalStreamDiagnostics m_debug = new();
        readonly StreamInputAccount m_inputs = new();
        bool m_rawPool;

        IReadOnlyList<StreamCutMember> m_committed = Array.Empty<StreamCutMember>();
        IReadOnlyList<StreamCutMember> m_desired = Array.Empty<StreamCutMember>();
        PlayCanvasLodSelector.TargetWorkspace m_targetWorkspace;
        readonly StreamCoverage.PlanWorkspace m_plan = new();
        readonly List<StreamCoverageTransaction> m_groups = new();
        CoverageFloor m_floor;
        StreamCatalog m_catalog;
        GsplatStreamRendererImpl m_draw;
        GsplatSortPass m_gpuRadix;
        ComputeShader m_gpuSeed;
        StreamOrderBackend m_orderBackend;
        string m_sortFallbackReason, m_nativeSortFallbackReason;
        int m_nativeWebContextBytes, m_nativeWebWorkers;
#if UNITY_WEBGL && !UNITY_EDITOR
        WebNativeStreamOrder m_nativeWebOrder;
        WebStreamCpuOrder m_sorter;
#else
        StreamCpuOrder m_sorter;
#endif
        StreamBudget m_budget;
        StreamBudget.Lease m_catalogLease;
        StreamBudget.Lease m_poolLease;
        Task<StreamSourceOpen> m_openJob;
        IStreamPageSource m_adapter;
        StreamSourceOpen m_source;
#if UNITY_EDITOR
        internal int? SourceShDegree => m_source?.Profile.ShDegree;
#endif
        ReadWave m_wave;
        SortWork m_sort;
        Camera[] m_cameras = Array.Empty<Camera>();
        ViewFrame m_view;
        int m_target;
        int m_sortCapacity, m_terminalPages, m_physicalSlots, m_wavePageLimit;
        long m_waveBudget, m_budgetWaitEpoch = -1, m_quoteAttempts, m_targetSelections;
        long m_viewEpoch, m_selectedViewEpoch = -1, m_desiredEpoch, m_committedSequence, m_residencyEpoch;
        int m_covered, m_lastSelectedTarget;
        double m_nextSelection, m_nextViewSort;
        Quaternion m_lastSelectedRotation;
        Matrix4x4 m_publishedView, m_publishedTransform;
        int m_publishedLayer, m_publishedCamera;
        string m_capacityReason, m_targetReason, m_handoffReason;
        bool m_firstDraw, m_fullCoarseReady, m_poolReady, m_closing, m_drained, m_resourcesReleased;
        bool m_planDirty = true;
        long m_readyDemand = -1, m_readyCommit = -1, m_readyResident = -1;
        List<StreamCutMember> m_readyCut;

        internal Task Opened => m_opened.Task;
        internal Task Retirement => m_closed.Task;
        internal bool Closed => m_resourcesReleased;
#if UNITY_EDITOR
        internal CancellationToken AcceptanceCancellation => m_cancel.Token;
#endif
        internal GsplatStreamStatus Status { get; private set; } = GsplatStreamStatus.Opening;
        internal string Diagnostic { get; private set; }

        internal LocalStreamSession(GsplatStreamRenderer owner, in StreamSourceSpec spec,
            CancellationToken cancellation, Task precedingClose)
        {
            // All session construction is on the Unity thread, including threadless Web players.
            m_generation = ++s_nextGeneration;
            m_owner = owner;
            m_spec = spec;
            m_cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            m_precedingClose = precedingClose;
        }

        static TaskCompletionSource<bool> NewCompletion()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new();
#else
            return new(TaskCreationOptions.RunContinuationsAsynchronously);
#endif
        }

        internal Task Close()
        {
            BeginClose(GsplatStreamStatus.Closing);
            return m_closed.Task;
        }

        void BeginClose(GsplatStreamStatus phase)
        {
            if (m_closing)
                return;
            m_closing = true;
            Status = phase;
            // Cancellation prevents new consumers, not reuse. Running native reads/sorts and recorded graph draws
            // can hold references until they actually finish; TryFinishClose is their single teardown path.
            m_cancel.Cancel();
            m_adapter?.AbortPendingOnMainThread();
            m_draw?.StopDrawing();
            ClearGpuOffer();
            // Suspended entries have no worker references. The active one drains separately.
            m_budget?.ReleaseInputs(m_inputs);
            m_budget?.EndCatalog(this);
            m_opened.TrySetCanceled(m_cancel.Token);
        }

        internal bool Tick(StreamBudget budget)
        {
            if (m_closing)
                return TryFinishClose(false);
            if (!m_owner || !m_owner.isActiveAndEnabled ||
                Application.isPlaying != (m_spec.Domain == StreamSessionDomain.Play) || m_cancel.IsCancellationRequested)
            {
                BeginClose(m_cancel.IsCancellationRequested ? GsplatStreamStatus.Cancelled : GsplatStreamStatus.Closing);
                return TryFinishClose(false);
            }

            m_budget = budget;
            try
            {
                m_target = GsplatSettings.EffectiveStreamedLodTargetSplats;
                ObserveView();
                // A preview never allocates on an inspector/importer camera; a Play open still may
                // finish without any view. In-flight preview work drains when its last SceneView closes.
                if (!m_poolReady && (m_spec.Domain == StreamSessionDomain.Play || m_view.Present))
                {
                    UpdateOpen(budget);
                    // A threadless player can run an OpenAsync continuation inline. It may already
                    // have closed this pool; do not start the first read after its cancellation.
                    if (m_closing)
                        return TryFinishClose(false);
                }
                if (m_poolReady)
                {
                    m_draw.SetAppearance(m_owner);
                    UpdateStream();
                }
                ReportActivity();
            }
            catch (OperationCanceledException) when (m_cancel.IsCancellationRequested)
            {
                BeginClose(GsplatStreamStatus.Cancelled);
            }
            catch (Exception ex)
            {
                Diagnostic = ex.Message;
                if (!m_opened.Task.IsCompleted)
                    m_opened.TrySetException(ex);
                else if (m_owner)
                    Debug.LogWarning($"[Gsplat Stream] The session stopped: {Diagnostic}", m_owner);
                BeginClose(GsplatStreamStatus.OpenFailed);
            }
            return false;
        }

        void UpdateOpen(StreamBudget budget)
        {
            if (!m_precedingClose.IsCompleted)
                return;

            if (m_source == null)
            {
                if (m_openJob == null)
                {
                    // PlayerLoop drives this stage; RenderGraph may have no Game camera for the whole open.
                    // Only a necessary shared reservation can block the operation before the catalog exists.
                    // A rapid reopen can be created while its old pool is still retiring. Read project
                    // limits here, after the close barrier, so a truly idle account can take the edit
                    // without replacing an account or stranding a queued open on its old epoch.
                    budget.RefreshProjectLimitsWhileIdle();
                    if (m_budgetWaitEpoch == budget.Epoch)
                        return;
                    if (budget.Facts.CpuLimit < CatalogReservation)
                        throw new InvalidOperationException($"HardCapacity: catalog needs {CatalogReservation} CPU bytes, " +
                            $"available {budget.Facts.CpuLimit} CPU bytes.");
                    if (!budget.TryBeginCatalog(this, CatalogReservation, out m_catalogLease))
                    {
                        WaitForBudget(budget, "WaitingShared: the catalog preflight or its CPU reservation is busy.");
                        return;
                    }
                    m_budgetWaitEpoch = -1;
                    ValidatePipeline();
                    GsplatStreamRendererImpl.ValidateBackend(0);
                    ResolveSortBackend();
                    var ct = m_cancel.Token;
                    ++m_debug.CatalogReads;
                    m_adapter = StreamSourceFactory.Create(m_spec);
                    if (m_adapter is UriRawPageSource raw)
                        raw.Transport.BindPreparation(budget.Preparation);
                    else if (m_adapter is BakedStreamPageSource baked)
                        baked.BindBudget(budget);
#if UNITY_WEBGL && !UNITY_EDITOR
                    m_openJob = m_adapter.OpenAsync(ct);
#else
                    m_openJob = m_adapter.Affinity == StreamJobAffinity.WorkerOnly
                        ? Task.Run(() => m_adapter.OpenAsync(ct), ct) : m_adapter.OpenAsync(ct);
#endif
                    return;
                }
                if (!m_openJob.IsCompleted)
                    return;

                var readerJob = m_openJob;
                m_openJob = null;
                m_source = readerJob.GetAwaiter().GetResult();
                // The minimum backend was checked before I/O. Only the opened source can tell us
                // how many extra vertex bindings and resident planes this immutable pool requires.
                GsplatStreamRendererImpl.ValidateBackend(m_source.Profile.ShDegree);
                m_floor = PlayCanvasLodSelector.BuildFloor(m_source.Catalog, PageCapacity);
                foreach (var failure in m_source.InitialFailures)
                    m_failedUnits.Add(failure.Key, failure.Value);
                m_budgetWaitEpoch = -1;
            }

            if (m_budgetWaitEpoch == budget.Epoch)
                return;
            // A parsed source remains owned and counted across the wait. Reopening the manifest each tick
            // could monopolize the catalog allowance and prevent the existing pool from returning capacity.
            long bufferLimit = SystemInfo.maxGraphicsBufferSize;
            int sortLimit = int.MaxValue;
            int slotLimit = int.MaxValue;
#if UNITY_WEBGL && !UNITY_EDITOR
            bufferLimit = GsplatWebGpuStreamBackend.GetStoragePlaneLimit(bufferLimit);
#endif
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
            slotLimit = m_owner.AcceptanceMaxSlots;
            sortLimit = m_owner.AcceptanceMaxSortPoints;
#endif
#if UNITY_EDITOR
            m_checkLimits = (bufferLimit, sortLimit, slotLimit);
#endif
            ++m_quoteAttempts;
            var quote = StreamCapacityPlanner.Quote(m_source.Catalog, m_floor, m_target, m_view.Present ? m_views : null,
                bufferLimit, budget.PlanningFacts, CatalogReservation, orderBackend: m_orderBackend, maxSortPoints: sortLimit,
                allowHeadroom: budget.AllowOptionalHeadroom(this), maxPhysicalSlots: slotLimit,
                waveBytes: m_adapter.WaveBytes, nativeWebContextBytes: m_nativeWebContextBytes, shDegree: m_source.Profile.ShDegree,
                inputHeadroom: budget.PreferredHeadroom(m_adapter is RawStreamPageSource));
            long fallbackCpuBytes = 0;
#if UNITY_WEBGL && !UNITY_EDITOR
            if (m_orderBackend == StreamOrderBackend.WebNativeCpu && quote.Kind != CapacityKind.Impossible)
            {
                // Retaining several native catalogs must not exhaust the headroom needed by a
                // cooperative fallback if native WASM allocation fails. Only the retention check
                // uses this camera-free mandatory package; the native lease is still exact.
                var fallback = StreamCapacityPlanner.Quote(m_source.Catalog, m_floor, m_target, null,
                    bufferLimit, budget.PlanningFacts, CatalogReservation, StreamOrderBackend.WebCooperativeCpu,
                    sortLimit, allowHeadroom: false, maxPhysicalSlots: slotLimit, waveBytes: m_adapter.WaveBytes,
                    shDegree: m_source.Profile.ShDegree);
                if (fallback.Kind != CapacityKind.Impossible)
                    fallbackCpuBytes = fallback.CpuBytes;
            }
#endif
            if (quote.Kind == CapacityKind.Wait)
            {
                // A parsed waiter holds a bounded catalog lease, not the only preflight slot. If its
                // mandatory package cannot be committed, a later affordable open must be able to proceed.
                budget.ParkCatalog(this, quote, fallbackCpuBytes);
                WaitForBudget(budget, $"WaitingShared: {quote.Reason}");
                return;
            }
            if (quote.Kind == CapacityKind.Impossible)
                throw new NotSupportedException($"HardCapacity: {quote.Reason}");
            Func<bool> prepare = null;
            bool tryCooperativeQuote = false;
#if UNITY_WEBGL && !UNITY_EDITOR
            if (m_orderBackend == StreamOrderBackend.WebNativeCpu)
            {
                prepare = () =>
                {
                    var layout = quote.Caps;
                    if (WebNativeStreamOrder.TryCreate(layout.SortPoints, layout.PageSize, m_floor.RequiredLeaves,
                            out m_nativeWebOrder, out m_nativeSortFallbackReason))
                        return true;
                    // A capability probe does not allocate large WASM arrays. If these later fail,
                    // release the reserved package and quote the cooperative layout with the same
                    // billed catalog. Never open a larger/different workspace against the native quote.
                    m_orderBackend = StreamOrderBackend.WebCooperativeCpu;
                    m_nativeWebWorkers = m_nativeWebContextBytes = 0;
                    tryCooperativeQuote = true;
                    return false;
                };
            }
#endif
            if (!budget.TryCommitCapacity(this, quote, out m_poolLease, prepare: prepare, fallbackCpuBytes: fallbackCpuBytes))
            {
                if (tryCooperativeQuote)
                {
                    m_budgetWaitEpoch = -1;
                    return;
                }
                WaitForBudget(budget, $"WaitingShared: commit needs {quote.CpuBytes} CPU and {quote.GpuBytes} GPU bytes.");
                return;
            }

            // One atomic package lease includes the sort workspace, copied centers, physical GPU pool,
            // and one bounded wave. Requiring another 48 MiB global decode reservation would deadlock two
            // valid opens that had each already taken a share of the ledger.
            try
            {
                var caps = quote.Caps;
                var shader = Shader.Find("Gsplat/Standard");
                if (!shader || !shader.isSupported)
                    throw new NotSupportedException("The Gsplat/Standard shader is missing or unsupported.");
                m_draw = new GsplatStreamRendererImpl(caps.PageSize, caps.PhysicalSlots, m_source.Profile.ShDegree,
                    m_source.Profile.Antialiased, shader, layerOwner: m_owner.gameObject, gpuRadix: m_gpuRadix,
                    gpuSeed: m_gpuSeed, gpuSortPoints: m_gpuRadix != null ? caps.SortPoints : 0,
                    domain: m_spec.Domain);
                m_draw.SetViewAvailable(m_view.Present);
                m_draw.SetGpuPrimaryCamera(m_view.Camera);
                if (m_draw.UsesGpuOrder)
                    m_draw.GpuCutSubmitted = CommitGpuCut;
                else
                {
#if UNITY_WEBGL && !UNITY_EDITOR
                    if (m_orderBackend == StreamOrderBackend.WebCooperativeCpu)
                        m_sorter = new WebStreamCpuOrder(caps.SortPoints);
#else
                    m_sorter = new StreamCpuOrder(caps.SortPoints);
#endif
                }
                m_sortCapacity = caps.SortPoints;
                m_terminalPages = caps.TerminalPages;
                m_physicalSlots = caps.PhysicalSlots;
                m_poolGpuBytes = quote.GpuBytes;
                m_waveBudget = quote.WaveBytes;
                for (int n = 1; n <= MaxCoalescedPages && m_adapter.WaveBytes(PageCapacity, n) <= m_waveBudget; ++n)
                    m_wavePageLimit = n;
                if (m_wavePageLimit == 0)
                    throw new InvalidOperationException("The pool package lacks a required decode wave.");
            }
            catch
            {
                // No view could have recorded an order yet: partially created buffers can be closed immediately.
                DisposeSortWorkspace();
                m_draw?.Dispose();
                m_draw = null;
                m_poolLease.Dispose();
                m_poolLease = null;
                throw;
            }
            m_catalog = m_source.Catalog;
            m_capacityReason = quote.Kind == CapacityKind.Partial ? $"HardCapacity: {quote.Reason}" : null;
            m_rawPool = m_adapter is RawStreamPageSource;
            if (m_rawPool) budget.AttachRawPool();
            m_debug.OpenBasis = quote.Basis.ToString();
            m_debug.QuotedDirectPages = quote.QuotedDirectPages;
            m_poolReady = true;
            budget.EndCatalog(this);
            Status = GsplatStreamStatus.CatalogReady;
            SetDesired(m_floor.Members);
            m_opened.TrySetResult(true);
        }

        void WaitForBudget(StreamBudget budget, string reason)
        {
            m_budgetWaitEpoch = budget.Epoch;
            Diagnostic = reason;
        }

        static void ValidatePipeline()
        {
#if GSPLAT_ENABLE_URP
            if (GraphicsSettings.currentRenderPipeline is not UniversalRenderPipelineAsset)
                throw new NotSupportedException("Local streamed SOG requires Universal Render Pipeline with RenderGraph.");
#if !UNITY_6000_4_OR_NEWER
            // Compatibility Mode was an optional URP setting through 6000.3; later SDKs removed it.
            if (GraphicsSettings.TryGetRenderPipelineSettings<RenderGraphSettings>(out var settings) &&
                settings.enableRenderCompatibilityMode)
                throw new NotSupportedException("Local streamed SOG does not support URP Compatibility Mode.");
#endif
#else
            throw new NotSupportedException("Universal Render Pipeline is not installed.");
#endif
        }

        void ObserveView()
        {
            int layer = 1 << m_owner.gameObject.layer;
            bool preview = m_spec.Domain == StreamSessionDomain.EditorPreview;
            var camera = preview ? m_spec.PreviewCamera?.Invoke() : Camera.main;
            if (!preview && !AcceptsCamera(camera, layer))
            {
                camera = null;
                int count = Camera.allCamerasCount;
                if (m_cameras.Length < count)
                    m_cameras = new Camera[count];
                if (count > 0)
                {
                    count = Camera.GetAllCameras(m_cameras);
                    for (int i = 0; i < count; ++i)
                    {
                        var fallback = m_cameras[i];
                        if (AcceptsCamera(fallback, layer) && (!camera || fallback.GetInstanceID() < camera.GetInstanceID()))
                            camera = fallback;
                    }
                }
            }

            if (!camera || preview && (camera.cameraType != CameraType.SceneView || camera.stereoEnabled ||
                (camera.cullingMask & layer) == 0))
            {
                if (m_view.Present)
                {
                    m_view = default;
                    ++m_viewEpoch;
                    m_selectedViewEpoch = -1;
                }
                m_draw?.SetViewAvailable(false);
                m_draw?.SetGpuPrimaryCamera(0);
                ClearGpuOffer();
                return;
            }

            var transform = m_owner.transform.localToWorldMatrix;
            var view = camera.worldToCameraMatrix * transform;
            var projection = camera.projectionMatrix;
            int id = camera.GetInstanceID();
            bool changed = !m_view.Present || !m_view.Matches(id, layer, view, transform, projection);
            m_view = new ViewFrame(id, layer, view, transform, projection, camera.transform.rotation);
            if (changed)
            {
                ++m_viewEpoch;
                var local = transform.inverse;
                // Keep the existing desktop PlayCanvas distance axis and its vertical source scale.
                float scale = Mathf.Max(1e-6f, transform.GetColumn(1).magnitude);
                m_views[0] = new LodView(local.MultiplyPoint3x4(camera.transform.position),
                    local.MultiplyVector(camera.transform.forward),
                    camera.orthographic ? LodProjection.Orthographic : LodProjection.Perspective,
                    camera.fieldOfView, camera.aspect, false, camera.orthographicSize, scale, true,
                    viewVertical: camera.orthographic ? new Vector3(view.m10, view.m11, view.m12) : null);
            }
            m_draw?.SetViewAvailable(true);
            m_draw?.SetGpuPrimaryCamera(id);
        }

        static bool AcceptsCamera(Camera camera, int layer) => camera && camera.isActiveAndEnabled &&
            camera.cameraType == CameraType.Game && !camera.stereoEnabled && (camera.cullingMask & layer) != 0 &&
            !GsplatRelighting.IsProxyCamera(camera);

        void RefreshTarget(double now)
        {
            if (!m_fullCoarseReady || !m_view.Present)
                return;
            if (m_selectedViewEpoch == m_viewEpoch && m_lastSelectedTarget == m_target)
                return;
            bool newTarget = m_lastSelectedTarget != m_target;
            bool first = m_selectedViewEpoch < 0;
            if (!first && !newTarget && now < m_nextSelection &&
                Quaternion.Angle(m_lastSelectedRotation, m_view.Rotation) < QuickTurnDegrees)
                return;

            using var sample = s_selectTargetMarker.Auto();
            ++m_targetSelections;
            m_targetWorkspace ??= new PlayCanvasLodSelector.TargetWorkspace();
            var selected = m_targetWorkspace.SelectLive(m_catalog, m_views, m_floor, m_target,
                m_sortCapacity, m_terminalPages, m_desired);
            m_selectedViewEpoch = m_viewEpoch;
            m_lastSelectedTarget = m_target;
            m_lastSelectedRotation = m_view.Rotation;
            m_nextSelection = now + SelectionPeriod;
            m_progressTargetRejection = selected.FirstRejected?.Reason;
            m_targetReason = selected.FirstRejected is { } rejected
                ? $"{rejected.Reason}: node {rejected.Node} needs {rejected.Needed}; limit={rejected.Limit}." : null;
            SetDesired(selected.DesiredMembers);
        }

        void SetDesired(IReadOnlyList<StreamCutMember> cut)
        {
            if (SameCut(m_desired, cut))
                return;
            m_desired = cut;
            ++m_desiredEpoch;
            m_planDirty = true;
        }

        internal bool TryFinishClose(bool shutdown)
        {
            if (!m_closing)
                return false;
            if (m_resourcesReleased)
                return true;
#if UNITY_WEBGL && !UNITY_EDITOR
            // Unity must keep pumping network abort and cooperative work. A native request is also
            // polled to its last-reader acknowledgement: synchronously joining it here would violate
            // browser main-thread constraints and may stall other sessions sharing the pool.
            m_nativeWebOrder?.Advance();
            m_sorter?.Advance(0);
#else
            if (shutdown)
            {
                // HTTP continuations need Unity's thread to resume. Shutdown may join only native workers.
                m_adapter?.AbortPendingOnMainThread();
                if (m_adapter?.Affinity == StreamJobAffinity.WorkerOnly)
                {
                    ObserveTask(m_openJob);
                    ObserveTask(m_wave?.Job);
                }
                ObserveTask(m_sort?.Job);
            }
#endif
            if (!StreamSessionEligibility.WorkersDrained(m_openJob, m_wave?.Job, m_sort?.Job))
                return false;

            if (!m_drained)
            {
                // Drain actual CPU borrows before disposing arrays. The pool's GPU/CPU package remains counted
                // until graph references and fences retire, even after workers finish on another thread.
                if (m_wave?.Job.Status == TaskStatus.RanToCompletion)
                    DisposePages(m_wave.Job.Result);
                _ = m_openJob?.Exception;
                _ = m_wave?.Job.Exception;
                _ = m_sort?.Job.Exception;
                m_openJob = null;
                m_wave = null;
                ClearSort();
                foreach (var page in m_pages.Values)
                    if (page.Centers.IsCreated)
                        page.Centers.Dispose();
                m_pages.Clear();
                m_committedKeys.Clear();
                m_claims.RetainOnly(Array.Empty<StreamCoverageTransaction>());
                m_committed = Array.Empty<StreamCutMember>();
                m_desired = Array.Empty<StreamCutMember>();
                m_groups.Clear();
                m_plan.Groups.Clear();
                m_targetWorkspace = null;
                m_readyWorkspace.AllReady.Clear();
                m_readyCut = null;
                DisposeSortWorkspace();
                m_floor = null;
                m_catalog = null;
                m_source = null;
                if (m_rawPool) m_budget.DetachRawPool();
                m_adapter?.Dispose();
                m_adapter = null;
                m_catalogLease?.Dispose();
                m_catalogLease = null;
                m_drained = true;
            }

            if (m_draw != null)
            {
                bool released = shutdown ? m_draw.TryFinishTerminalClose() : m_draw.TryFinishClose();
                if (!released)
                {
                    if (m_draw.RetirementFailure != null && !m_closed.Task.IsCompleted)
                    {
                        Diagnostic = $"StreamGpuRetirement: {m_draw.RetirementFailure} Protected GPU resources remain accounted.";
                        m_closed.TrySetException(new InvalidOperationException(Diagnostic));
                    }
                    return false;
                }
                m_draw = null;
            }
            m_poolLease?.Dispose();
            m_poolLease = null;
            m_cancel.Dispose();
            if (Status == GsplatStreamStatus.Closing)
                Status = GsplatStreamStatus.Closed;
            m_resourcesReleased = true;
            m_closed.TrySetResult(true);
            return true;
        }

        void DisposeSortWorkspace()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            m_nativeWebOrder?.Dispose();
            m_nativeWebOrder = null;
#endif
            m_sorter?.Dispose();
            m_sorter = null;
        }

        static void ObserveTask(Task task)
        {
            if (task == null)
                return;
            try { task.GetAwaiter().GetResult(); }
            catch (Exception) { /* Opening and worker paths own exception reporting; shutdown only joins. */ }
        }

        static void DisposePages(PreparedStreamPage[] pages)
        {
            if (pages == null)
                return;
            foreach (var page in pages)
                page?.Dispose();
        }

        static bool SameCut(IReadOnlyList<StreamCutMember> a, IReadOnlyList<StreamCutMember> b)
        {
            if (a.Count != b.Count)
                return false;
            for (int i = 0; i < a.Count; ++i)
                if (!a[i].SameMember(b[i]))
                    return false;
            return true;
        }

        readonly struct ViewFrame
        {
            internal readonly int Camera, Layer;
            internal readonly Matrix4x4 View, Transform, Projection;
            internal readonly Quaternion Rotation;
            internal bool Present => Camera != 0;

            internal ViewFrame(int camera, int layer, Matrix4x4 view, Matrix4x4 transform, Matrix4x4 projection,
                Quaternion rotation)
            {
                Camera = camera;
                Layer = layer;
                View = view;
                Transform = transform;
                Projection = projection;
                Rotation = rotation;
            }

            internal bool Matches(int camera, int layer, Matrix4x4 view, Matrix4x4 transform, Matrix4x4 projection) =>
                Camera == camera && Layer == layer && View == view && Transform == transform && Projection == projection;
        }

    }
}
