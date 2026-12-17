// Copyright (c) 2025 Yize Wu
// SPDX-License-Identifier: MIT

using System;
using System.IO;
#if UNITY_EDITOR
using UnityEditor;
#endif
using UnityEngine;

namespace Gsplat
{
    public class GsplatSettings : ScriptableObject
    {
        const string k_gsplatSettingsResourcesPath = "GsplatSettings";

        const string k_gsplatSettingsPath =
            "Assets/Gsplat/Settings/Resources/" + k_gsplatSettingsResourcesPath + ".asset";

        static GsplatSettings s_instance;

        public static GsplatSettings Instance
        {
            get
            {
                if (s_instance)
                    return s_instance;

                var settings = LoadExisting();
#if UNITY_EDITOR
                if (!settings)
                {
                    var assetPath = Path.GetDirectoryName(k_gsplatSettingsPath);
                    if (!Directory.Exists(assetPath))
                        Directory.CreateDirectory(assetPath);

                    settings = CreateInstance<GsplatSettings>();
                    settings.Reset();
                    AssetDatabase.CreateAsset(settings, k_gsplatSettingsPath);
                    AssetDatabase.SaveAssets();
                }
                else
                {
                    Version previousVersion = settings.Version;
                    bool changed = false;
                    if (previousVersion < new Version("1.2.0"))
                    {
                        settings.Materials = DefaultMaterials;
                        settings.GlobalMaterial = DefaultGlobalMaterial;
                        settings.m_prevComputeShader = null;
                        changed = true;
                    }
                    else if (previousVersion < new Version("1.4.0"))
                    {
                        settings.GlobalMaterial = DefaultGlobalMaterial;
                        changed = true;
                    }

                    if (previousVersion < new Version("1.5.0"))
                    {
                        // Cross-renderer sorting used to be an obscure opt-in project setting.
                        // Enable it once on upgrade; subsequent user changes are preserved.
                        settings.EnableGlobalSort = true;
                        changed = true;
                    }

                    // Missing fields use initializers. Repair explicitly invalid values without
                    // rerunning ordinary material upgrades or creating a Player resource.
                    if (settings.RestoreInvalidStreamedValues())
                    {
                        EditorUtility.SetDirty(settings);
                        if (!changed) AssetDatabase.SaveAssets();
                    }

                    if (changed)
                    {
                        Debug.Log($"Updated GsplatSettings from version {previousVersion}.");
                        settings.Version = GsplatUtils.k_SettingsVersion;
                        settings.OnValidate();
                        EditorUtility.SetDirty(settings);
                        AssetDatabase.SaveAssets();
                    }
                }
#endif

                s_instance = settings;
                return s_instance;
            }
        }

        internal static GsplatSettings LoadExisting() => s_instance ? s_instance : Resources.Load<GsplatSettings>(k_gsplatSettingsResourcesPath);

        public ComputeShader ComputeShader;
        public GsplatGlobalMaterial GlobalMaterial;

        [Tooltip(
            "When enabled, 2+ active Gaussian splat renderers are merged into a single globally depth-sorted draw call.")]
        public bool EnableGlobalSort = true;

        [Tooltip("Allow optional native background CPU radix sorting for ordinary splats and streamed SOG on supported Unity 6000+ WebGPU players. " +
                 "This does not enable build threading. Without native workers, CPU sorting stays on the main thread. " +
                 "Streamed SOG prefers available GPU radix and selects its backend at the next open.")]
        public bool EnableNativeWebSort = false;

        [Tooltip("CPU fallback only: reduce CPU view-Z sorting work with spatial culling and a near-exact/far-bucket order. " +
                 "Adds CPU memory for the culling tree, selection/order buffers and sort scratch; memory grows with splat count. " +
                 "GPU sorting is unchanged.")]
        public bool EnableCpuSortOptimization = false;

