// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Gsplat.Streaming
{
    internal static class GsplatStreamRuntime
    {
        static StreamBudget s_budget;
        static List<LocalStreamSession> s_sessions;
        static int s_next;

        // A returned retirement fence, not a removed logical page, returns global bytes.
        static StreamBudget Budget => s_budget ??= new StreamBudget();
        internal static BudgetFacts BudgetFacts => Budget.Facts;

        internal static void Register(LocalStreamSession session)
        {
            s_sessions ??= new List<LocalStreamSession>();
            if (s_sessions.Count == 0)
            {
                // Preview can install Editor resolvers without opening a Play session. In that
                // case it must not create a Play ledger or subscribe Play retirement callbacks.
                GsplatPlayerLoopHook.StreamUpdate = Tick;
                Application.quitting += Shutdown;
#if UNITY_EDITOR
                EditorApplication.update += UpdateOutsidePlayMode;
                AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
#endif
            }
            s_sessions.Add(session);
        }

        static void DetachWhenIdle()
        {
            if (s_sessions.Count != 0)
                return;

            // Keep pumping until cancelled IO and GPU retirement actually return the last lease.
            // Removing an enabled component is not itself proof that those users are gone.
            GsplatPlayerLoopHook.StreamUpdate = null;
            Application.quitting -= Shutdown;
#if UNITY_EDITOR
            EditorApplication.update -= UpdateOutsidePlayMode;
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
#endif
        }

        internal static void Tick()
        {
            // Completing Open/Close can invoke main-thread continuations inline on Web. A newly
            // registered session belongs to the next rotation, not to the array being iterated.
            int count = s_sessions.Count;
            if (count == 0) return;

            int start = s_next % count;
            for (int i = 0; i < count; ++i)
                s_sessions[(start + i) % count].Tick(Budget);
            s_sessions.RemoveAll(static session => session.Closed);
            s_next = s_sessions.Count == 0 ? 0 : (start + 1) % s_sessions.Count;
            DetachWhenIdle();
        }

#if UNITY_EDITOR
        internal static System.Func<System.Threading.Tasks.Task> DescribePreviewBarrier;
        internal static System.Func<StreamPublishedPin, StreamBudget, System.Threading.CancellationToken,
            System.Threading.Tasks.Task<System.IDisposable>> VerifyEditorPublication;
        internal static System.Threading.Tasks.Task EditorPreviewBarrier() =>
            DescribePreviewBarrier?.Invoke() ?? System.Threading.Tasks.Task.CompletedTask;

        static void UpdateOutsidePlayMode()
        {
            if (!Application.isPlaying)
                Tick();
        }

        static void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingPlayMode)
                for (int i = s_sessions.Count - 1; i >= 0; --i)
                    _ = s_sessions[i].Close();
        }
#endif

        static void Shutdown()
        {
            for (int i = s_sessions.Count - 1; i >= 0; --i)
                _ = s_sessions[i].Close();
            for (int i = s_sessions.Count - 1; i >= 0; --i)
            {
                if (s_sessions[i].TryFinishClose(true))
                    s_sessions.RemoveAt(i);
                else
                    Debug.LogWarning("[Gsplat Stream] A GPU consumer did not retire before shutdown. Its slots were not reused.");
            }
            s_next = 0;
            DetachWhenIdle();
        }
    }
}
