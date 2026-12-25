// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Opc.Ua.Lds.Server
{
    /// <summary>
    /// Persistence file of <see cref="RegisteredServerStore"/>.
    /// </summary>
    internal sealed class PersistentRegistrations
    {
        public List<PersistentRegistration?>? Registrations { get; set; }
    }

    /// <summary>
    /// A saved registration.
    /// </summary>
    internal sealed class PersistentRegistration
    {
        public string? ServerUri { get; set; }
        public string? ProductUri { get; set; }
        public List<PersistentServerName?>? ServerNames { get; set; }
        public int ServerType { get; set; }
        public string? GatewayServerUri { get; set; }
        public List<string?>? DiscoveryUrls { get; set; }
        public string? SemaphoreFilePath { get; set; }

        /// <summary>
        /// Time of the last register call. Only set without a semaphore file, because the
        /// registration otherwise lasts as long as that file.
        /// </summary>
        public DateTimeOffset? LastSeenUtc { get; set; }

        public bool HasMdnsConfiguration { get; set; }
        public string? MdnsServerName { get; set; }
        public List<string?>? ServerCapabilities { get; set; }
    }

    /// <summary>
    /// A saved localized server name.
    /// </summary>
    internal sealed class PersistentServerName
    {
        public string? Locale { get; set; }
        public string? Text { get; set; }
    }

    /// <summary>
    /// Source-generated serialization of <see cref="PersistentRegistrations"/>.
    /// </summary>
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(PersistentRegistrations))]
    internal sealed partial class PersistentRegistrationsJsonContext : JsonSerializerContext;
}
