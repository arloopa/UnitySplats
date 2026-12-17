// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Gsplat.Streaming
{
    /// <summary>The lifecycle of the active raw streamed SOG session.</summary>
    public enum GsplatStreamStatus
    {
        Closed,
        Opening,
        CatalogReady,
        FirstDrawSubmitted,
        OpenFailed,
        Cancelled,
        Closing
    }

    /// <summary>Loads a PlayCanvas LOD manifest and draws its SOG v1 or v2 shards (SH0 to SH3) with URP RenderGraph.</summary>
    /// <remarks>Each session keeps a fixed pool and a complete-coverage goal; a hard device limit can allow only partial drawing.</remarks>
    [DisallowMultipleComponent]
    [AddComponentMenu("Rendering/Gaussian Splat Stream Renderer")]
    public sealed partial class GsplatStreamRenderer : MonoBehaviour
    {
        [SerializeField, Tooltip("Absolute path to an unpacked local lod-meta.json (not a Web Player source).")]
        string m_localManifest;
        [SerializeField] SourceCoordinates m_sourceCoordinates;

        // Leave an absent selection unopened. Selecting one source must not reinterpret an inactive input.
        [SerializeField] StreamSourceKind m_sourceKind;
        [SerializeField] GsplatStreamAsset m_streamAsset;
        [SerializeField] string m_url;
        [SerializeField] string m_streamingAssetsManifest;
        [SerializeField] int m_appearanceVersion;
        [SerializeField] bool m_gammaToLinear;
        [SerializeField] float m_brightness;

        /// <summary>Fraction of projected splat size removed at draw time, from 0 (original) to 1 (collapsed).</summary>
        [Tooltip("Shrinks projected splats without reducing the sorted point count. High values can leave gaps.")]
        [Range(0f, 1f)] public float SplatDownscaleFactor;

        /// <summary>Maximum directional color degree, clamped to 0–3 and the source degree at draw time.</summary>
        [Tooltip("Limits view-dependent color at draw time. 0 uses DC only. Loading and memory use are unchanged.")]
        [Range(0, 3)] public int SHDegree = 3;

        LocalStreamSession m_session;
        internal LocalStreamSession StreamSession => m_session;
        long m_requestEpoch;
        Task m_retirement = Task.CompletedTask;

        /// <summary>Current lifecycle phase. CatalogReady does not imply that a draw was submitted.</summary>
        public GsplatStreamStatus Status => m_session?.Status ?? GsplatStreamStatus.Closed;

        /// <summary>The last blocking, per-source, or opening diagnostic, if any.</summary>
        public string Diagnostic => m_session?.Diagnostic;

        /// <summary>Replaces the active session with an unpacked local SOG dataset on the Unity thread.</summary>
        /// <param name="localManifest">Absolute filesystem path to <c>lod-meta.json</c>; URLs and Web Players are not supported.</param>
        /// <param name="cancellation">Cancels opening or requests close of the resulting session.</param>
        /// <returns>
        /// Completes when the catalog and fixed pool are ready, without requiring a camera. Waits for shared
        /// capacity, faults on invalid or unsupported input, and cancels if closed before readiness.
        /// </returns>
        /// <exception cref="InvalidOperationException">The component is not active in Play Mode.</exception>
        public Task OpenAsync(string localManifest, CancellationToken cancellation = default) =>
            OpenRaw(StreamSourceKind.LocalPath, localManifest, cancellation);

        /// <summary>Replaces the active session with a remotely hosted raw SOG dataset on the Unity thread.</summary>
        /// <param name="manifestUrl">Absolute HTTP(S) <c>lod-meta.json</c> URL without embedded credentials or a fragment.</param>
        /// <param name="cancellation">Cancels opening or requests close of the resulting session.</param>
        /// <returns>
        /// Completes when the catalog and fixed pool are ready, without requiring a camera. Waits for shared
        /// capacity, faults on invalid input or transport failure, and cancels if closed before readiness.
        /// </returns>
        /// <exception cref="InvalidOperationException">The component is not active in Play Mode.</exception>
        public Task OpenUrlAsync(string manifestUrl, CancellationToken cancellation = default) =>
            OpenRaw(StreamSourceKind.Url, manifestUrl, cancellation);

        /// <summary>Reopens the selected Inspector Source on the Unity thread. Inactive fields are ignored.</summary>
        /// <param name="cancellation">Cancels opening or requests close of the resulting session.</param>
        /// <returns>
        /// Completes when the selected catalog and fixed pool are ready, not when the first frame is drawn.
        /// Waits for shared capacity, faults on an absent or invalid Source, and cancels if closed before readiness.
        /// </returns>
        /// <exception cref="InvalidOperationException">The component is not active in Play Mode.</exception>
        public Task OpenConfiguredAsync(CancellationToken cancellation = default)
        {
            RequireActivePlay();
            return OpenSpec(ConfiguredSource(), cancellation);
        }

        Task OpenRaw(StreamSourceKind kind, string address, CancellationToken cancellation)
        {
            RequireActivePlay();
            return OpenSpec(new StreamSourceSpec(kind, address, m_sourceCoordinates), cancellation);
        }

        void RequireActivePlay()
        {
            if (!Application.isPlaying || !isActiveAndEnabled)
                throw new InvalidOperationException("The stream renderer must be active in Play Mode.");
        }

        Task OpenSpec(in StreamSourceSpec spec, CancellationToken cancellation)
        {
            var barrier = BeginRequest(out long request);
#if UNITY_EDITOR
            if (request == m_requestEpoch)
                barrier = Task.WhenAll(barrier, GsplatStreamRuntime.EditorPreviewBarrier());
#endif
            // Never register a superseded open: the newer request may itself be a Close or OnDisable.
            if (request != m_requestEpoch)
                return Task.FromCanceled(new CancellationToken(true));

            var session = new LocalStreamSession(this, spec, cancellation, barrier);
            m_session = session;
            // Publish retirement before anyone can cancel this session. A replacement can close
            // before it even reaches the catalog, so its own retirement cannot stand in for older drains.
            m_retirement = m_retirement.IsCompleted ? session.Retirement : Task.WhenAll(m_retirement, session.Retirement);
            GsplatStreamRuntime.Register(session);
            return session.Opened;
        }

        internal bool GammaToLinear => m_appearanceVersion == 0 || m_gammaToLinear;
        internal float Brightness => m_appearanceVersion == 0 ? 1f : m_brightness;
        internal StreamSourceKind SourceKind => m_sourceKind;
        internal GsplatStreamAsset StreamAsset => m_streamAsset;
        internal StreamSourceSpec ConfiguredSource(StreamSessionDomain domain = StreamSessionDomain.Play) =>
            new(m_sourceKind, m_sourceKind switch
                {
                    StreamSourceKind.LocalPath => m_localManifest,
                    StreamSourceKind.Url => m_url,
                    StreamSourceKind.StreamingAssets => m_streamingAssetsManifest,
                    _ => null
                }, m_sourceKind == StreamSourceKind.Asset && m_streamAsset ? m_streamAsset.SourceCoordinates : m_sourceCoordinates,
                domain, pin: m_sourceKind == StreamSourceKind.Asset && m_streamAsset ? m_streamAsset.Pin : default);

#if UNITY_EDITOR
        void Reset()
        {
            m_sourceKind = StreamSourceKind.Asset;
            m_appearanceVersion = 1;
            m_gammaToLinear = true;
            m_brightness = 1f;
            SplatDownscaleFactor = 0f;
            SHDegree = 3;
        }

        // Validation is a cheap notification. Importers and prefab editing must never open a source.
        internal long ConfigurationEpoch { get; private set; }
        void OnValidate() => ++ConfigurationEpoch;
#endif

        /// <summary>Stops new draws and requests on the Unity thread.</summary>
        /// <returns>A task completing after outstanding workers and RenderGraph GPU consumers retire.</returns>
        public Task CloseAsync() => BeginRequest(out _);

        Task BeginRequest(out long request)
        {
            // Token callbacks on every platform, and task continuations on Web, can synchronously
            // call Open or Close again. Claim the request and snapshot its own barrier before either.
            request = ++m_requestEpoch;
            var retirement = m_retirement;
            _ = m_session?.Close();
            return retirement;
        }

#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
        readonly System.Collections.Generic.HashSet<int> m_acceptanceGates = new();
        internal long AcceptanceGateEpoch { get; private set; }
        internal int AcceptanceMaxSlots { get; private set; } = int.MaxValue;
        internal int AcceptanceMaxSortPoints { get; private set; } = int.MaxValue;
        internal GsplatStreamRendererImpl AcceptanceRenderer => m_session?.AcceptanceRenderer;
#if UNITY_EDITOR
        // CPU worker gates exist to test the unsupported-backend path even on a GPU-capable Editor.
        // This is not serialized, public, a player option, or an automatic fallback on budget failure.
        internal bool AcceptanceForceCpuSort { get; set; }
        internal StreamAcceptanceJobGate AcceptanceWaitAfterRead { get; set; }
        internal StreamAcceptanceJobGate AcceptanceWaitAfterSort { get; set; }
#endif

        internal bool AcceptanceIsShardBlocked(int fileIndex) => m_acceptanceGates.Contains(fileIndex);

        /// <summary>Prevents starting another read of the selected shard in this test session.</summary>
        /// <param name="fileIndex">Zero-based manifest file index.</param>
        public void AcceptanceBlockShard(int fileIndex)
        {
            if (fileIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(fileIndex));
            if (m_acceptanceGates.Add(fileIndex))
                ++AcceptanceGateEpoch;
        }

        /// <summary>Allows the selected shard to be considered at the next dispatch tick.</summary>
        public void AcceptanceAllowShard(int fileIndex)
        {
            if (m_acceptanceGates.Remove(fileIndex))
                ++AcceptanceGateEpoch;
        }

        /// <summary>Injects smaller device capacity limits for future test opens without increasing real limits.</summary>
        /// <exception cref="InvalidOperationException">The current session has not finished closing.</exception>
        public void AcceptanceSetCapacityCap(int maxSlots, int maxSortPoints = int.MaxValue)
        {
            if (m_session != null && !m_session.Closed)
                throw new InvalidOperationException("Set acceptance capacity before opening.");
            if (maxSlots < 0 || maxSortPoints < 0)
                throw new ArgumentOutOfRangeException(nameof(maxSlots));
            AcceptanceMaxSlots = maxSlots;
            AcceptanceMaxSortPoints = maxSortPoints;
        }

        /// <summary>Returns observations of published members and actual scheduler progress, not requested visibility.</summary>
        public GsplatStreamAcceptanceState AcceptanceReadState() => m_session?.AcceptanceReadState() ?? default;

        /// <summary>Returns the physical generation and upload/release counters for a chosen logical page.</summary>
        /// <remarks>Slot is -1 if that page has no live mapping.</remarks>
        public GsplatStreamAcceptancePageCounts AcceptancePageCounts(int file, int page) =>
            m_session?.AcceptancePageCounts(file, page) ?? new GsplatStreamAcceptancePageCounts(0, 0, -1, 0);

        /// <summary>Returns the shared ledger even after this component's session has completed closing.</summary>
        public static GsplatStreamAcceptanceBudget AcceptanceReadBudget() => new(GsplatStreamRuntime.BudgetFacts);
#endif

        async void OnEnable()
        {
            if (!Application.isPlaying)
                return;
            var spec = ConfiguredSource();
            if (spec.Kind == StreamSourceKind.Unassigned ||
                spec.Kind == StreamSourceKind.Asset && !m_streamAsset)
                return;

            try
            {
                await OpenSpec(spec, default);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (this && isActiveAndEnabled)
                    Debug.LogWarning($"[Gsplat Stream] {ex.Message}", this);
            }
        }

        void OnDisable() => _ = CloseAsync();
    }
}
