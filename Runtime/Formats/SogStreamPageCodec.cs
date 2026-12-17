using System;
using System.Collections.Generic;
using UnityEngine;
using Gsplat.Formats;

namespace Gsplat.Streaming
{
    /// <summary>Logical identity of a fixed-capacity page in an original SOG shard.</summary>
    internal readonly struct PageKey : IEquatable<PageKey>
    {
        public readonly uint FileIndex;
        public readonly uint PageInFile;

        public PageKey(uint fileIndex, uint pageInFile)
        {
            FileIndex = fileIndex;
            PageInFile = pageInFile;
        }

        public bool Equals(PageKey other) => FileIndex == other.FileIndex && PageInFile == other.PageInFile;

        public override bool Equals(object obj) => obj is PageKey other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(FileIndex, PageInFile);

        public static bool operator ==(PageKey left, PageKey right) => left.Equals(right);

        public static bool operator !=(PageKey left, PageKey right) => !left.Equals(right);
    }

    /// <summary>Decoded values for the core attributes of one point.</summary>
    internal readonly struct SogStreamRawCore
    {
        public readonly Vector3 DcColor;
        public readonly byte ActivatedOpacity;
        public readonly Quaternion Rotation;
        public readonly Vector3 LogScale;

        public SogStreamRawCore(Vector3 dcColor, byte activatedOpacity, Quaternion rotation, Vector3 logScale)
        {
            DcColor = dcColor;
            ActivatedOpacity = activatedOpacity;
            Rotation = rotation;
            LogScale = logScale;
        }
    }

    /// <summary>Decoded values for one point, ready for streamed page quantization.</summary>
    internal readonly struct SogStreamRawSplat
    {
        public readonly Vector3 Center;
        public readonly Vector3 DcColor;
        public readonly byte ActivatedOpacity;
        public readonly Quaternion Rotation;
        public readonly Vector3 LogScale;

        public SogStreamRawSplat(Vector3 center, Vector3 dcColor, byte activatedOpacity,
            Quaternion rotation, Vector3 logScale)
        {
            Center = center;
            DcColor = dcColor;
            ActivatedOpacity = activatedOpacity;
            Rotation = rotation;
            LogScale = logScale;
        }
    }

    /// <summary>Supplies one core-attribute point without retaining decoded image arrays.</summary>
    internal delegate void SogStreamRawCoreReader(uint sourcePointIndex, out SogStreamRawCore core);

    /// <summary>Supplies one decoded point and its SH coefficients using caller-owned scratch.</summary>
    internal delegate void SogStreamRawShReader(uint sourcePointIndex, Span<float> shCoefficients);

    /// <summary>Supplies one decoded point and its SH coefficients using caller-owned scratch.</summary>
    internal delegate void SogStreamRawSplatReader(uint sourcePointIndex,
        out SogStreamRawSplat splat, Span<float> shCoefficients);

    /// <summary>Bounded metadata and image references required to decode one SOG v1 or v2 shard.</summary>
    internal sealed class SogStreamShardHeader
    {
        const int MaxJsonCharacters = 1_048_576;
        const int MaxNestingDepth = 32;
        public int Version { get; private set; }
        public int Count { get; private set; }
        public string Model { get; private set; }
        public int ShDegree { get; private set; }
        public bool Antialiased { get; private set; }
        internal int PaletteCount { get; private set; }
        internal LegacyQuantization Legacy { get; private set; }
        public Vector3 MeansMin { get; private set; }
        public Vector3 MeansMax { get; private set; }
        public float[] ScaleCodebook { get; private set; }
        public float[] Sh0Codebook { get; private set; }
        public float[] ShCodebook { get; private set; }
        public string[] MeansFiles { get; private set; }
        public string ScalesFile { get; private set; }
        public string QuatsFile { get; private set; }
        public string Sh0File { get; private set; }
        public string[] ShFiles { get; private set; }

        SogStreamShardHeader() { }

        /// <summary>Parses a bounded shard header and validates format/model declarations before image allocation.</summary>
        public static SogStreamShardHeader Parse(string json, string manifestModel)
        {
            if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonCharacters)
                throw new FormatException("SOG shard metadata is empty or exceeds the supported size limit.");
            Dictionary<string, object> root = JsonValues.Object(
                MiniJson.DeserializeBounded(json, MaxNestingDepth, 8_192), "root");
            // The original SOG writer omitted version; only its means.shape layout identifies the count.
            int version = root.OptionalInt("version", 1);
            if (version != 1 && version != 2)
                throw new NotSupportedException($"Streamed shards require SOG v1 or v2, got version {version}.");

            string shardModel = root.TryGetValue("model", out object modelValue) && modelValue != null
                ? JsonValues.String(modelValue, "model")
                : null;
            if (shardModel != null && shardModel != "3dgs" && shardModel != "antialiased")
                throw new NotSupportedException($"Streamed SOG model '{shardModel}' is not supported.");
            string model = manifestModel ?? shardModel ??
                (version == 1 && root.OptionalBool("antialias", false) ? "antialiased" : "3dgs");
            if (model != "3dgs" && model != "antialiased")
                throw new NotSupportedException($"Streamed SOG model '{model}' is not supported.");

            Dictionary<string, object> means = RequiredObject(root, "means");
            int count = version == 2 ? root.RequiredInt("count") : ReadLegacyCount(means);
            if (count <= 0) throw new FormatException("SOG shard count must be positive.");
            Dictionary<string, object> scales = RequiredObject(root, "scales");
            Dictionary<string, object> quats = RequiredObject(root, "quats");
            Dictionary<string, object> sh0 = RequiredObject(root, "sh0");
            Dictionary<string, object> shN = root.OptionalObject("shN");

