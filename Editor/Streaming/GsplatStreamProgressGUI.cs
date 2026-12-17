// SPDX-License-Identifier: MIT

using Gsplat.Streaming;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal static class GsplatStreamProgressGUI
    {
        static readonly GUIContent FirstDraw = new("First draw submitted",
            "The session recorded an actual draw submission. This does not confirm the monitor/browser presented a frame.");
        static readonly GUIContent Coarse = new("Whole-scene coarse coverage",
            "Required leaves represented by the committed cut. Some leaves can use a finer level; this is not all finest LODs.");
        static readonly GUIContent Yes = new("Yes");
        static readonly GUIContent No = new("No");
        static readonly GUIContent CoarseValue = new();
        static readonly GUIContent Allocation = new("Committed LOD allocation",
            "Valid points and required leaves in the last committed cut. Excludes pending targets, padded slots and camera clipping.");

        static bool s_memory, s_limits;
        static System.WeakReference<LocalStreamSession> s_checked;
        static string s_result;

        internal static void DrawLimits(int cpu)
        {
            const long unit = StreamBudget.MiB;
            long bytes = System.Math.Max(0, cpu) * unit;
            s_limits = EditorGUILayout.Foldout(s_limits, "Shared memory estimates", true);
            if (!s_limits) return;
            EditorGUILayout.HelpBox($"CPU includes suspended inputs. Planned space for Raw " +
                $"{StreamBudget.InputHeadroom(bytes, true) / unit} MiB or Baked " +
                $"{StreamBudget.InputHeadroom(bytes, false) / unit} MiB. Spare CPU can fund up to " +
                $"{StreamBudget.BurstLimit / unit} MiB total. Baked blocks share an 8 MiB cap. " +
                "Required coverage takes priority. Low CPU can repeat reads and decoding. Low GPU can limit " +
                "quality below the target. Changes apply on reopening an idle domain.", MessageType.Info);
            DrawDomain("Play", GsplatStreamRuntime.BudgetFacts);
            DrawDomain("Preview", GsplatStreamPreviewService.PreviewBudgetFacts);
        }

        static void DrawDomain(string mode, BudgetFacts b)
        {
            if (b.CpuUsed == 0 && b.GpuUsed == 0) return;
            EditorGUILayout.LabelField(mode + " shared CPU", BudgetText(b.CpuUsed, b.CpuLimit));
            EditorGUILayout.LabelField(mode + " shared GPU", BudgetText(b.GpuUsed, b.GpuLimit));
        }

        internal static void DrawPlay(GsplatStreamRenderer owner)
        {
            Draw(owner.GetProgress(), "Play Mode");
            DrawMemory(owner.StreamSession);
        }

        static void DrawMemory(LocalStreamSession session)
        {
            if (session == null) return;
            var m = session.Memory;
            s_memory = EditorGUILayout.Foldout(s_memory, $"Memory · {m.Hits} resumes / {m.Losses} pressure events", true);
            if (!s_memory) return;
            const double unit = StreamBudget.MiB;
            DrawDomain("Domain", m.Domain);
            EditorGUILayout.LabelField("Shared inputs", BudgetText(m.Shared, m.Limit));
            EditorGUILayout.LabelField("Required CPU / free", $"{m.Required / unit:F2} / {(m.Domain.CpuLimit - m.Domain.CpuUsed) / unit:F2} MiB");
            if (m.Pool == 0) return;
            EditorGUILayout.LabelField(m.Source.ToString(), m.Backend.ToString());
            EditorGUILayout.LabelField("Target / sort points", $"{m.Target} / {m.C}");
            EditorGUILayout.LabelField("Terminal / physical pages", $"{m.K} / {m.S}");
            EditorGUILayout.LabelField("Catalog / wave", $"{m.Catalog / unit:F2} / {m.Wave / unit:F2} MiB");
            EditorGUILayout.LabelField("Centers / sort CPU", $"{m.Centers / unit:F2} / {m.Sort / unit:F2} MiB");
            EditorGUILayout.LabelField("Session inputs / peak", $"{m.Bytes / unit:F2} / {m.Peak / unit:F2} MiB");
            EditorGUILayout.LabelField("Session GPU", $"{m.Gpu / unit:F2} MiB");
            if (m.Reason != null) EditorGUILayout.HelpBox(m.Reason, MessageType.Info);
            if (GUILayout.Button("Check current configuration"))
            {
                s_checked = new(session);
                s_result = session.CheckMemory();
            }
            if (s_checked != null && s_checked.TryGetTarget(out var prior) && prior == session) EditorGUILayout.HelpBox(s_result, MessageType.Info);
        }

        internal static void DrawPreview(GsplatStreamRenderer owner)
        {
            if (!GsplatStreamPreviewService.TryGetProgress(owner, out var progress, out bool published))
            {
                EditorGUILayout.HelpBox(GsplatStreamPreviewService.Status(owner), MessageType.Info);
                if (GsplatStreamPreviewService.HasRetiringProgress(owner))
                    EditorGUILayout.LabelField("Resources", "Waiting for preview retirement");
                return;
            }

            Draw(progress, published ? "Published Scene View preview" : "Raw Scene View preview");
            DrawMemory(GsplatStreamPreviewService.SessionFor(owner));
        }

        static string BudgetText(long used, long limit)
        {
            const double bytesPerMiB = 1024 * 1024;
            return $"{used / bytesPerMiB:0.##} / {limit / bytesPerMiB:0.##} MiB";
        }

        static void Draw(in GsplatStreamProgress progress, string mode)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(mode, EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Session", ObjectNames.NicifyVariableName(progress.Lifecycle.ToString()));
            if (progress.SessionGeneration == 0)
                return;

            EditorGUILayout.LabelField("Catalog and pool", progress.CatalogReady ? "Ready" : "Not ready");
            EditorGUILayout.LabelField(FirstDraw, progress.FirstDrawSubmitted ? Yes : No);
            string covered = progress.RequiredLeaves > 0
                ? $"{progress.CoveredLeaves:N0} / {progress.RequiredLeaves:N0} leaves"
                : "Not available";
            CoarseValue.text = progress.WholeCoarseReady ? $"Complete ({covered})" : covered;
            EditorGUILayout.LabelField(Coarse, CoarseValue);
            EditorGUILayout.LabelField("Current TARGET", DescribeTarget(progress.TargetState));
            if (progress.RequestedTargetSplats > 0 && progress.TargetState != GsplatStreamTargetState.Inactive)
                EditorGUILayout.LabelField("Requested points", progress.RequestedTargetSplats.ToString("N0"));
            if (progress.RetiringResources)
                EditorGUILayout.LabelField("Resources", "Waiting for workers or GPU retirement");

            if (progress.CommittedLods.Count > 0)
            {
                EditorGUILayout.LabelField(Allocation, EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Committed total", $"{progress.CommittedPoints:N0} points");
                for (int i = 0; i < progress.CommittedLods.Count; ++i)
                {
                    var level = progress.CommittedLods[i];
                    EditorGUILayout.LabelField($"LOD {level.Level}",
                        $"{level.Points:N0} points · {level.CoveredLeaves:N0} leaves · {level.Members:N0} members");
                }
                if (!progress.HasApplicableView)
                    EditorGUILayout.LabelField("Last committed cut; no applicable view.");
            }

            if (!string.IsNullOrEmpty(progress.Diagnostic))
            {
                var severity = progress.Lifecycle == GsplatStreamStatus.OpenFailed ||
                    progress.TargetState == GsplatStreamTargetState.SourceFailed ? MessageType.Error : MessageType.Info;
                EditorGUILayout.HelpBox(progress.Diagnostic, severity);
            }

            if (!string.IsNullOrEmpty(progress.TargetLimit) && progress.TargetLimit != progress.Diagnostic)
                EditorGUILayout.LabelField("Selection limit", progress.TargetLimit);
        }

        static string DescribeTarget(GsplatStreamTargetState state) => state switch
        {
            GsplatStreamTargetState.Inactive => "Inactive",
            GsplatStreamTargetState.WaitingForCatalog => "Waiting for catalog and pool",
            GsplatStreamTargetState.WaitingForSharedCapacity => "Waiting for shared capacity",
            GsplatStreamTargetState.WaitingForView => "Waiting for applicable view",
            GsplatStreamTargetState.BuildingCoarse => "Building coarse coverage",
            GsplatStreamTargetState.Selecting => "Selecting for latest view or target",
            GsplatStreamTargetState.Applying => "Waiting for selected cut or first draw",
            GsplatStreamTargetState.CapacityLimited => "Limited by capacity",
            GsplatStreamTargetState.HandoffBlocked => "Waiting for safe handoff",
            GsplatStreamTargetState.SourceFailed => "Source failed",
            GsplatStreamTargetState.Settled => "Settled for current view",
            _ => state.ToString()
        };
    }
}
