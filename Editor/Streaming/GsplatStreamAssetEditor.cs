// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Gsplat.Streaming;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Gsplat.Editor
{
    [CustomEditor(typeof(GsplatStreamAssetImporter))]
    internal sealed class GsplatStreamAssetImporterEditor : ScriptedImporterEditor
    {
        // Import replaces the output object and can rebuild this editor. Keep the operation gate
        // on the descriptor GUID so clicking twice, or selecting the file again, cannot start two writes.
        static readonly HashSet<string> s_pending = new(StringComparer.Ordinal);
        Object m_rebind;

        /// <summary>The source Inspector already shows the generated object's read-only status.</summary>
        public override bool showImportedObject => false;

        // These edits belong to the .sogstream JSON, not to serialized importer settings in its .meta.
        protected override bool needsApplyRevert => false;

        /// <summary>Shows status and explicit authoring actions for the selected .sogstream source file.</summary>
        public override void OnInspectorGUI()
        {
            string path = ((GsplatStreamAssetImporter)target).assetPath;
            var asset = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
            if (!asset)
            {
                EditorGUILayout.HelpBox("Wait for the streamed descriptor to import.", MessageType.Info);
                return;
            }

            GsplatStreamAssetEditor.DrawStatus(asset, showPin: false);
            string id = asset.DatasetId;
            string lastError = SessionState.GetString(ErrorKey(id), string.Empty);
            if (!string.IsNullOrEmpty(lastError))
            {
                EditorGUILayout.HelpBox("Last descriptor operation failed: " + lastError, MessageType.Error);
                if (GUILayout.Button("Dismiss Last Error")) ClearActionError(id);
            }

            try
            {
                string blocked = EditBlock(path, id);
                if (blocked != null) EditorGUILayout.HelpBox(blocked, MessageType.Info);
                using var disabled = new EditorGUI.DisabledScope(blocked != null);
                m_rebind = EditorGUILayout.ObjectField("Rebind source", m_rebind, typeof(Object), false);
                using (new EditorGUI.DisabledScope(!m_rebind))
                {
                    if (GUILayout.Button("Rebind"))
                    {
                        Object next = m_rebind;
                        Queue(path, id, latest =>
                        {
                            GsplatStreamCreateMenu.Rebind(latest, next);
                            return Task.CompletedTask;
                        });
                        return;
                    }
                }

                var descriptor = GsplatStreamDescriptor.Read(path);
                bool embed = EditorGUILayout.Toggle("Embed in StreamingAssets", descriptor.Embed);
                if (embed != descriptor.Embed)
                {
                    Queue(path, id, _ =>
                    {
                        // Resolve the current source again after the GUI pass; a rebind may have
                        // changed its GUID while this Inspector still held the old import result.
                        var current = GsplatStreamDescriptor.Read(path);
                        new GsplatStreamDescriptor(current.Type, current.SourceGuid, current.Coordinates, embed).Write(path, true);
                        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                        return Task.CompletedTask;
                    });
                    return;
                }

                var record = StreamPublishRecord.Read(id);
                DrawDeployment(descriptor, id, record);
                if (record?.Phase == StreamPublishPhase.Writing)
                    EditorGUILayout.HelpBox("An unfinished bake blocks Build. Use Tools/UnitySplats/Streamed SOG Cleanup to isolate its staging folder before retrying.", MessageType.Warning);
                else if (record != null && record.Phase != StreamPublishPhase.Published)
                    EditorGUILayout.HelpBox("PublicationPending: " + record.Phase + ". Prior generation is protected; Build is blocked.", MessageType.Warning);
                using (new EditorGUI.DisabledScope(!descriptor.Embed || asset.ImportError != null || record?.Phase == StreamPublishPhase.Writing))
                {
                    if (record?.Phase is StreamPublishPhase.Verified or StreamPublishPhase.Moved)
                    {
                        if (GUILayout.Button("Complete Publication"))
                            Queue(path, id, _ => StreamPublishProgress.RunAsync(p => GsplatStreamPublisher.CompleteAsync(id, p.Token, progress: p)));
                    }
                    else if (GUILayout.Button("Bake & Publish"))
                        Queue(path, id, _ => StreamPublishProgress.RunAsync(p => GsplatStreamPublisher.PublishAsync(id, p.Token, progress: p)));
                }

                if (record?.Phase == StreamPublishPhase.Published && record.Active != null)
                {
                    bool legacy = File.Exists(GsplatStreamDescriptor.AbsoluteAsset(StreamPublishRecord.AssetPath(id)));
                    if (legacy)
                        EditorGUILayout.HelpBox("Migrate Legacy Publish Records before removing this deployment.", MessageType.Info);
                    using var cannotRemove = new EditorGUI.DisabledScope(legacy);
                    if (GUILayout.Button("Unpublish & Remove Output...") &&
                        EditorUtility.DisplayDialog("Unpublish Streamed SOG",
                            "Move this descriptor's verified active and retired output to Trash:\n\n" +
                            GsplatStreamUnpublish.OutputPath(id) +
                            "\n\nThe raw source, descriptor and scene references are kept. A Player build using this Stream Asset will require Bake & Publish again.",
                            "Unpublish & Remove", "Cancel"))
                        Queue(path, id, _ => StreamPublishProgress.RunAsync(
                            p => GsplatStreamUnpublish.RemoveAsync(path, record, p.Token, p), removing: true));
                }
            }
            catch (Exception ex) { EditorGUILayout.HelpBox(ex.Message, MessageType.Warning); }
        }

        static void DrawDeployment(GsplatStreamDescriptor descriptor, string id, StreamPublishRecord record)
        {
            string output = GsplatStreamUnpublish.OutputPath(id);
            var active = record?.Active;
            bool folderExists = Directory.Exists(GsplatStreamDescriptor.AbsoluteAsset(output));
            bool catalogExists = active != null &&
                File.Exists(GsplatStreamDescriptor.AbsoluteAsset("Assets/StreamingAssets/" + active.CatalogPath));
            // This is a lightweight presence check, not a content hash on every Inspector repaint.
            // Strict build checks still validate source freshness and every deployed block.
            string state = record != null && record.Phase != StreamPublishPhase.Published ? "Publication pending" :
                active != null && !catalogExists ? "Output missing" :
                active != null ? descriptor.Embed ? "Published" : "Embed disabled (output retained)" :
                folderExists ? "Untracked output" :
                descriptor.Embed ? "Ready to publish" : "Not embedded";
            EditorGUILayout.LabelField(new GUIContent("Deployment", "Shows the recorded deployment and whether its catalog is present. Build checks validate all blocks and source freshness."), new GUIContent(state));
            if (active != null || folderExists)
            {
                string linkedPath = active != null ? "Assets/StreamingAssets/" + active.CatalogPath : output;
                EditorGUILayout.SelectableLabel(linkedPath, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
                if (folderExists && GUILayout.Button("Locate Output"))
                {
                    var folder = AssetDatabase.LoadAssetAtPath<DefaultAsset>(output);
                    if (folder) EditorGUIUtility.PingObject(folder);
                }
            }
            if (folderExists && record == null)
                EditorGUILayout.HelpBox("This folder has no publication record. Restore its owning descriptor and .meta, or review the folder manually; UnitySplats will not delete it.", MessageType.Warning);
            if (record != null && record.Retired.Length != 0)
                EditorGUILayout.HelpBox($"Retired generations: {record.Retired.Length}. Build remains blocked until cleanup.", MessageType.Warning);
            if (!descriptor.Embed && active == null)
                EditorGUILayout.HelpBox("Preview works without baking. To include this Stream Asset in a Player, enable Embed in StreamingAssets, then click Bake & Publish.", MessageType.Info);
        }

        static string EditBlock(string path, string pendingId)
        {
            if ((pendingId != null && s_pending.Contains(pendingId)) || StreamPublicationGate.Writing)
                return "Wait for the active descriptor operation to finish.";
            if (EditorApplication.isCompiling) return "Wait for script compilation to finish.";
            if (BuildPipeline.isBuildingPlayer) return "Wait for the Player build to finish.";
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "Exit Play Mode to edit or bake this descriptor.";
            if (!AssetDatabase.IsOpenForEdit(path) || new FileInfo(GsplatStreamDescriptor.AbsoluteAsset(path)).IsReadOnly)
                return "This descriptor is read-only. Make the source file writable before editing or baking.";
            return null;
        }

        void Queue(string path, string id, Func<GsplatStreamAsset, Task> action)
        {
            if (!s_pending.Add(id)) return;
            ClearActionError(id);
            // Reimport invalidates the current Inspector. Let this GUI event finish before writing
            // the source, then verify the same owner still occupies the path before touching it.
            EditorApplication.delayCall += Run;
            async void Run()
            {
                try
                {
                    if (AssetDatabase.GUIDToAssetPath(id) != path)
                        throw new InvalidOperationException("The descriptor moved. Select it again before editing.");
                    if (EditBlock(path, null) is string reason)
                        throw new InvalidOperationException(reason);
                    var latest = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(path);
                    if (!latest || latest.DatasetId != id)
                        throw new InvalidOperationException("The descriptor changed before the requested action.");
                    await action(latest);
                }
                catch (OperationCanceledException) { /* Explicit user cancellation is not a publish error. */ }
                catch (Exception ex) { SessionState.SetString(ErrorKey(id), ex.Message); }
                finally
                {
                    s_pending.Remove(id);
                    if (this) Repaint();
                }
            }
        }

        internal static void ClearActionError(string id) => SessionState.EraseString(ErrorKey(id));
        internal static string ErrorKey(string id) => "Gsplat.StreamedSource.ActionError." + id;
    }

    [CustomEditor(typeof(GsplatStreamAsset))]
    internal sealed class GsplatStreamAssetEditor : UnityEditor.Editor
    {
        /// <summary>Displays the imported output only; authoring belongs to the .sogstream source Inspector.</summary>
        public override void OnInspectorGUI() => DrawStatus((GsplatStreamAsset)target);

        static void DrawRow(string lod, string points, string share, string leaves, string shards, GUIStyle style)
        {
            var row = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight);
            float width = row.width;
            void Cell(float start, float fraction, string text) =>
                GUI.Label(new Rect(row.x + width * start, row.y, width * fraction, row.height), text, style);
            Cell(0, 0.12f, lod);
            Cell(0.12f, 0.32f, points);
            Cell(0.44f, 0.18f, share);
            Cell(0.62f, 0.2f, leaves);
            Cell(0.82f, 0.18f, shards);
        }

        internal static void DrawStatus(GsplatStreamAsset asset, bool showPin = true)
        {
            EditorGUILayout.LabelField("Dataset GUID", asset.DatasetId);
            if (asset.ImportError == null && asset.Levels is { Length: > 0 } levels)
            {
                long total = 0;
                foreach (var level in levels) total += level.Points;

                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Source metadata", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Splats (all levels)", total.ToString("N0"));
                EditorGUILayout.LabelField("SH degree", asset.ImportedShDegree >= 0 ? asset.ImportedShDegree.ToString() : "Unknown");
                EditorGUILayout.LabelField("Model", asset.Model);
                EditorGUILayout.LabelField("Source coordinates", asset.SourceCoordinates.ToString());
                EditorGUILayout.LabelField("Shards", asset.ShardCount.ToString("N0"));
                EditorGUILayout.LabelField("Spatial leaves", asset.LeafCount.ToString("N0"));
                if (asset.TryGetLocalBounds(out var bounds))
                {
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("Local bounds (Unity)", EditorStyles.boldLabel);
                    EditorGUILayout.LabelField("Center", bounds.center.ToString("G6"));
                    EditorGUILayout.LabelField("Size", bounds.size.ToString("G6"));
                }

                EditorGUILayout.Space();
                EditorGUILayout.LabelField($"LOD levels ({levels.Length})", EditorStyles.boldLabel);
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    DrawRow("LOD", "Splats", "Share", "Leaves", "Shards", EditorStyles.miniBoldLabel);
                    for (int i = 0; i < levels.Length; ++i)
                    {
                        var level = levels[i];
                        DrawRow(i.ToString(), level.Points.ToString("N0"),
                            total > 0 ? ((double)level.Points / total).ToString("P1") : "–",
                            level.Leaves.ToString("N0"), level.Shards.ToString("N0"), EditorStyles.miniLabel);
                    }
                }
                EditorGUILayout.LabelField("LOD 0 is the finest level. Counts include alternative levels, not just the active draw.",
                    EditorStyles.wordWrappedMiniLabel);
                EditorGUILayout.Space();
            }
            else if (asset.ImportError == null)
                EditorGUILayout.HelpBox("Reimport this descriptor to show source metadata.", MessageType.Info);
            if (asset.ImportError != null) EditorGUILayout.HelpBox(asset.ImportError, MessageType.Error);
            else if (showPin)
                EditorGUILayout.HelpBox(asset.HasPublishedPin ? "Published pin" :
                    "Unpublished. Drop this descriptor into a scene to preview raw data.", MessageType.Info);
        }
    }
}