            var header = new SogStreamShardHeader
            {
                Version = version,
                Count = count,
                Model = model,
                ShDegree = shN == null ? 0 : shN.OptionalInt("bands", -1),
                PaletteCount = shN == null ? 0 : shN.OptionalInt("count", 0),
                Antialiased = model == "antialiased",
                MeansMin = ReadVector3(means, "mins"),
                MeansMax = ReadVector3(means, "maxs"),
                MeansFiles = ReadFiles(means, "means", 2, 2),
                ScalesFile = ReadFiles(scales, "scales", 1, 1)[0],
                QuatsFile = ReadFiles(quats, "quats", 1, 1)[0],
                Sh0File = ReadFiles(sh0, "sh0", 1, 1)[0],
                Legacy = version == 1 ? new LegacyQuantization(scales, sh0) : null,
                ScaleCodebook = version == 2 ? ReadCodebook(scales, "scales.codebook") : Array.Empty<float>(),
                Sh0Codebook = version == 2 ? ReadCodebook(sh0, "sh0.codebook") : Array.Empty<float>(),
                ShCodebook = shN == null ? Array.Empty<float>() : version == 2
                    ? ReadCodebook(shN, "shN.codebook") : ReadLegacyShCodebook(shN),
                ShFiles = shN == null ? Array.Empty<string>() : ReadFiles(shN, "shN", 2, 2)
            };

            // Modern writers declare the palette; early writers used its image dimensions alone.
            // Reject invalid declarations rather than silently turning indexed garbage into a different profile.
            if (shN != null && (shN.ContainsKey("bands") && (header.ShDegree < 1 || header.ShDegree > 3) ||
                shN.ContainsKey("count") && (header.PaletteCount < 1 || header.PaletteCount > 65536)))
                throw new FormatException("SOG v2 shN.bands must be 1..3 and shN.count must be 1..65536 when present.");
            if (root.TryGetValue("shDegree", out object degreeValue) && degreeValue != null)
            {
                int degree = JsonValues.Int(degreeValue, "shDegree");
                if (degree < 0 || degree > 3 || (degree == 0) != (shN == null) || header.ShDegree >= 0 && degree != header.ShDegree)
                    throw new FormatException("SOG v2 shDegree is outside the supported image layout.");
                header.ShDegree = degree;
            }
            return header;
        }

        /// <summary>Returns the exact valid count for a shard page and rejects keys beyond its point range.</summary>
        public int ExpectedPagePointCount(uint pageInFile, int pageCapacity)
        {
            if (pageCapacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(pageCapacity));
            ulong start = (ulong)pageInFile * (uint)pageCapacity;
            if (start >= (uint)Count)
                throw new FormatException("Page key begins beyond the SOG shard point count.");
            return (int)Math.Min((ulong)(uint)pageCapacity, (uint)Count - start);
        }

        /// <summary>Resolves an optional SH degree from the decoded PlayCanvas centroid image width.</summary>
        public void ResolveShDegree(int centroidWidth)
        {
            int resolved = ShDegreeFromCentroidWidth(centroidWidth);
            if (ShDegree >= 0 && ShDegree != resolved)
                throw new FormatException("SOG SH degree declaration does not match the decoded centroid image.");
            ShDegree = resolved;
        }

        // Each palette row contains 64 entries, and labels are unsigned 16-bit indices. Check before
        // allocating RGBA, then exclude unreferenced padding in the final row when decoding labels.
        internal void ResolvePalette(int width, int height)
        {
            if (width <= 0 || height < 1 || height > 1024 || PaletteCount > height * 64)
                throw new FormatException("SOG SH centroid dimensions cannot address the declared palette.");
            ResolveShDegree(width);
            if (PaletteCount == 0) PaletteCount = height * 64;
        }

        // ResolvePalette fills missing degree/count from the current WebP. Keep those mutations
        // private to one read, sharing only the read-only codebooks and file names.
        internal SogStreamShardHeader ForRead() => (SogStreamShardHeader)MemberwiseClone();

        internal bool MatchesProfile(SogStreamShardHeader profile) =>
            Antialiased == profile.Antialiased &&
            (ShDegree == profile.ShDegree || ShDegree < 0 && profile.ShDegree > 0);

        /// <summary>Maps PlayCanvas SH centroid image widths to supported degrees.</summary>
        public static int ShDegreeFromCentroidWidth(int width) => width switch
        {
            0 => 0,
            192 => 1,
            512 => 2,
            960 => 3,
            _ => throw new FormatException($"Unsupported SOG SH centroid width {width}.")
        };

        static int ReadLegacyCount(Dictionary<string, object> means)
        {
            var shape = means.RequiredArray("shape");
            if (shape.Count == 0) throw new FormatException("SOG v1 means.shape must contain the splat count.");
            return JsonValues.Int(shape[0], "means.shape[0]");
        }

        // V1 uses independent per-channel ranges, not v2's single shared codebook. Prequantize the
        // 256 possible inputs once per metadata read; neither coefficient storage nor sigmoid work scales
        // with the total shard size. V2 allocates none of these compatibility tables.
        internal sealed class LegacyQuantization
        {
            readonly Vector3[] m_scales = new Vector3[256];
            readonly Vector3[] m_dc = new Vector3[256];
            readonly byte[] m_alpha = new byte[256];

            internal LegacyQuantization(Dictionary<string, object> scales, Dictionary<string, object> sh0)
            {
                var scaleMin = scales.FloatArray("mins", 3);
                var scaleMax = scales.FloatArray("maxs", 3);
                var dcMin = sh0.FloatArray("mins", 4);
                var dcMax = sh0.FloatArray("maxs", 4);
                for (int i = 0; i < 256; i++)
                {
                    float t = i / 255f;
                    m_scales[i] = LerpRgb(scaleMin, scaleMax, t);
                    m_dc[i] = LerpRgb(dcMin, dcMax, t);
                    float logit = Mathf.Lerp(dcMin[3], dcMax[3], t);
                    m_alpha[i] = GsplatUtils.FloatToByte(GsplatUtils.Sigmoid(logit));
                }
            }

            internal Vector3 Scale(byte r, byte g, byte b) => new(m_scales[r].x, m_scales[g].y, m_scales[b].z);
            internal Vector3 Dc(byte r, byte g, byte b) => new(m_dc[r].x, m_dc[g].y, m_dc[b].z);
            internal byte Opacity(byte a) => m_alpha[a];

            static Vector3 LerpRgb(float[] lo, float[] hi, float t) =>
                new(Mathf.Lerp(lo[0], hi[0], t), Mathf.Lerp(lo[1], hi[1], t), Mathf.Lerp(lo[2], hi[2], t));
        }

