// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal static class GsplatBoxColliderEditor
    {
        internal readonly struct FitTarget
        {
            internal readonly BoxCollider Collider;
            internal readonly Bounds Bounds;

            internal FitTarget(BoxCollider collider, Bounds bounds) { Collider = collider; Bounds = bounds; }
        }

        // Keep a weak, Editor-only stamp so an Inspector repaint after Undo does not re-apply an
        // automatic fit. This must not burden the component's serialization or keep old scenes alive.
        static readonly ConditionalWeakTable<BoxCollider, object> s_observed = new();
        static readonly object s_seen = new();
        const string k_undoLabel = "Fit Box Colliders to Splat Bounds";

        internal static bool TryGetTarget(Component owner, in Bounds bounds, out FitTarget target)
        {
            target = default;
            if (!owner || !GsplatBoundsUtility.IsUsable(bounds) || !owner.TryGetComponent(out BoxCollider box))
                return false;
            target = new FitTarget(box, bounds);
            return true;
        }

        internal static void Draw(IReadOnlyList<FitTarget> targets)
        {
            if (targets.Count == 0)
                return;
            if (GUI.enabled && !EditorApplication.isPlayingOrWillChangePlaymode)
                foreach (var target in targets)
                    FitDefaultOnce(target);

            string label = targets.Count == 1 ? "Fit Box Collider to Splat Bounds" :
                $"Fit {targets.Count} Box Colliders to Splat Bounds";
            if (GUILayout.Button(new GUIContent(label,
                "Copies the full local dataset bounds to each existing BoxCollider. Undo restores authored shapes.")))
                FitWithUndo(targets);
        }

        internal static bool FitDefaultOnce(in FitTarget target)
        {
            var box = target.Collider;
            if (!box || s_observed.TryGetValue(box, out _))
                return false;
            // A later reset, source change or LOD cut must not turn an already-observed box back
            // into an implicit edit. An intentional fit remains available even for authored boxes.
            s_observed.Add(box, s_seen);
            return GsplatBoundsUtility.HasDefaultBox(box) && FitWithUndo(new[] { target }) != 0;
        }

        internal static int FitWithUndo(IReadOnlyList<FitTarget> targets)
        {
            List<BoxCollider> edits = null;
            foreach (var target in targets)
                if (NeedsFit(target))
                    (edits ??= new List<BoxCollider>()).Add(target.Collider);
            if (edits == null)
                return 0;

            Undo.RecordObjects(edits.ToArray(), k_undoLabel);
            int changed = 0;
            foreach (var target in targets)
            {
                var box = target.Collider;
                if (!box || !GsplatBoundsUtility.FitBoxCollider(box, target.Bounds))
                    continue;
                if (PrefabUtility.IsPartOfPrefabInstance(box))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(box);
                EditorUtility.SetDirty(box);
                ++changed;
            }
            return changed;
        }

        static bool NeedsFit(in FitTarget target) => target.Collider &&
            (!target.Collider.center.Equals(target.Bounds.center) || !target.Collider.size.Equals(target.Bounds.size));
    }
}
