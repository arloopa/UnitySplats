// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Gsplat.Editor;
using Gsplat.Streaming;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Gsplat.Tests
{
    [Category("LodSched_T8")]
    internal sealed class StreamSettingsCompatibilityTests
    {
        const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        const long MiB = 1024L * 1024;

        [Test]
        public void T8_Settings_MigrationResetAndIsolation()
        {
            int initial = GsplatSettings.DefaultStreamedLodTargetSplats;
            Assert.That(initial, Is.EqualTo(4_000_000));
            Assert.That(GsplatSettings.ReadStreamedTarget(null), Is.EqualTo(initial));
            Assert.That(GsplatSettingsProvider.CreateGsplatSettingsProvider().settingsPath, Is.EqualTo("Project/Gsplat"));

            var settings = ScriptableObject.CreateInstance<GsplatSettings>();
            var wrapper = ScriptableObject.CreateInstance<GsplatMaterial>();
            var validate = typeof(GsplatSettings).GetMethod("OnValidate", PrivateInstance);
            var cache = typeof(GsplatMaterial).GetField("m_material", PrivateInstance);
            var global = typeof(GsplatSorter).GetField("m_globalRenderer", PrivateInstance).GetValue(GsplatSorter.Instance);
            var dirty = global.GetType().GetField("m_globalBuffersDirty", PrivateInstance);
            bool oldDirty = (bool)dirty.GetValue(global);
            try
            {
                // Missing fields in old serializations keep their initialized default. An explicit
                // old zero and direct runtime invalid input also need a safe value without an asset write.
                JsonUtility.FromJsonOverwrite("{}", settings);
                Assert.That(GsplatSettings.ReadStreamedTarget(settings), Is.EqualTo(initial));
                settings.StreamedLodTargetSplats = 0;
                Assert.That(GsplatSettings.ReadStreamedTarget(settings), Is.EqualTo(initial));
                settings.StreamedLodTargetSplats = -1;
                validate.Invoke(settings, null);
                Assert.That(settings.StreamedLodTargetSplats, Is.EqualTo(initial));

                // A positive serialized project choice is not a legacy default, even if it
                // happens to equal the value used by the old prototype.
                JsonUtility.FromJsonOverwrite("{\"StreamedLodTargetSplats\":393216}", settings);
                validate.Invoke(settings, null);
                Assert.That(GsplatSettings.ReadStreamedTarget(settings), Is.EqualTo(393_216));
                settings.StreamedCpuBudgetMiB = 1;
                settings.StreamedGpuBudgetMiB = int.MaxValue;
                Assert.That(GsplatSettings.ReadStreamedBudgetBytes(settings), Is.EqualTo((MiB, int.MaxValue * MiB)));
                settings.StreamedCpuBudgetMiB = 0;
                settings.StreamedGpuBudgetMiB = -1;
                Assert.That(GsplatSettings.ReadStreamedBudgetBytes(settings), Is.EqualTo((352 * MiB, 256 * MiB)));
                validate.Invoke(settings, null);
                Assert.That(settings.StreamedCpuBudgetMiB, Is.EqualTo(352));
                Assert.That(settings.StreamedGpuBudgetMiB, Is.EqualTo(256));
                settings.StreamedCpuBudgetMiB = 400;
                settings.StreamedGpuBudgetMiB = 96;
                settings.Reset();
                Assert.That(settings.StreamedLodTargetSplats, Is.EqualTo(initial));
                Assert.That(GsplatSettings.ReadStreamedBudgetBytes(settings), Is.EqualTo((352 * MiB, 256 * MiB)));
                settings.Materials = new[] { wrapper };
                validate.Invoke(settings, null);
                Mesh mesh = settings.Mesh;
                var existingMaterials = new[] { new Material[1] };
                cache.SetValue(wrapper, existingMaterials);
                dirty.SetValue(global, false);
                settings.StreamedLodTargetSplats = 11;
                validate.Invoke(settings, null);
                Assert.That(GsplatSettings.ReadStreamedTarget(settings), Is.EqualTo(11));
                Assert.That(settings.Mesh, Is.SameAs(mesh));
                Assert.That(cache.GetValue(wrapper), Is.SameAs(existingMaterials));
                Assert.False((bool)dirty.GetValue(global), "A quality-only edit cannot invalidate ordinary global buffers.");

                // Settings Provider edits the cap fields through SerializedObject; their validation
                // must not rebuild ordinary renderer state, even if T did not change this time.
                using var serialized = new SerializedObject(settings);
                serialized.FindProperty(nameof(GsplatSettings.StreamedCpuBudgetMiB)).intValue = 444;
                serialized.FindProperty(nameof(GsplatSettings.StreamedGpuBudgetMiB)).intValue = 121;
                Assert.True(serialized.ApplyModifiedProperties());
                Assert.That(GsplatSettings.ReadStreamedBudgetBytes(settings), Is.EqualTo((444 * MiB, 121 * MiB)));
                Assert.That(settings.Mesh, Is.SameAs(mesh));
                Assert.That(cache.GetValue(wrapper), Is.SameAs(existingMaterials));
                Assert.False((bool)dirty.GetValue(global), "A cap-only edit cannot invalidate ordinary global buffers.");

                // An Undo/paste containing *both* kinds of edits must not bypass ordinary validation.
                settings.StreamedGpuBudgetMiB = 122;
                settings.SplatInstanceSize += 1;
                validate.Invoke(settings, null);
                Assert.That(settings.Mesh, Is.Not.SameAs(mesh));
                Assert.That(cache.GetValue(wrapper), Is.Null);
            }
            finally
            {
                dirty.SetValue(global, oldDirty);
                if (settings.Mesh) Object.DestroyImmediate(settings.Mesh);
                Object.DestroyImmediate(wrapper);
                Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void T8_Settings_BudgetDefaultsForAnImportedLegacyAsset()
        {
            Assert.That(GsplatSettings.ReadStreamedBudgetBytes(null), Is.EqualTo((352 * MiB, 256 * MiB)));
            string scriptGuid = AssetDatabase.AssetPathToGUID(GsplatUtils.k_PackagePath + "Runtime/GsplatSettings.cs");
            Assert.That(scriptGuid, Is.Not.Null.And.Not.Empty);
            string name = $"GsplatLegacyBudget_{Guid.NewGuid():N}.asset";
            string assetPath = "Assets/" + name;
            string absolute = Path.Combine(Application.dataPath, name);
            GsplatSettings legacy = null;
            var currentSettings = GsplatSettings.LoadExisting();
            try
            {
                // Import a genuine pre-budget serialization. The explicit target is not a
                // migration marker and first opening must use 352/256 without an asset rewrite.
                File.WriteAllText(absolute,
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                    "  m_ObjectHideFlags: 0\n  m_Enabled: 1\n  m_EditorHideFlags: 0\n" +
                    $"  m_Script: {{fileID: 11500000, guid: {scriptGuid}, type: 3}}\n" +
                    $"  m_Name: {Path.GetFileNameWithoutExtension(name)}\n  m_EditorClassIdentifier:\n" +
                    "  StreamedLodTargetSplats: 3100000\n  SplatInstanceSize: 128\n  m_version: 1.5.0\n");
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
                legacy = AssetDatabase.LoadAssetAtPath<GsplatSettings>(assetPath);
                Assert.That(legacy, Is.Not.Null);
                Assert.That(GsplatSettings.ReadStreamedTarget(legacy), Is.EqualTo(3_100_000));
                Assert.That(legacy.StreamedCpuBudgetMiB, Is.EqualTo(352));
                Assert.That(legacy.StreamedGpuBudgetMiB, Is.EqualTo(256));
                Assert.That(GsplatSettings.ReadStreamedBudgetBytes(legacy), Is.EqualTo((352 * MiB, 256 * MiB)));
            }
            finally
            {
                if (legacy && legacy.Mesh) Object.DestroyImmediate(legacy.Mesh);
                if (!AssetDatabase.DeleteAsset(assetPath))
                {
                    File.Delete(absolute);
                    File.Delete(absolute + ".meta");
                }
                if (currentSettings)
                {
                    GsplatSorter.Instance.InitSorter(currentSettings.ComputeShader);
                    GsplatSorter.Instance.InitGlobal(currentSettings.GlobalMaterial);
                }
            }
        }

        [Test]
        public void T8_Budget_IdleEditsKeepOneLimitPairAndSeparateAccounts()
        {
            // Unit-test the ledger transition without consuming real Editor GPU or changing project settings.
            // The static domains below must still construct separate accounts themselves.
            const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
            var previewAccount = typeof(GsplatStreamPreviewService).GetProperty("Budget", StaticPrivate);
            var playAccount = typeof(GsplatStreamRuntime).GetProperty("Budget", StaticPrivate);
            Assert.That(previewAccount, Is.Not.Null);
            Assert.That(playAccount, Is.Not.Null);
            // Exercise the lazy accessors: two uninitialized backing fields would both be null.
            var activePlayAccount = playAccount.GetValue(null);
            var activePreviewAccount = previewAccount.GetValue(null);
            Assert.That(activePlayAccount, Is.InstanceOf<StreamBudget>());
            Assert.That(activePreviewAccount, Is.InstanceOf<StreamBudget>());
            Assert.That(activePreviewAccount, Is.Not.SameAs(activePlayAccount));
            var play = new StreamBudget();
            var preview = new StreamBudget();
            Assert.That((play.Facts.CpuLimit, play.Facts.GpuLimit), Is.EqualTo((352 * MiB, 256 * MiB)));
            Assert.That((preview.Facts.CpuLimit, preview.Facts.GpuLimit), Is.EqualTo((352 * MiB, 256 * MiB)));

            Assert.True(play.TryReserve(220 * MiB, 200 * MiB, out var stillRetiring));
            var before = play.Facts;
            Assert.False(play.TryUpdateLimitsWhileIdle(120 * MiB, 55 * MiB));
            Assert.False(play.TryUpdateLimitsWhileIdle(500 * MiB, 400 * MiB));
            Assert.That(play.Facts.Epoch, Is.EqualTo(before.Epoch));
            Assert.That(play.GpuUsed, Is.EqualTo(200 * MiB));

            // Another domain can read the new project pair without changing the retiring pool.
            Assert.True(preview.TryUpdateLimitsWhileIdle(120 * MiB, 55 * MiB));
            Assert.That(preview.Facts.GpuLimit, Is.EqualTo(55 * MiB));
            Assert.That(play.Facts.GpuLimit, Is.EqualTo(256 * MiB));

            var owner = new object();
            Assert.False(preview.TryBeginCatalog(owner, 121 * MiB, out _));
            Assert.That(preview.CpuUsed, Is.Zero);
            Assert.False(preview.TryUpdateLimitsWhileIdle(500 * MiB, 400 * MiB),
                "A zero-charge queued opener still depends on the ledger epoch.");
            preview.EndCatalog(owner);

            stillRetiring.Dispose();
            long returnedEpoch = play.Epoch;
            Assert.True(play.TryUpdateLimitsWhileIdle(120 * MiB, 55 * MiB));
            Assert.That(play.Epoch, Is.EqualTo(returnedEpoch + 1));
            Assert.That((play.Facts.CpuLimit, play.Facts.GpuLimit), Is.EqualTo((preview.Facts.CpuLimit, preview.Facts.GpuLimit)));

            Assert.True(play.TryReserve(2 * MiB, 3 * MiB, out var reopened));
            stillRetiring.Dispose(); // An old handle is idempotent, even across idle reconfiguration.
            Assert.That((play.CpuUsed, play.GpuUsed), Is.EqualTo((2 * MiB, 3 * MiB)));
            Assert.That((preview.CpuUsed, preview.GpuUsed), Is.EqualTo((0L, 0L)));
            reopened.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void T8_Budget_RapidReopenReadsLimitsAfterThePriorClose(bool preview)
        {
            var settings = ScriptableObject.CreateInstance<GsplatSettings>();
            var singleton = typeof(GsplatSettings).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic);
            var previousSettings = singleton.GetValue(null);
            var currentSettings = GsplatSettings.LoadExisting();
            var retirement = new TaskCompletionSource<bool>();
            var spec = new StreamSourceSpec(StreamSourceKind.LocalPath, "unused.json", default,
                preview ? StreamSessionDomain.EditorPreview : StreamSessionDomain.Play);
            var replacement = new LocalStreamSession(null, spec, default, retirement.Task);
            var updateOpen = typeof(LocalStreamSession).GetMethod("UpdateOpen", PrivateInstance);
            var account = new StreamBudget();
            StreamBudget.Lease oldPool = null;
            try
            {
                singleton.SetValue(null, settings);
                Assert.True(account.TryReserve(100 * MiB, 100 * MiB, out oldPool));
                settings.StreamedCpuBudgetMiB = 1;
                settings.StreamedGpuBudgetMiB = 33;

                var fixedAccount = new StreamBudget(200 * MiB, 50 * MiB);
                fixedAccount.RefreshProjectLimitsWhileIdle();
                Assert.That((fixedAccount.Facts.CpuLimit, fixedAccount.Facts.GpuLimit), Is.EqualTo((200 * MiB, 50 * MiB)));

                // Test the actual shared preflight boundary, not a new renderer or an artificial
                // frame delay. A 1 MiB limit stops before catalog I/O or a Unity device check.
                Assert.DoesNotThrow(() => updateOpen.Invoke(replacement, new object[] { account }));
                Assert.That((account.Facts.CpuLimit, account.Facts.GpuLimit), Is.EqualTo((352 * MiB, 256 * MiB)));
                oldPool.Dispose();
                retirement.SetResult(true);
                var failure = Assert.Throws<TargetInvocationException>(() => updateOpen.Invoke(replacement, new object[] { account }));
                Assert.That(failure.InnerException, Is.TypeOf<InvalidOperationException>());
                StringAssert.Contains("HardCapacity: catalog needs 67108864 CPU bytes, available 1048576 CPU bytes.", failure.InnerException.Message);
                Assert.That((account.Facts.CpuLimit, account.Facts.GpuLimit), Is.EqualTo((MiB, 33 * MiB)));
                Assert.That((account.CpuUsed, account.GpuUsed), Is.EqualTo((0L, 0L)));
            }
            finally
            {
                oldPool?.Dispose();
                singleton.SetValue(null, previousSettings);
                _ = replacement.Close();
                replacement.TryFinishClose(false);
                if (settings.Mesh) Object.DestroyImmediate(settings.Mesh);
                Object.DestroyImmediate(settings);
                if (currentSettings)
                {
                    GsplatSorter.Instance.InitSorter(currentSettings.ComputeShader);
                    GsplatSorter.Instance.InitGlobal(currentSettings.GlobalMaterial);
                }
            }
        }

        [Test]
        public void T8_Compat_StableTiesAndStaticPath()
        {
            using var centers = new NativeArray<float3>(new[] { new float3(1, 0, -5) }, Allocator.Temp);
            using var order = new StreamCpuOrder(2);
            foreach (uint first in new uint[] { 4096, 8192 })
            {
                uint second = first == 4096 ? 8192u : 4096u;
                var slices = new[] { new StreamCpuOrder.Slice(centers, 0, 1, first), new StreamCpuOrder.Slice(centers, 0, 1, second) };
                int count = order.Sort(slices, Matrix4x4.identity, default);
                CollectionAssert.AreEqual(new[] { first, second }, order.Order(count).ToArray(),
                    "Equal depth follows logical source order, not pool allocation order.");
            }
            Assert.True(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.WebGPU, 8));
            Assert.False(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.WebGPU, 0));
            Assert.False(GsplatUtils.UsesOrderBuffer(GraphicsDeviceType.Vulkan, 8));
            Assert.That(typeof(GsplatRenderer).GetField(nameof(GsplatSettings.StreamedLodTargetSplats)), Is.Null,
                "Ordinary splats do not participate in a streamed session's quality budget.");
        }
    }
}