        static float[] ReadLegacyShCodebook(Dictionary<string, object> sh)
        {
            float lo = Scalar("mins"), hi = Scalar("maxs");
            var table = new float[256];
            for (int i = 0; i < table.Length; i++) table[i] = Mathf.Lerp(lo, hi, i / 255f);
            return table;

            float Scalar(string name)
            {
                if (!sh.TryGetValue(name, out var value))
                    throw new FormatException($"Missing SOG v1 shN.{name}.");
                // Legacy writers used both a scalar and a one-element array for this shared range.
                if (value is List<object> values)
                {
                    if (values.Count == 0) throw new FormatException($"Empty SOG v1 shN.{name}.");
                    value = values[0];
                }
                return JsonValues.Float(value, $"shN.{name}");
            }
        }

        static Dictionary<string, object> RequiredObject(Dictionary<string, object> root, string name) =>
            root.TryGetValue(name, out object value)
                ? JsonValues.Object(value, name)
                : throw new FormatException($"Required SOG section '{name}' is missing.");

        static Vector3 ReadVector3(Dictionary<string, object> section, string name)
        {
            float[] values = section.FloatArray(name, 3);
            return new Vector3(values[0], values[1], values[2]);
        }

        static string[] ReadFiles(Dictionary<string, object> section, string name, int minimum, int maximum)
        {
            string[] files = section.StringArray("files");
            if (files.Length < minimum || files.Length > maximum)
                throw new FormatException($"SOG v2 {name}.files must contain {minimum}..{maximum} references.");
            for (int i = 0; i < files.Length; i++)
                if (string.IsNullOrWhiteSpace(files[i]) || files[i].Length > 4096)
                    throw new FormatException($"SOG v2 {name}.files[{i}] is empty or too long.");
            return files;
        }

