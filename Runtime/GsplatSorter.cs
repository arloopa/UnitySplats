// Copyright (c) 2025 Yize Wu
// Copyright (c) 2026 Keir Rice
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
#if UNITY_EDITOR
using UnityEditor;
#endif
using UnityEngine;
using UnityEngine.Rendering;

namespace Gsplat
{
    public interface IGsplat
    {
        public Transform transform { get; }
        public uint RemainingCount { get; }
        public ISorterResource SorterResource { get; }
        public bool isActiveAndEnabled { get; }
        public bool Valid { get; }
        public bool ComputeSortRequired { get; }
        public void ComputeDepth(CommandBuffer cmd, Matrix4x4 matrixMv);
        public void Draw();

        // Used by GsplatSorter to populate the global packed buffer.
        public GsplatResource GsplatResource { get; }
        public uint SplatCount { get; }
        public byte SHBands { get; }
    }

    public interface ISorterResource
    {
        public GraphicsBuffer OrderBuffer { get; }
        public GraphicsBuffer InputKeys { get; }
        public bool Initialized { get; set; }
        public void Dispose();
    }

    // some codes of this class originated from the GaussianSplatRenderSystem in aras-p/UnityGaussianSplatting by Aras Pranckevičius
    // https://github.com/aras-p/UnityGaussianSplatting/blob/main/package/Runtime/GaussianSplatRenderer.cs
    public class GsplatSorter
    {
        const int k_cpuSortRadix = 1 << 8;
        const int k_cpuSortPasses = sizeof(uint);
        const int k_cpuCancellationCheckMask = (1 << 14) - 1;

        sealed class CpuCenterCache
        {
            public readonly Vector3[] Centers;
            public int RefCount;

            public CpuCenterCache(Vector3[] centers)
            {
                Centers = centers;
            }
        }

        sealed class CpuSortWorkspace
        {
            public uint[] Order = Array.Empty<uint>();
            public uint[] ScratchOrder = Array.Empty<uint>();
            public uint[] Keys = Array.Empty<uint>();
            public uint[] ScratchKeys = Array.Empty<uint>();
            public readonly int[] Histograms = new int[k_cpuSortPasses * k_cpuSortRadix];
            public readonly int[] Offsets = new int[k_cpuSortRadix];

            public void EnsureCapacity(int count)
            {
                if (Order.Length < count)
                    Order = new uint[count];
                if (ScratchOrder.Length < count)
                    ScratchOrder = new uint[count];
                if (Keys.Length < count)
                    Keys = new uint[count];
                if (ScratchKeys.Length < count)
                    ScratchKeys = new uint[count];
            }
        }

        readonly struct CpuSortRequest
        {
            public readonly Vector3[] Centers;
            public readonly uint[] SourceIds;
            public readonly int Count;
            public readonly int Generation;
            public readonly GsplatSkinningSnapshot Skinning;
            public readonly float M20;
            public readonly float M21;
            public readonly float M22;
            public readonly float M23;

            public CpuSortRequest(Vector3[] centers, uint[] sourceIds, int count, int generation,
                Matrix4x4 matrixMv, GsplatSkinningSnapshot skinning)
            {
                Centers = centers;
                SourceIds = sourceIds;
                Count = count;
                Generation = generation;
                Skinning = skinning;
                M20 = matrixMv.m20;
                M21 = matrixMv.m21;
                M22 = matrixMv.m22;
                M23 = matrixMv.m23;
            }

            // Keep the non-deformed construction path stable for tests and package users that
            // reflect the CPU fallback implementation for diagnostics.
            public CpuSortRequest(Vector3[] centers, uint[] sourceIds, int count, int generation,
                Matrix4x4 matrixMv) : this(centers, sourceIds, count, generation, matrixMv, null)
            {
            }

            public float Depth(uint sourceId)
            {
                Vector3 center = Centers[sourceId];
                if (Skinning != null)
                    center = Skinning.TransformPoint(sourceId, center);
                return M20 * center.x + M21 * center.y + M22 * center.z + M23;
            }

            public uint SourceId(int selectionIndex) =>
                SourceIds == null ? (uint)selectionIndex : SourceIds[selectionIndex];
        }

        readonly struct CpuSortResult
        {
            public readonly int Generation;
            public readonly int Count;
            public readonly double SortMs;

            public CpuSortResult(int generation, int count, double sortMs = 0)
            {
                Generation = generation;
                Count = count;
                SortMs = sortMs;
            }
        }

        class Resource : ISorterResource
        {
            readonly bool m_usesGpuSort;
            bool m_disposed;

            Vector3[] m_cpuCenters;
            uint[] m_activeSourceIds;
            int m_cpuGeneration;
            CpuSortRequest m_pendingCpuRequest;
            bool m_hasPendingCpuRequest;
            Task<CpuSortResult> m_cpuTask;
            CancellationTokenSource m_cpuCancellation;
            CpuSortWorkspace m_idleCpuWorkspace = new();
            CpuSortWorkspace m_activeCpuWorkspace;
            readonly Texture2D m_orderTexture;
            Color32[] m_orderTextureData;
            GsplatWebNativeSort m_nativeSort;
            CpuSortResult m_nativeResult;
            GsplatWebSortDiagnostics m_nativeDiagnostics;
            double m_pendingCpuSampledAt, m_nativeSampledAt, m_nativePendingMs;
            double m_legacySortSum, m_legacySortMax;
            double m_legacyUploadSum, m_legacyUploadMax;
            double m_legacyLogAt = GsplatWebSortDiagnostics.NowMs;
            int m_legacySamples;
            Vector3 m_nativeDepthDirection, m_currentCpuDepthDirection;
            bool m_nativeRejected;
            bool m_reportedNativeStart;
            bool m_reportedSkinningFallback;
            readonly int m_capacity;

            // Debug-log label that tells resources sharing an asset apart. A plain counter avoids
            // Object.GetInstanceID(), which newer Unity 6 releases reject as obsolete (CS0619).
            static int s_nextLogId;
            readonly int m_logId = ++s_nextLogId;

            GsplatCpuSpatialSort m_spatialSort;
            bool m_spatialRejected, m_cpuOrderDeferred;
            int m_cpuCameraFrame = int.MinValue, m_cpuMultiCameraFrame = int.MinValue;
            Camera m_cpuFirstCamera;

            public void ObserveCpuCamera(Camera camera, int layer)
            {
                if (m_usesGpuSort || m_disposed || !camera || camera.cameraType == CameraType.Preview ||
                    GsplatRelighting.IsProxyCamera(camera) || (camera.cullingMask & (1 << layer)) == 0) return;
                int frame = Time.frameCount;
                if (m_cpuCameraFrame != frame)
                {
                    m_cpuCameraFrame = frame;
                    m_cpuFirstCamera = camera;
                }
                else if (m_cpuFirstCamera != camera)
                    m_cpuMultiCameraFrame = frame;
            }

            public bool AllowCpuSpatialCulling(Camera camera, int layer) =>
                camera && (camera.cullingMask & (1 << layer)) != 0 &&
                m_cpuMultiCameraFrame < Time.frameCount - 1;


            public GraphicsBuffer OrderBuffer { get; }
            public GraphicsBuffer InputKeys { get; private set; }
            public GsplatSortPass.SupportResources Resources { get; }
            public bool Initialized { get; set; }
            public bool UsesGpuSort => m_usesGpuSort;
            public GsplatAsset CpuAsset { get; private set; }
            public uint LastCpuRequestedCount { get; private set; } = uint.MaxValue;
            Vector4 m_lastCpuDepthAxis;

