// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Gsplat.Streaming;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Gsplat.Editor
{
    /// <summary>
    /// Makes ordinary and streamed splat bounds selectable through Unity's Scene-view picker.
    /// Unity still owns clicks, selection modifiers, handles, Prefab roots and overlap cycling.
    /// </summary>
    [InitializeOnLoad]
    static class GsplatScenePicker
    {
        const float k_selectionBoundsPadding = 0.02f;
        const float k_minSelectionBoundsPadding = 1e-4f;
        static readonly int k_selectionId = Shader.PropertyToID("_SelectionId");
        static Mesh s_boundsMesh;
        static Material s_pickingMaterial;

        readonly struct Candidate
        {
            internal readonly GameObject Object;
            internal readonly Bounds Bounds;
            internal readonly Matrix4x4 LocalToWorld;
            internal Candidate(GameObject gameObject, Bounds bounds, Matrix4x4 localToWorld)
            { Object = gameObject; Bounds = bounds; LocalToWorld = localToWorld; }
        }

        static GsplatScenePicker()
        {
            // Submit the same local-space proxy to Unity's depth-tested picking target as ordinary
            // geometry. A direct Scene GUI click could bypass foreground occluders and tool handles.
            HandleUtility.UnregisterRenderPickingCallback(RenderPickingBounds);
            HandleUtility.RegisterRenderPickingCallback(RenderPickingBounds);
            HandleUtility.pickGameObjectCustomPasses -= PickGameObject;
            HandleUtility.pickGameObjectCustomPasses += PickGameObject;
        }

        static RenderPickingResult RenderPickingBounds(in RenderPickingArgs args)
        {
            Camera camera = Camera.current;
            if (!camera && SceneView.currentDrawingSceneView)
                camera = SceneView.currentDrawingSceneView.camera;
            if (!camera || GsplatRiggingWindow.IsSceneRiggingActive)
                return RenderPickingResult.NoOperation;

            EnsurePickingResources();
            if (!s_boundsMesh || !s_pickingMaterial)
                return RenderPickingResult.NoOperation;

            List<GameObject> pickedObjects = null;
            foreach (var candidate in Candidates(camera, camera.cullingMask))
            {
                // The GPU pass is not a Renderer, so Unity cannot automatically apply
                // its include/exclude set or derive an object ID for this proxy.
                if (!args.NeedToRenderForPicking(candidate.Object))
                    continue;

                int pickingIndex = args.pickingIndex + (pickedObjects?.Count ?? 0);
                s_pickingMaterial.SetVector(k_selectionId, HandleUtility.EncodeSelectionId(pickingIndex));
                if (!s_pickingMaterial.SetPass(0))
                    continue;

                Matrix4x4 boundsTransform = candidate.LocalToWorld *
                                            Matrix4x4.TRS(candidate.Bounds.center, Quaternion.identity, candidate.Bounds.size);
                Graphics.DrawMeshNow(s_boundsMesh, boundsTransform);
                (pickedObjects ??= new List<GameObject>()).Add(candidate.Object);
            }

            if (pickedObjects == null)
                return RenderPickingResult.NoOperation;

            return new RenderPickingResult(pickedObjects.Count, localPickingIndex =>
                localPickingIndex >= 0 && localPickingIndex < pickedObjects.Count
                    ? pickedObjects[localPickingIndex]
                    : null);
        }

        static GameObject PickGameObject(Camera camera, int layers, Vector2 screenPixel,
            GameObject[] ignore, GameObject[] filter, out int materialIndex)
        {
            materialIndex = -1;
            if (!camera || GsplatRiggingWindow.IsSceneRiggingActive)
                return null;

            // HandleUtility calls this only after its native depth pick missed. It has already
            // converted the GUI point to bottom-left pixels; a second GUI conversion flips the ray.
            Ray ray = camera.ScreenPointToRay(screenPixel);
            return FindClosestBounds(camera, ray, layers, ignore, filter);
        }

        internal static GameObject FindClosestBounds(Camera camera, Ray ray, int layers, GameObject[] ignore, GameObject[] filter)
        {
            if (!camera)
                return null;
            GameObject closest = null;
            float closestDistance = float.PositiveInfinity;
            foreach (var candidate in Candidates(camera, layers & camera.cullingMask))
            {
                if ((ignore != null && Array.IndexOf(ignore, candidate.Object) >= 0) ||
                    (filter != null && Array.IndexOf(filter, candidate.Object) < 0))
                    continue;

                if (!IntersectLocalBounds(ray, candidate.LocalToWorld.inverse, candidate.Bounds, out float distance) ||
                    distance >= closestDistance)
                    continue;

                // An infinite CPU ray must not select a volume beyond the GPU picking camera.
                float depth = camera.WorldToViewportPoint(ray.GetPoint(distance)).z;
                if (!float.IsFinite(depth) || depth < camera.nearClipPlane || depth > camera.farClipPlane)
                    continue;

                closest = candidate.Object;
                closestDistance = distance;
            }
            return closest;
        }

        static IEnumerable<Candidate> Candidates(Camera camera, int layers)
        {
            foreach (var renderer in GsplatUtils.FindActiveObjects<GsplatRenderer>())
                if (renderer && renderer.isActiveAndEnabled && renderer.GsplatAsset &&
                    CanPickInCamera(renderer.gameObject, camera, layers) &&
                    TryMakeCandidate(renderer.gameObject, renderer.GsplatAsset.Bounds, out var candidate))
                    yield return candidate;

            foreach (var renderer in GsplatUtils.FindActiveObjects<GsplatStreamRenderer>())
                if (renderer && renderer.isActiveAndEnabled && CanPickInCamera(renderer.gameObject, camera, layers) &&
                    GsplatStreamPreviewService.TryGetPickingBounds(renderer, camera, out var bounds) &&
                    TryMakeCandidate(renderer.gameObject, bounds, out var candidate))
                    yield return candidate;
        }

        static bool CanPickInCamera(GameObject target, Camera camera, int layers)
        {
            if (!target.activeInHierarchy || (layers & (1 << target.layer)) == 0 ||
                !StageUtility.IsGameObjectRenderedByCamera(target, camera))
                return false;
            var visibility = SceneVisibilityManager.instance;
            return visibility == null ||
                   (!visibility.IsHidden(target, false) && !visibility.IsPickingDisabled(target, false));
        }

        static bool TryMakeCandidate(GameObject target, Bounds bounds, out Candidate candidate)
        {
            candidate = default;
            if (!GsplatBoundsUtility.IsUsable(bounds))
                return false;

            // Coverage bounds describe centers; only picking (not collider fitting) adds this
            // shell so flat captures and footprints on the boundary can still be clicked.
            float largestDimension = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z);
            bounds.Expand(Mathf.Max(largestDimension * k_selectionBoundsPadding, k_minSelectionBoundsPadding));
            Matrix4x4 matrix = target.transform.localToWorldMatrix;
            float determinant = matrix.determinant;
            if (!IsFinite(bounds.min) || !IsFinite(bounds.max) || !float.IsFinite(determinant) || determinant == 0f)
                return false;
            candidate = new Candidate(target, bounds, matrix);
            return true;
        }

        static bool IsFinite(Vector3 value) =>
            float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

        internal static bool IntersectLocalBounds(Ray worldRay, Matrix4x4 worldToLocal,
            Bounds localBounds, out float distance)
        {
            Vector3 origin = worldToLocal.MultiplyPoint3x4(worldRay.origin);
            Vector3 direction = worldToLocal.MultiplyVector(worldRay.direction);
            Vector3 min = localBounds.min;
            Vector3 max = localBounds.max;
            float near = float.NegativeInfinity;
            float far = float.PositiveInfinity;
            distance = 0f;

            // Don't normalize after inverse scale: the parameter must compare as world distance
            // across objects, including rotated, negatively scaled and parent-scaled splats.
            if (!IsFinite(origin) || !IsFinite(direction) || !IsFinite(min) || !IsFinite(max) ||
                !IntersectAxis(origin.x, direction.x, min.x, max.x, ref near, ref far) ||
                !IntersectAxis(origin.y, direction.y, min.y, max.y, ref near, ref far) ||
                !IntersectAxis(origin.z, direction.z, min.z, max.z, ref near, ref far))
                return false;

            // The shader is two sided. A near-plane ray starting inside hits the exit face,
            // not depth zero; this also gives overlapping enclosing boxes a stable closest hit.
            distance = near >= 0f ? near : far;
            return float.IsFinite(distance) && distance >= 0f;
        }

        static bool IntersectAxis(float origin, float direction, float min, float max, ref float near, ref float far)
        {
            if (direction == 0f)
                return origin >= min && origin <= max;

            float first = (min - origin) / direction;
            float second = (max - origin) / direction;
            if (first > second)
                (first, second) = (second, first);
            near = Mathf.Max(near, first);
            far = Mathf.Min(far, second);
            return near <= far;
        }


        static void EnsurePickingResources()
        {
            if (!s_pickingMaterial)
            {
                Shader shader = Shader.Find("Hidden/Gsplat/EditorBoundsPicking");
                if (shader)
                {
                    s_pickingMaterial = new Material(shader)
                    {
                        name = "Gsplat Editor Bounds Picking",
                        hideFlags = HideFlags.HideAndDontSave
                    };
                }
            }

            if (s_boundsMesh)
                return;

            s_boundsMesh = new Mesh
            {
                name = "Gsplat Editor Bounds Picking Cube",
                hideFlags = HideFlags.HideAndDontSave,
                vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, -0.5f),
                    new Vector3( 0.5f, -0.5f, -0.5f),
                    new Vector3( 0.5f,  0.5f, -0.5f),
                    new Vector3(-0.5f,  0.5f, -0.5f),
                    new Vector3(-0.5f, -0.5f,  0.5f),
                    new Vector3( 0.5f, -0.5f,  0.5f),
                    new Vector3( 0.5f,  0.5f,  0.5f),
                    new Vector3(-0.5f,  0.5f,  0.5f)
                },
                triangles = new[]
                {
                    0, 2, 1, 0, 3, 2,
                    1, 2, 6, 1, 6, 5,
                    5, 6, 7, 5, 7, 4,
                    4, 7, 3, 4, 3, 0,
                    3, 7, 6, 3, 6, 2,
                    4, 0, 1, 4, 1, 5
                }
            };
            s_boundsMesh.RecalculateBounds();
            s_boundsMesh.UploadMeshData(true);
        }
    }
}
