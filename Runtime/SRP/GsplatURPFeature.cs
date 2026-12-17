// Originated from the GaussianSplatHDRPPass in aras-p/UnityGaussianSplatting by Aras Pranckevičius
// https://github.com/aras-p/UnityGaussianSplatting/blob/main/package/Runtime/GaussianSplatHDRPPass.cs
// Copyright (c) 2023 Aras Pranckevičius
// Modified by Yize Wu
// Copyright (c) 2025 Yize Wu
// SPDX-License-Identifier: MIT

#if GSPLAT_ENABLE_URP

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_0_OR_NEWER
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Gsplat
{
    class GsplatURPFeature : ScriptableRendererFeature
    {
        class GsplatRenderPass : ScriptableRenderPass
        {
            // Unity 6000.0-6000.3 still expose Execute for URP compatibility mode.
            // Unity 6000.4 / URP 17.4 removed that override point and use only the
            // RecordRenderGraph path below.
            public CommandBuffer CommandBuffer;

#if UNITY_6000_0_OR_NEWER
            class PassData
            {
                public UniversalCameraData CameraData;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                using var builder = renderGraph.AddUnsafePass(GsplatSorter.k_passName, out PassData passData);
                passData.CameraData = frameData.Get<UniversalCameraData>();
                builder.AllowPassCulling(false);
                // DispatchSort records camera-local relighting globals. RenderGraph must know
                // that this pass mutates global shader state, otherwise it may reorder the pass
                // or let another camera's Scene/Game binding remain active for transparent draws.
                builder.AllowGlobalStateModification(true);
                builder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                {
                    var commandBuffer = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                    GsplatSorter.Instance.DispatchSort(commandBuffer, data.CameraData.camera);
                });
            }
#endif

#if !UNITY_6000_4_OR_NEWER
#pragma warning disable CS0672 // Compatibility-mode override is obsolete in RenderGraph mode.
            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                if (CommandBuffer == null)
                    return;
                GsplatSorter.Instance.DispatchSort(CommandBuffer, renderingData.cameraData.camera);
                context.ExecuteCommandBuffer(CommandBuffer);
            }
#pragma warning restore CS0672
#endif
        }

        class GsplatStreamRenderPass : ScriptableRenderPass
        {
#if UNITY_6000_0_OR_NEWER
            sealed class DrawEntry
            {
                public readonly GsplatStreamRendererImpl.Snapshot Snapshot;
                public readonly GraphicsBuffer Order;
                public readonly BufferHandle OrderHandle, CenterHandle;
                public readonly int GpuCache;
                public readonly Matrix4x4 LocalToWorld;
                public GsplatStreamGpuOrder.WriteTicket Ticket;
                public bool Prepared, CommandsRecorded, Drew;

                public GsplatStreamRendererImpl Owner => Snapshot.Owner;
                public bool IsGpu => GpuCache >= 0;

                public DrawEntry(GsplatStreamRendererImpl.Snapshot snapshot, RenderGraph graph, Camera camera)
                {
                    Snapshot = snapshot;
                    GpuCache = Owner.UsesGpuOrder ? Owner.GpuCacheIndex(camera) : -1;
                    Order = IsGpu ? Owner.GpuWorkspace.Output(GpuCache) : snapshot.OrderBuffer;
                    // Import once and use the same handles across compute and raster. Importing the
                    // same GraphicsBuffer separately would not express the UAV -> vertex read edge.
                    OrderHandle = graph.ImportBuffer(Order);
                    CenterHandle = graph.ImportBuffer(Owner.Centers);
                    // A moving CPU cut can reuse the same order across frames. Capture its placement
                    // now so a delayed graph never draws with a newer frame's matrix.
                    LocalToWorld = snapshot.LocalToWorld;
                }
            }

            sealed class Capture
            {
                readonly Camera m_camera;
                public readonly List<DrawEntry> Entries;
                public bool Armed { get; private set; }
                public bool CommandsRecorded, DrawPassCompleted, FenceRecorded;

                public Capture(Camera camera, List<DrawEntry> entries)
                {
                    m_camera = camera;
                    Entries = entries;
                }

                public void Arm(bool usesReadback)
                {
                    // A graph may retain passes created before a later builder failed. Their delegates
                    // must stay inert until every dependency and the retirement callback are registered.
                    if (usesReadback)
                        RenderPipelineManager.endContextRendering += EndContext;
                    else
                        RenderPipelineManager.endCameraRendering += EndCamera;
                    Armed = true;
                }

                void EndContext(ScriptableRenderContext context, List<Camera> cameras)
                {
                    if (!cameras.Contains(m_camera))
                        return;
                    RenderPipelineManager.endContextRendering -= EndContext;
                    Armed = false;
                    if (CommandsRecorded && !DrawPassCompleted)
                    {
                        MarkUnconfirmed("The camera context did not finish recording streamed splats.");
                        return;
                    }
                    foreach (var entry in Entries)
                        if (entry.CommandsRecorded)
                            entry.Snapshot.MarkContextSubmitted(entry.Drew);
                    Complete();
                }

                void EndCamera(ScriptableRenderContext context, Camera camera)
                {
                    if (m_camera != camera)
                        return;
                    RenderPipelineManager.endCameraRendering -= EndCamera;
                    Armed = false;
                    if (CommandsRecorded && !FenceRecorded)
                    {
                        MarkUnconfirmed("The camera context did not record its graphics retirement fence.");
                        return;
                    }
                    Complete();
                }

                void MarkUnconfirmed(string reason)
                {
                    // A failed later graph pass is not permission to reuse any slot or scratch
                    // referenced by work already recorded in this context.
                    foreach (var entry in Entries)
                    {
                        if (entry.CommandsRecorded)
                            entry.Owner.MarkRetirementFailure(reason);
                        else
                            GsplatStreamRendererImpl.ReleaseGraphReference(entry.Snapshot);
                    }
                    Debug.LogError($"[Gsplat Stream] {reason} Captured resources will not be reused.");
                }

                void Complete()
                {
                    foreach (var entry in Entries)
                    {
                        // Certify a cache and transfer the primary's new cut only after these graph
                        // callbacks actually recorded both work and draw in the submitted context.
                        try
                        {
                            if (entry.IsGpu && entry.Prepared && entry.Drew)
                                entry.Owner.ConfirmGpuDraw(entry.Snapshot, entry.GpuCache, entry.Ticket);
                        }
                        catch (System.Exception exception)
                        {
                            // Publication may notify the session. A failing listener does not invalidate
                            // the recorded fence or take ownership of this camera's other graph borrows.
                            Debug.LogException(exception);
                        }
                        finally
                        {
                            GsplatStreamRendererImpl.ReleaseGraphReference(entry.Snapshot);
                        }
                    }
                }
            }

            sealed class PassData
            {
                public Capture Capture;
                public Matrix4x4 CameraView;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                var snapshots = new List<GsplatStreamRendererImpl.Snapshot>();
                GsplatStreamRenderRegistry.Gather(cameraData.camera, snapshots);
                using var borrows = new GsplatStreamRendererImpl.GraphSetupBorrows(snapshots);
                if (borrows.Reserve() == 0)
                    return;

                var entries = new List<DrawEntry>(snapshots.Count);
                bool gpu = false;
                foreach (var snapshot in snapshots)
                {
                    var entry = new DrawEntry(snapshot, renderGraph, cameraData.camera);
                    entries.Add(entry);
                    gpu |= entry.IsGpu;
                }
                bool usesReadback = GsplatStreamRendererImpl.UsesReadbackRetirement;
                // Readback retirement follows the base camera's context; overlay IDs need not appear
                // in its endContextRendering list. Fence retirement is signaled per camera instead.
                var capture = new Capture(usesReadback && cameraData.baseCamera ? cameraData.baseCamera : cameraData.camera, entries);
                RecordPasses(renderGraph, resourceData, capture, gpu, usesReadback, cameraData);
                capture.Arm(usesReadback);
                borrows.TransferToGraph();
            }

            static void RecordPasses(RenderGraph renderGraph, UniversalResourceData resourceData, Capture capture,
                bool gpu, bool usesReadback, UniversalCameraData cameraData)
            {
                var entries = capture.Entries;
                if (gpu)
                {
                    // Do not enable asynchronous compute. The two C-sized order caches and radix
                    // scratch are reused by later cameras on this same graphics command queue.
                    using var sortBuilder = renderGraph.AddUnsafePass<PassData>("Order Streamed Splats", out var sortData);
                    sortData.Capture = capture;
                    sortData.CameraView = cameraData.GetViewMatrix();
                    sortBuilder.AllowPassCulling(false);
                    foreach (var entry in entries)
                    {
                        if (!entry.IsGpu)
                            continue;
                        var workspace = entry.Owner.GpuWorkspace;
                        var scratch = workspace.Scratch;
                        sortBuilder.UseBuffer(entry.CenterHandle, AccessFlags.Read);
                        sortBuilder.UseBuffer(entry.OrderHandle, AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(workspace.SpanBufferHandle), AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(workspace.KeysBuffer), AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(scratch.AltBuffer), AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(scratch.AltPayloadBuffer), AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(scratch.PassHistBuffer), AccessFlags.ReadWrite);
                        sortBuilder.UseBuffer(renderGraph.ImportBuffer(scratch.GlobalHistBuffer), AccessFlags.ReadWrite);
                    }
                    sortBuilder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                    {
                        if (!data.Capture.Armed)
                            return;
                        var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        foreach (var entry in data.Capture.Entries)
                        {
                            if (!entry.IsGpu)
                                continue;
                            entry.CommandsRecorded = data.Capture.CommandsRecorded = true;
                            var snapshot = entry.Snapshot;
                            entry.Ticket = entry.Owner.GpuWorkspace.Record(cmd, entry.Owner.Centers, snapshot.GpuSpans,
                                snapshot.Count, snapshot.GpuCut, data.CameraView * entry.LocalToWorld, entry.GpuCache);
                            entry.Prepared = true;
                        }
                    });
                }

                using (var builder = renderGraph.AddRasterRenderPass<PassData>(
                           "Draw Streamed Splats", out PassData passData))
                {
                    passData.Capture = capture;
                    builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.ReadWrite);
                    builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.Read);
                    foreach (var entry in entries)
                    {
                        var owner = entry.Owner;
                        builder.UseBuffer(entry.CenterHandle, AccessFlags.Read);
                        builder.UseBuffer(renderGraph.ImportBuffer(owner.Core), AccessFlags.Read);
                        builder.UseBuffer(entry.OrderHandle, AccessFlags.Read);
                        if (owner.Sh1 != null) builder.UseBuffer(renderGraph.ImportBuffer(owner.Sh1), AccessFlags.Read);
                        if (owner.Sh2 != null) builder.UseBuffer(renderGraph.ImportBuffer(owner.Sh2), AccessFlags.Read);
                        if (owner.Sh3 != null) builder.UseBuffer(renderGraph.ImportBuffer(owner.Sh3), AccessFlags.Read);
                    }
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (PassData data, RasterGraphContext context) =>
                    {
                        if (!data.Capture.Armed)
                            return;
                        foreach (var entry in data.Capture.Entries)
                        {
                            if (entry.IsGpu && !entry.Prepared)
                                continue; // Do not draw a buffer whose compute dependency failed.
                            entry.CommandsRecorded = data.Capture.CommandsRecorded = true;
                            GsplatStreamRendererImpl.RecordDraw(entry.Snapshot, context.cmd, entry.LocalToWorld, entry.Order);
                            entry.Drew = true;
                        }
                        data.Capture.DrawPassCompleted = true;
                    });
                }

                if (usesReadback)
                    return;

                using (var fenceBuilder = renderGraph.AddUnsafePass<PassData>(
                           "Fence Streamed Splats", out PassData fenceData))
                {
                    fenceData.Capture = capture;
                    fenceBuilder.UseTexture(resourceData.activeColorTexture, AccessFlags.Read);
                    fenceBuilder.AllowPassCulling(false);
                    fenceBuilder.SetRenderFunc(static (PassData data, UnsafeGraphContext context) =>
                    {
                        if (!data.Capture.Armed || !data.Capture.CommandsRecorded)
                            return;
                        CommandBuffer commandBuffer = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        // Only backends that can poll this documented fence type use this pass.
                        // All producers and readers are still recorded on the graphics queue.
                        var fence = commandBuffer.CreateGraphicsFence(GraphicsFenceType.AsyncQueueSynchronisation,
                            SynchronisationStageFlags.AllGPUOperations);
                        foreach (var entry in data.Capture.Entries)
                            if (entry.CommandsRecorded)
                                entry.Snapshot.SetSubmissionFence(fence, entry.Drew);
                        data.Capture.FenceRecorded = true;
                    });
                }
            }