            public Resource(uint count, GraphicsBuffer orderBuffer, bool useGpuSort, Texture2D orderTexture)
            {
                OrderBuffer = orderBuffer;
                m_usesGpuSort = useGpuSort;
                m_orderTexture = orderTexture;
                m_capacity = checked((int)count);
                if (useGpuSort)
                {
                    InputKeys = new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)count, sizeof(uint));
                    Resources = GsplatSortPass.SupportResources.Load(count);
                }
                else
                {
                    InputKeys = null;
                    Resources = default;
                }

                Initialized = false;
            }

            public void BindCpuCenters(GsplatAsset asset, Vector3[] centers)
            {
                if (m_usesGpuSort || m_disposed)
                    return;

                ReleaseSpatialSort();
                CancelCpuWork();
                ReleaseNativeSort();
                m_nativeRejected = false;
                CpuAsset = asset;
                m_cpuCenters = centers ?? Array.Empty<Vector3>();
                m_cpuGeneration++;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;

                InitializeCpuOrder();
            }

            public void SetActiveSourceIds(uint[] sourceIds)
            {
                if (m_disposed)
                    return;
                if (sourceIds == null)
                    throw new ArgumentNullException(nameof(sourceIds));
                if (sourceIds.Length > m_capacity)
                    throw new ArgumentOutOfRangeException(nameof(sourceIds),
                        "Active source-ID count exceeds the renderer order-buffer capacity.");

                ReleaseSpatialSort();
                CancelCpuWork();
                m_cpuGeneration++;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;
                m_activeSourceIds = sourceIds;
                if (m_usesGpuSort)
                {
                    if (sourceIds.Length > 0) UploadOrder(sourceIds, sourceIds.Length);
                    Initialized = true;
                }
                else InitializeCpuOrder();
            }

            public void ClearActiveSourceIds()
            {
                if (m_disposed)
                    return;

                ReleaseSpatialSort();
                CancelCpuWork();
                m_cpuGeneration++;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;
                m_activeSourceIds = null;

                if (m_usesGpuSort)
                {
                    // The next GPU sort seeds dense identity order before computing depth.
                    Initialized = false;
                    return;
                }

                InitializeCpuOrder();
            }

            public void UnbindCpuCenters()
            {
                if (m_usesGpuSort)
                    return;

                ReleaseSpatialSort();
                CancelCpuWork();
                ReleaseNativeSort();
                CpuAsset = null;
                m_cpuCenters = null;
                m_activeSourceIds = null;
                m_cpuGeneration++;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;
                Initialized = false;
            }

            public uint CpuDrawCount(uint fallback) => m_spatialSort != null
                ? (uint)m_spatialSort.VisibleCount : m_cpuOrderDeferred ? 0 : fallback;

            void ReleaseSpatialSort()
            {
                m_spatialSort?.Dispose();
                m_spatialSort = null;
                m_spatialRejected = false;
            }

