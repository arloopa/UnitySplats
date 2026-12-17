// SPDX-License-Identifier: MIT

using UnityEngine;

namespace Gsplat.Streaming
{
    /// <summary>Stable descriptor of one streamed SOG dataset. Does not contain its source bytes or decoded attributes.</summary>
    public sealed class GsplatStreamAsset : ScriptableObject
    {
        [SerializeField] string m_datasetId;
        [SerializeField] string m_generation;
        [SerializeField] string m_catalogRelativePath;
        [SerializeField] long m_catalogLength;
        [SerializeField] string m_catalogSha256;
        [SerializeField] int m_envelopeVersion;
        [SerializeField] int m_pageLayoutVersion;
        [SerializeField] SourceCoordinates m_sourceCoordinates;
        [SerializeField] bool m_hasLocalBounds;
        [SerializeField] Bounds m_localBounds;

#if UNITY_EDITOR
        // Keep the summary with the editor artifact. The player already reads a validated catalog.
        [System.Serializable]
        internal struct LevelInfo
        {
            [SerializeField] internal long Points;
            [SerializeField] internal int Leaves;
            [SerializeField] internal int Shards;
        }

        [SerializeField] LevelInfo[] m_levels;
        [SerializeField] int m_leafCount;
        [SerializeField] string m_model;
        internal LevelInfo[] Levels => m_levels;
        internal int LeafCount => m_leafCount;
        internal string Model => m_model;

        internal void SetCatalogSummary(StreamCatalog catalog, string model)
        {
            m_model = model;
            m_leafCount = catalog.Leaves.Count;
            m_levels = new LevelInfo[catalog.LodLevels];
            // Parent nodes aggregate leaf ranges. Counting both would inflate the manifest total.
            // A single file can supply several leaves and can appear in multiple levels.
            var seen = new int[catalog.Filenames.Length];
            for (int level = 0; level < m_levels.Length; ++level)
            {
                ref var info = ref m_levels[level];
                for (int i = 0; i < m_leafCount; ++i)
                {
                    var range = catalog.Leaves[i].Lods[level];
                    if (!range.IsPresent) continue;
                    info.Points += range.Count;
                    ++info.Leaves;
                    if (seen[range.FileIndex] == level + 1) continue;
                    seen[range.FileIndex] = level + 1;
                    ++info.Shards;
                }
            }
        }

        [SerializeField] string m_importError;
        [SerializeField] int m_shardCount;
        [SerializeField] int m_importedShDegree = -1;
        internal int ImportedShDegree => m_importedShDegree;
        [SerializeField] string[] m_importDependencies;
#endif

        /// <summary>The lowercase N-format GUID of this descriptor, or empty until Unity has imported it.</summary>
        public string DatasetId => m_datasetId;
        /// <summary>Current published generation, or empty when the descriptor cannot ship.</summary>
        public string Generation => m_generation;
        /// <summary>Coordinate convention of the raw source. Published pages are already in Unity coordinates.</summary>
        public SourceCoordinates SourceCoordinates => m_sourceCoordinates;
        /// <summary>Whether this asset contains a published pin. The catalog is still verified before opening.</summary>
        public bool HasPublishedPin => !string.IsNullOrEmpty(m_generation);

        /// <summary>Reads the imported full dataset bounds in Unity local coordinates, whether or not it was baked.</summary>
        /// <param name="bounds">The bounds from a valid import, otherwise the default value.</param>
        /// <returns>False for an invalid or unverified descriptor. This does not open any raw or published data.</returns>
        public bool TryGetLocalBounds(out Bounds bounds)
        {
            bounds = default;
            if (!this || !m_hasLocalBounds || !GsplatBoundsUtility.IsUsable(m_localBounds))
                return false;

            bounds = m_localBounds;
            return true;
        }
        internal string CatalogRelativePath => m_catalogRelativePath;
        internal long CatalogLength => m_catalogLength;
        internal string CatalogSha256 => m_catalogSha256;
        internal int EnvelopeVersion => m_envelopeVersion;
        internal int PageLayoutVersion => m_pageLayoutVersion;
        internal StreamPublishedPin Pin => new(m_datasetId, m_generation, m_catalogRelativePath, m_catalogLength,
            m_catalogSha256, m_envelopeVersion, m_pageLayoutVersion, m_sourceCoordinates);

#if UNITY_EDITOR
        // Unity serializes an unset string as empty on load. Treat that as a successful import,
        // otherwise a freshly reloaded valid asset can never become eligible for SceneView preview.
        internal string ImportError => string.IsNullOrEmpty(m_importError) ? null : m_importError;
        internal int ShardCount => m_shardCount;
        internal string[] ImportDependencies => m_importDependencies ?? System.Array.Empty<string>();

        internal void SetPin(StreamPublishedPin pin)
        {
            m_generation = pin.Generation;
            m_catalogRelativePath = pin.Catalog;
            m_catalogLength = pin.Length;
            m_catalogSha256 = pin.Sha;
            m_envelopeVersion = pin.Envelope;
            m_pageLayoutVersion = pin.Layout;
        }

        internal void SetImport(string id, SourceCoordinates coordinates, string error, int shards, string[] dependencies,
            Bounds? catalogBounds = null, int shDegree = -1)
        {
            m_datasetId = id;
            m_sourceCoordinates = coordinates;
            m_importError = error;
            m_shardCount = shards;
            m_importedShDegree = string.IsNullOrEmpty(error) ? shDegree : -1;
            m_importDependencies = dependencies;
            // Reimport can legitimately become invalid. Never keep an older dataset's box in that case.
            m_hasLocalBounds = string.IsNullOrEmpty(error) && catalogBounds.HasValue &&
                GsplatBoundsUtility.IsUsable(catalogBounds.GetValueOrDefault());
            m_localBounds = m_hasLocalBounds ? catalogBounds.GetValueOrDefault() : default;
        }
#endif
    }
}
