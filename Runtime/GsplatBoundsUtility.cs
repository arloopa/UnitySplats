// SPDX-License-Identifier: MIT

using UnityEngine;

namespace Gsplat
{
    internal static class GsplatBoundsUtility
    {
        internal static bool IsUsable(in Bounds bounds)
        {
            var extents = bounds.extents;
            // Degenerate extents are valid for planar captures. Reject overflow in the bounds
            // operations that the gizmo, collider and picker will perform on the result.
            return extents.x >= 0f && extents.y >= 0f && extents.z >= 0f && IsFinite(bounds.center) &&
                IsFinite(bounds.size) && IsFinite(bounds.min) && IsFinite(bounds.max);
        }

        internal static bool TryTransform(in Bounds local, Matrix4x4 localToWorld, out Bounds world)
        {
            world = default;
            if (!IsUsable(local))
                return false;

            Vector3 e = local.extents;
            // Transform the AABB with the absolute linear matrix. Unlike lossyScale this includes
            // rotations, negative scale and shear under a rotated, non-uniformly scaled parent.
            var candidate = new Bounds
            {
                center = localToWorld.MultiplyPoint3x4(local.center),
                extents = new Vector3(
                    Mathf.Abs(localToWorld.m00) * e.x + Mathf.Abs(localToWorld.m01) * e.y + Mathf.Abs(localToWorld.m02) * e.z,
                    Mathf.Abs(localToWorld.m10) * e.x + Mathf.Abs(localToWorld.m11) * e.y + Mathf.Abs(localToWorld.m12) * e.z,
                    Mathf.Abs(localToWorld.m20) * e.x + Mathf.Abs(localToWorld.m21) * e.y + Mathf.Abs(localToWorld.m22) * e.z)
            };
            if (!IsUsable(candidate))
                return false;

            world = candidate;
            return true;
        }

        internal static bool HasDefaultBox(BoxCollider box) =>
            box && box.center.Equals(Vector3.zero) && box.size.Equals(Vector3.one);

        internal static bool FitBoxCollider(BoxCollider box, in Bounds bounds)
        {
            // Preserve the ordinary renderer's comparisons, including Unity's Vector3 equality.
            // Callers own eligibility, undo and dirtying. Deliberate fitting never adds a collider.
            if (!box || box.center == bounds.center && box.size == bounds.size)
                return false;

            box.center = bounds.center;
            box.size = bounds.size;
            return true;
        }

        static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);
    }
}