            void DrainCpuWork()
            {
                CancelCpuWork();
                try { m_cpuTask?.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
                catch (Exception exception) { Debug.LogException(exception); }
                m_cpuTask = null;
                m_cpuCancellation?.Dispose();
                m_cpuCancellation = null;
                m_activeCpuWorkspace = null;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;
            }

            public bool TryUpdateCpuSpatial(Camera camera, IGsplat gs)
            {
                if (m_usesGpuSort || m_disposed) return false;
                var settings = GsplatSettings.Instance;
                var renderer = gs as GsplatRenderer;
                int count = m_activeSourceIds?.Length ?? m_cpuCenters?.Length ?? 0;
                bool eligible = settings.EnableCpuSortOptimization && !m_spatialRejected && renderer &&
                    CpuAsset && count > 0 && count == gs.RemainingCount &&
                    gs.GsplatResource?.UploadedCount == CpuAsset.SplatCount && !renderer.HasActiveSkinningAnimation;
                if (m_spatialSort != null && (!eligible ||
                    m_spatialSort.LeafCapacity != GsplatCpuSpatialSort.DefaultLeafCapacity ||
                    m_spatialSort.MaxDepth != GsplatCpuSpatialSort.DefaultMaxDepth ||
                    m_spatialSort.NativeRequested != GsplatWebNativeSort.Requested))
                {
                    ReleaseSpatialSort();
                    m_cpuOrderDeferred = true;
                }
                if (!eligible)
                {
                    if (m_cpuOrderDeferred) InitializeCpuOrder(true);
                    return false;
                }
                try
                {
                    if (m_spatialSort == null)
                    {
                        // Hard backend transitions drain workers; ordinary camera motion never does.
                        DrainCpuWork();
                        ReleaseNativeSort();
                        m_idleCpuWorkspace = null;
                        m_orderTextureData = null;
                        int capacity = m_orderTexture ? checked(m_orderTexture.width * m_orderTexture.height) : m_capacity;
                        m_spatialSort = new GsplatCpuSpatialSort(m_cpuCenters, m_activeSourceIds, count,
                            CpuAsset, capacity, GsplatCpuSpatialSort.DefaultLeafCapacity,
                            GsplatCpuSpatialSort.DefaultMaxDepth, GsplatCpuSpatialSort.DefaultCullToFrustum);
                        m_cpuOrderDeferred = false;
                    }
                    bool allowCulling = AllowCpuSpatialCulling(camera, gs.transform.gameObject.layer);
                    var matrix = gs.transform.localToWorldMatrix;
                    float scaleFactor = 1 - renderer.SplatDownscaleFactor;
                    bool changed = m_spatialSort.Update(camera, matrix, scaleFactor, settings, allowCulling);
                    if (changed && m_spatialSort.VisibleCount > 0)
                    {
                        double at = GsplatWebSortDiagnostics.NowMs;
                        int uploadBytes;
                        if (m_spatialSort.HasNativeOutput)
                        {
                            uploadBytes = m_orderTexture
                                ? m_spatialSort.UploadNativeOrder(m_orderTexture)
                                : m_spatialSort.UploadNativeOrder(OrderBuffer);
                        }
                        else
                        {
                            uploadBytes = UploadSpatialOrder(m_spatialSort.Output,
                                m_spatialSort.VisibleCount);
                        }
                        m_spatialSort.RecordUpload(GsplatWebSortDiagnostics.NowMs - at, uploadBytes,
                            settings.ShowDebugLog);
                    }
                    // Consume the completed output before either backend can overwrite it.
                    m_spatialSort.TryStartNext(camera, matrix, scaleFactor, settings);
                    Initialized = m_spatialSort.Ready;
                    m_spatialSort.Report(CpuAsset, settings.ShowDebugLog);
                    return true;
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or
                    InvalidOperationException or OverflowException or OutOfMemoryException)
                {
                    ReleaseSpatialSort();
                    m_spatialRejected = true;
                    Debug.LogWarning($"[GsplatSorter] CPU spatial sorting unavailable for '{CpuAsset?.name}': {exception.Message}; using global CPU view-Z sorting.", CpuAsset);
                    InitializeCpuOrder(true);
                    return false;
                }
            }

            unsafe int UploadSpatialOrder(uint[] source, int count)
            {
                if (source == null || count <= 0) return 0;
                if (!m_orderTexture)
                {
                    OrderBuffer.SetData(source, 0, 0, count);
                    return count * sizeof(uint);
                }
                // RGBA8 order textures encode little-endian uint IDs. LoadRawTextureData
                // requires the complete texture payload; the game shader uses only the visible
                // draw count, but stale IDs after that prefix still have to be present.
                fixed (uint* pointer = source)
                    m_orderTexture.LoadRawTextureData((IntPtr)pointer, checked(source.Length * sizeof(uint)));
                m_orderTexture.Apply(false, false);
                return source.Length * sizeof(uint);
            }

            public void QueueCpuSort(Matrix4x4 matrixMv, uint requestedCount, bool force,
                bool sortRequested, GsplatSkinningSnapshot skinning)
            {
                if (m_usesGpuSort || m_disposed || m_cpuCenters == null)
                    return;

                var selectableCount = m_activeSourceIds?.LongLength ?? m_cpuCenters.LongLength;
                var count = (uint)Math.Min((long)requestedCount, selectableCount);
                // The order depends only on the view-depth axis, the selected IDs and (when
                // skinned) the pose. Resorting an unchanged view every frame cost a full sort per
                // frame on Web, where this sort runs on the main thread. Selection and backend
                // changes reset LastCpuRequestedCount, so they still sort.
                var depthAxis = new Vector4(matrixMv.m20, matrixMv.m21, matrixMv.m22, matrixMv.m23);
                bool viewUnchanged = skinning == null && depthAxis.Equals(m_lastCpuDepthAxis);
                if (!force && count == LastCpuRequestedCount && (!sortRequested || viewUnchanged))
                    return;

                LastCpuRequestedCount = count;
                m_lastCpuDepthAxis = depthAxis;
                if (count == 0)
                    return;

                // Coalesce camera-pose updates instead of cancelling each in-flight sort. Hard
                // source/selection/camera-identity changes are invalidated separately.
                m_pendingCpuRequest = new CpuSortRequest(m_cpuCenters, m_activeSourceIds, (int)count,
                    m_cpuGeneration, matrixMv, skinning);
                m_pendingCpuSampledAt = GsplatSettings.Instance.ShowDebugLog
                    ? GsplatWebSortDiagnostics.NowMs : 0;
                m_hasPendingCpuRequest = true;
            }

            public void UpdateNativeTimingView(Matrix4x4 matrixMv)
            {
                m_currentCpuDepthDirection = new Vector3(matrixMv.m20, matrixMv.m21, matrixMv.m22);
            }

            public void InvalidateCpuCamera()
            {
                if (m_usesGpuSort || m_disposed)
                    return;

                // A task queued for another camera must never overwrite the order selected for
                // the newly active Scene/Game viewport when it happens to finish a frame later.
                CancelCpuWork();
                m_cpuGeneration++;
                m_hasPendingCpuRequest = false;
                LastCpuRequestedCount = uint.MaxValue;
            }

            // Called only from GsplatPlayerLoopHook. Completed CPU work is uploaded here so
            // GraphicsBuffer.SetData is never invoked from a render-thread/SRP callback.
            public void UpdateCpuWork()
            {
                if (m_usesGpuSort || m_disposed)
                    return;

                if (m_nativeSort != null && !GsplatWebNativeSort.Requested)
                {
                    ReleaseNativeSort();
                    LastCpuRequestedCount = uint.MaxValue;
                }
                CompleteCpuWork();
                if (m_cpuTask == null && m_nativeSort is not { Running: true } && m_hasPendingCpuRequest)
                    StartCpuWork();
            }

            void StartCpuWork()
            {
                var request = m_pendingCpuRequest;
                m_hasPendingCpuRequest = false;

                if (request.Skinning == null && EnsureNativeSort())
                {
                    bool collectTimings = GsplatSettings.Instance.ShowDebugLog;
                    double submittedAt = collectTimings ? GsplatWebSortDiagnostics.NowMs : 0;
                    if (m_nativeSort.TryStart(request.SourceIds, request.Count, request.M20, request.M21, request.M22, request.M23, collectTimings))
                    {
                        if (!m_reportedNativeStart)
                        {
                            m_reportedNativeStart = true;
                            if (GsplatSettings.Instance.ShowDebugLog)
                                Debug.Log($"[GsplatSorter] Native WebGPU radix sorting active: {request.Count:N0} splats; direct order upload, no managed index repacking.");
                        }
                        if (collectTimings)
                        {
                            m_nativeDiagnostics ??= new GsplatWebSortDiagnostics();
                            m_nativeSampledAt = m_pendingCpuSampledAt > 0 ? m_pendingCpuSampledAt : submittedAt;
                            m_nativePendingMs = submittedAt - m_nativeSampledAt;
                            m_nativeDepthDirection = new Vector3(request.M20, request.M21, request.M22);
                        }
                        else m_nativeDiagnostics = null;
                        m_nativeResult = new CpuSortResult(request.Generation, request.Count);
                        return;
                    }
                    RejectNativeSort("Native sort submission failed");
                }
                else if (request.Skinning != null)
                {
                    ReleaseNativeSort(); // Keep the existing deformed-center CPU semantics.
                    if (GsplatWebNativeSort.Requested && !m_reportedSkinningFallback)
                    {
                        m_reportedSkinningFallback = true;
                        Debug.LogWarning("[GsplatSorter] CPU-skinned centers use main-thread sorting on Web; the native backend currently handles undeformed centers only.");
                    }
                }

                m_activeCpuWorkspace = m_idleCpuWorkspace ?? new CpuSortWorkspace();
                m_idleCpuWorkspace = null;
                m_activeCpuWorkspace.EnsureCapacity(request.Count);
                m_cpuCancellation = new CancellationTokenSource();
                var token = m_cpuCancellation.Token;
                var workspace = m_activeCpuWorkspace;
#if UNITY_WEBGL && !UNITY_EDITOR
                // Unity Web has no managed background threads. Complete the same counting sort
                // on the player thread; the result is uploaded by the next UpdateCpuWork call.
                try
                {
                    m_cpuTask = Task.FromResult(SortCpu(request, workspace, token));
                }
                catch (Exception exception)
                {
                    m_cpuTask = Task.FromException<CpuSortResult>(exception);
                }
#else
                m_cpuTask = Task.Run(() => SortCpu(request, workspace, token), token);
#endif
            }

            void CompleteCpuWork()
            {
                CompleteNativeWork();
                if (m_cpuTask is not { IsCompleted: true })
                    return;

                if (m_cpuTask.Status == TaskStatus.RanToCompletion)
                {
                    var result = m_cpuTask.Result;
                    if (result.Generation == m_cpuGeneration && result.Count > 0 &&
                        result.Count == (int)LastCpuRequestedCount &&
                        (OrderBuffer != null || m_orderTexture != null) && !m_disposed)
                    {
                        double uploadStarted = GsplatSettings.Instance.ShowDebugLog
                            ? GsplatWebSortDiagnostics.NowMs : 0;
                        UploadOrder(m_activeCpuWorkspace.Order, result.Count);
                        Initialized = true;
                        if (uploadStarted > 0 && result.SortMs > 0)
                            RecordLegacyTiming(result.Count, result.SortMs,
                                GsplatWebSortDiagnostics.NowMs - uploadStarted);
                    }
                }
                else if (m_cpuTask.IsFaulted &&
                         m_cpuTask.Exception?.GetBaseException() is not OperationCanceledException)
                {
                    Debug.LogException(m_cpuTask.Exception?.GetBaseException());
                    // An unchanged view is not resubmitted, so a failed sort must not count as
                    // the last request. Cancellation paths already reset this themselves.
                    LastCpuRequestedCount = uint.MaxValue;
                }

                m_cpuCancellation?.Dispose();
                m_cpuCancellation = null;
                m_cpuTask = null;
                if (m_idleCpuWorkspace == null ||
                    m_idleCpuWorkspace.Order.Length < m_activeCpuWorkspace.Order.Length)
                    m_idleCpuWorkspace = m_activeCpuWorkspace;
                m_activeCpuWorkspace = null;
            }

            void RecordLegacyTiming(int count, double sortMs, double uploadMs)
            {
                sortMs = Math.Max(0, sortMs);
                uploadMs = Math.Max(0, uploadMs);
                m_legacySortSum += sortMs;
                m_legacySortMax = Math.Max(m_legacySortMax, sortMs);
                m_legacyUploadSum += uploadMs;
                m_legacyUploadMax = Math.Max(m_legacyUploadMax, uploadMs);
                ++m_legacySamples;
                double now = GsplatWebSortDiagnostics.NowMs;
                double elapsed = now - m_legacyLogAt;
                if (elapsed < 1000) return;
                string scheduling = GsplatWebNativeSort.Requested
                    ? "main-thread fallback"
                    : GsplatUtils.SupportsBackgroundCpuSort ? "background" : "main-thread";
                Debug.Log($"[GsplatSorter][CpuSortTiming] asset='{(CpuAsset ? CpuAsset.name : "<none>")}' " +
                    $"points(last)={count:N0} scheduling={scheduling} windowSec={elapsed / 1000:F2} " +
                    $"applied={m_legacySamples} appliedHz={m_legacySamples * 1000 / elapsed:F2} " +
                    $"avg/max sortMs={m_legacySortSum / m_legacySamples:F2}/{m_legacySortMax:F2} " +
                    $"uploadMs={m_legacyUploadSum / m_legacySamples:F2}/{m_legacyUploadMax:F2}", CpuAsset);
                m_legacySamples = 0;
                m_legacySortSum = m_legacySortMax = 0;
                m_legacyUploadSum = m_legacyUploadMax = 0;
                m_legacyLogAt = now;
            }

            void CancelCpuWork()
            {
                m_cpuCancellation?.Cancel();
                m_nativeSort?.CancelAndWait();
            }

            public void Dispose()
            {
                m_disposed = true;
                ReleaseSpatialSort();
                DrainCpuWork();
                ReleaseNativeSort();
                m_hasPendingCpuRequest = false;
                m_cpuCenters = null;
                m_activeSourceIds = null;
                if (m_orderTextureData != null)
                    Array.Clear(m_orderTextureData, 0, m_orderTextureData.Length);
                InputKeys?.Dispose();
                Resources.Dispose();
                InputKeys = null;
            }

            bool EnsureNativeSort()
            {
                // WebGPU's CPU path has no order texture; its StructuredBuffer is still a valid
                // native upload target.
                if (!GsplatWebNativeSort.Requested || (!m_orderTexture && OrderBuffer == null))
                {
                    ReleaseNativeSort();
                    return false;
                }
                if (m_nativeRejected || m_cpuCenters == null || m_cpuCenters.Length == 0)
                    return false;
                if (m_nativeSort != null) return true;
                int nativeCapacity = m_orderTexture
                    ? checked(m_orderTexture.width * m_orderTexture.height)
                    : m_capacity;
                m_nativeSort = GsplatWebNativeSort.TryCreate(m_cpuCenters, nativeCapacity, out var reason);
                if (m_nativeSort == null)
                {
                    if (reason != null) RejectNativeSort(reason);
                    return false;
                }
                // Do not retain duplicate managed radix/output workspaces on the native path.
                m_idleCpuWorkspace = null;
                m_orderTextureData = null;
                return true;
            }

            void InitializeCpuOrder(bool forceLegacy = false)
            {
                if (!forceLegacy && GsplatSettings.Instance.EnableCpuSortOptimization)
                {
                    m_cpuOrderDeferred = true;
                    Initialized = false;
                    return;
                }
                m_cpuOrderDeferred = false;
                int count = m_activeSourceIds?.Length ?? m_capacity;
                if (EnsureNativeSort())
                {
                    m_nativeSort.Seed(m_activeSourceIds, count);
                    if (count > 0)
                    {
                        if (m_orderTexture)
                            m_nativeSort.UploadOrderTexture(m_orderTexture);
                        else if (OrderBuffer != null)
                            m_nativeSort.UploadOrderBuffer(OrderBuffer, count);
                    }
                }
                else if (m_activeSourceIds != null)
                {
                    if (count > 0) UploadOrder(m_activeSourceIds, count);
                }
                else
                {
                    var workspace = m_idleCpuWorkspace ?? new CpuSortWorkspace();
                    workspace.EnsureCapacity(m_capacity);
                    for (var i = 0; i < m_capacity; ++i) workspace.Order[i] = (uint)i;
                    if (m_capacity > 0) UploadOrder(workspace.Order, m_capacity);
                    m_idleCpuWorkspace = workspace;
                }
                Initialized = true;
            }

            void CompleteNativeWork()
            {
                if (m_nativeSort is not { Running: true }) return;
                var state = m_nativeSort.Status;
                if (state is GsplatWebNativeSort.SortStatus.Queued or GsplatWebNativeSort.SortStatus.Running)
                    return;
                m_nativeSort.CancelAndWait();
                if (state == GsplatWebNativeSort.SortStatus.Complete)
                {
                    // Never apply an old asset/selection result. A newer camera pose alone
                    // does not invalidate this complete result while its replacement is sorting.
                    if (m_nativeResult.Generation == m_cpuGeneration &&
                        m_nativeResult.Count == (int)LastCpuRequestedCount && !m_disposed)
                    {
                        GsplatWebNativeSort.NativeTimings nativeTimings = default;
                        bool collectTimings = m_nativeDiagnostics != null &&
                            GsplatSettings.Instance.ShowDebugLog &&
                            m_nativeSort.TryGetTimings(out nativeTimings);
                        GsplatWebNativeSort.UploadTimings upload = default;
                        int uploadBytes;
                        if (m_orderTexture)
                        {
                            upload = m_nativeSort.UploadOrderTexture(m_orderTexture, collectTimings);
                            uploadBytes = m_nativeSort.UploadBytes;
                        }
                        else
                        {
                            upload = m_nativeSort.UploadOrderBuffer(OrderBuffer, m_nativeResult.Count, collectTimings);
                            uploadBytes = m_nativeResult.Count * sizeof(uint);
                        }
                        if (collectTimings)
                        {
                            m_nativeDiagnostics.Record(m_nativePendingMs, nativeTimings, upload,
                                GsplatWebSortDiagnostics.NowMs - m_nativeSampledAt,
                                Vector3.Angle(m_nativeDepthDirection, m_currentCpuDepthDirection),
                                m_nativeResult.Count, uploadBytes, CpuAsset, m_logId);
                        }
                        Initialized = true;
                    }
                }
                else
                {
                    RejectNativeSort($"Native sort ended with status {state}");
                    LastCpuRequestedCount = uint.MaxValue;
                }
            }

            void ReleaseNativeSort()
            {
                m_nativeSort?.Dispose();
                m_nativeSort = null;
                m_nativeDiagnostics = null;
            }

            void RejectNativeSort(string reason)
            {
                ReleaseNativeSort();
                m_nativeRejected = true;
                Debug.LogWarning($"[GsplatSorter] {reason}; using main-thread CPU sorting on Web for this resource.");
            }

            void UploadOrder(uint[] source, int count)
            {
                if (!m_orderTexture)
                {
                    OrderBuffer.SetData(source, 0, 0, count);
                    return;
                }

                m_orderTextureData ??= new Color32[checked(m_orderTexture.width * m_orderTexture.height)];
                for (int i = 0; i < count; ++i)
                    m_orderTextureData[i] = GsplatUtils.PackVertexTextureUInt(source[i]);
                GsplatUtils.UploadVertexDataTexture(m_orderTexture, m_orderTextureData,
                    m_orderTextureData.Length, 1, false);
            }
        }

