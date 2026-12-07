// Copyright (c) 2025 Yize Wu
// SPDX-License-Identifier: MIT

using System;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Gsplat
{
    public static class GsplatUtils
    {
        public const string k_PackagePath = "Packages/com.arloopa.unitysplats/";
        public static readonly Version k_Version = new("2.2.0");
        internal static readonly Version k_SettingsVersion = new("1.5.0");
        public const string k_VertexTextureKeyword = "GSPLAT_VERTEX_TEXTURES";
        public const string k_VertexBufferKeyword = "GSPLAT_VERTEX_BUFFERS";
        public const string k_OrderBufferKeyword = "GSPLAT_ORDER_BUFFER";

        /// <summary>
        /// Unity Web players run managed code on one thread, so the portable sorter must execute
        /// synchronously there. Native players retain the asynchronous background sort.
        /// </summary>
        public static bool SupportsBackgroundCpuSort
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return false;
#else
                return true;
#endif
            }
        }

        /// <summary>
        /// GLES drivers are inconsistent about vertex-stage SSBO support. Some report zero slots;
        /// others report slots but reject Unity's BufferBlock binding locations during linking.
        /// Use the portable sampled-texture draw path on Unity Web and all GLES devices. OpenGL
        /// Core only needs it when the driver reports no vertex-stage slots.
        /// </summary>
        public static bool UseVertexDataTextures
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return true;
#else
                GraphicsDeviceType type = SystemInfo.graphicsDeviceType;
                return type == GraphicsDeviceType.OpenGLES3 ||
                       (type == GraphicsDeviceType.OpenGLCore &&
                        SystemInfo.maxComputeBufferInputsVertex <= 0);
