// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Gsplat.Streaming.Tests
{
    internal sealed class StreamLayerGatherTests
    {
        [Test]
        public void AppearanceCanChangeWithoutReplacingSourceBuffers()
        {
            var go = new GameObject("Stream appearance");
            try
            {
                go.SetActive(false);
                var owner = go.AddComponent<GsplatStreamRenderer>();
                using var renderer = new GsplatStreamRendererImpl(4, 1, 1, false, Shader.Find("Gsplat/Standard"));
                var sh1 = renderer.Sh1;
                var properties = new MaterialPropertyBlock();
                void Check(int degree, float scale)
                {
                    renderer.SetAppearance(owner);
                    renderer.WriteAppearance(properties);
                    Assert.That(properties.GetInteger("_SHDegree"), Is.EqualTo(degree));
                    Assert.That(properties.GetFloat("_ScaleFactor"), Is.EqualTo(scale));
                    Assert.That(renderer.Sh1, Is.SameAs(sh1));
                }

                Assert.That(owner.SHDegree, Is.EqualTo(3));
                Check(1, 1f);
                owner.SHDegree = 0;
                owner.SplatDownscaleFactor = 0.25f;
                Check(0, 0.75f);
                owner.SHDegree = -1;
                owner.SplatDownscaleFactor = 2f;
                Check(0, 0f);
                owner.SHDegree = 3;
                owner.SplatDownscaleFactor = float.NaN;
                Check(1, 1f);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void PreviewRespectsSceneIsolationAndVisibilityButNotPickingLock()
        {
            var owner = new GameObject("Preview visibility probe");
            var view = new GameObject("Isolated Scene view");
            var visibility = SceneVisibilityManager.instance;
            try
            {
                var camera = view.AddComponent<Camera>();
                camera.enabled = false;
                camera.cameraType = CameraType.SceneView;
                camera.cullingMask = 1 << owner.layer;
                using var renderer = new GsplatStreamRendererImpl(1, 1, 0, false, Shader.Find("Gsplat/Standard"),
                    layerOwner: owner, domain: StreamSessionDomain.EditorPreview);
                Assert.That(renderer.AcceptsDomain(camera), Is.True);
                visibility.Hide(owner, false);
                Assert.That(renderer.AcceptsDomain(camera), Is.False);
                visibility.Show(owner, false);
                visibility.DisablePicking(owner, false);
                Assert.That(renderer.AcceptsDomain(camera), Is.True);

                // Keep the layer selected but isolate the camera from the owner's scene.
                camera.overrideSceneCullingMask = EditorSceneManager.CalculateAvailableSceneCullingMask();
                Assert.That(renderer.AcceptsDomain(camera), Is.False);
            }
            finally
            {
                visibility.Show(owner, false);
                visibility.EnablePicking(owner, false);
                Object.DestroyImmediate(view);
                Object.DestroyImmediate(owner);
            }
        }

        [Test]
        public void GatherChecksLiveLayerWithoutRevokingAnOldGraphBorrow()
        {
            const int previousLayer = 28;
            const int liveLayer = 29;
            var owner = new GameObject("Stream layer owner") { layer = previousLayer };
            var oldCameraObject = new GameObject("Previous-layer-only camera");
            var bothCameraObject = new GameObject("Both-layer camera");
            try
            {
                var oldCamera = oldCameraObject.AddComponent<Camera>();
                oldCamera.enabled = false;
                oldCamera.cullingMask = 1 << previousLayer;
                var bothCamera = bothCameraObject.AddComponent<Camera>();
                bothCamera.enabled = false;
                bothCamera.cullingMask = (1 << previousLayer) | (1 << liveLayer);

                var shader = Shader.Find("Gsplat/Standard");
                Assert.That(shader != null && shader.isSupported, Is.True);
                using var renderer = new GsplatStreamRendererImpl(1, 1, 0, false, shader, layerOwner: owner);
                using var centers = new NativeArray<float3>(new[] { new float3(0, 0, 2) }, Allocator.Temp);
                using var core = new NativeArray<uint3>(1, Allocator.Temp);
                Assert.That(renderer.TryAcquireSlot(out int slot), Is.True);
                Assert.That(renderer.TryUploadPage(slot, centers, core, default, default, default, 1), Is.True);
                using var order = new NativeArray<uint>(new[] { (uint)slot }, Allocator.Temp);
                Assert.That(renderer.TryPublish(order, new Bounds(Vector3.zero, Vector3.one),
                    Matrix4x4.identity, 1 << previousLayer), Is.True);

                var snapshot = renderer.CurrentSnapshot;
                Assert.That(GsplatStreamRendererImpl.TryReserveGraphReference(snapshot), Is.True);
                try
                {
                    var snapshots = new List<GsplatStreamRendererImpl.Snapshot>();
                    GsplatStreamRenderRegistry.Gather(oldCamera, snapshots);
                    Assert.That(snapshots.Contains(snapshot), Is.True);

                    // Relighting is allowed to capture this same layer, but not the splats themselves.
                    var relighting = oldCameraObject.AddComponent<GsplatRelighting>();
                    relighting.ProxyLayers = 1 << previousLayer;
                    relighting.Refresh();
                    var proxy = (Camera)typeof(GsplatRelighting).GetField("m_proxyCamera",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .GetValue(relighting);
                    Assert.That(GsplatRelighting.IsProxyCamera(proxy), Is.True);
                    Assert.That(proxy.cullingMask & (1 << previousLayer), Is.Not.Zero);
                    Assert.That(GsplatStreamRenderRegistry.HasDrawables(proxy), Is.False);
                    GsplatStreamRenderRegistry.Gather(proxy, snapshots);
                    Assert.That(snapshots, Is.Empty);

                    // Keep the original snapshot/version and its outstanding borrow. A layer change alone
                    // must stop new captures by the previous-layer camera before another order is publishable.
                    owner.layer = liveLayer;
                    GsplatStreamRenderRegistry.Gather(oldCamera, snapshots);
                    Assert.That(snapshots.Contains(snapshot), Is.False);
                    Assert.That(snapshot.PendingGraphReferences, Is.EqualTo(1));

                    GsplatStreamRenderRegistry.Gather(bothCamera, snapshots);
                    Assert.That(snapshots.Contains(snapshot), Is.True, "A camera still eligible for the live object may keep old coverage.");
                    Assert.That(renderer.CurrentSnapshot, Is.SameAs(snapshot));

                    owner.layer = previousLayer;
                    GsplatStreamRenderRegistry.Gather(oldCamera, snapshots);
                    Assert.That(snapshots.Contains(snapshot), Is.True, "Returning to the layer must not require a new order.");
                }
                finally
                {
                    GsplatStreamRendererImpl.ReleaseGraphReference(snapshot);
                }
            }
            finally
            {
                Object.DestroyImmediate(bothCameraObject);
                Object.DestroyImmediate(oldCameraObject);
                Object.DestroyImmediate(owner);
            }
        }
    }
}
