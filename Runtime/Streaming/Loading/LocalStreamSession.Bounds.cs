// SPDX-License-Identifier: MIT

using UnityEngine;

namespace Gsplat.Streaming
{
    internal sealed partial class LocalStreamSession
    {
        internal bool TryGetCatalogLocalBounds(out Bounds bounds)
        {
            bounds = default;
            // The adapter has already validated the catalog by the time this result is accepted.
            // It can be used while a pool is parked, and is independent of all current LOD members.
            // A close starts retiring the old resources immediately; it ends this authority too.
            if (m_closing || m_resourcesReleased || m_cancel.IsCancellationRequested || !m_owner ||
                !m_owner.isActiveAndEnabled || m_source?.Catalog?.Root is not { } root ||
                !GsplatBoundsUtility.IsUsable(root.Bounds))
                return false;

            bounds = root.Bounds;
            return true;
        }
    }
}