        // SuperSplat Viewer v1.44.0 uses 4M for the desktop Default rung. Use that as the
        // initial quality target for desktop and desktop WebGPU, not as a resident point cap.
        // Do not import the viewer's device presets: the local fixed pool and handoff still
        // follow actual page, sorter, device and shared-byte limits.
        // https://github.com/playcanvas/supersplat-viewer/blob/1f3e986b3278fb66b089d174df0319e42405ed14/src/quality.ts#L35-L39
        internal const int DefaultStreamedLodTargetSplats = 4_000_000;

        /// <summary>Positive per-session streamed LOD quality target in valid splats. Full coarse coverage takes
        /// precedence. A change reselects within the existing pool; it never resizes GPU or ordinary renderer data.</summary>
        [Min(1), Tooltip("Per-session quality target, not a memory limit. Start at 4M on desktop or try 2M on constrained hardware. " +
                        "Complete coarse coverage takes priority. Changing this does not resize an open pool.")]
        public int StreamedLodTargetSplats = DefaultStreamedLodTargetSplats;

        internal const long StreamedBytesPerMiB = 1024L * 1024;
        internal const int DefaultStreamedCpuBudgetMiB = 352;
        internal const int DefaultStreamedGpuBudgetMiB = 256;

        /// <summary>Positive shared CPU budget in MiB for streamed SOG. Preview and Play use independent
        /// accounts with the same limit. An edit is applied when that domain next opens from idle.</summary>
        [Min(1), Tooltip("Includes reclaimable decoded inputs and baked blocks. Each session reserves a 64 MiB catalog + a bounded read/decode wave + GPU-sort descriptors. " +
                         "CPU-sort fallback instead adds mirrored centers (12 bytes × 4096 × peak page slots) and sort workspace after catalog/decode. " +
                         "Changes apply when the mode next opens from idle.")]
        public int StreamedCpuBudgetMiB = DefaultStreamedCpuBudgetMiB;

        /// <summary>Positive shared GPU budget in MiB for streamed SOG, independent of the quality target.
        /// Preview and Play are accounted separately; an edit does not resize an existing pool.</summary>
        [Min(1), Tooltip("Shared GPU limit per mode, independent of the quality target. Attribute bytes per point: SH0/1/2/3 = 24/32/48/64. GPU radix: attribute bytes × 4096 × peak page slots " +
                         "(including old/new overlap) + 20 bytes × sort capacity, plus histograms and descriptors. " +
                         "CPU sort: (attribute bytes + 12) × 4096 × peak page slots. Divide bytes by 1,048,576 for MiB; device and WebGPU binding limits still apply. " +
                         "Changes apply when the mode next opens from idle.")]
        public int StreamedGpuBudgetMiB = DefaultStreamedGpuBudgetMiB;

        static bool s_streamAssetResolved;
        static GsplatSettings s_streamAsset;

        // Stream-only scenes may never ask for Instance. Cache a *missing* Resources asset as
        // well as a present one: an idle stream must not issue a native resource lookup each tick.
        // Do not fill s_instance here; doing so would bypass the editor's ordinary settings migration.
        static GsplatSettings StreamSettingsAsset
        {
            get
            {
                if (s_instance) return s_instance;
                if (!s_streamAssetResolved)
                {
                    s_streamAsset = LoadExisting();
                    s_streamAssetResolved = true;
                }
                return s_streamAsset;
            }
        }

        internal static int EffectiveStreamedLodTargetSplats => ReadStreamedTarget(StreamSettingsAsset);
        internal static (long Cpu, long Gpu) EffectiveStreamedBudgetBytes => ReadStreamedBudgetBytes(StreamSettingsAsset);

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        static void TrackStreamSettingsResource()
        {
            EditorApplication.projectChanged -= InvalidateStreamSettingsResource;
            EditorApplication.projectChanged += InvalidateStreamSettingsResource;
        }

        static void InvalidateStreamSettingsResource()
        {
            // Import, removal or creation can change which Resources object the path resolves to.
            s_streamAssetResolved = false;
            s_streamAsset = null;
        }
#endif

