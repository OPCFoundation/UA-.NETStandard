// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Opc.Ua.SpecTraceability
{
    internal static class WotSpecVectors
    {
        /// <summary>
        /// Loads only the requested edition from the byte-verified shared boundary corpus.
        /// </summary>
        internal static JsonElement MetaverseBoundaryEdition(string revision, string sha256, string edition)
        {
            using Stream stream = typeof(WotSpecVectors).Assembly.GetManifestResourceStream(
                "wot-metaverse-boundary-vectors.json")
                ?? throw new InvalidOperationException("The WoT Metaverse boundary corpus is not embedded.");
            using var algorithm = SHA256.Create();
            string actual = CoreUtils.ToHexString(algorithm.ComputeHash(stream)).ToLowerInvariant();
            if (!string.Equals(actual, sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"WoT Metaverse boundary corpus SHA-256 mismatch: {actual}.");
            }

            stream.Position = 0;
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            if (root.GetProperty("contract").GetString() != "WOT-CONTEXT-FIXTURE" ||
                root.GetProperty("revision").GetString() != revision)
            {
                throw new InvalidDataException($"WoT Metaverse boundary corpus revision '{revision}' not found.");
            }

            if (!root.GetProperty("editions").TryGetProperty(edition, out JsonElement selected))
            {
                throw new InvalidDataException($"WoT Metaverse boundary corpus edition '{edition}' not found.");
            }
            return selected.Clone();
        }

        internal static List<JsonElement> Cases(string group)
        {
            Assembly assembly = typeof(WotSpecVectors).Assembly;
            string resource = assembly.GetManifestResourceNames()
                .Single(name => name.EndsWith("wot-binding-vectors.json", StringComparison.Ordinal));
            using Stream stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException("The specification vectors are not embedded.");
            using var document = JsonDocument.Parse(stream);
            JsonElement cases = document.RootElement.GetProperty("groups").GetProperty(group).GetProperty("cases");
            if (cases.GetArrayLength() == 0)
            {
                throw new InvalidOperationException($"The specification vector group '{group}' is empty.");
            }
            return cases.EnumerateArray().Select(value => value.Clone()).ToList();
        }
    }
}