        public static GsplatSorter Instance => s_instance ??= new GsplatSorter();
        static GsplatSorter s_instance;

        CommandBuffer m_commandBuffer;
        readonly HashSet<IGsplat> m_gsplats = new();
        readonly HashSet<Camera> m_camerasInjected = new();
        readonly List<IGsplat> m_activeGsplats = new();
        readonly HashSet<UnityEngine.Object> m_warnedUncompressed = new();
        readonly HashSet<UnityEngine.Object> m_warnedGlobalIndexLimit = new();
        readonly HashSet<UnityEngine.Object> m_warnedGlobalLayer = new();
        readonly HashSet<UnityEngine.Object> m_warnedGlobalRenderOrder = new();
        readonly HashSet<UnityEngine.Object> m_warnedGlobalRelightingSource = new();
        readonly HashSet<UnityEngine.Object> m_warnedGlobalVolumeLighting = new();
        bool m_warnedGlobalCapacity;
        readonly Dictionary<GsplatAsset, CpuCenterCache> m_cpuCenterCaches = new();
        GsplatSortPass m_sortPass;
        Camera m_cpuSortCamera;
        Camera m_lastCpuSortCamera;
        Camera[] m_cpuDrawCameras = Array.Empty<Camera>();
        int m_cpuDrawCameraCount;
#if UNITY_EDITOR
        Camera m_editorPreferredCpuSortCamera;
#endif
        bool m_warnedCpuFallback;
        public const string k_passName = "SortGsplats";
        const string k_depthPassName = "Gsplat.ComputeDepth";
        const string k_radixSortPassName = "Gsplat.RadixSort";

