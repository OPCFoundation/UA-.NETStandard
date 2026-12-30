// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;

namespace Opc.Ua.OpenUsd.Client
{
    /// <summary>
    /// Asset content delivery (spec §5.15): when a stage advertises an <c>Assets</c>
    /// folder, the connector streams the server-delivered USD layers (Part 5 FileType),
    /// verifies each layer's digest, and writes them to a local cache preserving the
    /// <c>AssetIdentifier</c> relative paths — so a viewer renders the twin with no
    /// external asset resolver. A stage can instead use externally resolved layers.
    /// </summary>
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// One layer fetched from the server into the local cache.
        /// </summary>
        public sealed class FetchedAsset
        {
            public string Identifier { get; set; } = string.Empty;
            public OpenUsdAssetKind Kind { get; set; }
            public string LocalPath { get; set; } = string.Empty;
            public int Length { get; set; }
            public bool DigestVerified { get; set; }
        }

        /// <summary>
        /// Fetches every served stage-asset closure into <paramref name="cacheDir"/>,
        /// verifying each layer's digest (fail-closed) and preserving relative
        /// <c>AssetIdentifier</c> paths. Returns the fetched assets (empty when no stage
        /// advertises an <c>Assets</c> facility). Distinct assets with the same identifier
        /// share a cache file only if their bytes and layer kind agree.
        /// </summary>
        public Task<List<FetchedAsset>> FetchServedAssetsAsync(string cacheDir, CancellationToken ct)
        {
            return FetchClosureAssetsAsync(cacheDir, ct);
        }

        /// <summary>
        /// Requires a matching digest before caching a delivered asset.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        internal static void VerifyDeliveredAsset(
            string identifier,
            byte[] bytes,
            ByteString digest,
            OpenUsdDigestAlgorithm algorithm)
        {
            if (digest.IsEmpty)
            {
                throw new InvalidOperationException(
                    $"Served asset '{identifier}' was delivered without a digest — refusing to cache.");
            }
            if (!VerifyBytesDigest(bytes, digest, algorithm))
            {
                throw new InvalidOperationException(
                    $"Served asset '{identifier}' failed digest verification — refusing to cache.");
            }
        }

        /// <summary>
        /// Streams the root-layer bytes from the stage's selected closure.
        /// Returns <c>null</c> when the stage does not serve its content, in which case
        /// §5.2 verification cannot be performed and the stage stays unverified.
        /// </summary>
        internal Task<byte[]?> TryReadRootLayerBytesAsync(
            RepresentationInfo rep, CancellationToken ct)
        {
            return ReadClosureRootAsync(rep.StageNodeId, ct);
        }

        private static bool VerifyBytesDigest(byte[] bytes, ByteString digest, OpenUsdDigestAlgorithm alg)
        {
            byte[] computed = ComputeBytesDigest(bytes, alg);
            ReadOnlySpan<byte> expected = digest.Span;
            if (computed.Length != expected.Length)
            {
                return false;
            }
            int diff = 0;
            for (int i = 0; i < computed.Length; i++)
            {
                diff |= computed[i] ^ expected[i];
            }
            return diff == 0;
        }

        private static byte[] ComputeBytesDigest(byte[] bytes, OpenUsdDigestAlgorithm alg)
        {
#pragma warning disable CA1850 // Prefer static HashData (net48/netstandard2.0 compatibility)
            using System.Security.Cryptography.HashAlgorithm hash = alg switch
            {
                OpenUsdDigestAlgorithm.Sha384 => System.Security.Cryptography.SHA384.Create(),
                OpenUsdDigestAlgorithm.Sha512 => System.Security.Cryptography.SHA512.Create(),
                _ => System.Security.Cryptography.SHA256.Create()
            };
            return hash.ComputeHash(bytes);
#pragma warning restore CA1850
        }

        // Writes a fetched layer to the cache at its (sanitised) relative identifier so
        // that @...@ references resolve locally. Rejects path traversal / absolute paths.
        private static string WriteAssetToCache(string cacheDir, string identifier, byte[] bytes)
        {
            string root = Path.GetFullPath(cacheDir);
            string rel = SanitizeRelativePath(identifier);
            string full = Path.GetFullPath(Path.Combine(root, rel));

            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !string.Equals(full, root, StringComparison.Ordinal))
            {
                // Traversal attempt — collapse to the file name inside the cache root.
                full = Path.Combine(root, Path.GetFileName(rel));
            }
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllBytes(full, bytes);
            return full;
        }

        private static readonly char[] s_pathSeparators = { '/' };

        private static string SanitizeRelativePath(string identifier)
        {
            string s = identifier.Trim().Trim('@').Replace('\\', '/');
            // Drop an anchor prim suffix if authored as @file@</Prim> (strip from the first '<').
            int lt = -1;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '<')
                {
                    lt = i;
                    break;
                }
            }
            if (lt >= 0)
            {
                s = s.Substring(0, lt);
            }
            string[] parts = s.Split(s_pathSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p != "." && p != ".." && !p.Any(ch => ch == ':'))
                .ToArray();
            string rel = string.Join(Path.DirectorySeparatorChar.ToString(), parts);
            return string.IsNullOrEmpty(rel) ? "asset.usda" : rel;
        }
    }
}
