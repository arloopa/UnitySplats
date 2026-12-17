// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;

namespace Gsplat.Streaming
{
    /// <summary>Literal source roots and references, never the current working directory or browser document URL.</summary>
    internal static class StreamLocation
    {
        internal static string Normalize(string value)
        {
            var relative = StreamCatalog.NormalizeReference(value);
            foreach (string segment in relative.Split('/'))
            {
                int last = segment.Length - 1;
                if (!segment.IsNormalized(NormalizationForm.FormC) || segment[last] == ' ' || segment[last] == '.' ||
                    segment.IndexOfAny(new[] { '<', '>', '"', '|', '*', '\r', '\n', '\t' }) >= 0)
                    throw new FormatException("The source has a non-canonical filename segment.");
                var device = segment.Split('.')[0].ToUpperInvariant();
                if (device == "CON" || device == "PRN" || device == "AUX" || device == "NUL" ||
                    device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) ||
                    device.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(device[3].ToString()))
                    throw new FormatException("The source references a reserved device name.");
            }
            return relative;
        }

        internal static string Escape(string reference) =>
            string.Join("/", Array.ConvertAll(Normalize(reference).Split('/'), Uri.EscapeDataString));

        internal static string UnderDirectory(string root, string relative)
        {
            string basePath = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(basePath, Normalize(relative)));
            if (!path.StartsWith(basePath, StringComparison.Ordinal))
                throw new FormatException("The requested file is outside the source root.");
            return path;
        }

        internal static Uri ExplicitUrl(string address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsHttp(uri) || string.IsNullOrEmpty(uri.Host) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
                !uri.AbsolutePath.EndsWith("/lod-meta.json", StringComparison.Ordinal))
                throw new ArgumentException("Choose a full HTTP(S) lod-meta.json URL without user credentials or a fragment.");
            return uri;
        }

        internal static Uri StreamingAssets(string root, string relative)
        {
            string suffix = Escape(relative);
            if (root.StartsWith("jar:", StringComparison.OrdinalIgnoreCase))
                return new Uri(root.TrimEnd('/') + "/" + suffix);
            if (Uri.TryCreate(root, UriKind.Absolute, out var uri) && IsHttp(uri))
                return new Uri(root.TrimEnd('/') + "/" + suffix);
            return new Uri(UnderDirectory(root, relative));
        }

        internal static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }
}