        static float[] ReadCodebook(Dictionary<string, object> section, string name)
        {
            if (!section.TryGetValue("codebook", out object raw))
                throw new FormatException($"Required SOG v2 {name} is missing.");
            List<object> values = JsonValues.Array(raw, name);
            if (values.Count != 256)
                throw new FormatException($"SOG v2 {name} must contain exactly 256 values.");
            var result = new float[256];
            for (int i = 0; i < result.Length; i++)
            {
                if (values[i] == null)
                {
                    if (i != 0)
                        throw new FormatException($"SOG v2 {name}[{i}] must be finite.");
                    continue;
                }
                result[i] = JsonValues.Float(values[i], name, i);
            }
            if (values[0] == null)
                result[0] = result[1] + (result[1] - result[255]) / 255f;
            return result;
        }
    }

    /// <summary>Fields encoded by the fixed 32-byte GSPG page header.</summary>
    internal readonly struct SogStreamPageHeader
    {
        public const uint CurrentLayoutVersion = 1;

        public readonly uint LayoutVersion;
        public readonly uint FileIndex;
        public readonly uint PageInFile;
        public readonly uint ValidCount;
        public readonly byte ShDegree;
        public readonly bool Antialiased;

        public SogStreamPageHeader(uint layoutVersion, uint fileIndex, uint pageInFile,
            uint validCount, byte shDegree, bool antialiased)
        {
            LayoutVersion = layoutVersion;
            FileIndex = fileIndex;
            PageInFile = pageInFile;
            ValidCount = validCount;
            ShDegree = shDegree;
            Antialiased = antialiased;
        }
    }

    /// <summary>Explicit little-endian codec for the 32-byte GSPG disk header.</summary>
    internal static class SogStreamPageHeaderCodec
    {
        public const int HeaderSize = 32;

        static readonly byte[] k_magic = { (byte)'G', (byte)'S', (byte)'P', (byte)'G' };

        public static bool TryRead(ReadOnlySpan<byte> source, out SogStreamPageHeader header)
        {
            header = default;
            if (source.Length < HeaderSize || !source.Slice(0, 4).SequenceEqual(k_magic))
                return false;

            uint layout = ReadUInt32(source, 4);
            uint file = ReadUInt32(source, 8);
            uint page = ReadUInt32(source, 12);
            uint count = ReadUInt32(source, 16);
            byte shDegree = source[20];
            byte antialiased = source[21];
            if (layout != SogStreamPageHeader.CurrentLayoutVersion || count == 0 ||
                shDegree > 3 || antialiased > 1)
                return false;

            for (int i = 22; i < HeaderSize; i++)
                if (source[i] != 0)
                    return false;

            header = new SogStreamPageHeader(layout, file, page, count, shDegree, antialiased != 0);
            return true;
        }

        public static void Write(in SogStreamPageHeader header, Span<byte> destination)
        {
            if (destination.Length < HeaderSize)
                throw new ArgumentException("Destination is smaller than the GSPG header.", nameof(destination));
            if (header.LayoutVersion != SogStreamPageHeader.CurrentLayoutVersion || header.ValidCount == 0 ||
                header.ShDegree > 3)
                throw new ArgumentOutOfRangeException(nameof(header), "Header fields are outside the supported GSPG v1 range.");

            destination.Slice(0, HeaderSize).Clear();
            destination[0] = (byte)'G';
            destination[1] = (byte)'S';
            destination[2] = (byte)'P';
            destination[3] = (byte)'G';
            WriteUInt32(destination, 4, header.LayoutVersion);
            WriteUInt32(destination, 8, header.FileIndex);
            WriteUInt32(destination, 12, header.PageInFile);
            WriteUInt32(destination, 16, header.ValidCount);
            destination[20] = header.ShDegree;
            destination[21] = header.Antialiased ? (byte)1 : (byte)0;
        }

        internal static uint ReadUInt32(ReadOnlySpan<byte> source, int offset) =>
            (uint)(source[offset] | (source[offset + 1] << 8) |
                   (source[offset + 2] << 16) | (source[offset + 3] << 24));

        internal static void WriteUInt32(Span<byte> destination, int offset, uint value)
        {
            destination[offset] = (byte)value;
            destination[offset + 1] = (byte)(value >> 8);
            destination[offset + 2] = (byte)(value >> 16);
            destination[offset + 3] = (byte)(value >> 24);
        }
    }

    /// <summary>Shared quantization used for raw and baked streamed pages.</summary>
    internal static class SogStreamQuantization
    {
        const float ShC0 = 0.28209479177387814f;

        /// <summary>Encodes natural-log scale without exponentiating the input.</summary>
        public static byte EncodeSogLogScale(float logScale)
        {
            if (!float.IsFinite(logScale))
                throw new ArgumentOutOfRangeException(nameof(logScale), "Log scale must be finite.");
            if (logScale < -30f)
                return 0;

            double clamped = Math.Max(-12.0, Math.Min(9.0, logScale));
            double encoded = 1.0 + (clamped + 12.0) * 254.0 / 21.0;
            return (byte)Math.Round(encoded, MidpointRounding.ToEven);
        }

        internal static byte EncodeDcColor(float dc)
        {
            if (!float.IsFinite(dc))
                throw new ArgumentOutOfRangeException(nameof(dc), "DC color must be finite.");
            double linear = Math.Max(0.0, Math.Min(1.0, 0.5 + dc * ShC0));
            return (byte)Math.Round(linear * 255.0, MidpointRounding.ToEven);
        }

        internal static byte EncodeSigned(float value, int magnitude)
        {
            if (!float.IsFinite(value))
                throw new ArgumentOutOfRangeException(nameof(value), "SH coefficient must be finite.");
            double scaled = Math.Max(-magnitude, Math.Min(magnitude, value * magnitude));
            int signed = (int)Math.Round(scaled, MidpointRounding.ToEven);
            return (byte)(signed & (magnitude switch { 63 => 0x7f, 31 => 0x3f, _ => 0xff }));
        }
    }

    /// <summary>Borrowed RGBA image view with explicit dimensions and WebP row orientation.</summary>
    internal readonly ref struct SogStreamRgbaImage
    {
        readonly ReadOnlySpan<byte> m_pixels;
        public readonly int Width;
        public readonly int Height;
        public readonly bool FlipRows;

        public SogStreamRgbaImage(ReadOnlySpan<byte> pixels, int width, int height, bool flipRows)
        {
            if (width <= 0 || height <= 0 || (long)width * height * 4 > pixels.Length)
                throw new ArgumentException("RGBA image buffer is smaller than its declared dimensions.", nameof(pixels));
            m_pixels = pixels;
            Width = width;
            Height = height;
            FlipRows = flipRows;
        }

        public void GetPixel(uint sourceIndex, out byte r, out byte g, out byte b, out byte a)
        {
            if (sourceIndex >= (ulong)Width * (uint)Height)
                throw new FormatException("SOG point index exceeds decoded image capacity.");
            int x = (int)(sourceIndex % (uint)Width);
            int y = (int)(sourceIndex / (uint)Width);
            if (FlipRows)
                y = Height - 1 - y;
            int offset = (y * Width + x) * 4;
            r = m_pixels[offset];
            g = m_pixels[offset + 1];
            b = m_pixels[offset + 2];
            a = m_pixels[offset + 3];
        }
    }

    /// <summary>Packs decoded points into the fixed page payload without whole-shard arrays.</summary>
    internal static class SogStreamRawPagePacker
    {
        public const int CoreStride = 12;

        /// <summary>Unpacks SOG v2 center images, applies the log-position and coordinate transforms, and writes the center plane.</summary>
        public static void PackSogCenters(SogStreamRgbaImage meansLow, SogStreamRgbaImage meansHigh,
            Vector3 meansMin, Vector3 meansMax, SourceCoordinates coordinates, PageKey key,
            int validCount, int pageCapacity, Span<byte> page)
        {
            ValidatePage(key, validCount, pageCapacity, page);
            ValidateMatchingImages(meansLow, meansHigh);
            Vector3 signs = AxisSigns(coordinates);
            int offset = SogStreamPageHeaderCodec.HeaderSize;
            for (int i = 0; i < validCount; i++)
            {
                uint sourceIndex = SourceIndex(key, pageCapacity, i);
                meansLow.GetPixel(sourceIndex, out byte lx, out byte ly, out byte lz, out _);
                meansHigh.GetPixel(sourceIndex, out byte hx, out byte hy, out byte hz, out _);
                float x = Unlog(Lerp(meansMin.x, meansMax.x, ((hx << 8) | lx) / 65535f)) * signs.x;
                float y = Unlog(Lerp(meansMin.y, meansMax.y, ((hy << 8) | ly) / 65535f)) * signs.y;
                float z = Unlog(Lerp(meansMin.z, meansMax.z, ((hz << 8) | lz) / 65535f)) * signs.z;
                Vector3 center = new Vector3(x, y, z);
                if (!Finite(center))
                    throw new FormatException("SOG position decoded to a non-finite center.");
                int pointOffset = offset + i * 12;
                WriteSingle(page, pointOffset, center.x);
                WriteSingle(page, pointOffset + 4, center.y);
                WriteSingle(page, pointOffset + 8, center.z);
            }
        }

        /// <summary>Unpacks raw SOG core attributes, preserving v2 activated opacity or transforming v1 logit opacity.</summary>
        public static void PackSogCore(SogStreamRgbaImage scales, SogStreamRgbaImage quats,
            SogStreamRgbaImage sh0, ReadOnlySpan<float> scaleCodebook, ReadOnlySpan<float> sh0Codebook,
            SourceCoordinates coordinates, PageKey key, int validCount, int pageCapacity, Span<byte> page,
            SogStreamShardHeader.LegacyQuantization legacy = null)
        {
            ValidatePage(key, validCount, pageCapacity, page);
            ValidateMatchingImages(scales, quats, sh0);
            if (legacy == null)
            {
                ValidateCodebook(scaleCodebook, nameof(scaleCodebook));
                ValidateCodebook(sh0Codebook, nameof(sh0Codebook));
            }
            // Six v2 channel conversions per point amortize two 256-entry tables on larger pages.
            // Keep short tails and v1 per-axis interpolation on the scalar path. The tables
            // are local to this call because callers can supply different codebooks per shard.
            const int LookupMinCount = 256;
            bool lookup = legacy == null && validCount >= LookupMinCount;
            Span<byte> dc = stackalloc byte[lookup ? 256 : 0];
            Span<byte> scale = stackalloc byte[lookup ? 256 : 0];
            for (int j = 0; j < dc.Length; ++j)
            {
                dc[j] = SogStreamQuantization.EncodeDcColor(sh0Codebook[j]);
                scale[j] = SogStreamQuantization.EncodeSogLogScale(scaleCodebook[j]);
            }

            Vector3 signs = AxisSigns(coordinates);
            int offset = SogStreamPageHeaderCodec.HeaderSize + validCount * 12;
            for (int i = 0; i < validCount; i++)
            {
                uint sourceIndex = SourceIndex(key, pageCapacity, i);
                scales.GetPixel(sourceIndex, out byte sx, out byte sy, out byte sz, out _);
                quats.GetPixel(sourceIndex, out byte qx, out byte qy, out byte qz, out byte qw);
                sh0.GetPixel(sourceIndex, out byte cr, out byte cg, out byte cb, out byte alpha);
                Quaternion decoded = DecodeSogQuaternion(qx, qy, qz, qw);
                float qxSign = signs.y * signs.z;
                float qySign = signs.x * signs.z;
                float qzSign = signs.x * signs.y;
                Quaternion unityRotation = new Quaternion(decoded.x * qxSign,
                    decoded.y * qySign, decoded.z * qzSign, decoded.w);
                unityRotation.Normalize();
                int pointOffset = offset + i * CoreStride;
                if (lookup)
                {
                    page[pointOffset] = dc[cr];
                    page[pointOffset + 1] = dc[cg];
                    page[pointOffset + 2] = dc[cb];
                    page[pointOffset + 8] = scale[sx];
                    page[pointOffset + 9] = scale[sy];
                    page[pointOffset + 10] = scale[sz];
                }
                else
                {
                    Vector3 logScale = legacy == null ? new Vector3(scaleCodebook[sx], scaleCodebook[sy], scaleCodebook[sz]) : legacy.Scale(sx, sy, sz);
                    Vector3 color = legacy == null ? new Vector3(sh0Codebook[cr], sh0Codebook[cg], sh0Codebook[cb]) : legacy.Dc(cr, cg, cb);
                    if (legacy != null) alpha = legacy.Opacity(alpha);
                    if (!Finite(logScale) || !Finite(color))
                        throw new FormatException("SOG core quantization produced a non-finite value.");
                    page[pointOffset] = SogStreamQuantization.EncodeDcColor(color.x);
                    page[pointOffset + 1] = SogStreamQuantization.EncodeDcColor(color.y);
                    page[pointOffset + 2] = SogStreamQuantization.EncodeDcColor(color.z);
                    page[pointOffset + 8] = SogStreamQuantization.EncodeSogLogScale(logScale.x);
                    page[pointOffset + 9] = SogStreamQuantization.EncodeSogLogScale(logScale.y);
                    page[pointOffset + 10] = SogStreamQuantization.EncodeSogLogScale(logScale.z);
                }
                page[pointOffset + 3] = alpha;
                EncodeRotation(unityRotation, page.Slice(pointOffset + 4, 3));
                page[pointOffset + 7] = 0;
                page[pointOffset + 11] = 0;
            }
        }

        /// <summary>Unpacks SOG SHN palette images and applies coordinate-frame SH signs.</summary>
        public static void PackSogSh(SogStreamRgbaImage centroids, SogStreamRgbaImage labels,
            ReadOnlySpan<float> shCodebook, SourceCoordinates coordinates, PageKey key,
            int validCount, int pageCapacity, Span<byte> page, int paletteCount = 65536)
        {
            SogStreamPageHeader header = ValidatePage(key, validCount, pageCapacity, page);
            if (header.ShDegree == 0)
                return;
            ValidateCodebook(shCodebook, nameof(shCodebook));
            AxisSigns(coordinates);
            int bands = header.ShDegree;
            int coefficientsPerShard = bands switch { 1 => 3, 2 => 8, 3 => 15, _ => 0 };
            const int paletteWidth = 64;
            if (centroids.Width != paletteWidth * coefficientsPerShard)
                throw new FormatException("SOG SH centroid image width does not match its declared degree.");
            int sh1Offset = SogStreamPageHeaderCodec.HeaderSize + validCount * (12 + CoreStride);
            int sh2Offset = sh1Offset + (bands >= 2 ? validCount * 8 : 0);
            int sh3Offset = sh2Offset + (bands >= 3 ? validCount * 16 : 0);
            Span<float> coefficients = stackalloc float[45];
            Span<float> signs = stackalloc float[15];
            for (int k = 0; k < coefficientsPerShard; ++k) signs[k] = ShSign(coordinates, k);
            for (int i = 0; i < validCount; i++)
            {
                uint sourceIndex = SourceIndex(key, pageCapacity, i);
                labels.GetPixel(sourceIndex, out byte labelLow, out byte labelHigh, out _, out _);
                int label = labelLow | (labelHigh << 8);
                int paletteX = label % paletteWidth;
                int paletteY = label / paletteWidth;
                if (label >= paletteCount || paletteY >= centroids.Height)
                    throw new FormatException("SOG SH label exceeds the centroid palette.");
                int basisStart = 0;
                int packedStart = 0;
                for (int band = 1; band <= bands; band++)
                {
                    int bandCount = band * 2 + 1;
                    for (int k = 0; k < bandCount; k++)
                    {
                        int coefficientIndex = basisStart + k;
                        int px = paletteX * coefficientsPerShard + coefficientIndex;
                        centroids.GetPixel((uint)(paletteY * centroids.Width + px), out byte r, out byte g, out byte b, out _);
                        float sign = signs[coefficientIndex];
                        int output = packedStart + k * 3;
                        coefficients[output] = shCodebook[r] * sign;
                        coefficients[output + 1] = shCodebook[g] * sign;
                        coefficients[output + 2] = shCodebook[b] * sign;
                    }
                    basisStart += bandCount;
                    packedStart += bandCount * 3;
                }

                if (bands >= 1)
                    PackSh1(coefficients.Slice(0, 9), page.Slice(sh1Offset + i * 8, 8));
                if (bands >= 2)
                    PackSh2(coefficients.Slice(9, 15), page.Slice(sh2Offset + i * 16, 16));
                if (bands >= 3)
                    PackSh3(coefficients.Slice(24, 21), page.Slice(sh3Offset + i * 16, 16));
            }
        }

        static void ValidateMatchingImages(SogStreamRgbaImage left, SogStreamRgbaImage right)
        {
            if (left.Width != right.Width || left.Height != right.Height)
                throw new FormatException("SOG v2 image dimensions do not match.");
        }

        static void ValidateMatchingImages(SogStreamRgbaImage first, SogStreamRgbaImage second,
            SogStreamRgbaImage third)
        {
            ValidateMatchingImages(first, second);
            ValidateMatchingImages(first, third);
        }

        static void ValidateCodebook(ReadOnlySpan<float> codebook, string name)
        {
            if (codebook.Length != 256)
                throw new FormatException($"SOG v2 {name} must have exactly 256 values.");
            for (int i = 0; i < codebook.Length; i++)
                if (!float.IsFinite(codebook[i]))
                    throw new FormatException($"SOG v2 {name}[{i}] is not finite.");
        }

        static Vector3 AxisSigns(SourceCoordinates coordinates)
        {
            if (!Enum.IsDefined(typeof(SourceCoordinates), coordinates))
                throw new ArgumentOutOfRangeException(nameof(coordinates));
            var (x, y, z) = GsplatUtils.AxisSigns(coordinates);
            return new Vector3(x, y, z);
        }

        static float ShSign(SourceCoordinates coordinates, int coefficient)
        {
            int band = coefficient < 3 ? 1 : coefficient < 8 ? 2 : 3;
            int bandStart = band * band - 1;
            return GsplatUtils.ShSign(coordinates, band, coefficient - bandStart);
        }

        static Quaternion DecodeSogQuaternion(byte r, byte g, byte b, byte mode)
        {
            const float sqrt2 = 1.4142135623730951f;
            float a = (r / 255f - 0.5f) * sqrt2;
            float c0 = (g / 255f - 0.5f) * sqrt2;
            float c1 = (b / 255f - 0.5f) * sqrt2;
            float missing = Mathf.Sqrt(Mathf.Max(0f, 1f - a * a - c0 * c0 - c1 * c1));
            return (mode - 252) switch
            {
                0 => new Quaternion(a, c0, c1, missing),
                1 => new Quaternion(missing, c0, c1, a),
                2 => new Quaternion(c0, missing, c1, a),
                3 => new Quaternion(c0, c1, missing, a),
                _ => throw new FormatException($"Invalid SOG v2 quaternion mode byte {mode}.")
            };
        }

        static float Lerp(float min, float max, float t) => min + (max - min) * t;

        static float Unlog(float value) => Mathf.Sign(value) * (Mathf.Exp(Mathf.Abs(value)) - 1f);

        // GPU pools, decode reservations and serialized pages must all price exactly the same planes.
        internal static int PointStride(int shDegree) => shDegree switch
        {
            0 => 24, 1 => 32, 2 => 48, 3 => 64, _ => throw new ArgumentOutOfRangeException(nameof(shDegree))
        };

        /// <summary>Returns the exact serialized page size, with checked wide arithmetic.</summary>
        public static int RequiredByteLength(int validCount, byte shDegree)
        {
            if (validCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(validCount));
            int stride = PointStride(shDegree);
            long byteLength = SogStreamPageHeaderCodec.HeaderSize + (long)validCount * stride;
            if (byteLength > int.MaxValue)
                throw new OverflowException("Serialized page exceeds the maximum managed span length.");
            return (int)byteLength;
        }

        /// <summary>Writes the canonical header before independent image dependency groups are packed.</summary>
        public static void WritePageHeader(PageKey key, int validCount, byte shDegree,
            bool antialiased, Span<byte> page)
        {
            int required = RequiredByteLength(validCount, shDegree);
            if (page.Length != required)
                throw new ArgumentException("Destination length must exactly match this page's serialized length.", nameof(page));
            var header = new SogStreamPageHeader(SogStreamPageHeader.CurrentLayoutVersion,
                key.FileIndex, key.PageInFile, checked((uint)validCount), shDegree, antialiased);
            SogStreamPageHeaderCodec.Write(header, page);
        }

        /// <summary>Writes a page header only when its valid count matches the shard's point range.</summary>
        public static void WritePageHeader(SogStreamShardHeader shard, PageKey key, int pageCapacity,
            int validCount, byte shDegree, bool antialiased, Span<byte> page)
        {
            if (shard == null)
                throw new ArgumentNullException(nameof(shard));
            int expectedCount = shard.ExpectedPagePointCount(key.PageInFile, pageCapacity);
            if (validCount != expectedCount)
                throw new FormatException("Page valid count does not match the SOG shard point range.");
            WritePageHeader(key, validCount, shDegree, antialiased, page);
        }

        /// <summary>Packs centers from paired position images while retaining only their decoded buffers.</summary>
        public static void PackCenters(PageKey key, int validCount, int pageCapacity,
            Func<uint, Vector3> readCenter, Span<byte> page)
        {
            if (readCenter == null)
                throw new ArgumentNullException(nameof(readCenter));
            SogStreamPageHeader header = ValidatePage(key, validCount, pageCapacity, page);
            int offset = SogStreamPageHeaderCodec.HeaderSize;
            for (int i = 0; i < validCount; i++)
            {
                Vector3 center = readCenter(SourceIndex(key, pageCapacity, i));
                if (!Finite(center))
                    throw new FormatException("A raw SOG point contains a non-finite center.");
                int pointOffset = offset + i * 12;
                WriteSingle(page, pointOffset, center.x);
                WriteSingle(page, pointOffset + 4, center.y);
                WriteSingle(page, pointOffset + 8, center.z);
            }
        }

        /// <summary>Packs core attributes from scale, rotation, and SH0 image dependencies.</summary>
        public static void PackCore(PageKey key, int validCount, int pageCapacity,
            SogStreamRawCoreReader readCore, Span<byte> page)
        {
            if (readCore == null)
                throw new ArgumentNullException(nameof(readCore));
            ValidatePage(key, validCount, pageCapacity, page);
            int offset = SogStreamPageHeaderCodec.HeaderSize + validCount * 12;
            for (int i = 0; i < validCount; i++)
            {
                readCore(SourceIndex(key, pageCapacity, i), out SogStreamRawCore core);
                if (!Finite(core.DcColor) || !Finite(core.LogScale) ||
                    !float.IsFinite(core.Rotation.x) || !float.IsFinite(core.Rotation.y) ||
                    !float.IsFinite(core.Rotation.z) || !float.IsFinite(core.Rotation.w))
                    throw new FormatException("A raw SOG point contains non-finite core attributes.");

                int pointOffset = offset + i * CoreStride;
                page[pointOffset] = SogStreamQuantization.EncodeDcColor(core.DcColor.x);
                page[pointOffset + 1] = SogStreamQuantization.EncodeDcColor(core.DcColor.y);
                page[pointOffset + 2] = SogStreamQuantization.EncodeDcColor(core.DcColor.z);
                page[pointOffset + 3] = core.ActivatedOpacity;
                EncodeRotation(core.Rotation, page.Slice(pointOffset + 4, 3));
                page[pointOffset + 7] = 0;
                page[pointOffset + 8] = SogStreamQuantization.EncodeSogLogScale(core.LogScale.x);
                page[pointOffset + 9] = SogStreamQuantization.EncodeSogLogScale(core.LogScale.y);
                page[pointOffset + 10] = SogStreamQuantization.EncodeSogLogScale(core.LogScale.z);
                page[pointOffset + 11] = 0;
            }
        }

        /// <summary>Packs optional SH planes from their own decoded image dependency group.</summary>
        public static void PackSh(PageKey key, int validCount, int pageCapacity,
            SogStreamRawShReader readSh, Span<byte> page)
        {
            if (readSh == null)
                throw new ArgumentNullException(nameof(readSh));
            SogStreamPageHeader header = ValidatePage(key, validCount, pageCapacity, page);
            if (header.ShDegree == 0)
                return;

            int sh1Offset = SogStreamPageHeaderCodec.HeaderSize + validCount * (12 + CoreStride);
            int sh2Offset = sh1Offset + (header.ShDegree >= 2 ? validCount * 8 : 0);
            int sh3Offset = sh2Offset + (header.ShDegree >= 3 ? validCount * 16 : 0);
            Span<float> shScratch = stackalloc float[45];
            int coefficientCount = header.ShDegree switch { 1 => 9, 2 => 24, 3 => 45, _ => 0 };
            for (int i = 0; i < validCount; i++)
            {
                Span<float> coefficients = shScratch.Slice(0, coefficientCount);
                readSh(SourceIndex(key, pageCapacity, i), coefficients);
                for (int coefficient = 0; coefficient < coefficients.Length; coefficient++)
                    if (!float.IsFinite(coefficients[coefficient]))
                        throw new FormatException("A raw SOG point contains a non-finite SH coefficient.");

                if (header.ShDegree >= 1)
                    PackSh1(coefficients.Slice(0, 9), page.Slice(sh1Offset + i * 8, 8));
                if (header.ShDegree >= 2)
                    PackSh2(coefficients.Slice(9, 15), page.Slice(sh2Offset + i * 16, 16));
                if (header.ShDegree >= 3)
                    PackSh3(coefficients.Slice(24, 21), page.Slice(sh3Offset + i * 16, 16));
            }
        }

        static SogStreamPageHeader ValidatePage(PageKey key, int validCount, int pageCapacity, Span<byte> page)
        {
            if (pageCapacity <= 0 || validCount <= 0 || validCount > pageCapacity)
                throw new ArgumentOutOfRangeException(nameof(validCount), "Valid page count must be in [1, pageCapacity].");
            if (!SogStreamPageHeaderCodec.TryRead(page, out SogStreamPageHeader header) ||
                header.FileIndex != key.FileIndex || header.PageInFile != key.PageInFile || header.ValidCount != (uint)validCount)
                throw new FormatException("Page header does not match the requested page key and valid count.");
            if (page.Length != RequiredByteLength(validCount, header.ShDegree))
                throw new FormatException("Page length does not match its header and layout.");
            SourceIndex(key, pageCapacity, validCount - 1);
            return header;
        }

        static uint SourceIndex(PageKey key, int pageCapacity, int localIndex)
        {
            ulong index = (ulong)key.PageInFile * (uint)pageCapacity + (uint)localIndex;
            if (index > uint.MaxValue)
                throw new OverflowException("Source point index exceeds the supported 32-bit shard range.");
            return (uint)index;
        }

        /// <summary>Packs one page, asking the caller for one decoded source point at a time.</summary>
        public static void PackPage(PageKey key, int validCount, int pageCapacity, byte shDegree,
            bool antialiased, SogStreamRawSplatReader readSplat, Span<byte> destination)
        {
            if (readSplat == null)
                throw new ArgumentNullException(nameof(readSplat));
            if (pageCapacity <= 0 || validCount <= 0 || validCount > pageCapacity)
                throw new ArgumentOutOfRangeException(nameof(validCount), "Valid page count must be in [1, pageCapacity].");

            int requiredLength = RequiredByteLength(validCount, shDegree);
            if (destination.Length != requiredLength)
                throw new ArgumentException("Destination length must exactly match this page's serialized length.", nameof(destination));

            var header = new SogStreamPageHeader(SogStreamPageHeader.CurrentLayoutVersion,
                key.FileIndex, key.PageInFile, checked((uint)validCount), shDegree, antialiased);
            SogStreamPageHeaderCodec.Write(header, destination);

            int centerOffset = SogStreamPageHeaderCodec.HeaderSize;
            int coreOffset = checked(centerOffset + validCount * 12);
            int sh1Offset = coreOffset + validCount * CoreStride;
            int sh2Offset = sh1Offset + (shDegree >= 1 ? validCount * 8 : 0);
            int sh3Offset = sh2Offset + (shDegree >= 2 ? validCount * 16 : 0);
            int shCoefficientCount = shDegree switch { 0 => 0, 1 => 9, 2 => 24, 3 => 45, _ => 0 };
            Span<float> shScratch = stackalloc float[45];

            for (int i = 0; i < validCount; i++)
            {
                Span<float> sh = shScratch.Slice(0, shCoefficientCount);
                readSplat(SourceIndex(key, pageCapacity, i), out SogStreamRawSplat splat, sh);
                Validate(splat, sh);

                int position = centerOffset + i * 12;
                WriteSingle(destination, position, splat.Center.x);
                WriteSingle(destination, position + 4, splat.Center.y);
                WriteSingle(destination, position + 8, splat.Center.z);

                int core = coreOffset + i * CoreStride;
                destination[core] = SogStreamQuantization.EncodeDcColor(splat.DcColor.x);
                destination[core + 1] = SogStreamQuantization.EncodeDcColor(splat.DcColor.y);
                destination[core + 2] = SogStreamQuantization.EncodeDcColor(splat.DcColor.z);
                destination[core + 3] = splat.ActivatedOpacity;
                EncodeRotation(splat.Rotation, destination.Slice(core + 4, 3));
                destination[core + 7] = 0;
                destination[core + 8] = SogStreamQuantization.EncodeSogLogScale(splat.LogScale.x);
                destination[core + 9] = SogStreamQuantization.EncodeSogLogScale(splat.LogScale.y);
                destination[core + 10] = SogStreamQuantization.EncodeSogLogScale(splat.LogScale.z);
                destination[core + 11] = 0;

                if (shDegree >= 1)
                    PackSh1(sh.Slice(0, 9), destination.Slice(sh1Offset + i * 8, 8));
                if (shDegree >= 2)
                    PackSh2(sh.Slice(9, 15), destination.Slice(sh2Offset + i * 16, 16));
                if (shDegree >= 3)
                    PackSh3(sh.Slice(24, 21), destination.Slice(sh3Offset + i * 16, 16));
            }
        }

        static void Validate(in SogStreamRawSplat splat, Span<float> sh)
        {
            if (!Finite(splat.Center) || !Finite(splat.DcColor) || !Finite(splat.LogScale) ||
                !float.IsFinite(splat.Rotation.x) || !float.IsFinite(splat.Rotation.y) ||
                !float.IsFinite(splat.Rotation.z) || !float.IsFinite(splat.Rotation.w))
                throw new FormatException("A raw SOG point contains non-finite attributes.");
            for (int i = 0; i < sh.Length; i++)
                if (!float.IsFinite(sh[i]))
                    throw new FormatException("A raw SOG point contains a non-finite SH coefficient.");
        }

        static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

        static void EncodeRotation(Quaternion rotation, Span<byte> output)
        {
            float norm = Mathf.Sqrt(rotation.x * rotation.x + rotation.y * rotation.y +
                                    rotation.z * rotation.z + rotation.w * rotation.w);
            if (norm <= 1e-20f)
                throw new FormatException("A raw SOG point contains a zero-length rotation.");
            float x = rotation.x / norm;
            float y = rotation.y / norm;
            float z = rotation.z / norm;
            float w = rotation.w / norm;
            if (w < 0f)
            {
                x = -x;
                y = -y;
                z = -z;
                w = -w;
            }

            double theta = 2.0 * Math.Acos(Math.Max(0.0, Math.Min(1.0, w)));
            float axisLength = Mathf.Sqrt(x * x + y * y + z * z);
            if (axisLength < 1e-6f)
            {
                x = 1f;
                y = 0f;
                z = 0f;
            }
            else
            {
                x /= axisLength;
                y /= axisLength;
                z /= axisLength;
            }

            float sum = Math.Abs(x) + Math.Abs(y) + Math.Abs(z);
            float u = x / sum;
            float v = y / sum;
            if (z < 0f)
            {
                float oldU = u;
                u = (1f - Math.Abs(v)) * (u > 0f ? 1f : -1f);
                v = (1f - Math.Abs(oldU)) * (v > 0f ? 1f : -1f);
            }

            output[0] = (byte)Math.Round((u * 0.5 + 0.5) * 255.0, MidpointRounding.ToEven);
            output[1] = (byte)Math.Round((v * 0.5 + 0.5) * 255.0, MidpointRounding.ToEven);
            output[2] = (byte)Math.Round(theta * (255.0 / Math.PI), MidpointRounding.ToEven);
        }

        static void PackSh1(ReadOnlySpan<float> coefficients, Span<byte> output)
        {
            ulong bits = 0;
            for (int i = 0; i < 9; i++)
                bits |= (ulong)SogStreamQuantization.EncodeSigned(coefficients[i], 63) << (i * 7);
            for (int i = 0; i < 8; i++)
                output[i] = (byte)(bits >> (i * 8));
        }

        static void PackSh2(ReadOnlySpan<float> coefficients, Span<byte> output)
        {
            for (int i = 0; i < 15; i++)
                output[i] = SogStreamQuantization.EncodeSigned(coefficients[i], 127);
            output[15] = 0;
        }

        static void PackSh3(ReadOnlySpan<float> coefficients, Span<byte> output)
        {
            ulong low = 0;
            ulong high = 0;
            for (int i = 0; i < 21; i++)
            {
                ulong value = SogStreamQuantization.EncodeSigned(coefficients[i], 31);
                int bit = i * 6;
                if (bit < 64)
                {
                    low |= value << bit;
                    if (bit > 58)
                        high |= value >> (64 - bit);
                }
                else
                {
                    high |= value << (bit - 64);
                }
            }

            for (int i = 0; i < 8; i++)
            {
                output[i] = (byte)(low >> (i * 8));
                output[i + 8] = (byte)(high >> (i * 8));
            }
        }

        static void WriteSingle(Span<byte> destination, int offset, float value)
        {
            int bits = BitConverter.SingleToInt32Bits(value);
            SogStreamPageHeaderCodec.WriteUInt32(destination, offset, unchecked((uint)bits));
        }
    }
}
