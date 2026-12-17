// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Gsplat.Streaming;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine.SceneManagement;

namespace Gsplat.Editor
{
    internal sealed class GsplatStreamBuildChecks : IPreprocessBuildWithReport, IProcessSceneWithReport, IPostprocessBuildWithReport
    {
        // Unity dispatches the interfaces separately. Tie receipts to the actual report, not
        // the callback object or project: failed builds need not receive postprocessing.
        static BuildReport s_build;
        static GsplatStreamInventory.BuildVerification s_verified;

        /// <summary>Run before copy/pack so invalid managed inventory can never enter a Player output.</summary>
        public int callbackOrder => -100;

        /// <summary>Validates the actual generated inventory, including unreferenced still-owned generations.</summary>
        /// <param name="report">The current player build report.</param>
        /// <exception cref="BuildFailedException">A publication or its source cannot be verified.</exception>
        public void OnPreprocessBuild(BuildReport report)
        {
            s_build = null;
            s_verified = null;
            var verified = new GsplatStreamInventory.BuildVerification();
            try { GsplatStreamInventory.ValidateBuild(verified); }
            catch (Exception ex) { throw new BuildFailedException("UnitySplats publication namespace: " + ex.Message); }
            if (report != null)
            {
                s_verified = verified;
                s_build = report;
            }
        }

        /// <inheritdoc/>
        public void OnPostprocessBuild(BuildReport report)
        {
            if (report != s_build) return;
            s_build = null;
            s_verified = null;
        }

        /// <summary>Validates every referenced Asset in each scene actually selected by the build caller.</summary>
        /// <param name="scene">Processed scene, including inactive objects and instances.</param>
        /// <param name="report">Null for non-build scene processing.</param>
        /// <exception cref="BuildFailedException">The Asset cannot be shipped as a verified generation.</exception>
        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report != null) ValidateScene(scene, report == s_build ? s_verified : null);
        }

        internal static void ValidateScene(Scene scene, GsplatStreamInventory.BuildVerification verification = null)
        {
            // Standalone scene checks have no trusted preflight; verify on first use.
            verification ??= new GsplatStreamInventory.BuildVerification();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var source in root.GetComponentsInChildren<GsplatStreamRenderer>(true))
                {
                    if (source.SourceKind != StreamSourceKind.Asset) continue;
                    var asset = source.StreamAsset;
                    if (!asset)
                        throw new BuildFailedException($"{SceneContext(scene, source)}: Missing Stream Asset reference. Restore the original .sogstream and .meta, assign a descriptor, or choose an explicit raw source.");

                    string origin = GsplatStreamInventory.DescribeBuildSource(asset.DatasetId, asset.CatalogRelativePath);
                    if (!asset.HasPublishedPin)
                    {
                        string reason = string.IsNullOrEmpty(asset.ImportError) ? "" : $" Import error: {asset.ImportError}";
                        throw new BuildFailedException($"{SceneContext(scene, source)}: UnpublishedAsset. {origin}.{reason} Enable Embed in StreamingAssets and Bake & Publish, or choose an explicit raw source.");
                    }

                    try { GsplatStreamInventory.CheckOwner(asset.DatasetId, asset, verification); }
                    catch (Exception ex)
                    {
                        throw new BuildFailedException($"{SceneContext(scene, source)}: {origin}. {ex.Message}");
                    }
                }
        }

        static string SceneContext(Scene scene, GsplatStreamRenderer component)
        {
            // Object names alone are ambiguous for nested prefab instances in the same scene.
            var path = new Stack<string>();
            for (var transform = component.transform; transform != null; transform = transform.parent)
                path.Push(transform.name);
            return $"UnitySplats scene '{scene.path}', object '{string.Join("/", path)}' (Gaussian Splat Stream Renderer)";
        }
    }
}
