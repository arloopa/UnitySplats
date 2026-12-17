// SPDX-License-Identifier: MIT

using System;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal sealed class GsplatStreamCleanupWindow : EditorWindow
    {
        GsplatStreamInventory.Owned[] m_rows = Array.Empty<GsplatStreamInventory.Owned>();
        Vector2 m_scroll;
        string m_result;

        [MenuItem("Tools/UnitySplats/Streamed SOG Cleanup")]
        static void ShowWindow()
        {
            var window = GetWindow<GsplatStreamCleanupWindow>("Streamed SOG Cleanup");
            window.Refresh();
        }

        void Refresh()
        {
            try { m_rows = GsplatStreamInventory.OwnedTrash(); m_result = null; }
            catch (Exception ex) { m_result = ex.Message; }
        }

        void OnGUI()
        {
            EditorGUILayout.HelpBox("Only verified generations may go to Trash. Interrupted writes can be isolated intact in Library.", MessageType.Info);
            if (GUILayout.Button("Refresh")) Refresh();
            if (m_result != null) EditorGUILayout.HelpBox(m_result, MessageType.Warning);
            using var scroll = new EditorGUILayout.ScrollViewScope(m_scroll);
            m_scroll = scroll.scrollPosition;
            foreach (var row in m_rows)
            {
                bool writing = row.Pending && row.Generation.CatalogSha == null;
                EditorGUILayout.LabelField(writing ? "Interrupted bake" : row.Missing ? "Missing retired generation" :
                    row.Pending ? "Abandonable pending" : row.Orphan ? "Orphaned" : "Retired", EditorStyles.boldLabel);
                EditorGUILayout.SelectableLabel(row.Directory, GUILayout.Height(EditorGUIUtility.singleLineHeight));
                if (!writing) EditorGUILayout.LabelField(EditorUtility.FormatBytes(row.Bytes));
                string action = writing ? "Isolate interrupted bake" : row.Missing ? "Forget missing retired reference" :
                    row.Pending ? "Abandon verified pending generation" : "Move verified generation to Trash";
                if (!GUILayout.Button(action)) continue;
                string detail = writing ? "Move any unverified staging folder intact to Library/UnitySplats/Recovered and clear this transaction. Deployed files will not change." :
                    row.Missing ? "Forget the retired reference only; no files will be removed." :
                    "Only the verified target will be moved to Trash or isolated holding.";
                if (!EditorUtility.DisplayDialog(action, row.Directory + "\n\n" + detail, "Confirm", "Cancel")) continue;
                try { GsplatStreamInventory.Trash(row); Refresh(); }
                catch (Exception ex) { m_result = ex.Message; }
                GUIUtility.ExitGUI();
            }
        }
    }
}