#endif
            }
        }

        /// <summary>
        /// Whether draw order uses a StructuredBuffer while splat data remains in sampled
        /// textures. WebGPU uses this mixed path so the CPU sorter can upload only visible IDs.
        /// </summary>
        public static bool UseOrderBuffer =>
            UsesOrderBuffer(SystemInfo.graphicsDeviceType, SystemInfo.maxComputeBufferInputsVertex);

        /// <summary>
        /// WebGPU devices can expose no vertex-stage storage buffers (for example in WebGPU
        /// compatibility mode). Those keep the RGBA8 order texture so splats still render.
        /// </summary>
        internal static bool UsesOrderBuffer(GraphicsDeviceType type, int vertexBufferInputs) =>
            type == GraphicsDeviceType.WebGPU && vertexBufferInputs > 0;

        /// <summary>Graphics APIs accept at most this many thread groups per dispatch dimension.</summary>
        internal const uint k_MaxDispatchGroupsPerDimension = 65535;

        /// <summary>
        /// Unity's Mono runtime rejects any single managed array of 4 GiB or more, regardless of
        /// free memory. Stay a little below that so array headers still fit.
        /// </summary>
        internal const long k_MaxManagedArrayBytes = (4L << 30) - (64L << 10);

        static readonly int k_dispatchRowThreads = Shader.PropertyToID("_GsplatDispatchRowThreads");

        /// <summary>
        /// Splits a 1D launch of <paramref name="threadCount"/> threads into a 2D grid of thread
        /// groups that stays within <see cref="k_MaxDispatchGroupsPerDimension"/> per dimension.
        /// Kernels recover the linear index with <c>GsplatDispatchIndex</c> from GsplatDispatch.hlsl.
        /// Returns (0, 0) when there is no work.
        /// </summary>
        internal static Vector2Int DispatchGrid(uint threadCount, uint groupSize, out uint rowThreads)
        {
            uint groups = DivRoundUp(threadCount, groupSize);
            uint rows = DivRoundUp(groups, k_MaxDispatchGroupsPerDimension);
            uint columns = rows == 0 ? 0 : DivRoundUp(groups, rows);
            rowThreads = columns * groupSize;
            return new Vector2Int((int)columns, (int)rows);
        }

        /// <summary>Dispatches one thread per element, past the 65,535-group limit when needed.</summary>
        internal static void Dispatch1D(CommandBuffer cmd, ComputeShader shader, int kernel, uint threadCount,
            uint groupSize = 256)
        {
            Vector2Int grid = DispatchGrid(threadCount, groupSize, out uint rowThreads);
            if (grid.x == 0)
                return;
            cmd.SetComputeIntParam(shader, k_dispatchRowThreads, (int)rowThreads);
            cmd.DispatchCompute(shader, kernel, grid.x, grid.y, 1);
        }

        /// <inheritdoc cref="Dispatch1D(CommandBuffer, ComputeShader, int, uint, uint)"/>
        internal static void Dispatch1D(ComputeShader shader, int kernel, uint threadCount, uint groupSize = 256)
        {
            Vector2Int grid = DispatchGrid(threadCount, groupSize, out uint rowThreads);
            if (grid.x == 0)
                return;
            shader.SetInt(k_dispatchRowThreads, (int)rowThreads);
            shader.Dispatch(kernel, grid.x, grid.y, 1);
        }

        /// <summary>Rounds an element count up to whole instances without float rounding.</summary>
        internal static int InstanceCount(uint elementCount, uint instanceSize) =>
            (int)DivRoundUp(elementCount, Math.Max(1u, instanceSize));

        /// <summary>
        /// Throws a clear error, instead of Mono's bare OutOfMemoryException, when one managed
        /// array would reach the 4 GiB per-array limit.
        /// </summary>
        internal static void EnsureManagedArrayFits(long elementCount, int elementBytes, string description,
            string remedy)
        {
            long bytes = elementCount * elementBytes;
            if (elementCount <= int.MaxValue && bytes <= k_MaxManagedArrayBytes)
                return;
            throw new NotSupportedException(
                $"{description} needs {bytes / (double)(1L << 30):F2} GiB in one array, but Unity can allocate " +
                $"at most 4 GiB per array. {remedy}");
        }

        /// <summary>
        /// Returns <paramref name="elementCount"/> as a GraphicsBuffer count, or throws a clear error
        /// when the buffer would exceed this device's maximum buffer size.
        /// </summary>
        internal static int CheckedGraphicsBufferCount(long elementCount, int stride, string description,
            string remedy)
        {
            if (elementCount > int.MaxValue)
                throw new NotSupportedException(
                    $"{description} needs {elementCount:N0} GPU buffer elements, above the " +
                    $"{int.MaxValue:N0}-element limit. {remedy}");
            long bytes = elementCount * stride;
            long maxBytes = SystemInfo.maxGraphicsBufferSize;
            if (maxBytes > 0 && bytes > maxBytes)
                throw new NotSupportedException(
                    $"{description} needs a {bytes / 1048576.0:N0} MB GPU buffer, but " +
                    $"{SystemInfo.graphicsDeviceName} allows at most {maxBytes / 1048576.0:N0} MB per buffer. {remedy}");
            return (int)elementCount;
        }

        // Active scene objects in no particular order. Unity 6000.6 deprecates the
        // FindObjectsSortMode overloads; older versions lack the replacement overload.
        internal static T[] FindActiveObjects<T>() where T : UnityEngine.Object =>
#if UNITY_6000_6_OR_NEWER
            UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude);
