// Copyright (c) 2026.
// LOD selection algorithm derived from PlayCanvas Engine v2.24.3.
// Source: https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-budget-balancer.js
// and https://github.com/playcanvas/engine/blob/v2.24.3/src/scene/gsplat-unified/gsplat-octree-instance.js
// Changes: complete-cut TARGET, normalized StreamCatalog input, Unity view structs, and an
// orthographic projected-size strategy. See the MIT license notice below.
//
// PlayCanvas Engine is Copyright (c) 2011-2025 PlayCanvas Ltd. and contributors.
// MIT License
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software
// and associated documentation files (the "Software"), to deal in the Software without
// restriction, including without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING
// BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM,
// DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Gsplat.Streaming
{
    internal enum LodProjection
    {
        Perspective,
        Orthographic
    }

    /// <summary>One camera view used to protect a stream's desired LOD cut.</summary>
    /// <remarks>Camera position/forward use the same catalog-local frame as node bounds.</remarks>
    internal readonly struct LodView
    {
        internal readonly Vector3 CameraPosition;
        internal readonly Vector3 CameraForward;
        internal readonly LodProjection Projection;
        internal readonly float FieldOfViewDegrees;
        internal readonly float Aspect;
        internal readonly bool HorizontalFieldOfView;
        internal readonly float OrthographicSize;
        internal readonly Vector3? ViewVertical;
        internal readonly float UniformScale;
        internal readonly bool IsPrimary;

        internal LodView(Vector3 cameraPosition, Vector3 cameraForward, LodProjection projection,
            float fieldOfViewDegrees, float aspect, bool horizontalFieldOfView,
            float orthographicSize, float uniformScale, bool isPrimary, Vector3? viewVertical = null)
        {
            CameraPosition = cameraPosition;
            CameraForward = cameraForward;
            Projection = projection;
            FieldOfViewDegrees = fieldOfViewDegrees;
            Aspect = aspect;
            HorizontalFieldOfView = horizontalFieldOfView;
            OrthographicSize = orthographicSize;
            ViewVertical = viewVertical;
            UniformScale = uniformScale;
            IsPrimary = isPrimary;
        }
    }

    /// <summary>Shared PlayCanvas projection metrics and deterministic switch ordering for a normalized LOD tree.</summary>
    internal static partial class PlayCanvasLodSelector
    {
        // Matches PlayCanvas' reference 45-degree field of view.
        const double ReferenceTanHalfFov = 0.4142135623730950488;
        const double MinimumDistanceSquared = 1e-12;
        const double DefaultBaseDistance = 5.0;
        const double DefaultDistanceMultiplier = 3.0;
        const double BehindViewPenalty = 1.5;

        internal static IReadOnlyList<int> Coarsest(StreamCatalog catalog) =>
            catalog.Root.Level < 0 ? catalog.Root.Children : new[] { catalog.Root.Index };

        static long CheckedChildDelta(StreamCatalog catalog, StreamNode node)
        {
            long children = 0;
            foreach (int childIndex in node.Children)
            {
                if ((uint)childIndex >= (uint)catalog.Nodes.Count)
                    throw new ArgumentException("Catalog contains an invalid child index.", nameof(catalog));
                children = checked(children + catalog.Nodes[childIndex].PointCount);
            }
            return children - node.PointCount;
        }

        /// <summary>Returns the PlayCanvas facing penalty on linear AABB distance.</summary>
        /// <param name="delta">Vector from the camera to the closest point of the bounds.</param>
        /// <param name="distanceSquared">Squared length of that same vector, before any log floor.</param>
        /// <param name="cameraForward">Forward in the same local frame; need not be normalized.</param>
        /// <returns>One when facing is inapplicable, including inside the AABB; otherwise the behind-view multiplier.</returns>
        internal static double BehindViewDistanceFactor(Vector3 delta, double distanceSquared, Vector3 cameraForward)
        {
            // A vector this short has no useful direction. Keep the neutral factor here so
            // readers can preserve exact zero, and only TARGET needs its separate logarithm floor.
            if (distanceSquared > 1e-4 && cameraForward.sqrMagnitude > 1e-12f)
            {
                double facing = Vector3.Dot(cameraForward.normalized, delta) / Math.Sqrt(distanceSquared);
                if (facing < 0.0)
                    return 1.0 + (-facing) * (BehindViewPenalty - 1.0);
            }
            return 1.0;
        }

        static NodeMetric Measure(StreamNode node, IReadOnlyList<LodView> views)
        {
            double bestLogDistance = double.PositiveInfinity;
            double primaryLogDistance = double.PositiveInfinity;
            for (int i = 0; i < views.Count; i++)
            {
                LodView view = views[i];
                Vector3 extents = node.Bounds.extents;
                Vector3 closest = node.Bounds.ClosestPoint(view.CameraPosition);
                Vector3 delta = closest - view.CameraPosition;
                double distanceSquared = delta.sqrMagnitude;
                double penalty = BehindViewDistanceFactor(delta, distanceSquared, view.CameraForward);

                double effectiveDistance;
                if (view.Projection == LodProjection.Orthographic)
                {
                    // Orthographic LOD is based on projected AABB size, not camera-to-object
                    // distance, which does not change apparent size in an orthographic projection.
                    // The local-to-view vertical row preserves camera roll and nonuniform object
                    // scale. A reconstructed up vector is only the reference-view fallback.
                    double projectedHeight = view.ViewVertical is { } vertical
                        ? AabbHeightAlong(extents, vertical)
                        : ProjectedAabbHeight(extents, view.CameraForward) * view.UniformScale;
                    effectiveDistance = 2.0 * view.OrthographicSize / Math.Max(projectedHeight, 1e-6);
                }
                else
                {
                    double fovScale = PerspectiveScale(view);
                    effectiveDistance = Math.Sqrt(Math.Max(distanceSquared, MinimumDistanceSquared)) * penalty
                        * fovScale * Math.Max(view.UniformScale, 1e-6f);
                }

                double logDistance = Math.Log(Math.Max(effectiveDistance / DefaultBaseDistance, 1e-12));
                bestLogDistance = Math.Min(bestLogDistance, logDistance);
                if (view.IsPrimary)
                    primaryLogDistance = Math.Min(primaryLogDistance, logDistance);
            }

            // Any view may require detail; the primary view wins exact switch-point ties.
            double log = double.IsPositiveInfinity(bestLogDistance) ? 0.0 : bestLogDistance;
            bool isPrimary = primaryLogDistance <= bestLogDistance;
            return new NodeMetric(log, isPrimary);
        }

        static double ProjectedAabbHeight(Vector3 extents, Vector3 forward)
        {
            Vector3 f = forward.sqrMagnitude > 1e-12f ? forward.normalized : Vector3.forward;
            Vector3 up = Vector3.up - Vector3.Dot(Vector3.up, f) * f;
            if (up.sqrMagnitude < 1e-12f)
                up = Vector3.right - Vector3.Dot(Vector3.right, f) * f;
            up.Normalize();
            return AabbHeightAlong(extents, up);
        }

        // The row is not necessarily unit length: the model transform supplies world scale.
        static double AabbHeightAlong(Vector3 extents, Vector3 row) =>
            2.0 * (Math.Abs(row.x) * (double)extents.x + Math.Abs(row.y) * (double)extents.y
                + Math.Abs(row.z) * (double)extents.z);

        static double PerspectiveScale(LodView view)
        {
            double aspect = view.Aspect;
            double tanHalfVertical = Math.Tan(view.FieldOfViewDegrees * Math.PI / 360.0);
            if (view.HorizontalFieldOfView)
                tanHalfVertical /= aspect;
            double tanHalfHorizontal = tanHalfVertical * aspect;
            return Math.Min(tanHalfVertical, tanHalfHorizontal) / ReferenceTanHalfFov;
        }

        static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        static void ValidateView(LodView view)
        {
            if (view.Projection != LodProjection.Perspective && view.Projection != LodProjection.Orthographic)
                throw new ArgumentOutOfRangeException(nameof(view), "Unknown LOD projection.");
            if (!IsFinite(view.CameraPosition.x) || !IsFinite(view.CameraPosition.y)
                || !IsFinite(view.CameraPosition.z) || !IsFinite(view.CameraForward.x)
                || !IsFinite(view.CameraForward.y) || !IsFinite(view.CameraForward.z))
                throw new ArgumentOutOfRangeException(nameof(view), "Camera vectors must be finite.");
            if (view.UniformScale <= 0f || !IsFinite(view.UniformScale))
                throw new ArgumentOutOfRangeException(nameof(view), "View scale must be finite and positive.");
            if (view.Projection == LodProjection.Perspective
                && (!IsFinite(view.FieldOfViewDegrees) || view.FieldOfViewDegrees <= 0f
                    || view.FieldOfViewDegrees >= 180f || !IsFinite(view.Aspect) || view.Aspect <= 0f))
                throw new ArgumentOutOfRangeException(nameof(view), "Perspective FOV and aspect must be finite and positive.");
            if (view.Projection == LodProjection.Orthographic
                && (!IsFinite(view.OrthographicSize) || view.OrthographicSize <= 0f
                    || view.ViewVertical is { } row && (!IsFinite(row.x) || !IsFinite(row.y) || !IsFinite(row.z))))
                throw new ArgumentOutOfRangeException(nameof(view), "Orthographic size must be finite and positive.");
        }

        readonly struct NodeMetric
        {
            internal readonly double LogDistance;
            internal readonly bool IsPrimary;

            internal NodeMetric(double logDistance, bool isPrimary)
            {
                LogDistance = logDistance;
                IsPrimary = isPrimary;
            }
        }

        internal readonly struct SwitchEvent
        {
            internal readonly double SwitchPoint;
            internal readonly int NodeIndex;
            internal readonly bool IsPrimary;

            internal SwitchEvent(double switchPoint, int nodeIndex, bool isPrimary)
            {
                SwitchPoint = switchPoint;
                NodeIndex = nodeIndex;
                IsPrimary = isPrimary;
            }
        }

        internal sealed class SwitchHeap
        {
            readonly List<SwitchEvent> items = new List<SwitchEvent>();

            internal int Count => items.Count;
            internal void Clear() => items.Clear();

            internal SwitchEvent Peek() => items[0];

            internal void Push(SwitchEvent value)
            {
                int index = items.Count;
                items.Add(value);
                while (index > 0)
                {
                    int parent = (index - 1) / 2;
                    if (Compare(items[parent], value) <= 0) break;
                    items[index] = items[parent];
                    index = parent;
                }
                items[index] = value;
            }

            internal void Pop()
            {
                int last = items.Count - 1;
                SwitchEvent tail = items[last];
                items.RemoveAt(last);
                if (last == 0) return;

                int index = 0;
                while (true)
                {
                    int child = index * 2 + 1;
                    if (child >= last) break;
                    if (child + 1 < last && Compare(items[child + 1], items[child]) < 0)
                        child++;
                    if (Compare(items[child], tail) >= 0) break;
                    items[index] = items[child];
                    index = child;
                }
                items[index] = tail;
            }

            static int Compare(SwitchEvent left, SwitchEvent right)
            {
                int byPoint = left.SwitchPoint.CompareTo(right.SwitchPoint);
                if (byPoint != 0) return byPoint;
                int byPrimary = right.IsPrimary.CompareTo(left.IsPrimary);
                return byPrimary != 0 ? byPrimary : left.NodeIndex.CompareTo(right.NodeIndex);
            }
        }
    }
}
