// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.Networking;

namespace Gsplat.Streaming
{
    /// <summary>Fetches a resolved streamed source on Unity's main thread; Web Players use the bounded browser transport.</summary>
    internal sealed partial class UriStreamSource
    {
        const int ReceiveBufferBytes = 64 * 1024;
        static readonly Unity.Profiling.ProfilerMarker s_receive = new("Gsplat.Stream.ReceiveChunk");
#if UNITY_EDITOR || GSPLAT_LOD_ACCEPTANCE
        internal readonly bool TrackReads = true;
#else
        // Capture the diagnostic setting once. Never query a Unity asset from a worker or per packet.
        internal readonly bool TrackReads;
#endif
#if UNITY_EDITOR
        internal int LastPreparationThread { get; private set; }
#endif
        internal long FetchTicks, WorkerWaitTicks, UnityWaitTicks;
        internal int BudgetDeferrals;
        internal long DecodeTicks, RejectedPeak, RejectedLimit;
        internal long Attempts, ResponseBytes, Decodes, BlockChecks, Reuses, BudgetDrops, PeakBuffers, CompactBytes;
        internal long OpenBytes, OpenAttempts, Retries, FailedBytes;
        internal void MarkOpened()
        {
            OpenBytes = ResponseBytes;
            OpenAttempts = Attempts;
        }
        RawStreamHeaderCache m_headers;
        readonly Uri m_manifest;
        internal StreamPreparationBudget Preparation;
        internal bool PrepareOnWorker { get; private set; }

        // Thread affinity describes the outer request, which must never be joined on the Unity
        // thread. A single serial CPU stage can still run off-thread with parallel decode disabled.
        internal void BindPreparation(StreamPreparationBudget budget)
        {
            PrepareOnWorker = GsplatDecodeOptions.ThreadingAvailable;
            Preparation = PrepareOnWorker ? null : budget;
        }

        int PreparationFrame
        {
            get
            {
#if UNITY_EDITOR
                if (m_editorNextUpdate != null) return Preparation.PreviewFrame;
#endif
                return Time.frameCount;
            }
        }

        internal bool TryPrepare(bool hashing = false)
        {
            if (Preparation == null || Preparation.TryBegin(this, PreparationFrame, hashing)) return true;
            if (TrackReads) ++BudgetDeferrals;
            return false;
        }

        internal long Timestamp => TrackReads ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // Measure the actual continuation. Wrapping the switch in an async helper could
        // marshal its caller back to Unity instead of keeping the CPU stage on the worker.
        internal void RecordDispatch(long queued)
        {
#if UNITY_EDITOR
            LastPreparationThread = Thread.CurrentThread.ManagedThreadId;
#endif
            if (TrackReads) Interlocked.Add(ref WorkerWaitTicks, Timestamp - queued);
        }

        readonly Func<CancellationToken, Task> m_editorNextUpdate;
        UnityWebRequest m_liveRequest;
#if UNITY_WEBGL && !UNITY_EDITOR
        int m_browserRequest;
#else
        // A session runs one transfer at a time. Only the handler borrows this array;
        // completed payloads own their native bytes and may outlive the next request.
        byte[] m_receiveBuffer;
#endif

        internal UriStreamSource(Uri manifest, Func<CancellationToken, Task> editorNextUpdate)
        {
            m_manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            m_editorNextUpdate = editorNextUpdate;
#if !UNITY_EDITOR && !GSPLAT_LOD_ACCEPTANCE
            var settings = GsplatSettings.LoadExisting();
            TrackReads = settings && settings.ShowDebugLog;
#endif
        }

        internal void Abort()
        {
            // Cancellation may arrive from another thread; only the Unity-thread close pump can Abort.
            if (m_liveRequest != null && !m_liveRequest.isDone) m_liveRequest.Abort();
#if UNITY_WEBGL && !UNITY_EDITOR
            if (m_browserRequest != 0) WebBoundedFetch.End(m_browserRequest);
#endif
        }

        internal async Task YieldAsync(CancellationToken ct)
        {
            if (m_editorNextUpdate != null)
                await m_editorNextUpdate(ct);
            else
                await Awaitable.NextFrameAsync();
            ct.ThrowIfCancellationRequested();
        }

        Uri Resource(string reference) => ResolveResource(m_manifest, reference);

        // References in SOG are literal filenames, not URLs. Escaping each canonical segment prevents
        // aliases and query forwarding; Android's jar: StreamingAssets is not a hierarchical base URI.
        internal static Uri ResolveResource(Uri manifest, string reference)
        {
            string relative = StreamLocation.Escape(reference);
            if (manifest.Scheme == "jar")
            {
                string absolute = manifest.AbsoluteUri;
                return new Uri(absolute.Substring(0, absolute.LastIndexOf('/') + 1) + relative);
            }
            return new Uri(manifest, relative);
        }