        internal static int ReadStreamedTarget(GsplatSettings settings) =>
            settings && settings.StreamedLodTargetSplats > 0 ? settings.StreamedLodTargetSplats : DefaultStreamedLodTargetSplats;

        internal static (long Cpu, long Gpu) ReadStreamedBudgetBytes(GsplatSettings settings)
        {
            int cpu = settings && settings.StreamedCpuBudgetMiB > 0 ? settings.StreamedCpuBudgetMiB : DefaultStreamedCpuBudgetMiB;
            int gpu = settings && settings.StreamedGpuBudgetMiB > 0 ? settings.StreamedGpuBudgetMiB : DefaultStreamedGpuBudgetMiB;
            return (cpu * StreamedBytesPerMiB, gpu * StreamedBytesPerMiB);
        }

        internal const float DefaultCpuNearExactDistance = 40f;

        [Tooltip("CPU fallback only: camera-space distance (world units) within which points use exact 32-bit " +
                 "view-depth sorting. Farther points keep the faster 18-bit bucket order. Like an LOD or shadow " +
                 "distance, this is independent of model depth span and point count. 0 sorts all selected points exactly.")]
        [Min(0f)]
        public float CpuNearExactDistance = DefaultCpuNearExactDistance;
        // The near distance is the one intentional tuning value: it is scene-unit dependent
        // and directly controls the visual-quality/performance trade-off, like an LOD or
        // shadow distance. Leaf size and bucket width remain fixed implementation policy.

        public uint SplatInstanceSize;
        public uint UploadBatchSize;
        [Range(1, 20)] public uint MaxRenderOrder;
        public bool DisplayBoundingBoxes;

        [Tooltip(
            "If a camera moves more that this threshold, each GsplatRenderer compute sorting and cutouts regardless of refresh rate")]
        [Range(0.05f, 1f)]
        public float CameraTranslationRefreshTreshold;

        [Tooltip(
            "If a camera rotates more that this threshold, each GsplatRenderer compute sorting and cutouts refresh regardless of refresh rate")]
        [Range(0.2f, 30f)]
        public float CameraRotationRefreshTreshold;

        public bool ShowImportErrors;
        [Tooltip("Show CPU/Web sorting and local stream residency timing summaries. Warnings and errors are always logged.")]
        public bool ShowDebugLog = false;
        public GsplatMaterial[] Materials;
        public Mesh Mesh { get; private set; }

        public bool Valid => Materials?.Length != 0 && Mesh && SplatInstanceSize > 0;

        public Version Version
        {
            get => Version.Parse(m_version);
            set => m_version = value.ToString();
        }

        ComputeShader m_prevComputeShader;
        uint m_prevSplatInstanceSize;

        [HideInInspector] [SerializeField] string m_version = "1.5.0";

#if UNITY_EDITOR
        static ComputeShader DefaultComputeShader => AssetDatabase.LoadAssetAtPath<ComputeShader>(
            GsplatUtils.k_PackagePath + "Runtime/Shaders/Gsplat.compute");

        static GsplatGlobalMaterial DefaultGlobalMaterial => AssetDatabase.LoadAssetAtPath<GsplatGlobalMaterial>(
            GsplatUtils.k_PackagePath + "Runtime/Materials/GsplatGlobal.asset");

        static GsplatMaterial[] DefaultMaterials
        {
            get
            {
                var materials = new GsplatMaterial[Enum.GetValues(typeof(CompressionMode)).Length];
                materials[(int)CompressionMode.Uncompressed] =
                    AssetDatabase.LoadAssetAtPath<GsplatMaterial>(GsplatUtils.k_PackagePath +
                                                                  "Runtime/Materials/GsplatUncompressed.asset");
                materials[(int)CompressionMode.Spark] =
                    AssetDatabase.LoadAssetAtPath<GsplatMaterial>(GsplatUtils.k_PackagePath +
                                                                  "Runtime/Materials/GsplatSpark.asset");
                return materials;
            }
        }

