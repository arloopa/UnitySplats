// SPDX-License-Identifier: MIT

using UnityEngine;

namespace Gsplat.Streaming
{
    public sealed partial class GsplatStreamRenderer
    {
#if UNITY_EDITOR
        internal delegate bool EditorBoundsQuery(GsplatStreamRenderer owner, out Bounds bounds);
        internal static EditorBoundsQuery EditorPreviewBoundsResolver;
#endif

        /// <summary>Reads this source's full catalog bounds in renderer-local Unity coordinates on the Unity thread.</summary>
        /// <param name="bounds">The source bounds when available, otherwise the default value.</param>
        /// <returns>
        /// True for the current verified catalog, or for a valid assigned Stream Asset's imported bounds when no Play
        /// session has taken over. In Edit Mode a verified live raw preview can also supply bounds. This query does not
        /// open a source or depend on the currently committed LOD. A Play session never borrows an unrelated inspector
        /// asset's bounds while its own source is opening, failing, closing or closed.
        /// </returns>
        public bool TryGetLocalBounds(out Bounds bounds)
        {
            bounds = default;
            if (!this)
                return false;

            if (Application.isPlaying && m_session != null)
                return m_session.TryGetCatalogLocalBounds(out bounds);

            if (m_sourceKind == StreamSourceKind.Asset)
                return m_streamAsset && m_streamAsset.TryGetLocalBounds(out bounds);

#if UNITY_EDITOR
            if (!Application.isPlaying && m_sourceKind != StreamSourceKind.Unassigned &&
                EditorPreviewBoundsResolver != null)
                return EditorPreviewBoundsResolver(this, out bounds);
#endif
            return false;
        }

        /// <summary>Reads a world-space AABB of the full source, using the current hierarchy transform on the Unity thread.</summary>
        /// <param name="bounds">The transformed AABB when available and finite, otherwise the default value.</param>
        /// <returns>True if local bounds are available and the transformed AABB is valid; never opens a source.</returns>
        public bool TryGetWorldBounds(out Bounds bounds)
        {
            bounds = default;
            return TryGetLocalBounds(out var local) && GsplatBoundsUtility.TryTransform(local, transform.localToWorldMatrix, out bounds);
        }

        /// <summary>Explicitly fits an existing BoxCollider on this GameObject to the full source's local bounds.</summary>
        /// <returns>True if a collider was changed; false if the bounds or collider are unavailable, or the collider already fits.</returns>
        public bool FitBoxColliderToStreamBounds() =>
            this && TryGetComponent(out BoxCollider box) && TryGetLocalBounds(out var bounds) &&
                GsplatBoundsUtility.FitBoxCollider(box, bounds);

#if UNITY_EDITOR
        void OnDrawGizmos()
        {
            if (!isActiveAndEnabled)
                return;

            // The settings accessor here must not create a settings asset just because a Scene View repainted.
            var settings = GsplatSettings.LoadExisting();
            if (!settings || !settings.DisplayBoundingBoxes || !TryGetLocalBounds(out var bounds))
                return;

            Matrix4x4 previousMatrix = Gizmos.matrix;
            Color previousColor = Gizmos.color;
            try
            {
                Gizmos.matrix = transform.localToWorldMatrix;
                Gizmos.color = Color.green;
                Gizmos.DrawWireCube(bounds.center, bounds.size);
            }
            finally
            {
                Gizmos.matrix = previousMatrix;
                Gizmos.color = previousColor;
            }
        }
#endif
    }
}