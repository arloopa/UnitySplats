// SPDX-License-Identifier: MIT

namespace Gsplat.Streaming
{
    public sealed partial class GsplatStreamRenderer
    {
        /// <summary>Observes the current Play Mode session from the Unity thread without causing I/O or selection.</summary>
        /// <returns>
        /// An immutable snapshot of lifecycle, coarse coverage, the current target and the last committed LOD allocation.
        /// With no session the snapshot is closed and has no committed allocation. FirstDrawSubmitted does not imply
        /// a presented frame, and a selected cut can be committed without the requested target being settled.
        /// </returns>
        public GsplatStreamProgress GetProgress() => m_session?.ReadProgress() ?? default;
    }
}
