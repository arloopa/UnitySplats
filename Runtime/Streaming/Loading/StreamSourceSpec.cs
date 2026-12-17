// SPDX-License-Identifier: MIT

using System;

namespace Gsplat.Streaming
{
    // These values are written to scenes and prefabs. A missing selection must not auto-open a file.
    internal enum StreamSourceKind { Unassigned = 0, Asset = 1, Url = 2, StreamingAssets = 3, LocalPath = 4 }
    internal enum StreamSessionDomain : byte { Play, EditorPreview }

    /// <summary>One immutable source choice. Hidden Inspector values never participate in opening it.</summary>
    internal readonly struct StreamSourceSpec
    {
        internal readonly StreamSourceKind Kind;
        internal readonly string Address;
        internal readonly SourceCoordinates Coordinates;
        internal readonly StreamSessionDomain Domain;
        internal readonly Func<IStreamPageSource> EditorInput;
        internal readonly StreamPublishedPin Pin;
        internal readonly Func<UnityEngine.Camera> PreviewCamera;
        internal readonly Func<System.Threading.CancellationToken, System.Threading.Tasks.Task> EditorNextUpdate;

        internal StreamSourceSpec(StreamSourceKind kind, string address, SourceCoordinates coordinates,
            StreamSessionDomain domain = StreamSessionDomain.Play, Func<IStreamPageSource> editorInput = null,
            Func<UnityEngine.Camera> previewCamera = null,
            Func<System.Threading.CancellationToken, System.Threading.Tasks.Task> editorNextUpdate = null,
            StreamPublishedPin pin = default)
        {
            Kind = kind;
            Address = address;
            Coordinates = coordinates;
            Domain = domain;
            EditorInput = editorInput;
            Pin = pin;
            PreviewCamera = previewCamera;
            EditorNextUpdate = editorNextUpdate;
        }
    }

    internal static class StreamSourceFactory
    {
        internal static IStreamPageSource Create(in StreamSourceSpec spec)
        {
            switch (spec.Kind)
            {
#if UNITY_EDITOR
                case StreamSourceKind.Asset when spec.Domain == StreamSessionDomain.EditorPreview && spec.EditorInput != null:
                    return spec.EditorInput();
#endif
                case StreamSourceKind.Asset:
                    return new BakedStreamPageSource(spec.Pin, spec.EditorNextUpdate);
                case StreamSourceKind.LocalPath:
#if UNITY_WEBGL && !UNITY_EDITOR
                    throw new NotSupportedException("Local Path cannot open files in a WebGPU Player.");
#else
                    return new LocalRawPageSource(new LocalStreamSource(spec.Address), spec.Coordinates);
#endif
                case StreamSourceKind.Url:
                    return new UriRawPageSource(new UriStreamSource(StreamLocation.ExplicitUrl(spec.Address),
                        spec.EditorNextUpdate), spec.Coordinates);
                case StreamSourceKind.StreamingAssets:
                    if (!StreamLocation.Normalize(spec.Address).EndsWith("/lod-meta.json", StringComparison.Ordinal) &&
                        spec.Address != "lod-meta.json")
                        throw new ArgumentException("Streaming Assets needs a relative lod-meta.json entry.");
                    var uri = StreamLocation.StreamingAssets(UnityEngine.Application.streamingAssetsPath, spec.Address);
                    return new UriRawPageSource(new UriStreamSource(uri, spec.EditorNextUpdate), spec.Coordinates);
                default:
                    throw new NotSupportedException("Choose an explicit Source for the streamed renderer.");
            }
        }
    }
}
