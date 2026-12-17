// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Gsplat.Streaming;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Gsplat.Editor
{
    internal static class GsplatStreamCreateMenu
    {
        const string Menu = "Assets/UnitySplats/Create Streamed SOG Descriptor";

        [MenuItem(Menu, true)]
        static bool CanCreate() => Selection.objects.Length == 1 &&
            TrySource(AssetDatabase.GetAssetPath(Selection.activeObject), out _, out _);

        [MenuItem(Menu)]
        static void CreateSelected()
        {
            if (!CanCreate()) return;
            string selected = AssetDatabase.GetAssetPath(Selection.activeObject);
            try { Selection.activeObject = Create(selected); }
            catch (Exception ex) { EditorUtility.DisplayDialog("Streamed SOG", ex.Message, "OK"); }
        }

        internal static GsplatStreamAsset Create(string selected)
        {
            if (!TrySource(selected, out var source, out var type))
                throw new ArgumentException("Select lod-meta.json, its direct directory, or a ZIP with root lod-meta.json.");
            if (type == "zip")
                using (var archive = new ZipStreamInput(GsplatStreamDescriptor.AbsoluteAsset(source))) { }
            string parent = source.Substring(0, source.LastIndexOf('/'));
            string name = type == "zip" ? Path.GetFileNameWithoutExtension(source) : Path.GetFileName(parent);
            string owner = AssetDatabase.GenerateUniqueAssetPath(parent + "/" + name + ".sogstream");
            new GsplatStreamDescriptor(type, AssetDatabase.AssetPathToGUID(source), SourceCoordinates.Unspecified, false).Write(owner);
            AssetDatabase.ImportAsset(owner, ImportAssetOptions.ForceSynchronousImport);
            var created = AssetDatabase.LoadAssetAtPath<GsplatStreamAsset>(owner);
            // A descriptor recreated with the same .meta can keep its GUID. An error from a
            // previous Inspector action does not belong to the new descriptor. A normal reimport,
            // by contrast, preserves the current operation's error across Inspector recreation.
            if (created) GsplatStreamAssetImporterEditor.ClearActionError(created.DatasetId);
            return created;
        }

        internal static bool TrySource(string selected, out string source, out string type)
        {
            source = null;
            type = null;
            if (string.IsNullOrEmpty(selected) || !selected.StartsWith("Assets/", StringComparison.Ordinal)) return false;
            if (AssetDatabase.IsValidFolder(selected)) selected += "/lod-meta.json";
            if (Path.GetFileName(selected) == "lod-meta.json") type = "loose";
            else if (string.Equals(Path.GetExtension(selected), ".zip", StringComparison.OrdinalIgnoreCase)) type = "zip";
            else return false;
            try
            {
                string path = GsplatStreamDescriptor.AbsoluteAsset(selected);
                LocalStreamSource.RejectReparsePoints(path);
                if (!File.Exists(path)) return false;
                // Menu validation is cheap and never reads archive payloads. The actual Create action
                // asks the bounded archive parser to verify the single root entry before writing.
                source = selected;
                return !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(source, AssetPathToGUIDOptions.OnlyExistingAssets));
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException ||
                ex is UnauthorizedAccessException || ex is FormatException || ex is ArgumentException)
            {
                return false;
            }
        }

        internal static void Rebind(GsplatStreamAsset asset, Object next)
        {
            string owner = AssetDatabase.GetAssetPath(asset);
            var old = GsplatStreamDescriptor.Read(owner);
            if (!TrySource(AssetDatabase.GetAssetPath(next), out string source, out string type))
                throw new ArgumentException("Select a valid project lod-meta.json, containing directory, or ZIP.");
            using (GsplatStreamAssetImporter.OpenInput(type, GsplatStreamDescriptor.AbsoluteAsset(source))) { }
            new GsplatStreamDescriptor(type, AssetDatabase.AssetPathToGUID(source), old.Coordinates, old.Embed).Write(owner, true);
            AssetDatabase.ImportAsset(owner, ImportAssetOptions.ForceUpdate);
        }
    }

    [InitializeOnLoad]
    internal static class GsplatStreamAssetDrag
    {
        const string UndoName = "Create Streamed SOG Renderer";

        static GsplatStreamAssetDrag()
        {
#if UNITY_6000_3_OR_NEWER
            DragAndDrop.AddDropHandlerV2(Hierarchy);
            DragAndDrop.AddDropHandlerV2(Scene);
#else
#pragma warning disable CS0618
            DragAndDrop.AddDropHandler(Hierarchy);
            DragAndDrop.AddDropHandler(Scene);
#pragma warning restore CS0618
#endif
        }

#if UNITY_6000_3_OR_NEWER
        static DragAndDropVisualMode Hierarchy(EntityId id, HierarchyDropFlags flags, Transform parent, bool perform)
#else
        static DragAndDropVisualMode Hierarchy(int id, HierarchyDropFlags flags, Transform parent, bool perform)
#endif
        {
            if (!parent)
            {
#if UNITY_6000_3_OR_NEWER
                var go = EditorUtility.EntityIdToObject(id) as GameObject;
#else
#pragma warning disable CS0618
                var go = EditorUtility.InstanceIDToObject(id) as GameObject;
#pragma warning restore CS0618
#endif
                if (go) parent = (flags & HierarchyDropFlags.DropUpon) != 0 ? go.transform : go.transform.parent;
            }
            return Handle(DragAndDrop.objectReferences, parent, parent ? parent.position : Vector3.zero, perform, true);
        }

        static DragAndDropVisualMode Scene(Object target, Vector3 point, Vector2 viewport, Transform parent, bool perform)
        {
            if (!Finite(point.x) || !Finite(point.y) || !Finite(point.z))
                point = SceneView.lastActiveSceneView ? SceneView.lastActiveSceneView.pivot : Vector3.zero;
            return Handle(DragAndDrop.objectReferences, parent, point, perform, true);
        }

        static bool Finite(float x) => !float.IsNaN(x) && !float.IsInfinity(x);

        internal static DragAndDropVisualMode Handle(Object[] dragged, Transform parent, Vector3 point,
            bool perform, bool fromUnityDrag)
        {
            if (dragged == null || dragged.Length == 0) return DragAndDropVisualMode.None;
            foreach (var obj in dragged)
                if (!(obj is GsplatStreamAsset asset) || !asset) return DragAndDropVisualMode.None;
            if (!perform) return DragAndDropVisualMode.Copy;
            if (fromUnityDrag) DragAndDrop.AcceptDrag();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(UndoName);
            var created = new Object[dragged.Length];
            for (int i = 0; i < dragged.Length; ++i)
            {
                var go = new GameObject(dragged[i].name);
                Undo.RegisterCreatedObjectUndo(go, UndoName);
                if (parent) Undo.SetTransformParent(go.transform, parent, UndoName);
                go.transform.position = point;
                var component = Undo.AddComponent<GsplatStreamRenderer>(go);
                var serialized = new SerializedObject(component);
                serialized.FindProperty("m_sourceKind").intValue = (int)StreamSourceKind.Asset;
                serialized.FindProperty("m_streamAsset").objectReferenceValue = dragged[i];
                serialized.ApplyModifiedProperties();
                created[i] = go;
            }
            Undo.CollapseUndoOperations(group);
            Selection.objects = created;
            return DragAndDropVisualMode.Copy;
        }
    }
}
