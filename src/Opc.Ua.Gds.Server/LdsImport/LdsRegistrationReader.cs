// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// Reads the Servers registered with a LocalDiscoveryServer.
    /// </summary>
    internal interface ILdsRegistrationReader
    {
        /// <summary>
        /// Reads the registrations of one LocalDiscoveryServer.
        /// </summary>
        /// <param name="discoveryUrl">The DiscoveryUrl of the LocalDiscoveryServer.</param>
        /// <param name="maxRecords">The maximum number of registrations to return.</param>
        /// <param name="ct">The cancellation token.</param>
        ValueTask<LdsRegistrationSnapshot> ReadAsync(string discoveryUrl, int maxRecords, CancellationToken ct);
    }

    /// <summary>
    /// The registrations of one LocalDiscoveryServer.
    /// </summary>
    /// <param name="Registrations">The accepted registrations.</param>
    /// <param name="Skipped">The number of registrations that are invalid or over the limit.</param>
    internal sealed record LdsRegistrationSnapshot(IReadOnlyList<LdsRegistration> Registrations, int Skipped)
    {
        /// <summary>
        /// The ApplicationUris of the skipped registrations: the
        /// LocalDiscoveryServer still has them, although they are not returned.
        /// </summary>
        public HashSet<string> SkippedUris { get; init; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads a LocalDiscoveryServer with FindServers and FindServersOnNetwork.
    /// </summary>
    /// <remarks>
    /// Only the LocalDiscoveryServer is contacted, never a URL it returns.
    /// FindServersOnNetwork returns no ApplicationUri, so it only supplies the
    /// ServerCapabilities of the Servers FindServers returned; Servers of other
    /// hosts on the MulticastSubnet are read from the LDS of their host.
    /// </remarks>
    internal sealed class LdsRegistrationReader : ILdsRegistrationReader
    {
        /// <summary>
        /// Creates the reader.
        /// </summary>
        public LdsRegistrationReader(ApplicationConfiguration configuration)
        {
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        }

        /// <inheritdoc/>
        public async ValueTask<LdsRegistrationSnapshot> ReadAsync(
            string discoveryUrl,
            int maxRecords,
            CancellationToken ct)
        {
            var endpointConfiguration = EndpointConfiguration.Create(m_configuration);
            endpointConfiguration.MaxMessageSize = MaxMessageSize;
            endpointConfiguration.MaxStringLength = MaxStringLength;
            endpointConfiguration.MaxByteStringLength = MaxStringLength;
            endpointConfiguration.MaxArrayLength = MaxArrayLength;

            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                m_configuration,
                new Uri(discoveryUrl),
                endpointConfiguration,
                ct: ct).ConfigureAwait(false);

            ArrayOf<ApplicationDescription> servers =
                await client.FindServersAsync(default, ct).ConfigureAwait(false);
            Dictionary<string, HashSet<string>> capabilities =
                await ReadCapabilitiesAsync(client, maxRecords, ct).ConfigureAwait(false);

            return CreateSnapshot(servers, capabilities, maxRecords);
        }

        /// <summary>
        /// Combines and limits the results of the two Services.
        /// </summary>
        internal static LdsRegistrationSnapshot CreateSnapshot(
            ArrayOf<ApplicationDescription> servers,
            Dictionary<string, HashSet<string>> capabilities,
            int maxRecords)
        {
            var registrations = new List<LdsRegistration>();
            var uris = new HashSet<string>(StringComparer.Ordinal);
            var skippedUris = new HashSet<string>(StringComparer.Ordinal);
            int skipped = 0;
            foreach (ApplicationDescription server in servers)
            {
                if (server?.ApplicationType == ApplicationType.DiscoveryServer)
                {
                    // The LocalDiscoveryServer itself.
                    continue;
                }
                if (registrations.Count >= maxRecords ||
                    !LdsRegistration.TryCreate(
                        server,
                        (server?.DiscoveryUrls.ToArray() ?? [])
                            .Where(url => url != null)
                            .Take(LdsRegistration.MaxDiscoveryUrls)
                            .SelectMany(url => capabilities.TryGetValue(NormalizeUrl(url), out HashSet<string>? found)
                                ? found
                                : Enumerable.Empty<string>()),
                        out LdsRegistration? registration) ||
                    !uris.Add(registration.ApplicationUri))
                {
                    skipped++;
                    if (!string.IsNullOrEmpty(server?.ApplicationUri))
                    {
                        skippedUris.Add(server!.ApplicationUri!);
                    }
                    continue;
                }
                registrations.Add(registration);
            }
            return new LdsRegistrationSnapshot(registrations, skipped) { SkippedUris = skippedUris };
        }

        /// <summary>
        /// The key of a DiscoveryUrl: scheme and host ignore the case, the path
        /// and the query do not.
        /// </summary>
        internal static string NormalizeUrl(string url)
        {
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            int path = scheme < 0 ? -1 : url.IndexOfAny(s_authorityEnd, scheme + 3);
            if (path < 0)
            {
                return url.ToUpperInvariant();
            }
            string rest = url.Substring(path);
            return url.Substring(0, path).ToUpperInvariant() + (rest == "/" ? string.Empty : rest);
        }

        private static async ValueTask<Dictionary<string, HashSet<string>>> ReadCapabilitiesAsync(
            DiscoveryClient client,
            int maxRecords,
            CancellationToken ct)
        {
            var capabilities = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            // An LDS-ME also returns the Servers of the other hosts and one
            // record per DiscoveryUrl.
            long remaining = (long)maxRecords * 4;
            uint startingRecordId = 0;
            while (remaining > 0)
            {
                ArrayOf<ServerOnNetwork> records;
                try
                {
                    (records, _) = await client
                        .FindServersOnNetworkAsync(startingRecordId, PageSize, default, ct)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException ex) when (
                    ex.StatusCode == StatusCodes.BadServiceUnsupported ||
                    ex.StatusCode == StatusCodes.BadNotImplemented ||
                    ex.StatusCode == StatusCodes.BadNotSupported)
                {
                    // An LDS without FindServersOnNetwork.
                    break;
                }

                uint highest = startingRecordId;
                foreach (ServerOnNetwork record in records)
                {
                    highest = Math.Max(highest, record.RecordId);
                    if (string.IsNullOrEmpty(record.DiscoveryUrl) || record.ServerCapabilities.Count == 0)
                    {
                        continue;
                    }
                    string key = NormalizeUrl(record.DiscoveryUrl!);
                    if (!capabilities.TryGetValue(key, out HashSet<string>? found))
                    {
                        found = new HashSet<string>(StringComparer.Ordinal);
                        capabilities.Add(key, found);
                    }
                    foreach (string capability in record.ServerCapabilities)
                    {
                        if (!string.IsNullOrEmpty(capability) && found.Count < LdsRegistration.MaxCapabilities)
                        {
                            found.Add(capability);
                        }
                    }
                }
                if (records.Count == 0 || highest <= startingRecordId)
                {
                    break;
                }
                remaining -= records.Count;
                startingRecordId = highest;
            }
            return capabilities;
        }

        private static readonly char[] s_authorityEnd = ['/', '?', '#'];
        private const uint PageSize = 1000;
        private const int MaxMessageSize = 4 * 1024 * 1024;
        private const int MaxStringLength = 64 * 1024;
        private const int MaxArrayLength = 64 * 1024;
        private readonly ApplicationConfiguration m_configuration;
    }
}