#endif
        }

        GsplatRenderPass m_pass;
        GsplatStreamRenderPass m_streamPass;
        bool m_hasGsplats;
        bool m_hasStreams;

        public override void Create()
        {
            m_pass = new GsplatRenderPass { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents };
        }

        public override void OnCameraPreCull(ScriptableRenderer renderer, in CameraData cameraData)
        {
            m_hasGsplats = GsplatSorter.Instance.GatherGsplatsForCamera(cameraData.camera);
            m_hasStreams = GsplatStreamRenderRegistry.HasDrawables(cameraData.camera);
            m_pass.CommandBuffer ??= new CommandBuffer { name = "SortGsplats" };
            m_pass.CommandBuffer.Clear();
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            // CPU fallback sorting is consumed by GsplatPlayerLoopHook, but it still needs this
            // lightweight pass so each camera receives its own relighting texture binding.
            if (GsplatSettings.Instance.Valid && m_hasGsplats)
                renderer.EnqueuePass(m_pass);
            if (m_hasStreams && GsplatSettings.Instance.Valid)
            {
                m_streamPass ??= new GsplatStreamRenderPass { renderPassEvent = RenderPassEvent.BeforeRenderingTransparents };
                renderer.EnqueuePass(m_streamPass);
            }
        }

        protected override void Dispose(bool disposing)
        {
            m_pass.CommandBuffer?.Dispose();
            m_pass.CommandBuffer = null;
            m_pass = null;
            m_streamPass = null;
        }
    }
}

#endif