        readonly GsplatGlobalRenderer m_globalRenderer = new();

        /// <summary>True when 2+ active renderers are being globally merged this frame.</summary>
        public bool GlobalRenderEnabled { get; private set; }

        GsplatSortPass ValidWaveSortPass => m_sortPass is { Valid: true } ? m_sortPass : null;

        /// <summary>True when the wave-op GPU radix sorter is usable with ordinary splat data.</summary>
        public bool GpuSortEnabled => !GsplatUtils.UseVertexDataTextures && ValidWaveSortPass != null;

        // Share the ordinary kernels and their support check, not ordinary data representation:
        // streamed WebGPU already uses structured centers even when ordinary Web assets use textures.
        internal GsplatSortPass StreamWaveSortPass => ValidWaveSortPass;

        /// <summary>True when sorting is using the portable CPU fallback.</summary>
        public bool CpuFallbackEnabled => !GpuSortEnabled && CpuFallbackSupported;

        internal uint GetCpuDrawCount(ISorterResource resource, uint fallback) =>
            resource is Resource { UsesGpuSort: false } cpu ? cpu.CpuDrawCount(fallback) : fallback;

        public bool Valid => GpuSortEnabled || CpuFallbackEnabled;

        static bool CpuFallbackSupported =>
            SystemInfo.supportsInstancing &&
            SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null &&
            (GsplatUtils.UseVertexDataTextures || SystemInfo.maxGraphicsBufferSize > 0);

        public void InitSorter(ComputeShader computeShader)
        {
            if (!SystemInfo.supportsComputeShaders)
            {
                m_sortPass = null;
                return;
            }

            try
            {
                m_sortPass = computeShader ? new GsplatSortPass(computeShader) : null;
            }
            catch (Exception)
            {
                // Some backends strip wave-op kernels entirely. The fallback warning below
                // reports the selected path once a renderer actually needs it.
                m_sortPass = null;
            }
        }

        public void InitGlobal(GsplatGlobalMaterial globalMaterial)
        {
            m_globalRenderer.InitGlobal(globalMaterial);
        }

        public void RegisterGsplat(IGsplat gsplat)
        {
            if (m_gsplats.Count == 0)
            {
                if (!GraphicsSettings.currentRenderPipeline)
                    Camera.onPreCull += OnPreCullCamera;
                RenderPipelineManager.beginCameraRendering += ObserveSrpCpuCamera;
            }

            m_gsplats.Add(gsplat);
            m_globalRenderer.MarkGlobalBuffersDirty();
        }

        public void UnregisterGsplat(IGsplat gsplat)
        {
            if (!m_gsplats.Remove(gsplat))
                return;

            if (gsplat is UnityEngine.Object obj)
            {
                m_warnedUncompressed.Remove(obj);
                m_warnedGlobalIndexLimit.Remove(obj);
                m_warnedGlobalLayer.Remove(obj);
                m_warnedGlobalRenderOrder.Remove(obj);
                m_warnedGlobalRelightingSource.Remove(obj);
                m_warnedGlobalVolumeLighting.Remove(obj);
            }

            m_globalRenderer.MarkGlobalBuffersDirty();

            if (m_gsplats.Count != 0) return;

            if (m_camerasInjected != null)
            {
                if (m_commandBuffer != null)
                    foreach (var cam in m_camerasInjected.Where(cam => cam))
                        cam.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, m_commandBuffer);
                m_camerasInjected.Clear();
            }

