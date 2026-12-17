// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Gsplat.Formats;
using UnityEditor;
using UnityEngine;

namespace Gsplat.Editor
{
    internal static class StreamPublicationGate
    {
        static bool s_writer;
        static readonly Dictionary<string, int> s_leases = new(StringComparer.Ordinal);
        internal static string ProjectRoot => Path.GetDirectoryName(GsplatStreamDescriptor.AssetsRoot);
        internal static string LocalRoot => Path.Combine(ProjectRoot, "Library", "UnitySplats");
        internal static string StagingRoot => Path.Combine(LocalRoot, "Staging");
        internal static string PublishedRoot => Path.Combine(GsplatStreamDescriptor.AssetsRoot, "StreamingAssets", "UnitySplats");
        internal static bool Writing => s_writer;

        internal static IDisposable BeginWrite()
        {
            CheckBuilding();
            if (s_writer) throw new InvalidOperationException("Another UnitySplats publication writer is active.");
            s_writer = true;
            return new EndWrite();
        }

        internal static void CheckBuilding()
        {
            if (BuildPipeline.isBuildingPlayer) throw new InvalidOperationException("Cannot change streamed publications during a build.");
        }

        internal static IDisposable Borrow(string id, string generation)
        {
            string key = id + "/" + generation;
            s_leases.TryGetValue(key, out int old);
            s_leases[key] = old + 1;
            return new Lease(key);
        }

        internal static bool Borrowed(string id, string gen) => s_leases.ContainsKey(id + "/" + gen);

        internal static string DirectoryOf(string root, string id, string gen)
        {
            _ = BakedStreamIds.Hex(id, 16); _ = BakedStreamIds.Hex(gen, 16);
            return Path.Combine(root, id, gen);
        }

        internal static void EnsureDirectories(string path)
        {
            if (Directory.Exists(path))
            {
                Streaming.LocalStreamSource.RejectReparsePoints(path);
                return;
            }
            string parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent)) throw new IOException("No trusted ancestor for the generated directory.");
            EnsureDirectories(parent);
            Directory.CreateDirectory(path);
            Streaming.LocalStreamSource.RejectReparsePoints(path);
        }

        sealed class EndWrite : IDisposable
        {
            /// <inheritdoc/>
            public void Dispose() => s_writer = false;
        }

        sealed class Lease : IDisposable
        {
            string m_key;
            internal Lease(string key) => m_key = key;

            /// <inheritdoc/>
            public void Dispose()
            {
                if (m_key == null) return;
                int count = s_leases[m_key];
                if (count == 1) s_leases.Remove(m_key);
                else s_leases[m_key] = count - 1;
                m_key = null;
            }
        }
    }
}
