// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Wot;

namespace Opc.Ua.WotCon.Client
{
    /// <summary>
    /// Exports Server-level Thing Descriptions using already selected, authenticated UA Sessions.
    /// </summary>
    public sealed class WotServerThingDescriptionExporter
    {
        /// <summary>
        /// Exports a Server-level Thing Description whose subject is the selected Server application.
        /// </summary>
        /// <param name="describedServer">The admitted Session binding provider for the described Server.</param>
        /// <param name="otherServers">
        /// Admitted binding providers for known distinct application instances in the producer's identity scope.
        /// Pass one provider per other instance, not one per endpoint.
        /// </param>
        /// <param name="description">The Server-level Thing Description to export.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The UTF-8 output. No document is returned on identity failure.</returns>
        /// <remarks>
        /// The Session owner selects peers and establishes certificate trust before export. This exporter only
        /// supports certificate-authenticated UA TCP Sessions and does not discover or reconnect peers.
        /// </remarks>
        public async ValueTask<ByteString> ExportAsync(
            ISessionBindingProvider describedServer,
            ArrayOf<ISessionBindingProvider> otherServers,
            JsonElement description,
            CancellationToken ct = default)
        {
            if (describedServer is null)
            {
                throw new ArgumentNullException(nameof(describedServer));
            }
            if (description.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("The Thing Description must be a JSON object.", nameof(description));
            }

            using ISessionClient selected = await describedServer.CreateBindingAsync(ct).ConfigureAwait(false);
            ISessionBinding binding = RequireCurrentBinding(selected);
            string applicationUri = await ReadApplicationUriAsync(binding, ct).ConfigureAwait(false);
            var otherApplicationUris = new string[otherServers.Count];
            for (int i = 0; i < otherServers.Count; i++)
            {
                ISessionBindingProvider provider = otherServers[i] ??
                    throw new ArgumentException(
                        "Other Server binding providers must not be null.", nameof(otherServers));
                using ISessionClient peer = await provider.CreateBindingAsync(ct).ConfigureAwait(false);
                otherApplicationUris[i] = await ReadApplicationUriAsync(RequireCurrentBinding(peer), ct)
                    .ConfigureAwait(false);
            }

            using var output = new MemoryStream();
            using var writer = new Utf8JsonWriter(output);
            if (!WotThingDescriptionExport.TryWrite(
                writer, description, true, [applicationUri], otherApplicationUris.ToArrayOf(),
                out WotDiagnostic? diagnostic))
            {
                throw new ServiceResultException(StatusCodes.BadCertificateUriInvalid, diagnostic.Message);
            }
            writer.Flush();
            ct.ThrowIfCancellationRequested();
            RequireCurrentBinding(binding);
            return ByteString.From(output.ToArray());
        }

        private static ISessionBinding RequireCurrentBinding(ISessionClient session)
        {
            if (session is not ISessionBinding { IsCurrent: true } binding)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "Server TD export requires a current, captured Session.");
            }
            return binding;
        }

        private static async ValueTask<string> ReadApplicationUriAsync(ISessionBinding binding, CancellationToken ct)
        {
            ITransportChannel channel = binding.TransportChannel;
            EndpointDescription endpoint = channel.EndpointDescription;
            if (endpoint.TransportProfileUri != Profiles.UaTcpTransport ||
                endpoint.SecurityMode is not (MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt) ||
                endpoint.SecurityPolicyUri is null or SecurityPolicies.None ||
                channel.ServerChannelCertificate is not { Length: > 0 } peerCertificate)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "Server TD export requires a certificate-authenticated UA TCP Session.");
            }

            // Read the local Server's entry over the captured Session, not from discovery metadata.
            DataValue value = await binding.ReadValueAsync(Ua.VariableIds.Server_ServerArray, ct).ConfigureAwait(false);
            if (!StatusCode.IsGood(value.StatusCode))
            {
                throw new ServiceResultException(value.StatusCode);
            }
            if (!value.WrappedValue.TryGetValue(out ArrayOf<string> serverUris) ||
                serverUris.Count == 0 ||
                serverUris[0] is not { Length: > 0 } applicationUri)
            {
                throw new ServiceResultException(
                    StatusCodes.BadCertificateUriInvalid,
                    "The authenticated Server did not supply its ApplicationUri.");
            }

            using var certificate = Certificate.FromRawData(peerCertificate);
            IReadOnlyList<string> certificateUris = X509Utils.GetApplicationUrisFromCertificate(certificate);
            if (certificateUris.Count == 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadCertificateUriInvalid,
                    "The authenticated channel certificate has no ApplicationUri.");
            }
            foreach (string assertedUri in certificateUris)
            {
                if (!string.Equals(applicationUri, assertedUri, StringComparison.Ordinal))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadCertificateUriInvalid,
                        "The channel certificate does not uniquely identify the Server's ApplicationUri.");
                }
            }
            RequireCurrentBinding(binding);
            return applicationUri;
        }
    }
}