            m_activeGsplats.Clear();
            m_cpuSortCamera = null;
            m_lastCpuSortCamera = null;
#if UNITY_EDITOR
            m_editorPreferredCpuSortCamera = null;
#endif
            m_commandBuffer?.Dispose();
            m_commandBuffer = null;
            Camera.onPreCull -= OnPreCullCamera;
            RenderPipelineManager.beginCameraRendering -= ObserveSrpCpuCamera;
            m_cpuDrawCameras = Array.Empty<Camera>();
            m_cpuDrawCameraCount = 0;
            m_globalRenderer.DisposeGlobalBuffers();
        }

        public bool GatherGsplatsForCamera(Camera cam)
        {
            if (cam.cameraType == CameraType.Preview || GsplatRelighting.IsProxyCamera(cam))
                return false;

            bool cpuFallback = CpuFallbackEnabled;
            bool observeCameras = cpuFallback && GsplatSettings.Instance.EnableCpuSortOptimization;
            if (cpuFallback)
                RememberCpuSortCamera(cam);

            m_activeGsplats.Clear();
            foreach (var gs in m_gsplats.Where(gs =>
                         gs is { isActiveAndEnabled: true, Valid: true } && gs.RemainingCount != 0))
            {
                m_activeGsplats.Add(gs);
                if (observeCameras && gs.SorterResource is Resource res)
                    res.ObserveCpuCamera(cam, gs.transform.gameObject.layer);
            }

            return m_activeGsplats.Count != 0;
        }

        void ObserveSrpCpuCamera(ScriptableRenderContext context, Camera camera)
        {
            // RenderMeshPrimitives has no camera binding. Observe SRP cameras even when their
            // renderer lacks our sorting feature; they can still consume this shared order.
            if (!CpuFallbackEnabled || !GsplatSettings.Instance.EnableCpuSortOptimization) return;
            foreach (var gs in m_gsplats)
                if (gs is { isActiveAndEnabled: true, Valid: true } && gs.RemainingCount != 0 &&
                    gs.SorterResource is Resource res)
                    res.ObserveCpuCamera(camera, gs.transform.gameObject.layer);
        }

        void RefreshCpuDrawCameras()
        {
            // Reuse the snapshot array; do not allocate Camera.allCameras every frame.
            int count = Camera.allCamerasCount;
            if (m_cpuDrawCameras.Length < count)
                m_cpuDrawCameras = new Camera[Mathf.NextPowerOfTwo(count)];
            m_cpuDrawCameraCount = Camera.GetAllCameras(m_cpuDrawCameras);
        }

        // Decides scene-wide whether the global merge can run this frame.
        bool CanRenderGlobally()
        {
            // renderer_id is packed into 8 bits ([31:24]); max 255 renderers.
            if (m_activeGsplats.Count > 255)
            {
                Debug.LogError(
                    "[GsplatSorter] Global merge supports at most 255 renderers. Falling back to per-renderer rendering.");
                return false;
            }

            var commonLayer = (m_activeGsplats[0] as Component)?.gameObject.layer ?? 0;
            GsplatRelighting commonRelightingSource = null;
            ulong totalSplatCount = 0;

            // Global merge requires every active renderer to use SPARK compression.
            foreach (var gs in m_activeGsplats)
            {
                var obj = gs as UnityEngine.Object;
                // Keep drawing streaming assets independently until their full GPU buffers
                // are resident. Rebuilding the concatenated global buffers for every upload
                // batch causes large allocation/copy spikes and can expose partial ranges.
                if (gs.SorterResource?.OrderBuffer != null &&
                    gs.SplatCount < (uint)gs.SorterResource.OrderBuffer.count)
                    return false;

                if (gs.GsplatResource is not GsplatResourceSpark)
                {
                    if (m_warnedUncompressed.Add(obj))
                        Debug.LogWarning(
                            $"[GsplatSorter] '{obj?.name}' uses an uncompressed asset; global sort requires every active renderer to use SPARK compression. Disabling global sort for this scene — all renderers fall back to per-renderer rendering.");
                    return false;
                }

                // Empty explicit selections are still valid renderers, but bypass the global
                // merge so it never dispatches a zero-group merge. Individual drawing is a no-op.
                if (gs.RemainingCount == 0)
                    return false;

                var layer = (gs as Component)?.gameObject.layer ?? 0;
                if (layer != commonLayer)
                {
                    if (m_warnedGlobalLayer.Add(obj))
                        Debug.LogWarning(
                            $"[GsplatSorter] '{obj?.name}' is on layer {layer}, while another active splat renderer is on layer {commonLayer}. A single merged draw cannot preserve different camera-culling layers, so global sort is disabled for this scene.");
                    return false;
                }

                if (gs is GsplatRenderer { RenderOrder: not 0 } renderer)
                {
                    if (m_warnedGlobalRenderOrder.Add(obj))
                        Debug.LogWarning(
                            $"[GsplatSorter] '{renderer.name}' uses custom Render Order {renderer.RenderOrder}. A single merged draw cannot preserve per-renderer transparent queues, so global sort is disabled for this scene.");
                    return false;
                }

                // Animated splats read renderer-owned skin buffers. The global path currently
                // concatenates only immutable SPARK buffers, so keep animated renderers on their
                // individual draw path where both deformation and sorting share the same bones.
                if (gs is GsplatRenderer { HasActiveSkinningAnimation: true })
                    return false;

                // Each mesh-free lighting component owns a different 3D opacity texture. A
                // single merged draw cannot bind one renderer-local volume per packed ID, so
                // retain correct lighting by drawing these renderers independently.
                if (gs is GsplatRenderer { HasActiveVolumeLighting: true } volumeRenderer)
                {
                    if (m_warnedGlobalVolumeLighting.Add(obj))
                        Debug.LogWarning(
                            $"[GsplatSorter] '{volumeRenderer.name}' uses Gaussian Relighting in Volume mode. Its renderer-local opacity field is not compatible with one merged draw, so cross-renderer sorting falls back to individual draws while Volume mode is active.");
                    return false;
                }

                if (gs is GsplatRenderer relightedRenderer &&
                    relightedRenderer.TryGetActiveRelighting(out var relightingSource))
                {
                    if (!commonRelightingSource)
                    {
                        commonRelightingSource = relightingSource;
                    }
                    else if (commonRelightingSource != relightingSource)
                    {
                        if (m_warnedGlobalRelightingSource.Add(obj))
                            Debug.LogWarning(
                                $"[GsplatSorter] '{relightedRenderer.name}' uses a different relighting camera from another active splat. A merged draw can sample only one screen-space relighting texture, so global sorting is disabled for this scene.");
                        return false;
                    }
                }

                // GlobalOrderBuffer packs the local splat ID into 24 bits.
                if (gs.SplatCount > 0x01000000u)
                {
                    if (m_warnedGlobalIndexLimit.Add(obj))
                        Debug.LogWarning(
                            $"[GsplatSorter] '{obj?.name}' has {gs.SplatCount} splats; global sort supports at most 16,777,216 splats per renderer. Falling back to per-renderer rendering.");
                    return false;
                }

                totalSplatCount += gs.SplatCount;
            }

            var maxBufferBytes = (ulong)Math.Max(0L, SystemInfo.maxGraphicsBufferSize);
            if (totalSplatCount > int.MaxValue || totalSplatCount * 16UL > maxBufferBytes)
            {
                if (!m_warnedGlobalCapacity)
                {
                    m_warnedGlobalCapacity = true;
                    Debug.LogWarning(
                        $"[GsplatSorter] The merged scene needs {totalSplatCount:N0} splats in one structured buffer, which exceeds this device's global-buffer capacity. Falling back to per-renderer rendering.");
                }
                return false;
            }

            return true;
        }

        public void MarkGlobalBuffersDirty() => m_globalRenderer.MarkGlobalBuffersDirty();

        void InitialClearCmdBuffer(Camera cam)
        {
            m_commandBuffer ??= new CommandBuffer { name = k_passName };
            if (!GraphicsSettings.currentRenderPipeline && cam &&
                !m_camerasInjected.Contains(cam))
            {
                cam.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, m_commandBuffer);
                m_camerasInjected.Add(cam);
            }

            m_commandBuffer.Clear();
        }

        void OnPreCullCamera(Camera camera)
        {
            // This command buffer is persistent and can be attached to several built-in
            // cameras. Always erase the previous camera/frame's work before any early exit;
            // otherwise an all-empty LOD transition can replay dispatches that reference a
            // renderer which has since released its GraphicsBuffers.
            m_commandBuffer?.Clear();
            if (!Valid || !GsplatSettings.Instance.Valid || !GatherGsplatsForCamera(camera))
                return;

            InitialClearCmdBuffer(camera);
            DispatchSort(m_commandBuffer, camera);
        }

        public void DispatchSort(CommandBuffer cmd, Camera camera)
        {
            // Bind camera-local relighting inside the render command stream. Shader.SetGlobal*
            // callbacks can be overwritten when Game and Scene cameras are recorded together.
            GsplatRelighting.BindForCamera(cmd, camera);

            if (!GpuSortEnabled)
            {
                // Gather records the camera for the next player-loop CPU update. This callback
                // only records the texture binding and never uploads the CPU order buffer.
                if (CpuFallbackEnabled)
                    RememberCpuSortCamera(camera);
                return;
            }

            // Seed dense identity order before depth calculation. Interval-selected resources
            // are already initialized with their exact persistent source-ID map.
            foreach (var gs in m_activeGsplats)
            {
                if (gs.RemainingCount == 0 ||
                    gs.SorterResource is not Resource { UsesGpuSort: true } res || res.Initialized)
                    continue;
                m_sortPass.InitPayload(cmd, res.OrderBuffer, (uint)res.OrderBuffer.count);
                res.Initialized = true;
            }

            // --- Per-renderer depth computation ---
            cmd.BeginSample(k_depthPassName);
            foreach (var gs in m_activeGsplats)
            {
                if (gs.RemainingCount <= 0) continue;
                gs.ComputeDepth(cmd, camera.worldToCameraMatrix * gs.transform.localToWorldMatrix);
            }

            cmd.EndSample(k_depthPassName);

            // --- Per-renderer radix sort ---
            cmd.BeginSample(k_radixSortPassName);
            foreach (var gs in m_activeGsplats)
            {
                if (gs.SorterResource is not Resource { UsesGpuSort: true } res) continue;
                if (!gs.ComputeSortRequired || gs.RemainingCount <= 0)
                    continue;

                m_sortPass.Dispatch(cmd, new GsplatSortPass.Args
                {
                    Count = gs.RemainingCount,
                    MatrixMv = camera.worldToCameraMatrix * gs.transform.localToWorldMatrix,
                    InputKeys = res.InputKeys,
                    InputValues = res.OrderBuffer,
                    Resources = res.Resources
                });
            }

            cmd.EndSample(k_radixSortPassName);

            // --- Global K-way merge ---
            if (GlobalRenderEnabled)
                m_globalRenderer.DispatchMerge(cmd, m_activeGsplats);
        }

        // Called by GsplatPlayerLoopHook once per frame, before Unity's PostLateUpdate phase.
        // CPU sorting is scheduled and completed here, outside all camera render callbacks.
        public void Update()
        {
            if (!Valid || !GsplatSettings.Instance.Valid)
            {
                DisableGlobalRendering();
                return;
            }

            if (CpuFallbackEnabled)
            {
                DisableGlobalRendering();
                UpdateCpuFallback();
                DrawActiveIndividually();
                return;
            }

            // Rebuild before testing the count: the last camera gather can be stale when a
            // renderer is disabled or its asset is cleared before this player-loop phase.
            m_activeGsplats.Clear();
            foreach (var gs in m_gsplats.Where(gs => gs is { isActiveAndEnabled: true, Valid: true }))
            {
                if (gs is GsplatRenderer renderer)
                    renderer.PrepareForSortAndDraw();
                if (gs.RemainingCount != 0)
                    m_activeGsplats.Add(gs);
            }

            GlobalRenderEnabled = m_globalRenderer.Valid && GsplatSettings.Instance.EnableGlobalSort &&
                                  m_activeGsplats.Count >= 2 && CanRenderGlobally();
            if (GlobalRenderEnabled)
                m_globalRenderer.Update(m_activeGsplats);
            else
            {
                // A previous multi-renderer merge duplicates the complete packed/SH/order
                // data. Release that memory as soon as LOD filtering leaves no eligible
                // global set instead of retaining it beside the resident per-file buffers.
                m_globalRenderer.DisposeGlobalBuffers();
                m_globalRenderer.MarkGlobalBuffersDirty();
                DrawActiveIndividually();
            }
        }

        void DisableGlobalRendering()
        {
            GlobalRenderEnabled = false;
            m_globalRenderer.DisposeGlobalBuffers();
            m_globalRenderer.MarkGlobalBuffersDirty();
        }

        void DrawActiveIndividually()
        {
            foreach (var gs in m_activeGsplats)
                gs.Draw();
        }

        void UpdateCpuFallback()
        {
            if (!m_warnedCpuFallback && m_gsplats.Count != 0)
            {
                m_warnedCpuFallback = true;
                string vertexData = GsplatUtils.UseOrderBuffer
                    ? " Splat data use the portable sampled-texture path; draw order uses a StructuredBuffer."
                    : GsplatUtils.UseVertexDataTextures
                        ? $" Portable texture draw path is active ({SystemInfo.maxComputeBufferInputsVertex} vertex SSBO slots reported); splat data and draw order use RGBA8 byte-packed sampled textures."
                        : string.Empty;
                string scheduling = GsplatWebNativeSort.Requested ? "native-worker (with main-thread fallback)" : GsplatUtils.SupportsBackgroundCpuSort
                    ? "asynchronous"
                    : "main-thread";
                Debug.LogWarning(
                    $"[GsplatSorter] GPU wave-op radix sorting is unavailable on {SystemInfo.graphicsDeviceType}; using the {scheduling} full-precision CPU radix-sort fallback.{vertexData} Global merge and compute cutouts are disabled in this mode.");
            }

            m_activeGsplats.Clear();
            foreach (var gs in m_gsplats.Where(gs => gs is { isActiveAndEnabled: true, Valid: true }))
            {
                if (gs is GsplatRenderer renderer)
                    renderer.PrepareForSortAndDraw();
                if (gs.RemainingCount == 0)
                    continue;
                m_activeGsplats.Add(gs);
            }

            bool spatialEnabled = GsplatSettings.Instance.EnableCpuSortOptimization;
            if (spatialEnabled) RefreshCpuDrawCameras();
            var camera = ResolveCpuSortCamera();
            if (!camera)
            {
                foreach (var gs in m_activeGsplats)
                    if (gs.SorterResource is Resource { UsesGpuSort: false } res)
                        res.UpdateCpuWork();
                return;
            }

            var cameraChanged = camera != m_lastCpuSortCamera;
            m_lastCpuSortCamera = camera;
            var matrixV = camera.worldToCameraMatrix;
            foreach (var gs in m_activeGsplats)
            {
                if (gs.SorterResource is not Resource { UsesGpuSort: false } res)
                    continue;

                if (spatialEnabled)
                {
                    int layer = gs.transform.gameObject.layer;
                    res.ObserveCpuCamera(camera, layer);
                    for (int i = 0; i < m_cpuDrawCameraCount; ++i)
                        res.ObserveCpuCamera(m_cpuDrawCameras[i], layer);
                }
                if (res.TryUpdateCpuSpatial(camera, gs))
                    continue;
                if (cameraChanged)
                    res.InvalidateCpuCamera();
                if (GsplatSettings.Instance.ShowDebugLog)
                    res.UpdateNativeTimingView(matrixV * gs.transform.localToWorldMatrix);
                res.UpdateCpuWork();
                var countChanged = gs.RemainingCount != res.LastCpuRequestedCount;
                var forceSort = !res.Initialized || cameraChanged;
                if (forceSort || countChanged || gs.ComputeSortRequired)
                    res.QueueCpuSort(matrixV * gs.transform.localToWorldMatrix, gs.RemainingCount,
                        forceSort, gs.ComputeSortRequired,
                        (gs as GsplatRenderer)?.CaptureSkinningSnapshot());
                res.UpdateCpuWork();
            }
        }

        void RememberCpuSortCamera(Camera camera)
        {
            if (!camera)
                return;

            // Runtime players prefer a Game camera. In the Editor, ResolveCpuSortCamera applies
            // the active Scene/Game viewport preference before consuming this remembered value.
            if (!m_cpuSortCamera || camera.cameraType == CameraType.Game ||
                m_cpuSortCamera.cameraType != CameraType.Game)
                m_cpuSortCamera = camera;
        }

        Camera ResolveCpuSortCamera()
        {
#if UNITY_EDITOR
            var editorCamera = ResolveEditorCpuSortCamera();
            if (IsUsableCpuSortCamera(editorCamera))
            {
                m_cpuSortCamera = editorCamera;
                return editorCamera;
            }
#endif

            if (IsUsableCpuSortCamera(m_cpuSortCamera))
                return m_cpuSortCamera;

            var main = Camera.main;
            if (IsUsableCpuSortCamera(main))
            {
                m_cpuSortCamera = main;
                return main;
            }

            foreach (var camera in Camera.allCameras)
            {
                if (!IsUsableCpuSortCamera(camera))
                    continue;
                m_cpuSortCamera = camera;
                return camera;
            }

            m_cpuSortCamera = null;
            return null;
        }

        static bool IsUsableCpuSortCamera(Camera camera) =>
            camera &&
            camera.cameraType != CameraType.Preview &&
            !GsplatRelighting.IsProxyCamera(camera) &&
            (camera.isActiveAndEnabled || camera.cameraType == CameraType.SceneView);

