// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal enum StreamPublishStep { Preparing, Fingerprinting, Baking, Verifying, Committing, Reimporting }

    // Owned by the publication rather than the Inspector: reimport can destroy the Inspector
    // while the transaction still holds the reload lock and needs a final UI update.
    internal sealed class StreamPublishProgress
    {
        readonly CancellationTokenSource m_cancel = new();
        readonly object m_snapshot = new();
        readonly int m_editorThread = Environment.CurrentManagedThreadId;
        readonly bool m_interactive = !Application.isBatchMode;
        StreamPublishStep m_step;
        int m_completed, m_total;
        bool m_committing;
        double m_nextPaint;

        readonly bool m_removing;
        private StreamPublishProgress(bool removing) => m_removing = removing;
        internal CancellationToken Token => m_cancel.Token;

        internal static async Task RunAsync(Func<StreamPublishProgress, Task> publish, bool removing = false)
        {
            if (EditorApplication.isCompiling || EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer)
                throw new InvalidOperationException("Wait for compilation, Play Mode or the Player build to finish before publishing.");

            var progress = new StreamPublishProgress(removing);
            bool locked = false;
            bool interactive = progress.m_interactive;
            try
            {
                // A progress dialog cannot prevent an external script edit from starting a compilation.
                // Defer assembly reload until the writer is finished; never block EditorApplication.update
                // since both the preview shutdown and the publisher await the editor synchronization context.
                EditorApplication.LockReloadAssemblies();
                locked = true;
                if (interactive)
                {
                    EditorApplication.update += progress.Tick;
                    progress.Paint();
                }
                progress.Token.ThrowIfCancellationRequested();
                await publish(progress);
            }
            finally
            {
                try
                {
                    if (interactive && locked)
                    {
                        EditorApplication.update -= progress.Tick;
                        EditorUtility.ClearProgressBar();
                    }
                }
                finally
                {
                    progress.m_cancel.Dispose();
                    if (locked) EditorApplication.UnlockReloadAssemblies();
                }
            }
        }

        // The baker reports from a worker. Publish a consistent snapshot without touching any editor API.
        internal void Report(StreamPublishStep step, int completed = 0, int total = 0)
        {
            lock (m_snapshot) { m_step = step; m_completed = completed; m_total = total; }
            // Reimport is synchronous: paint it before entering AssetDatabase. Worker reports
            // never use Unity APIs, even if a future verifier reports this milestone off-thread.
            if (step == StreamPublishStep.Reimporting && m_interactive && Environment.CurrentManagedThreadId == m_editorThread) Paint();
        }

        // Called on the editor thread before the move/activation. A late cancel cannot roll back a
        // generation another importer may already see, so the committing UI has no Cancel button.
        internal void BeginCommit()
        {
            Token.ThrowIfCancellationRequested();
            m_committing = true;
            Report(StreamPublishStep.Committing);
            if (m_interactive) Paint();
        }

        internal void RequestCancel()
        {
            if (!m_committing && !m_cancel.IsCancellationRequested) m_cancel.Cancel();
        }

        void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < m_nextPaint) return;
            m_nextPaint = now + 0.1;
            Paint();
        }

        void Paint()
        {
            StreamPublishStep step;
            int completed, total;
            lock (m_snapshot) { step = m_step; completed = m_completed; total = m_total; }
            float fraction = total > 0 ? Mathf.Clamp01((float)completed / total) : 0;
            string info = step switch
            {
                StreamPublishStep.Preparing => m_removing ? "Waiting for preview to release the dataset" :
                    "Preparing the source and waiting for preview to release it",
                StreamPublishStep.Fingerprinting => "Checking source files",
                StreamPublishStep.Baking => total > 0 ? $"Baking pages: {completed:N0} / {total:N0}" : "Baking pages",
                StreamPublishStep.Verifying => m_removing ? "Verifying ownership and baked output" : "Verifying the baked data and source",
                StreamPublishStep.Committing => m_removing ? "Moving verified output to Trash" : "Installing the verified publication",
                _ => "Reimporting the descriptor"
            };
            // Only the baking phase has a real page denominator. The rest are milestones, not a time estimate.
            float value = step switch
            {
                StreamPublishStep.Preparing => 0, StreamPublishStep.Fingerprinting => 0.05f,
                StreamPublishStep.Baking => 0.1f + 0.65f * fraction, StreamPublishStep.Verifying => 0.75f,
                StreamPublishStep.Committing => 0.9f, _ => 0.97f
            };
            string title = m_removing ? "UnitySplats: Unpublish" : "UnitySplats: Bake & Publish";
            if (m_cancel.IsCancellationRequested)
                EditorUtility.DisplayProgressBar(title, "Cancelling; waiting for the writer to finish", value);
            else if (m_committing)
                EditorUtility.DisplayProgressBar(title, info, value);
            else if (EditorUtility.DisplayCancelableProgressBar(title, info, value))
                RequestCancel();
        }
    }
}
