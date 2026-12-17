// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using unity.libwebp;

namespace Gsplat.Streaming
{
    internal sealed class LocalStreamSource : IRawStreamInput
    {
        internal const int MaxCatalogBytes = 4 * 1024 * 1024;
        internal const int MaxMetadataBytes = 256 * 1024;
        internal const int MaxImageBytes = 8 * 1024 * 1024;
        internal const int MaxRgbaBytes = 8 * 1024 * 1024;

        readonly string m_root;
        internal LocalStreamSource(string manifest)
        {
            if (string.IsNullOrWhiteSpace(manifest) || !Path.IsPathFullyQualified(manifest))
                throw new ArgumentException("A fully qualified local lod-meta.json path is required.");
            string fullPath = Path.GetFullPath(manifest);
            m_root = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(m_root) || Path.GetFileName(fullPath) != "lod-meta.json")
                throw new ArgumentException("The local SOG entry must be named lod-meta.json.");
        }

        // Resolve within the dataset rather than accepting host-specific aliases for the same shard.
        string Resolve(string reference) => StreamLocation.UnderDirectory(m_root, reference);

        /// <inheritdoc/>
        public NativeArray<byte> Read(string relativeName, int maximum, CancellationToken ct) =>
            ReadFile(Resolve(relativeName), maximum, ct);

        /// <inheritdoc/>
        public void Dispose() { }

        static unsafe NativeArray<byte> ReadFile(string path, int maxBytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RejectReparsePoints(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = file.Length;
            if (length <= 0 || length > maxBytes)
                throw new InvalidDataException("The stream entry is empty or exceeds its byte limit.");

            var raw = new NativeArray<byte>((int)length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                var span = new Span<byte>(raw.GetUnsafePtr(), raw.Length);
                while (!span.IsEmpty)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = file.Read(span.Slice(0, Math.Min(span.Length, 64 * 1024)));
                    if (read == 0)
                        throw new EndOfStreamException("The stream entry changed while it was being read.");
                    span = span.Slice(read);
                }

                if (file.ReadByte() != -1)
                    throw new InvalidDataException("The stream entry grew while it was being read.");
                return raw;
            }
            catch
            {
                raw.Dispose();
                throw;
            }
        }

        internal static void RejectReparsePoints(string path)
        {
            // From the root down, so no intermediate lookup traverses an already detected link.
            string parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                RejectReparsePoints(parent);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A local stream entry traverses a symbolic link or reparse point.");
        }

        internal static unsafe NativeArray<byte> DecodeWebp(NativeArray<byte> encoded, CancellationToken ct,
            out int width, out int height, LocalStreamPageReader borrower)
        {
            var input = (byte*)encoded.GetUnsafeReadOnlyPtr();
            var size = new UIntPtr((uint)encoded.Length);
            var (w, h) = RgbaOwner.Dimensions(encoded, encoded.Length);

            // Keep the validated dimensions and the native decode in the same call. A
            // runtime borrower can drop completed groups before the output is allocated.
            borrower.CheckPeak(encoded.Length + 4L * w * h);
            width = w;
            height = h;
            ct.ThrowIfCancellationRequested();
            var pixels = new NativeArray<byte>(w * h * 4, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            try
            {
                var output = (byte*)pixels.GetUnsafePtr();
                if (NativeLibwebp.WebPDecodeRGBAInto(input, size, output, new UIntPtr((uint)pixels.Length), w * 4) != output)
                    throw new InvalidDataException("The SOG WebP image could not be decoded.");
                ct.ThrowIfCancellationRequested();
                return pixels;
            }
            catch
            {
                pixels.Dispose();
                throw;
            }
        }
    }
}