#if UNITY_EDITOR
        Camera ResolveEditorCpuSortCamera()
        {
            var focusedWindow = EditorWindow.focusedWindow;
            if (focusedWindow is SceneView focusedSceneView)
            {
                m_editorPreferredCpuSortCamera = focusedSceneView.camera;
            }
            else if (focusedWindow && focusedWindow.GetType().FullName == "UnityEditor.GameView")
            {
                m_editorPreferredCpuSortCamera = FindGameCpuSortCamera();
            }
            else if (!Application.isPlaying)
            {
                // In edit mode the Scene view is normally the camera the user manipulates, even
                // after focus moves to the Hierarchy or Inspector. A focused Game view above is
                // the explicit opt-in to sort from the Main camera instead.
                var sceneView = SceneView.lastActiveSceneView;
                if (sceneView)
                    m_editorPreferredCpuSortCamera = sceneView.camera;
            }

            if (IsUsableCpuSortCamera(m_editorPreferredCpuSortCamera))
                return m_editorPreferredCpuSortCamera;

            m_editorPreferredCpuSortCamera = null;
            return null;
        }

        static Camera FindGameCpuSortCamera()
        {
            var main = Camera.main;
            if (IsUsableCpuSortCamera(main) && main.cameraType == CameraType.Game)
                return main;

            foreach (var camera in Camera.allCameras)
                if (IsUsableCpuSortCamera(camera) && camera.cameraType == CameraType.Game)
                    return camera;
            return null;
        }