        internal Task<string> ReadCatalogAsync(CancellationToken ct) =>
            ReadTextAsync(m_manifest, LocalStreamSource.MaxCatalogBytes, ct);

        internal async Task<SogStreamShardHeader> ReadHeaderAsync(StreamCatalog catalog, int file, CancellationToken ct)
        {
            // The catalog and coarse floor can be built by a worker. Each URI request
            // still starts from Unity, including optional SH layout probes.
            if (PrepareOnWorker) await Awaitable.MainThreadAsync();
            var header = await ReadMetadataAsync(catalog, file, ct);
            if (header.ShDegree < 0)
            {
                string path = catalog.Filenames[file];
                string directory = path.Substring(0, path.LastIndexOf('/') + 1);
                using var encoded = await FetchAsync(Resource(directory + StreamCatalog.NormalizeReference(header.ShFiles[0])),
                    LocalStreamSource.MaxImageBytes, ct);
                RawStreamPageSource.ReadPaletteLayout(header, encoded.Bytes, encoded.Length);
            }
            return header;
        }

        async Task<SogStreamShardHeader> ReadMetadataAsync(StreamCatalog catalog, int file, CancellationToken ct)
        {
            var metadata = Resource(catalog.Filenames[file]);
            using var payload = await FetchAsync(metadata, LocalStreamSource.MaxMetadataBytes, ct);
            ct.ThrowIfCancellationRequested();
            var header = (m_headers ??= new RawStreamHeaderCache()).Read(file, catalog.Model, payload.Bytes, payload.Length);
            RawStreamPageSource.ValidateShardCount(catalog, file, header.Count);
            return header;
        }

        async Task<string> ReadTextAsync(Uri uri, int maximum, CancellationToken ct)
        {
            using var payload = await FetchAsync(uri, maximum, ct);
            ct.ThrowIfCancellationRequested();
            return payload.DecodeUtf8();
        }

        internal async Task<Payload> FetchAsync(Uri uri, int maximum, CancellationToken ct)
        {
            using var timer = new FetchTimer(this);
            // Only a transient connection failure is retried: status, redirects and malformed/oversized
            // content are permanent for this attempt, and a local-file error is not a network outage.
            if (StreamLocation.IsHttp(uri))
            {
                try { return await FetchOnce(uri, maximum, ct); }
                catch (StreamTransientNetworkException)
                {
                    if (TrackReads) ++Retries;
                    double until = Time.realtimeSinceStartupAsDouble + 0.25;
                    do { await YieldAsync(ct); } while (Time.realtimeSinceStartupAsDouble < until);
                }
            }
            return await FetchOnce(uri, maximum, ct);
        }

        readonly struct FetchTimer : IDisposable
        {
            readonly UriStreamSource m_source;
            readonly long m_start;

            internal FetchTimer(UriStreamSource source)
            {
                m_source = source;
                m_start = source.Timestamp;
            }

            public void Dispose()
            {
                if (m_source.TrackReads) m_source.FetchTicks += m_source.Timestamp - m_start;
            }
        }