#else
            UnityEngine.Object.FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#endif

        public static Texture2D CreateVertexDataTexture(int pixelCount, GraphicsFormat format, string name)
        {
            if (pixelCount <= 0)
                return null;
            if (!SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.Sample))
                throw new NotSupportedException(
                    $"{SystemInfo.graphicsDeviceName} cannot sample {format} textures required by the portable gsplat fallback.");

            int maxSize = Math.Max(1, SystemInfo.maxTextureSize);
            int width = Math.Min(maxSize, pixelCount);
            int height = checked((pixelCount + width - 1) / width);
            if (height > maxSize)
                throw new NotSupportedException(
                    $"The gsplat needs {pixelCount:N0} texture elements, exceeding this device's {maxSize}x{maxSize} texture limit.");

            return new Texture2D(width, height, format, TextureCreationFlags.None)
            {
                name = name,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 0,
                hideFlags = HideFlags.DontSave
            };
        }

        public static void UploadVertexDataTexture<T>(Texture2D texture, T[] source, int sourceCount,
            int valuesPerPixel = 1, bool makeNoLongerReadable = true) where T : struct
        {
            if (!texture) throw new ArgumentNullException(nameof(texture));
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (sourceCount < 0 || sourceCount > source.Length)
                throw new ArgumentOutOfRangeException(nameof(sourceCount));

            int capacity = checked(texture.width * texture.height * valuesPerPixel);
            if (sourceCount > capacity)
                throw new ArgumentException("Source data exceeds the texture capacity.", nameof(source));

            T[] upload = source;
            if (sourceCount != capacity || source.Length != capacity)
            {
                upload = new T[capacity];
                Array.Copy(source, upload, sourceCount);
            }

            texture.SetPixelData(upload, 0);
            texture.Apply(false, makeNoLongerReadable);
        }

        /// <summary>
        /// Encodes one uint into an RGBA8 UNorm texel. RGBA8 sampling is available on GLES3
        /// devices that reject R32/RG32/RGBA32 integer textures in vertex shaders.
        /// </summary>
        public static Color32 PackVertexTextureUInt(uint value) => new(
            (byte)value,
            (byte)(value >> 8),
            (byte)(value >> 16),
            (byte)(value >> 24));

        public static void UploadVertexUIntTexture(Texture2D texture, uint[] source,
            bool makeNoLongerReadable = true)
        {
            if (!texture) throw new ArgumentNullException(nameof(texture));
            if (source == null) throw new ArgumentNullException(nameof(source));
            int capacity = checked(texture.width * texture.height);
            if (source.Length > capacity)
                throw new ArgumentException("Source data exceeds the texture capacity.", nameof(source));

            var packed = new Color32[capacity];
            for (int i = 0; i < source.Length; ++i)
                packed[i] = PackVertexTextureUInt(source[i]);
            UploadVertexDataTexture(texture, packed, packed.Length, 1, makeNoLongerReadable);
        }

        public static void UploadVertexUInt4Texture(Texture2D texture, uint4[] source,
            bool makeNoLongerReadable = true)
        {
            if (!texture) throw new ArgumentNullException(nameof(texture));
            if (source == null) throw new ArgumentNullException(nameof(source));
            int valueCount = checked(source.Length * 4);
            int capacity = checked(texture.width * texture.height);
            if (valueCount > capacity)
                throw new ArgumentException("Source data exceeds the texture capacity.", nameof(source));

            var packed = new Color32[capacity];
            for (int i = 0; i < source.Length; ++i)
            {
                int offset = i * 4;
                uint4 value = source[i];
                packed[offset] = PackVertexTextureUInt(value.x);
                packed[offset + 1] = PackVertexTextureUInt(value.y);
                packed[offset + 2] = PackVertexTextureUInt(value.z);
                packed[offset + 3] = PackVertexTextureUInt(value.w);
            }
            UploadVertexDataTexture(texture, packed, packed.Length, 1, makeNoLongerReadable);
        }

        public static void DestroyRuntimeTexture(Texture2D texture)
        {
            if (!texture) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(texture);
            else UnityEngine.Object.DestroyImmediate(texture);
        }

        // radix sort etc. friendly, see http://stereopsis.com/radix.html
        public static uint FloatToSortableUint(float f)
        {
            uint fu = math.asuint(f);
            uint mask = (uint)(-((int)(fu >> 31)) | 0x80000000);
            return fu ^ mask;
        }

        public static float SortableUintToFloat(uint v)
        {
            uint mask = ((v >> 31) - 1) | 0x80000000u;
            return math.asfloat(v ^ mask);
        }

        /// <summary>
        /// Convert float ranging between -1..1 to a -127..127 sint8
        /// </summary>
        public static sbyte FloatToSByte(float x)
        {
            return (sbyte)Math.Max(-127.0, Math.Min(127.0, Math.Round(x * 127.0)));
        }

        /// <summary>
        /// Convert float ranging between 0..1 to a 0..255 uint8
        /// </summary>
        public static byte FloatToByte(float x)
        {
            return (byte)Math.Max(0.0, Math.Min(255.0, Math.Round(x * 255.0)));
        }

        public static float Sigmoid(float x)
        {
            return 1.0f / (1.0f + Mathf.Exp(-x));
        }

        public const int k_PlyPropertyCountNoSH = 17;

        public static byte CalcSHBandsFromPropertyCount(int propertyCount)
        {
            return CalcSHBandsFromSHPropertyCount(propertyCount - k_PlyPropertyCountNoSH);
        }

        public static byte CalcSHBandsFromSHPropertyCount(int shPropertyCount)
        {
            return (byte)(Math.Sqrt((shPropertyCount + 3) / 3) - 1);
        }

        public static int SHBandsToCoefficientCount(byte shBands)
        {
            return (shBands + 1) * (shBands + 1) - 1;
        }

        public static Bounds CalcWorldBounds(Bounds localBounds, Transform transform)
        {
            var localCenter = localBounds.center;
            var localExtents = localBounds.extents;

            var localCorners = new[]
            {
                localCenter + new Vector3(localExtents.x, localExtents.y, localExtents.z),
                localCenter + new Vector3(localExtents.x, localExtents.y, -localExtents.z),
                localCenter + new Vector3(localExtents.x, -localExtents.y, localExtents.z),
                localCenter + new Vector3(localExtents.x, -localExtents.y, -localExtents.z),
                localCenter + new Vector3(-localExtents.x, localExtents.y, localExtents.z),
                localCenter + new Vector3(-localExtents.x, localExtents.y, -localExtents.z),
                localCenter + new Vector3(-localExtents.x, -localExtents.y, localExtents.z),
                localCenter + new Vector3(-localExtents.x, -localExtents.y, -localExtents.z)
            };

            var worldBounds = new Bounds(transform.TransformPoint(localCorners[0]), Vector3.zero);
            for (var i = 1; i < 8; i++)
                worldBounds.Encapsulate(transform.TransformPoint(localCorners[i]));

            return worldBounds;
        }

        public static uint DivRoundUp(uint x, uint y) => (x + y - 1) / y;

        // ─── Coordinate-frame conversion helpers ─────────────────────────────────

        /// <summary>
        /// Decomposes <paramref name="src"/> into per-axis sign flips relative to Unity (RUF).
        /// xSign = −1 for Left frames, ySign = −1 for Down frames, zSign = −1 for Back frames.
        /// Unspecified defaults to RUB (the standard 3DGS / SPZ convention).
        /// </summary>
        public static (float xSign, float ySign, float zSign) AxisSigns(SourceCoordinates src)
        {
            if (src == SourceCoordinates.Unspecified) src = SourceCoordinates.RUB;
            bool left = src is SourceCoordinates.LDB or SourceCoordinates.LUB
                             or SourceCoordinates.LDF or SourceCoordinates.LUF;
            bool down = src is SourceCoordinates.LDB or SourceCoordinates.RDB
                             or SourceCoordinates.LDF or SourceCoordinates.RDF;
            bool back = src is SourceCoordinates.LDB or SourceCoordinates.RDB
                             or SourceCoordinates.LUB or SourceCoordinates.RUB;
            return (left ? -1f : 1f, down ? -1f : 1f, back ? -1f : 1f);
        }

        /// <summary>
        /// Returns the sign to apply to SH band <paramref name="band"/> coefficient at
        /// band-local index <paramref name="k"/> when converting from <paramref name="src"/> to Unity.
        /// The total sign is the product of each applicable single-axis sign:
        /// <list type="bullet">
        ///   <item>Flip Z: negate odd k  (parity from (−1)^k = (−1)^(l+m))</item>
        ///   <item>Flip Y: negate k &lt; band  (sin-φ terms, m &lt; 0)</item>
        ///   <item>Flip X: sign = (−1)^(k−l) for k&gt;l, 1 for k=l, (−1)^(l−k+1) for k&lt;l</item>
        /// </list>
        /// </summary>
        public static float ShSign(SourceCoordinates src, int band, int k)
        {
            var (xs, ys, zs) = AxisSigns(src);
            float sign = 1f;
            if (xs < 0) sign *= ShSignX(band, k);
            if (ys < 0) sign *= ShSignY(band, k);
            if (zs < 0) sign *= ShSignZ(band, k);
            return sign;
        }

        // Real SH sign under X-flip (φ → π−φ):
        //   m > 0 (k > l): (−1)^(k−l)
        //   m = 0 (k = l): 1
        //   m < 0 (k < l): (−1)^(l−k+1)
        static float ShSignX(int l, int k)
        {
            if (k == l) return 1f;
            int power = k > l ? k - l : l - k + 1;
            return (power & 1) == 1 ? -1f : 1f;
        }

        // Real SH sign under Y-flip (φ → −φ): negate sin-φ terms, i.e. m < 0 (k < l).
        static float ShSignY(int l, int k) => k < l ? -1f : 1f;

        // Real SH sign under Z-flip (θ → π−θ): negate when (−1)^(l+m) = (−1)^k is odd.
        static float ShSignZ(int l, int k) => (k & 1) == 1 ? -1f : 1f;
    }
}
