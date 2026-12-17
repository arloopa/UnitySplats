// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Gsplat.Streaming;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Gsplat.Editor
{
    [InitializeOnLoad]
    internal static class GsplatStreamPreviewService
    {
        // Same project limits as Play, but separate owners and leases. The Play handoff still
        // waits on preview retirement; matching limits never imply a shared pool or ledger.
        static StreamBudget s_budget;
        static StreamBudget Budget => s_budget ??= new StreamBudget();
        static readonly Dictionary<int, Entry> s_entries = new();
        static readonly List<LocalStreamSession> s_retiring = new();
        static readonly HashSet<GsplatStreamRenderer> s_unsavedStops = new();
        static readonly HashSet<string> s_publishing = new(StringComparer.Ordinal);
        static readonly Dictionary<string, Hash128> s_sourceHashes = new(StringComparer.Ordinal);
        static readonly List<(CancellationToken Token, TaskCompletionSource<bool> Promise)> s_updates = new();
        static GsplatStreamRenderer[] s_owners = Array.Empty<GsplatStreamRenderer>();
        static bool s_scan = true, s_frozen;
        static bool s_dependenciesDirty = true;

        sealed class Entry
        {
            internal GsplatStreamRenderer Owner;
            internal LocalStreamSession Session;
            internal StreamIdentity Identity;
            internal bool Tried, Armed, Published;
            internal string Error;
        }

        readonly struct StreamIdentity : IEquatable<StreamIdentity>
        {
            internal readonly StreamSourceKind Kind;
            internal readonly string Address;
            internal readonly SourceCoordinates Coordinates;
            internal readonly string Asset;
            internal readonly Hash128 Dependency;

            internal StreamIdentity(GsplatStreamRenderer owner, StreamSourceSpec spec)
            {
                Kind = spec.Kind;
                Address = spec.Address;
                Coordinates = spec.Coordinates;
                Asset = owner.StreamAsset && Kind == StreamSourceKind.Asset ? owner.StreamAsset.DatasetId : null;
                Dependency = Asset == null ? default : SourceHash(owner.StreamAsset);
            }

            /// <summary>Only the chosen source and imported content can restart a preview, never appearance.</summary>
            public bool Equals(StreamIdentity other) => Kind == other.Kind && Address == other.Address &&
                Coordinates == other.Coordinates && Asset == other.Asset && Dependency == other.Dependency;
        }

        static GsplatStreamPreviewService()
        {
            EditorApplication.update += Tick;
            EditorApplication.hierarchyChanged += () => s_scan = true;
            EditorApplication.projectChanged += () => { s_dependenciesDirty = true; s_scan = true; };
            EditorApplication.playModeStateChanged += OnPlayMode;
            AssemblyReloadEvents.beforeAssemblyReload += Reload;
            EditorApplication.quitting += Reload;
            GsplatStreamRuntime.DescribePreviewBarrier = Barrier;
            GsplatStreamRenderer.EditorPreviewBoundsResolver = TryGetPreviewLocalBounds;
        }

        static void OnPlayMode(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.EnteredPlayMode)
                Freeze();
            if (state == PlayModeStateChange.EnteredEditMode)
            {
                s_frozen = false;
                s_scan = true;
            }
        }

        static Task Barrier()
        {
            Freeze();
            var tasks = new Task[s_retiring.Count];
            for (int i = 0; i < tasks.Length; ++i) tasks[i] = s_retiring[i].Close();
            return Task.WhenAll(tasks);
        }

        static void Freeze()
        {
            s_frozen = true;
            foreach (var entry in s_entries.Values) Retire(entry);
            s_entries.Clear();
        }

        static void Reload()
        {
            Freeze();
            CompleteUpdates(cancelOnly: true);
            // Close aborts UWR synchronously. Only WorkerOnly tasks are joined below. Any GUI or GPU
            // completion that cannot run in this callback stays accounted until the actual terminal drain.
            for (int i = s_retiring.Count - 1; i >= 0; --i)
                if (s_retiring[i].TryFinishClose(true)) s_retiring.RemoveAt(i);
            if (s_retiring.Count != 0)
                Debug.LogWarning("[Gsplat Preview] Leaving protected consumers to terminal retirement; no resources are being reused.");
        }

        static void Retire(Entry e)
        {
            if (e.Session == null) return;
            _ = e.Session.Close();
            s_retiring.Add(e.Session);
            e.Session = null;
        }

        static Hash128 SourceHash(GsplatStreamAsset asset)
        {
            string path = AssetDatabase.GetAssetPath(asset);
            if (string.IsNullOrEmpty(path)) return default;
            if (!s_sourceHashes.TryGetValue(path, out var hash))
                s_sourceHashes[path] = hash = AssetDatabase.GetAssetDependencyHash(path);
            return hash;
        }

        static void Tick()
        {
            s_budget?.Preparation.AdvancePreview();
            CompleteUpdates(cancelOnly: false);
            if (s_dependenciesDirty)
            {
                s_dependenciesDirty = false;
                // ProjectChanged only invalidates this cheap lookup cache. An unrelated texture or
                // undo does not change the selected descriptor's dependencies, handles, or URL arm.
                s_sourceHashes.Clear();
            }
            for (int i = s_retiring.Count - 1; i >= 0; --i)
                if (s_retiring[i].TryFinishClose(false)) s_retiring.RemoveAt(i);
            if (s_frozen || EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer) return;
            if (s_scan)
            {
                s_scan = false;
                s_unsavedStops.RemoveWhere(static owner => !owner);
                s_owners = Object.FindObjectsByType<GsplatStreamRenderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            }

            var gone = new List<int>();
            foreach (var pair in s_entries)
                if (!Eligible(pair.Value.Owner))
                {
                    Retire(pair.Value);
                    gone.Add(pair.Key);
                }
            foreach (int key in gone) s_entries.Remove(key);
            foreach (var owner in s_owners)
            {
                if (!Eligible(owner)) continue;
                var e = Get(owner);
                var spec = owner.ConfiguredSource(StreamSessionDomain.EditorPreview);
                var identity = new StreamIdentity(owner, spec);
                if (!e.Identity.Equals(identity))
                {
                    Retire(e);
                    e.Identity = identity;
                    e.Armed = false;
                    e.Published = false;
                    e.Tried = false;
                    e.Error = null;
                }

                if (e.Session != null)
                {
                    e.Session.Tick(Budget);
                    if (e.Session.Closed || e.Session.Status == GsplatStreamStatus.OpenFailed)
                    {
                        e.Error = e.Session.Diagnostic;
                        _ = e.Session.Opened.Exception;
                        Retire(e);
                    }
                    continue;
                }

                if (spec.Kind == StreamSourceKind.Asset && owner.StreamAsset && s_publishing.Contains(owner.StreamAsset.DatasetId)) continue;
                if (e.Tried || Stopped(owner) || !SceneCamera(owner) ||
                    spec.Kind == StreamSourceKind.Unassigned || spec.Kind == StreamSourceKind.Url && !e.Armed)
                    continue;
                if (spec.Kind == StreamSourceKind.Asset && (!owner.StreamAsset || owner.StreamAsset.ImportError != null)) continue;
                e.Tried = true;
                try
                {
                    Func<IStreamPageSource> input = null;
                    if (spec.Kind == StreamSourceKind.Asset && !e.Published)
                    {
                        var descriptor = GsplatStreamDescriptor.Read(AssetDatabase.GetAssetPath(owner.StreamAsset));
                        string path = GsplatStreamDescriptor.AbsoluteAsset(descriptor.SourcePath());
                        // Open each preview's own ZIP/read handle. Its worker drain, not UI selection,
                        // owns the old handle after a source change.
                        input = () => new LocalRawPageSource(GsplatStreamAssetImporter.OpenInput(descriptor.Type, path),
                            descriptor.Coordinates);
                    }
                    var preview = new StreamSourceSpec(spec.Kind, spec.Address, spec.Coordinates, spec.Domain,
                        input, () => SceneCamera(owner), NextUpdate, spec.Pin);
                    var previous = new Task[s_retiring.Count];
                    for (int i = 0; i < previous.Length; ++i) previous[i] = s_retiring[i].Close();
                    e.Session = new LocalStreamSession(owner, preview, default, Task.WhenAll(previous));
                    e.Session.Tick(Budget);
                }
                catch (Exception ex) { e.Error = ex.Message; }
            }
        }

        internal static async Task<IDisposable> PauseForPublish(string id, CancellationToken ct)
        {
            s_publishing.Add(id);
            try
            {
                var pending = new List<Task>();
                foreach (var entry in s_entries.Values)
                    // Use the session identity until the old source has drained, even if the Inspector just changed modes.
                    if (entry.Identity.Asset == id)
                    {
                        if (entry.Session != null) pending.Add(entry.Session.Close());
                        Retire(entry);
                        entry.Tried = false;
                        entry.Published = false;
                    }
                // A ZIP or directory may still be held by a worker after Stop. Do not let Bake
                // capture the source snapshot while that preview's tracked read has yet to return.
                await Task.WhenAll(pending);
                ct.ThrowIfCancellationRequested();
                return new PublicationPause(id);
            }
            catch
            {
                s_publishing.Remove(id);
                throw;
            }
        }

        sealed class PublicationPause : IDisposable
        {
            readonly string m_id;
            internal PublicationPause(string id) => m_id = id;

            /// <inheritdoc/>
            public void Dispose() => s_publishing.Remove(m_id);
        }

        static Entry Get(GsplatStreamRenderer owner)
        {
            int id = owner.GetInstanceID();
            if (!s_entries.TryGetValue(id, out var e)) s_entries.Add(id, e = new Entry { Owner = owner });
            return e;
        }

        static bool Eligible(GsplatStreamRenderer owner) =>
            owner && owner.isActiveAndEnabled && !EditorUtility.IsPersistent(owner) && owner.gameObject.scene.IsValid() &&
            owner.gameObject.scene.isLoaded && !EditorSceneManager.IsPreviewScene(owner.gameObject.scene) &&
            PrefabStageUtility.GetPrefabStage(owner.gameObject) == null &&
            (owner.gameObject.hideFlags & HideFlags.HideAndDontSave) == 0;

        static Camera SceneCamera(GsplatStreamRenderer owner)
        {
            bool Accept(Camera camera) => GsplatStreamRendererImpl.CanPreviewInCamera(owner.gameObject, camera);
            var active = SceneView.lastActiveSceneView;
            if (active && Accept(active.camera)) return active.camera;
            Camera best = null;
            foreach (SceneView v in SceneView.sceneViews)
                if (v && Accept(v.camera) && (!best || v.camera.GetInstanceID() < best.GetInstanceID()))
                    best = v.camera;
            return best;
        }

        static string SavedKey(GsplatStreamRenderer owner)
        {
            if (string.IsNullOrEmpty(owner.gameObject.scene.path)) return null;
            var id = GlobalObjectId.GetGlobalObjectIdSlow(owner);
            return id.targetObjectId == 0 ? null : "Gsplat.Preview.Stop." + id;
        }

        internal static bool Stopped(GsplatStreamRenderer owner)
        {
            string key = SavedKey(owner);
            return s_unsavedStops.Contains(owner) || key != null && SessionState.GetBool(key, false);
        }

        internal static void Stop(GsplatStreamRenderer owner)
        {
            var e = Get(owner);
            e.Armed = false;
            s_unsavedStops.Add(owner);
            string key = SavedKey(owner);
            if (key != null) SessionState.SetBool(key, true);
            Retire(e);
        }

        internal static void Preview(GsplatStreamRenderer owner, bool published = false)
        {
            if (!Eligible(owner) || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (published && (owner.SourceKind != StreamSourceKind.Asset || !owner.StreamAsset || !owner.StreamAsset.HasPublishedPin))
                return;
            var e = Get(owner);
            Retire(e);
            e.Identity = new StreamIdentity(owner, owner.ConfiguredSource(StreamSessionDomain.EditorPreview));
            e.Armed = true;
            e.Published = published;
            e.Tried = false;
            e.Error = null;
            s_unsavedStops.Remove(owner);
            string key = SavedKey(owner);
            if (key != null) SessionState.EraseBool(key);
        }

        internal static LocalStreamSession SessionFor(GsplatStreamRenderer owner) =>
            s_entries.TryGetValue(owner.GetInstanceID(), out var entry) ? entry.Session : null;

        internal static BudgetFacts PreviewBudgetFacts => Budget.Facts;

        internal static bool TryGetPickingBounds(GsplatStreamRenderer owner, Camera sceneCamera, out Bounds bounds)
        {
            bounds = default;
            if (!Eligible(owner) || !sceneCamera || sceneCamera.cameraType != CameraType.SceneView ||
                sceneCamera.stereoEnabled || (sceneCamera.cullingMask & (1 << owner.gameObject.layer)) == 0 ||
                !StageUtility.GetStageHandle(owner.gameObject).Equals(StageUtility.GetCurrentStageHandle()))
                return false;

            if (Application.isPlaying)
                return owner.TryGetLocalBounds(out bounds);

            if (!CanReadEditorBounds(owner))
                return false;

            // Like an ordinary imported asset, a valid descriptor can be selected before its first
            // draw. Raw configurations have no such metadata and must already have a verified preview.
            return owner.SourceKind == StreamSourceKind.Asset
                ? owner.TryGetLocalBounds(out bounds)
                : TryReadCurrentRawPreviewBounds(owner, out bounds);
        }

        static bool TryGetPreviewLocalBounds(GsplatStreamRenderer owner, out Bounds bounds)
        {
            bounds = default;
            return CanReadEditorBounds(owner) && Eligible(owner) && SceneCamera(owner) &&
                TryReadCurrentRawPreviewBounds(owner, out bounds);
        }

        static bool CanReadEditorBounds(GsplatStreamRenderer owner) =>
            owner && !s_frozen && !EditorApplication.isPlayingOrWillChangePlaymode &&
                !BuildPipeline.isBuildingPlayer && !Stopped(owner);

        static bool TryReadCurrentRawPreviewBounds(GsplatStreamRenderer owner, out Bounds bounds)
        {
            bounds = default;
            // No Get(owner), source reads, or dependency refreshes in an Inspector/picking callback.
            // For these raw modes StreamIdentity compares only already-serialized configuration.
            if (owner.SourceKind is not (StreamSourceKind.LocalPath or StreamSourceKind.Url or StreamSourceKind.StreamingAssets) ||
                !s_entries.TryGetValue(owner.GetInstanceID(), out var entry) || entry.Session == null ||
                !string.IsNullOrEmpty(entry.Error))
                return false;

            var current = new StreamIdentity(owner, owner.ConfiguredSource(StreamSessionDomain.EditorPreview));
            return entry.Identity.Equals(current) && entry.Session.TryGetCatalogLocalBounds(out bounds);
        }

        internal static bool TryGetProgress(GsplatStreamRenderer owner, out GsplatStreamProgress progress, out bool published)
        {
            if (!Stopped(owner) && s_entries.TryGetValue(owner.GetInstanceID(), out var e) &&
                e.Session != null && string.IsNullOrEmpty(e.Error))
            {
                progress = e.Session.ReadProgress();
                published = e.Published;
                return true;
            }

            progress = default;
            published = false;
            return false;
        }

        internal static bool HasRetiringProgress(GsplatStreamRenderer owner)
        {
            foreach (var session in s_retiring)
                if (!session.Closed && session.ProgressBelongsTo(owner))
                    return true;

            return false;
        }

        internal static string Status(GsplatStreamRenderer owner)
        {
            if (Stopped(owner)) return "Stopped";
            if (s_entries.TryGetValue(owner.GetInstanceID(), out var e))
            {
                if (!string.IsNullOrEmpty(e.Error)) return e.Error;
                if (e.Session != null)
                {
                    var facts = e.Session.ReadProgress();
                    var budget = PreviewBudgetFacts;
                    return $"{(e.Published ? "Published" : "Raw")} preview: {facts.Lifecycle}; first draw={facts.FirstDrawSubmitted}; " +
                        $"coarse={facts.CoveredLeaves}/{facts.RequiredLeaves}; CPU={budget.CpuUsed}; GPU={budget.GpuUsed}. {facts.Diagnostic}";
                }
            }
            return "No active preview. A normal Scene View is required.";
        }

        internal static Task NextUpdate(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var next = new TaskCompletionSource<bool>();
            s_updates.Add((ct, next));
            return next.Task;
        }

        static void CompleteUpdates(bool cancelOnly)
        {
            // Complete only the previously queued updates: an inline continuation may queue another
            // decode slice and must yield again. During reload flush canceled awaiters on this thread
            // so the registered transport can leave its using/dispose path before native teardown.
            for (int i = s_updates.Count - 1; i >= 0; --i)
            {
                var item = s_updates[i];
                if (cancelOnly && !item.Token.IsCancellationRequested) continue;
                s_updates.RemoveAt(i);
                if (item.Token.IsCancellationRequested) item.Promise.TrySetCanceled(item.Token);
                else item.Promise.TrySetResult(true);
            }
        }
    }
}
