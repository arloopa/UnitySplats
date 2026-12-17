// Copyright (c) 2026 ARLOOPA
// SPDX-License-Identifier: MIT

using System;
using Gsplat.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Tests
{
    public class GsplatEditorFeatureTests
    {
        [Test]
        public void RendererInspectorSupportsMultiObjectEditing()
        {
            Assert.IsTrue(Attribute.IsDefined(typeof(GsplatRendererEditor),
                typeof(CanEditMultipleObjects), true));
        }

        [Test]
        public void ScenePickerIntersectsTransformedAssetBounds()
        {
            var transform = Matrix4x4.TRS(
                new Vector3(3f, -2f, 7f),
                Quaternion.Euler(15f, 35f, -20f),
                new Vector3(2f, 0.5f, 3f));
            var bounds = new Bounds(new Vector3(0.25f, -0.5f, 0.75f),
                new Vector3(4f, 2f, 6f));
            Vector3 worldCenter = transform.MultiplyPoint3x4(bounds.center);
            Vector3 direction = (worldCenter - new Vector3(-12f, 8f, -20f)).normalized;
            var hitRay = new Ray(worldCenter - direction * 50f, direction);

            Assert.IsTrue(GsplatScenePicker.IntersectLocalBounds(
                hitRay, transform.inverse, bounds, out float distance));
            Assert.Greater(distance, 0f);

            var missRay = new Ray(hitRay.origin + Vector3.up * 100f, hitRay.direction);
            Assert.IsFalse(GsplatScenePicker.IntersectLocalBounds(
                missRay, transform.inverse, bounds, out _));
        }

        [Test]
        public void ScenePickerUsesVisibleFacesAndWorldDistanceInsideScaledBox()
        {
            var basis = Matrix4x4.Scale(new Vector3(-3f, 0.25f, 5f));
            var bounds = new Bounds(Vector3.zero, Vector3.one * 2f);
            Assert.That(GsplatScenePicker.IntersectLocalBounds(
                new Ray(Vector3.zero, Vector3.forward), basis.inverse, bounds, out float depth), Is.True);
            Assert.That(depth, Is.EqualTo(5f).Within(1e-5f),
                "The two-sided GPU cube exposes the exit surface when the camera starts inside.");
        }

        [Test]
        public void ScenePickerFallbackHonorsLayerVisibilityPickingAndFilter()
        {
            var cameraObject = new GameObject("Isolated fallback camera");
            var nearer = new GameObject("Near ordinary splat");
            var farther = new GameObject("Far ordinary splat");
            var asset = ScriptableObject.CreateInstance<GsplatAssetSpark>();
            var visibility = SceneVisibilityManager.instance;
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.cullingMask = 1 << 8;
                camera.farClipPlane = 40f;
                nearer.layer = farther.layer = 8;
                nearer.transform.position = Vector3.forward * 4f;
                farther.transform.position = Vector3.forward * 9f;
                asset.Bounds = new Bounds(Vector3.zero, 2f * Vector3.one);
                nearer.AddComponent<GsplatRenderer>().GsplatAsset = asset;
                farther.AddComponent<GsplatRenderer>().GsplatAsset = asset;
                var ray = new Ray(Vector3.forward * camera.nearClipPlane, Vector3.forward);
                var both = new[] { nearer, farther };
                GameObject Pick(int layers, GameObject[] ignore = null, GameObject[] filter = null) =>
                    GsplatScenePicker.FindClosestBounds(camera, ray, layers, ignore, filter ?? both);

                Assert.That(Pick(-1), Is.SameAs(nearer));
                Assert.That(Pick(-1, new[] { nearer }), Is.SameAs(farther));
                Assert.That(Pick(-1, filter: new[] { farther }), Is.SameAs(farther));
                Assert.That(Pick(1 << 7), Is.Null);
                camera.cullingMask = 0;
                Assert.That(Pick(-1), Is.Null);
                camera.cullingMask = 1 << 8;
                visibility.Hide(nearer, false);
                Assert.That(Pick(-1), Is.SameAs(farther));
                visibility.Show(nearer, false);
                visibility.DisablePicking(nearer, false);
                Assert.That(Pick(-1), Is.SameAs(farther));
                visibility.EnablePicking(nearer, false);
                camera.farClipPlane = 2f;
                Assert.That(Pick(-1), Is.Null);
            }
            finally
            {
                visibility.Show(nearer, false);
                visibility.EnablePicking(nearer, false);
                UnityEngine.Object.DestroyImmediate(nearer);
                UnityEngine.Object.DestroyImmediate(farther);
                UnityEngine.Object.DestroyImmediate(cameraObject);
                UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void ColliderEditorDoesNotCreateBoxesOrPassivelyReplaceAnAuthoredShape()
        {
            var owner = new GameObject("Bounds editor target");
            try
            {
                var bounds = new Bounds(new Vector3(3f, -2f, 7f), new Vector3(9f, 6f, 5f));
                Assert.That(GsplatBoxColliderEditor.TryGetTarget(owner.transform, bounds, out _), Is.False);
                Assert.That(owner.GetComponent<BoxCollider>(), Is.Null);

                var box = owner.AddComponent<BoxCollider>();
                // Exact geometry, not Vector3's approximate operator: small authored edits still count.
                var authoredCenter = new Vector3(1e-7f, 0f, 0f);
                box.center = authoredCenter;
                box.isTrigger = true;
                Assert.That(GsplatBoxColliderEditor.TryGetTarget(owner.transform, bounds, out var target), Is.True);
                Assert.That(GsplatBoxColliderEditor.FitDefaultOnce(target), Is.False);
                Assert.That(box.center.Equals(authoredCenter), Is.True);

                Undo.IncrementCurrentGroup();
                Assert.That(GsplatBoxColliderEditor.FitWithUndo(new[] { target }), Is.EqualTo(1));
                Assert.That(box.center, Is.EqualTo(bounds.center));
                Assert.That(box.size, Is.EqualTo(bounds.size));
                Assert.That(box.isTrigger, Is.True);
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.That(box.center.Equals(authoredCenter), Is.True);
                Assert.That(box.size, Is.EqualTo(Vector3.one));
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
        }

        [Test]
        public void ColliderEditorDefaultFitPreservesUndoAndDoesNotFollowSubsequentBounds()
        {
            var owner = new GameObject("Unmodified box");
            try
            {
                var box = owner.AddComponent<BoxCollider>();
                var first = new Bounds(Vector3.one * 2f, Vector3.one * 7f);
                var later = new Bounds(Vector3.one * 3f, Vector3.one * 9f);
                Assert.That(GsplatBoxColliderEditor.TryGetTarget(owner.transform, first, out var target), Is.True);
                Undo.IncrementCurrentGroup();
                Assert.That(GsplatBoxColliderEditor.FitDefaultOnce(target), Is.True);
                Assert.That(box.center, Is.EqualTo(first.center));
                Assert.That(box.size, Is.EqualTo(first.size));
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.That(box.center, Is.EqualTo(Vector3.zero));
                Assert.That(box.size, Is.EqualTo(Vector3.one));
                Assert.That(GsplatBoxColliderEditor.TryGetTarget(owner.transform, later, out var refreshed), Is.True);
                Assert.That(GsplatBoxColliderEditor.FitDefaultOnce(refreshed), Is.False,
                    "Automatic fitting must not undo the user's explicit Undo on the next Inspector redraw.");
                Assert.That(box.size, Is.EqualTo(Vector3.one));
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
        }


        [Test]
        public void NewSettingsEnableCrossRendererSorting()
        {
            var settings = ScriptableObject.CreateInstance<GsplatSettings>();
            try
            {
                Assert.IsTrue(settings.EnableGlobalSort);
                Assert.AreEqual(GsplatSettings.DefaultCpuNearExactDistance, settings.CpuNearExactDistance);
                Assert.AreEqual(40f, settings.CpuNearExactDistance);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

    }
}
