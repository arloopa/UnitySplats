// SPDX-License-Identifier: MIT

using System;
using System.IO;
using Gsplat.Formats;

namespace Gsplat.Streaming
{
    internal readonly struct StreamPublishedPin
    {
        internal readonly string Dataset, Generation, Catalog, Sha;
        internal readonly long Length;
        internal readonly int Envelope, Layout;
        internal readonly SourceCoordinates Coordinates;

        internal StreamPublishedPin(string dataset, string generation, string catalog, long length, string sha,
            int envelope, int layout, SourceCoordinates coordinates)
        {
            Dataset = dataset; Generation = generation; Catalog = catalog; Length = length; Sha = sha;
            Envelope = envelope; Layout = layout; Coordinates = coordinates;
        }

        internal void Validate()
        {
            if (string.IsNullOrEmpty(Generation)) throw new InvalidOperationException("UnpublishedAsset: bake and publish the descriptor.");
            if (Catalog != BakedStreamIds.CatalogPath(Dataset, Generation) ||
                Length < BakedStreamCatalogCodec.Head || Length > BakedStreamCatalogCodec.MaxBytes ||
                Envelope != 1 || Layout != 1 || Coordinates == SourceCoordinates.Unspecified ||
                !Enum.IsDefined(typeof(SourceCoordinates), Coordinates))
                throw new InvalidDataException("The published asset pin does not match the V1 schema.");
            _ = BakedStreamIds.Hex(Sha, 32);
        }
    }
}