        /// <summary>Restores this settings asset's factory defaults, including the streamed quality target.</summary>
        public void Reset()
        {
            Version = GsplatUtils.k_SettingsVersion;
            ComputeShader = DefaultComputeShader;
            GlobalMaterial = DefaultGlobalMaterial;
            Materials = DefaultMaterials;
            EnableGlobalSort = true;
            EnableNativeWebSort = false;
            ShowDebugLog = false;
            EnableCpuSortOptimization = false;
            CpuNearExactDistance = DefaultCpuNearExactDistance;
            StreamedLodTargetSplats = DefaultStreamedLodTargetSplats;
            StreamedCpuBudgetMiB = DefaultStreamedCpuBudgetMiB;
            StreamedGpuBudgetMiB = DefaultStreamedGpuBudgetMiB;
            SplatInstanceSize = 128;
            UploadBatchSize = 100000;
            MaxRenderOrder = 1;
            DisplayBoundingBoxes = false;
            CameraTranslationRefreshTreshold = 0.2f;
            CameraRotationRefreshTreshold = 10;
            ShowImportErrors = true;

            m_prevComputeShader = null;
            m_prevSplatInstanceSize = 0;
            m_validatedStatic = null;
            OnValidate();
        }
#endif

        void CreateMeshInstance()
        {
            var meshPositions = new Vector3[4 * SplatInstanceSize];
            var meshIndices = new int[6 * SplatInstanceSize];
            for (uint i = 0; i < SplatInstanceSize; ++i)
            {
                // Store the sub-instance index as an ordinary, exactly representable float.
                // Reinterpreting small uint values as floats creates subnormals, which mobile
                // GPUs are allowed to flush to zero at the vertex-input/shader boundary.
                var subInstance = (float)i;
                meshPositions[i * 4] = new Vector3(-1, -1, subInstance);
                meshPositions[i * 4 + 1] = new Vector3(1, -1, subInstance);
                meshPositions[i * 4 + 2] = new Vector3(-1, 1, subInstance);
                meshPositions[i * 4 + 3] = new Vector3(1, 1, subInstance);

                int b = (int)i * 4;
                Array.Copy(new[] { 0 + b, 1 + b, 2 + b, 1 + b, 3 + b, 2 + b }, 0, meshIndices, i * 6, 6);
            }

            Mesh = new Mesh
            {
                name = "GsplatMeshInstance",
                vertices = meshPositions,
                triangles = meshIndices,
                hideFlags = HideFlags.HideAndDontSave
            };
        }

#if UNITY_EDITOR
        // Unity's OnValidate does not identify the serialized property that changed. Only bypass
        // the legacy path when a streamed settings edit is isolated; Undo/paste may change several fields
        // in one callback. Comparing actual values (including material array contents) avoids a
        // hash collision or an in-place array edit suppressing a real renderer change.
        sealed class StaticSettingsSnapshot
        {
            readonly (ComputeShader, GsplatGlobalMaterial) m_assets;
            readonly (bool, bool, bool, bool, bool, bool) m_flags;
            readonly (uint, uint, uint) m_counts;
            readonly (float, float, float) m_distances;
            readonly GsplatMaterial[] m_materials;

            internal StaticSettingsSnapshot(GsplatSettings s)
            {
                m_assets = (s.ComputeShader, s.GlobalMaterial);
                m_flags = (s.EnableGlobalSort, s.EnableNativeWebSort, s.EnableCpuSortOptimization,
                    s.DisplayBoundingBoxes, s.ShowImportErrors, s.ShowDebugLog);
                m_counts = (s.SplatInstanceSize, s.UploadBatchSize, s.MaxRenderOrder);
                m_distances = (s.CpuNearExactDistance, s.CameraTranslationRefreshTreshold, s.CameraRotationRefreshTreshold);
                m_materials = s.Materials == null ? null : (GsplatMaterial[])s.Materials.Clone();
            }

