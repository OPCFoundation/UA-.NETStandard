// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using UaLens.Storage;

namespace UaLens.Plugins.GdsPush
{
    /// <summary>
    /// Workspace persistence for the GDS Push tool. Only the offline view
    /// configuration is captured — the active trust-list bucket and the trust-list
    /// mask. Certificates, private keys, live sessions and endpoints are never
    /// serialized, and restoring never establishes a session or pushes anything.
    /// </summary>
    internal sealed partial class GdsPushPlugin : IWorkspaceState
    {
        /// <summary>
        /// Captures the active bucket and trust-list mask as a versioned JSON object.
        /// No certificate material or live session state is included.
        /// </summary>
        public JsonElement CaptureState()
        {
            return JsonSerializer.SerializeToElement(
                    new GdsPushState
                    {
                        ActiveBucket = ActiveBucket.ToString(),
                        TrustListMasks = TrustListMasks.ToString()
                    },
                    GdsPushStateJsonContext.Default.GdsPushState);
        }

        /// <summary>
        /// Restores the offline view configuration only. No session is established and
        /// nothing is pushed. Unknown or unsupported state throws.
        /// </summary>
        public Task RestoreStateAsync(JsonElement state, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            GdsPushState restored = state.Deserialize(GdsPushStateJsonContext.Default.GdsPushState)
                ?? throw new JsonException("GDS Push state cannot be null.");
            restored.Validate();
            if (Enum.TryParse(restored.ActiveBucket, out TrustListBucket bucket) && Enum.IsDefined(bucket))
            {
                ActiveBucket = bucket;
            }
            if (Enum.TryParse(restored.TrustListMasks, out Opc.Ua.TrustListMasks masks))
            {
                TrustListMasks = masks;
            }
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Versioned, typed snapshot of the GDS Push tool's offline view configuration.
    /// </summary>
    internal sealed class GdsPushState
    {
        /// <summary>
        /// Schema version. Restore rejects any value other than the current one.
        /// </summary>
        public int Version { get; set; } = 1;

        /// <summary>
        /// The active trust-list bucket (Trusted, Issuer, Rejected).
        /// </summary>
        public string ActiveBucket { get; set; } = nameof(TrustListBucket.Trusted);

        /// <summary>
        /// The trust-list categories the refresh command pulls.
        /// </summary>
        public string TrustListMasks { get; set; } = "All";

        /// <summary>
        /// Throws when the snapshot version is not understood by this build.
        /// </summary>
        public void Validate()
        {
            if (Version != 1)
            {
                throw new JsonException($"GDS Push state version '{Version}' is not supported.");
            }
        }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(GdsPushState))]
    internal sealed partial class GdsPushStateJsonContext : JsonSerializerContext;
}