        async Task<Payload> FetchOnce(Uri uri, int maximum, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (TrackReads) ++Attempts;
#if UNITY_WEBGL && !UNITY_EDITOR
            // The engine's Web transport can allocate a response before the handler enforces the bound.
            return await FetchBrowser(uri, maximum, ct);
#else
            if (m_liveRequest != null)
                throw new InvalidOperationException("A stream transport already has a pending request.");
            if (uri.IsFile) LocalStreamSource.RejectReparsePoints(uri.LocalPath);
            var payload = new Payload(maximum);
            try
            {
                // DownloadHandlerBuffer can grow without bound before a per-frame content-length check.
                // The script handles arbitrary/chunked responses against the same local v2 byte ceiling.
                using var sink = new LimitedHandler(payload, m_receiveBuffer ??= new byte[ReceiveBufferBytes]);
                using var request = new UnityWebRequest(uri, UnityWebRequest.kHttpVerbGET)
                {
                    downloadHandler = sink,
                    disposeDownloadHandlerOnDispose = false,
                    // The manifest controls a bounded subtree, not the right to redirect its requests elsewhere.
                    redirectLimit = 0,
                    timeout = 60
                };
                m_liveRequest = request;
                try
                {
                    var op = request.SendWebRequest();
                    while (!op.isDone)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (payload.Exceeded)
                            throw new InvalidDataException("The streamed response exceeds its byte limit.");
                        // Do not register Abort as a cancellation callback: the token may be canceled from
                        // any thread. Only the next Unity frame touches the UnityWebRequest and its handler.
                        await YieldAsync(ct);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (payload.Exceeded)
                        throw new InvalidDataException("The streamed response exceeds its byte limit.");
                    if (request.result != UnityWebRequest.Result.Success)
                    {
                        if (request.responseCode == 0 && request.result == UnityWebRequest.Result.ConnectionError)
                            throw new StreamTransientNetworkException();
                        // A manifest URL may be signed. Do not include backend strings that can echo its query.
                        throw new IOException($"Stream request failed (HTTP {request.responseCode}).");
                    }
                    if (payload.Length == 0)
                        throw new InvalidDataException("The streamed response is empty.");
                    if (TrackReads) ResponseBytes += payload.Length;
                    return payload;
                }
                finally
                {
                    if (!request.isDone) request.Abort();
                    m_liveRequest = null;
                }
            }
            catch
            {
                if (TrackReads) FailedBytes += payload.Length;
                payload.Dispose();
                throw;
            }
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        async Task<Payload> FetchBrowser(Uri uri, int maximum, CancellationToken ct)
        {
            if (!StreamLocation.IsHttp(uri))
                throw new NotSupportedException("WebGPU streamed sources must use bounded HTTP(S).");
            var payload = new Payload(maximum);
            int handle = 0;
            try
            {
                handle = m_browserRequest = WebBoundedFetch.Begin(uri.AbsoluteUri, payload);
                int state;
                while ((state = WebBoundedFetch.State(handle)) == 0)
                    await YieldAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (state == 1 && !payload.SetTransportLength(WebBoundedFetch.Length(handle)))
                    throw new InvalidDataException("The bounded browser response has an invalid length.");
                if (state == 1)
                {
                    if (TrackReads) ResponseBytes += payload.Length;
                    return payload;
                }
                if (state == 3) throw new InvalidDataException("The bounded browser response exceeds its byte limit.");
                if (state == 6) throw new NotSupportedException("This browser does not support bounded BYOB downloads. Use a verified browser.");
                if (state == 4) throw new StreamTransientNetworkException();
                if (state == 5) throw new OperationCanceledException(ct);
                int status = WebBoundedFetch.Status(handle);
                throw new IOException(status == 0 ? "Stream HTTP redirects are not allowed." : $"Stream request failed (HTTP {status}).");
            }
            catch
            {
                if (TrackReads && handle != 0) FailedBytes += WebBoundedFetch.Length(handle);
                // Invalidate the JS pointer before disposing the corresponding NativeArray.
                if (handle != 0) WebBoundedFetch.End(handle);
                payload.Dispose();
                throw;
            }
            finally
            {
                if (handle != 0) WebBoundedFetch.End(handle);
                m_browserRequest = 0;
            }
        }
#endif

        sealed class StreamTransientNetworkException : IOException
        {
            internal StreamTransientNetworkException() : base("The stream transport failed before receiving an HTTP response.") { }
        }

        sealed class LimitedHandler : DownloadHandlerScript
        {
            readonly Payload m_payload;
            internal LimitedHandler(Payload payload, byte[] buffer) : base(buffer)
            {
                m_payload = payload;
            }

            protected override void ReceiveContentLengthHeader(ulong length) => m_payload.Announce(length);
            protected override bool ReceiveData(byte[] bytes, int count) => m_payload.Append(bytes, count);
        }

        // One explicit owner for the fixed receive storage. The decoder borrows it without a second copy,
        // then drops that borrow before this array is disposed. Packed pages never point into this buffer.
        internal sealed class Payload : IDisposable
        {
            internal NativeArray<byte> Bytes;
            internal int Capacity => Bytes.Length;
            internal int Length { get; private set; }
            internal bool Exceeded { get; private set; }

            internal Payload(int maximum)
            {
                if (maximum <= 0) throw new ArgumentOutOfRangeException(nameof(maximum));
                Bytes = new NativeArray<byte>(maximum, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            internal void Announce(ulong length) => Exceeded |= length > (ulong)Capacity;

#if UNITY_WEBGL && !UNITY_EDITOR
            internal bool SetTransportLength(int length)
            {
                if (length <= 0 || length > Capacity) return false;
                Length = length;
                return true;
            }
#endif

            internal bool Append(byte[] bytes, int count)
            {
                if (Exceeded) return false;
                if (count == 0) return true;
                if (bytes == null || count < 0 || count > bytes.Length || count > Capacity - Length)
                {
                    Exceeded = true;
                    return false;
                }
                using (s_receive.Auto())
                    NativeArray<byte>.Copy(bytes, 0, Bytes, Length, count);
                Length += count;
                return true;
            }

            // Only valid after the handler has released this payload and before WebPIUpdate
            // borrows its pointer. The caller must charge both allocations during the copy.
            internal void Compact()
            {
                var exact = new NativeArray<byte>(Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                try { NativeArray<byte>.Copy(Bytes, exact, Length); }
                catch
                {
                    exact.Dispose();
                    throw;
                }
                Bytes.Dispose();
                Bytes = exact;
            }

            internal unsafe string DecodeUtf8()
            {
                return RawStreamBytes.DecodeUtf8(new ReadOnlySpan<byte>(Bytes.GetUnsafeReadOnlyPtr(), Length));
            }

            public void Dispose()
            {
                if (Bytes.IsCreated) Bytes.Dispose();
            }
        }
    }
}