            internal bool Matches(GsplatSettings s)
            {
                if (m_assets != (s.ComputeShader, s.GlobalMaterial) ||
                    m_flags != (s.EnableGlobalSort, s.EnableNativeWebSort, s.EnableCpuSortOptimization,
                        s.DisplayBoundingBoxes, s.ShowImportErrors, s.ShowDebugLog) ||
                    m_counts != (s.SplatInstanceSize, s.UploadBatchSize, s.MaxRenderOrder) ||
                    m_distances != (s.CpuNearExactDistance, s.CameraTranslationRefreshTreshold, s.CameraRotationRefreshTreshold) ||
                    (m_materials?.Length ?? -1) != (s.Materials?.Length ?? -1)) return false;
                for (int i = 0; i < (m_materials?.Length ?? 0); ++i)
                    if (m_materials[i] != s.Materials[i]) return false;
                return true;
            }
        }

        StaticSettingsSnapshot m_validatedStatic;
        (int Target, int Cpu, int Gpu) m_validatedStreamed;
#endif

        bool RestoreInvalidStreamedValues()
        {
            bool invalid = StreamedLodTargetSplats <= 0 || StreamedCpuBudgetMiB <= 0 || StreamedGpuBudgetMiB <= 0;
            if (StreamedLodTargetSplats <= 0) StreamedLodTargetSplats = DefaultStreamedLodTargetSplats;
            if (StreamedCpuBudgetMiB <= 0) StreamedCpuBudgetMiB = DefaultStreamedCpuBudgetMiB;
            if (StreamedGpuBudgetMiB <= 0) StreamedGpuBudgetMiB = DefaultStreamedGpuBudgetMiB;
            return invalid;
        }

        void OnValidate()
        {
#if UNITY_EDITOR
            if (StreamedLodTargetSplats <= 0)
                Debug.LogWarning($"Streamed LOD Target Splats must be positive; using {DefaultStreamedLodTargetSplats}.", this);
            if (StreamedCpuBudgetMiB <= 0)
                Debug.LogWarning($"Streamed CPU Budget (MiB) must be positive; using {DefaultStreamedCpuBudgetMiB}.", this);
            if (StreamedGpuBudgetMiB <= 0)
                Debug.LogWarning($"Streamed GPU Budget (MiB) must be positive; using {DefaultStreamedGpuBudgetMiB}.", this);
            bool invalid = RestoreInvalidStreamedValues();
            var streamed = (StreamedLodTargetSplats, StreamedCpuBudgetMiB, StreamedGpuBudgetMiB);
            bool streamedEdited = invalid || streamed != m_validatedStreamed;
            m_validatedStreamed = streamed;
            if (streamedEdited && m_validatedStatic != null && m_validatedStatic.Matches(this)) return;
            m_validatedStatic = new StaticSettingsSnapshot(this);
#else
            RestoreInvalidStreamedValues();
#endif
            if (ComputeShader != m_prevComputeShader)
            {
                GsplatSorter.Instance.InitSorter(ComputeShader);
                m_prevComputeShader = ComputeShader;
            }

            GsplatSorter.Instance.InitGlobal(GlobalMaterial);

            if (SplatInstanceSize != m_prevSplatInstanceSize)
            {
                DestroyImmediate(Mesh);
                CreateMeshInstance();
                m_prevSplatInstanceSize = SplatInstanceSize;
            }
#if UNITY_EDITOR
            if (Materials != null)
                foreach (var mat in Materials)
                    if (mat) mat.Reset();

            if (GlobalMaterial)
                GlobalMaterial.Reset();
#endif
        }

        void OnEnable()
        {
            GsplatSorter.Instance.InitSorter(ComputeShader);
            GsplatSorter.Instance.InitGlobal(GlobalMaterial);
            m_prevComputeShader = ComputeShader;

            CreateMeshInstance();
            m_prevSplatInstanceSize = SplatInstanceSize;
#if UNITY_EDITOR
            m_validatedStreamed = (StreamedLodTargetSplats, StreamedCpuBudgetMiB, StreamedGpuBudgetMiB);
            m_validatedStatic = new StaticSettingsSnapshot(this);
#endif
        }
    }
}
