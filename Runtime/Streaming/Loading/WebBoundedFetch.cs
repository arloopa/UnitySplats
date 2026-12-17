// SPDX-License-Identifier: MIT

#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
using Unity.Collections.LowLevel.Unsafe;

namespace Gsplat.Streaming
{
    /// <summary>Browser-only transport for bounded P3 bytes. The existing raw legacy UWR entry is not involved.</summary>
    internal static class WebBoundedFetch
    {
        [DllImport("__Internal", EntryPoint = "GsplatBoundedFetchBegin")]
        static extern int Start(string address, System.IntPtr destination, int maximum);

        [DllImport("__Internal", EntryPoint = "GsplatBoundedFetchStateCode")]
        internal static extern int State(int request);

        [DllImport("__Internal", EntryPoint = "GsplatBoundedFetchLength")]
        internal static extern int Length(int request);

        [DllImport("__Internal", EntryPoint = "GsplatBoundedFetchHttpStatus")]
        internal static extern int Status(int request);

        [DllImport("__Internal", EntryPoint = "GsplatBoundedFetchEnd")]
        internal static extern void End(int request);

        // Lifetime is owned by one FetchBrowser call. JS End first invalidates every late callback,
        // so cancellation can dispose the page without a detached promise writing fixed-size chunks.
        internal static unsafe int Begin(string address, UriStreamSource.Payload payload) =>
            Start(address, (System.IntPtr)payload.Bytes.GetUnsafePtr(), payload.Capacity);
    }
}
#endif
