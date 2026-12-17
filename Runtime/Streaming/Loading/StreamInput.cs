// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using unity.libwebp;
using unity.libwebp.Interop;

namespace Gsplat.Streaming
{
    internal struct RgbaOwner : IDisposable
    {
        internal NativeArray<byte> Bytes;
        internal readonly int Width, Height;

        internal RgbaOwner(NativeArray<byte> bytes, int width, int height)
        {
            Bytes = bytes;
            Width = width;
            Height = height;
        }

        internal RgbaOwner(int width, int height)
        {
            Width = width;
            Height = height;
            Bytes = new NativeArray<byte>(checked(width * height * 4), Allocator.Persistent,
                NativeArrayOptions.UninitializedMemory);
        }

        // URI buffers may be larger than the actual response. Never expose the unwritten tail to libwebp.
        internal static unsafe (int width, int height) Dimensions(NativeArray<byte> bytes, int length)
        {
            int w, h;
            if (length <= 0 || length > bytes.Length ||
                NativeLibwebp.WebPGetInfo((byte*)bytes.GetUnsafeReadOnlyPtr(), (UIntPtr)(uint)length, &w, &h) == 0 ||
                w <= 0 || h <= 0 || w > 16383 || h > 16383 || (long)w * h * 4 > LocalStreamSource.MaxRgbaBytes)
                throw new InvalidDataException("The WebP image is invalid or exceeds the decode limit.");
            return (w, h);
        }

        internal unsafe SogStreamRgbaImage View =>
            new(new ReadOnlySpan<byte>(Bytes.GetUnsafeReadOnlyPtr(), Bytes.Length), Width, Height, false);

        public void Dispose()
        {
            if (Bytes.IsCreated) Bytes.Dispose();
        }
    }

    // The source owns exactly one active container. The ledger can exchange it for another
    // container only after joining the worker. No page or graphics resource borrows these bytes.
    internal sealed class StreamInput
    {
        internal readonly RgbaOwner?[] Planes = new RgbaOwner?[7];
        internal SogStreamShardHeader Header;
        internal UriStreamSource.Payload Block;
        internal int Index = -1;
        internal long PlaneBytes;

        internal StreamReadUnit? Verified => Index < 0 ? null :
            Block != null ? new StreamReadUnit(StreamReadKind.BakedBlock, Index) :
            Header != null && PlaneBytes > 0 ? StreamReadUnit.Raw(Index) : (StreamReadUnit?)null;

        // Include array/object headers, alignment and the bounded legacy LUTs. Charge shared
        // codebooks conservatively even if the metadata FIFO retains a second reference.
        internal long Charge
        {
            get
            {
                if (Block != null) return Block.Capacity + 256L;
                var h = Header;
                if (h == null) return 0;
                long strings = Length(h.Model) + Length(h.ScalesFile) + Length(h.QuatsFile) + Length(h.Sh0File);
                foreach (string file in h.MeansFiles) strings += Length(file);
                if (h.ShFiles != null)
                    foreach (string file in h.ShFiles) strings += Length(file);
                return PlaneBytes + 4096L + (h.Legacy == null ? 0 : 8192) + 2L * strings +
                    4L * (h.ScaleCodebook.Length + h.Sh0Codebook.Length + h.ShCodebook.Length);
            }
        }

        static long Length(string value) => value?.Length ?? 0;

        internal void ReleaseThrough(int end)
        {
            for (int i = 0; i < end; ++i)
            {
                if (!(Planes[i] is RgbaOwner plane)) continue;
                PlaneBytes -= plane.Bytes.Length;
                plane.Dispose();
                Planes[i] = null;
            }
        }

        internal void Clear()
        {
            ReleaseThrough(Planes.Length);
            Block?.Dispose();
            Block = null;
            Header = null;
            Index = -1;
        }
    }

    // A source instance is never shared by sessions. A new open, even of the same URL,
    // always receives a distinct identity and cannot borrow an older generation.
    internal interface IStreamInputSource
    {
        /// <summary>Exclusive container. Exchange only on the Unity thread between completed jobs.</summary>
        StreamInput Active { get; set; }
        /// <summary>Starts one bounded borrow after successful slot acquisition.</summary>
        void BeginWave(StreamReadUnit unit, bool hasMore, long waveBudget);
        /// <summary>Releases the active container after its final reader exits.</summary>
        void EndReadRun();
    }
}