#endif

        public ISorterResource CreateSorterResource(uint count, GraphicsBuffer orderBuffer,
            Texture2D orderTexture = null)
        {
            return new Resource(count, orderBuffer, GpuSortEnabled, orderTexture);
        }

        public void SetActiveSourceIds(ISorterResource sorterResource, uint[] sourceIds)
        {
            if (sorterResource is Resource resource)
                resource.SetActiveSourceIds(sourceIds);
        }

        public void ClearActiveSourceIds(ISorterResource sorterResource)
        {
            if (sorterResource is Resource resource)
                resource.ClearActiveSourceIds();
        }

        public void BindSorterAsset(ISorterResource sorterResource, GsplatAsset asset)
        {
            if (sorterResource is not Resource { UsesGpuSort: false } res || !asset)
                return;

            UnbindSorterAsset(sorterResource);
            if (!m_cpuCenterCaches.TryGetValue(asset, out var cache))
            {
                cache = new CpuCenterCache(CreateCpuCenters(asset));
                m_cpuCenterCaches.Add(asset, cache);
            }

            cache.RefCount++;
            res.BindCpuCenters(asset, cache.Centers);
        }

        public void UnbindSorterAsset(ISorterResource sorterResource)
        {
            if (sorterResource is not Resource { UsesGpuSort: false } res)
                return;

            var asset = res.CpuAsset;
            res.UnbindCpuCenters();
            // A destroyed Unity object compares equal to null, but its managed reference is
            // still the cache key and must be released.
            if (ReferenceEquals(asset, null) || !m_cpuCenterCaches.TryGetValue(asset, out var cache))
                return;

            cache.RefCount--;
            if (cache.RefCount <= 0)
                m_cpuCenterCaches.Remove(asset);
        }

        static Vector3[] CreateCpuCenters(GsplatAsset asset)
        {
            if (asset is GsplatAssetUncompressed uncompressed)
                return uncompressed.Positions ?? Array.Empty<Vector3>();

            if (asset is not GsplatAssetSpark spark || spark.PackedSplats == null)
                return Array.Empty<Vector3>();

            var packedSplats = spark.PackedSplats;
            var centers = new Vector3[packedSplats.Length];
            for (var i = 0; i < packedSplats.Length; ++i)
            {
                var packed = packedSplats[i];
                centers[i] = new Vector3(
                    HalfToFloat(packed.y & 0xffffu),
                    HalfToFloat((packed.y >> 16) & 0xffffu),
                    HalfToFloat(packed.z & 0xffffu));
            }

            return centers;
        }

        static float HalfToFloat(uint value)
        {
            var sign = (value & 0x8000u) << 16;
            var exponent = (value >> 10) & 0x1fu;
            var mantissa = value & 0x3ffu;
            uint bits;

            if (exponent == 0)
            {
                if (mantissa == 0)
                {
                    bits = sign;
                }
                else
                {
                    var unbiasedExponent = -14;
                    while ((mantissa & 0x400u) == 0)
                    {
                        mantissa <<= 1;
                        unbiasedExponent--;
                    }

                    mantissa &= 0x3ffu;
                    bits = sign | (uint)(unbiasedExponent + 127) << 23 | mantissa << 13;
                }
            }
            else if (exponent == 0x1fu)
            {
                bits = sign | 0x7f800000u | mantissa << 13;
            }
            else
            {
                bits = sign | (exponent + 112u) << 23 | mantissa << 13;
            }

            return BitConverter.Int32BitsToSingle((int)bits);
        }

        static CpuSortResult SortCpu(CpuSortRequest request, CpuSortWorkspace workspace,
            CancellationToken cancellationToken)
        {
            double startedAt = GsplatWebSortDiagnostics.NowMs;
            int count = request.Count;
            uint[] sourceIds = workspace.Order;
            uint[] sourceKeys = workspace.Keys;
            int[] histograms = workspace.Histograms;
            Array.Clear(histograms, 0, histograms.Length);

            // Evaluate each depth once, in selection order, and gather every pass's digit
            // histogram in the same sweep. The passes then carry keys with their IDs instead of
            // re-reading centers in permuted (cache-hostile) order, which dominated sort time.
            for (var i = 0; i < count; ++i)
            {
                if ((i & k_cpuCancellationCheckMask) == 0)
                    cancellationToken.ThrowIfCancellationRequested();
                uint sourceId = request.SourceId(i);
                uint key = SortableDepthKey(request.Depth(sourceId));
                sourceIds[i] = sourceId;
                sourceKeys[i] = key;
                histograms[key & 0xffu]++;
                histograms[k_cpuSortRadix + (key >> 8 & 0xffu)]++;
                histograms[2 * k_cpuSortRadix + (key >> 16 & 0xffu)]++;
                histograms[3 * k_cpuSortRadix + (key >> 24)]++;
            }

            // Direct3D 11 and other wave-op-incompatible APIs use this CPU path. A stable LSD
            // radix sort matches the GPU sort's two important properties: complete IEEE-754
            // depth ordering and retention of source order when multiple centers have exactly
            // the same view depth. SPARK half-float centers make those ties common at particular
            // camera angles, where an unstable in-place partition produces localized artifacts.
            uint[] destinationIds = workspace.ScratchOrder;
            uint[] destinationKeys = workspace.ScratchKeys;
            int[] offsets = workspace.Offsets;
            for (var pass = 0; pass < k_cpuSortPasses && count > 0; ++pass)
            {
                int histogramStart = pass * k_cpuSortRadix;
                int shift = pass * 8;
                // When every key shares this digit the pass is the identity permutation, so
                // skipping it saves a full scatter without affecting stability.
                if (histograms[histogramStart + (int)(sourceKeys[0] >> shift & 0xffu)] == count)
                    continue;

                var offset = 0;
                for (var digit = 0; digit < k_cpuSortRadix; ++digit)
                {
                    offsets[digit] = offset;
                    offset += histograms[histogramStart + digit];
                }

                // Forward scattering makes every radix pass stable. Equal full-depth keys
                // therefore remain in their imported/selected order instead of being shuffled.
                for (var i = 0; i < count; ++i)
                {
                    if ((i & k_cpuCancellationCheckMask) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    uint key = sourceKeys[i];
                    int position = offsets[key >> shift & 0xffu]++;
                    destinationIds[position] = sourceIds[i];
                    destinationKeys[position] = key;
                }

                (sourceIds, destinationIds) = (destinationIds, sourceIds);
                (sourceKeys, destinationKeys) = (destinationKeys, sourceKeys);
            }

            // Skipped passes can leave the result in the scratch array.
            if (!ReferenceEquals(sourceIds, workspace.Order))
                Array.Copy(sourceIds, workspace.Order, count);

            return new CpuSortResult(request.Generation, count,
                GsplatWebSortDiagnostics.NowMs - startedAt);
        }

        static uint SortableDepthKey(float depth)
        {
            // Invalid centers are rejected by package importers, but custom assets can still
            // provide NaNs. Sort them to the near/end side instead of allowing NaN sign bits to
            // place them unpredictably among valid splats.
            if (float.IsNaN(depth))
                depth = float.PositiveInfinity;
            var bits = unchecked((uint)BitConverter.SingleToInt32Bits(depth));
            var mask = unchecked((uint)-(int)(bits >> 31)) | 0x80000000u;
            return bits ^ mask;
        }
    }
}
