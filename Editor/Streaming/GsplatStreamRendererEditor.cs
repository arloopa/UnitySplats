// SPDX-License-Identifier: MIT

using System;
using Gsplat.Streaming;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    [CustomEditor(typeof(GsplatStreamRenderer))]
    internal sealed class GsplatStreamRendererEditor : UnityEditor.Editor
    {
        static readonly string[] SourceLabels = { "Asset", "URL", "Streaming Assets", "Local Path" };
        static readonly int[] SourceValues = { (int)StreamSourceKind.Asset, (int)StreamSourceKind.Url,
            (int)StreamSourceKind.StreamingAssets, (int)StreamSourceKind.LocalPath };

        /// <summary>Draws only the selected Source without modifying inactive serialized fields.</summary>
        public override void OnInspectorGUI()
        {
            var owner = (GsplatStreamRenderer)target;
            serializedObject.Update();
            var source = serializedObject.FindProperty("m_sourceKind");
            // The popup order is not a serialization contract. No selection never maps to a valid file source.
            int selected = EditorGUILayout.Popup("Source", Array.IndexOf(SourceValues, source.intValue), SourceLabels);
            if (selected >= 0 && selected < SourceValues.Length)
                source.intValue = SourceValues[selected];
            switch ((StreamSourceKind)source.intValue)
            {
                case StreamSourceKind.Asset:
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("m_streamAsset"), new GUIContent("Stream Asset"));
                    break;
                case StreamSourceKind.Url:
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("m_url"), new GUIContent("Manifest URL",
                        "A full HTTP(S) lod-meta.json URL. Edit Mode only contacts it after Preview Raw."));
                    break;
                case StreamSourceKind.StreamingAssets:
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("m_streamingAssetsManifest"),
                        new GUIContent("Manifest (relative to StreamingAssets)", "A relative path such as district/lod-meta.json."));
                    break;
                case StreamSourceKind.LocalPath:
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("m_localManifest"),
                        new GUIContent("Local Manifest", "Absolute filesystem path to lod-meta.json. Not available in Web Players."));
                    break;
                case StreamSourceKind.Unassigned:
                    EditorGUILayout.HelpBox("Choose an explicit Source.", MessageType.Info);
                    break;
                default:
                    EditorGUILayout.HelpBox("Unsupported serialized source.", MessageType.Error);
                    break;
            }
            if ((StreamSourceKind)source.intValue is StreamSourceKind.LocalPath or StreamSourceKind.Url or StreamSourceKind.StreamingAssets)
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_sourceCoordinates"));

            EditorGUI.BeginChangeCheck();
            bool gamma = EditorGUILayout.Toggle("Gamma To Linear", owner.GammaToLinear);
            float brightness = EditorGUILayout.FloatField("Brightness", owner.Brightness);
            if (EditorGUI.EndChangeCheck())
            {
                serializedObject.FindProperty("m_appearanceVersion").intValue = 1;
                serializedObject.FindProperty("m_gammaToLinear").boolValue = gamma;
                serializedObject.FindProperty("m_brightness").floatValue =
                    float.IsNaN(brightness) || float.IsInfinity(brightness) ? 1f : Mathf.Max(0, brightness);
            }
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(GsplatStreamRenderer.SplatDownscaleFactor)));
            var session = Application.isPlaying ? owner.StreamSession : GsplatStreamPreviewService.SessionFor(owner);
            int imported = owner.SourceKind == StreamSourceKind.Asset && owner.StreamAsset
                ? owner.StreamAsset.ImportedShDegree : -1;
            int maxDegree = session?.SourceShDegree ?? (imported >= 0 ? imported : 3);
            GsplatRendererEditor.DrawShDegree(serializedObject.FindProperty(nameof(GsplatStreamRenderer.SHDegree)), maxDegree);
            serializedObject.ApplyModifiedProperties();

            if (owner.TryGetLocalBounds(out var localBounds) &&
                GsplatBoxColliderEditor.TryGetTarget(owner, localBounds, out var collider))
                GsplatBoxColliderEditor.Draw(new[] { collider });

            if (owner.SourceKind == StreamSourceKind.Asset && owner.StreamAsset)
            {
                var asset = owner.StreamAsset;
                EditorGUILayout.HelpBox(asset.ImportError ?? (asset.HasPublishedPin ? "Published pin" :
                    "Unpublished. Raw data is available for Scene View preview only."), asset.ImportError == null ? MessageType.Info : MessageType.Error);
            }
            if (Application.isPlaying)
            {
                GsplatStreamProgressGUI.DrawPlay(owner);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Open Configured Source")) OpenConfigured(owner);
                    if (GUILayout.Button("Close")) _ = owner.CloseAsync();
                }
            }
            else
            {
                GsplatStreamProgressGUI.DrawPreview(owner);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(owner.SourceKind == StreamSourceKind.Unassigned ||
                        owner.SourceKind == StreamSourceKind.Asset && (!owner.StreamAsset || owner.StreamAsset.ImportError != null)))
                        if (GUILayout.Button("Preview Raw")) GsplatStreamPreviewService.Preview(owner);
                    if (owner.SourceKind == StreamSourceKind.Asset && owner.StreamAsset && owner.StreamAsset.HasPublishedPin &&
                        GUILayout.Button("Preview Published")) GsplatStreamPreviewService.Preview(owner, true);
                    if (GUILayout.Button("Stop")) GsplatStreamPreviewService.Stop(owner);
                }
            }
        }

        static async void OpenConfigured(GsplatStreamRenderer owner)
        {
            try { await owner.OpenConfiguredAsync(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.LogWarning("[Gsplat Stream] " + ex.Message, owner); }
        }

        /// <summary>Repaints the displayed asynchronous preview/Play state while inspected.</summary>
        public override bool RequiresConstantRepaint() => true;
    }
}
