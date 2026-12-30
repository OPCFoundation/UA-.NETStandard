// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Defines numerous re-useable utility functions for clients.
    /// </summary>
    public static partial class CoreClientUtils
    {
        /// <summary>
        /// The default discover operation timeout.
        /// </summary>
        public static readonly int DefaultDiscoverTimeout = 15000;

        /// <summary>
        /// Discovers the servers on the local machine.
        /// </summary>
        /// <param name="configuration">The configuration.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>A list of server urls.</returns>
        public static ValueTask<IList<string>> DiscoverServersAsync(
            ApplicationConfiguration configuration,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return DiscoverServersAsync(configuration, DefaultDiscoverTimeout, telemetry, ct);
        }

        /// <summary>
        /// Discovers the servers on the local machine.
        /// </summary>
        /// <param name="configuration">The configuration.</param>
        /// <param name="discoverTimeout">Operation timeout in milliseconds.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>A list of server urls.</returns>
        public static async ValueTask<IList<string>> DiscoverServersAsync(
            ApplicationConfiguration configuration,
            int discoverTimeout,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            var serverUrls = new List<string>();

            // set a short timeout because this is happening in the drop down event.
            var endpointConfiguration = EndpointConfiguration.Create(configuration);
            endpointConfiguration.OperationTimeout = discoverTimeout;

            // Connect to the local discovery server and find the available servers.
            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                    new Uri(Utils.Format(Utils.DiscoveryUrls[0], "localhost")),
                    endpointConfiguration,
                    telemetry,
                    ct: ct).ConfigureAwait(false);

            ArrayOf<ApplicationDescription> servers =
                await client.FindServersAsync(default, ct).ConfigureAwait(false);

            // populate the drop down list with the discovery URLs for the available servers.
            for (int ii = 0; ii < servers.Count; ii++)
            {
                if (servers[ii].ApplicationType == ApplicationType.DiscoveryServer)
                {
                    continue;
                }

                for (int jj = 0; jj < servers[ii].DiscoveryUrls.Count; jj++)
                {
                    string? discoveryUrl = servers[ii].DiscoveryUrls[jj];

                    // a null entry is encodable but meaningless; skip it
                    // rather than failing the discovery of every server.
                    if (string.IsNullOrEmpty(discoveryUrl))
                    {
                        continue;
                    }

                    // Many servers will use the '/discovery' suffix for the discovery endpoint.
                    // The URL without this prefix should be the base URL for the server.
                    if (discoveryUrl.EndsWith(
                        ConfiguredEndpoint.DiscoverySuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        discoveryUrl =
                            discoveryUrl[..^ConfiguredEndpoint.DiscoverySuffix.Length];
                    }

                    // ensure duplicates do not get added.
                    if (!serverUrls.Exists(serverUrl =>
                            serverUrl.Equals(discoveryUrl, StringComparison.OrdinalIgnoreCase)))
                    {
                        serverUrls.Add(discoveryUrl);
                    }
                }
            }

            return serverUrls;
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        public static ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            ITransportWaitingConnection connection,
            bool useSecurity,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return SelectEndpointAsync(
                application,
                connection,
                useSecurity,
                DefaultDiscoverTimeout,
                telemetry,
                ct);
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public static ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            ITransportWaitingConnection connection,
            bool useSecurity,
            int discoverTimeout,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return SelectEndpointAsync(
                application,
                connection,
                useSecurity,
                discoverTimeout,
                useGetEndpoints2: null,
                telemetry,
                ct);
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        /// <param name="application">The application configuration.</param>
        /// <param name="connection">The reverse connection of the server.</param>
        /// <param name="useSecurity">if set to <c>true</c> select an endpoint that uses security.</param>
        /// <param name="discoverTimeout">The timeout for the discover operation.</param>
        /// <param name="useGetEndpoints2">Whether to call GetEndpoints2 before GetEndpoints;
        /// <c>null</c> for <see cref="ClientConfiguration.UseGetEndpoints2"/>.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <exception cref="ServiceResultException"></exception>
        public static async ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            ITransportWaitingConnection connection,
            bool useSecurity,
            int discoverTimeout,
            bool? useGetEndpoints2,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            var endpointConfiguration = EndpointConfiguration.Create(application);
            endpointConfiguration.OperationTimeout = discoverTimeout > 0
                ? discoverTimeout
                : DefaultDiscoverTimeout;

            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                application,
                connection,
                endpointConfiguration,
                ct: ct).ConfigureAwait(false);
            var url = new Uri(client.Endpoint?.EndpointUrl ??
                throw ServiceResultException.Unexpected("Endpoint missing"));
            return await DiscoverAndSelectEndpointAsync(
                application,
                client,
                url,
                useSecurity,
                useGetEndpoints2,
                telemetry,
                ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        /// <param name="application">The application configuration.</param>
        /// <param name="discoveryUrl">The discovery URL.</param>
        /// <param name="useSecurity">if set to <c>true</c> select an endpoint
        /// that uses security.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>The best available endpoint.</returns>
        public static ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            string discoveryUrl,
            bool useSecurity,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return SelectEndpointAsync(
                application,
                discoveryUrl,
                useSecurity,
                DefaultDiscoverTimeout,
                telemetry,
                ct);
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        /// <param name="application">The application configuration.</param>
        /// <param name="discoveryUrl">The discovery URL.</param>
        /// <param name="useSecurity">if set to <c>true</c> select an endpoint that uses security.</param>
        /// <param name="discoverTimeout">The timeout for the discover operation.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>The best available endpoint.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public static ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            string discoveryUrl,
            bool useSecurity,
            int discoverTimeout,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return SelectEndpointAsync(
                application,
                discoveryUrl,
                useSecurity,
                discoverTimeout,
                useGetEndpoints2: null,
                telemetry,
                ct);
        }

        /// <summary>
        /// Finds the endpoint that best matches the current settings.
        /// </summary>
        /// <param name="application">The application configuration.</param>
        /// <param name="discoveryUrl">The discovery URL.</param>
        /// <param name="useSecurity">if set to <c>true</c> select an endpoint that uses security.</param>
        /// <param name="discoverTimeout">The timeout for the discover operation.</param>
        /// <param name="useGetEndpoints2">Whether to call GetEndpoints2 before GetEndpoints;
        /// <c>null</c> for <see cref="ClientConfiguration.UseGetEndpoints2"/>.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>The best available endpoint.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public static async ValueTask<EndpointDescription?> SelectEndpointAsync(
            ApplicationConfiguration application,
            string discoveryUrl,
            bool useSecurity,
            int discoverTimeout,
            bool? useGetEndpoints2,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            Uri uri = GetDiscoveryUrl(discoveryUrl);
            var endpointConfiguration = EndpointConfiguration.Create(application);
            endpointConfiguration.OperationTimeout = discoverTimeout;

            using DiscoveryClient client = await DiscoveryClient.CreateAsync(
                application,
                uri,
                endpointConfiguration,
                ct: ct).ConfigureAwait(false);

            // Connect to the server's discovery endpoint and find the available configuration.
            var url = new Uri(client.Endpoint?.EndpointUrl ??
                throw ServiceResultException.Unexpected("Endpoint missing"));
            EndpointDescription? selectedEndpoint = await DiscoverAndSelectEndpointAsync(
                application,
                client,
                url,
                useSecurity,
                useGetEndpoints2,
                telemetry,
                ct).ConfigureAwait(false);

            if (selectedEndpoint != null)
            {
                Uri? endpointUrl = Utils.ParseUri(selectedEndpoint.EndpointUrl);
                if (endpointUrl != null && endpointUrl.Scheme == uri.Scheme)
                {
                    var builder = new UriBuilder(endpointUrl)
                    {
                        Host = uri.IdnHost,
                        Port = uri.Port
                    };
                    selectedEndpoint.EndpointUrl = builder.ToString();
                }
            }
            return selectedEndpoint;
        }

        /// <summary>
        /// Select the best supported endpoint from the
        /// EndpointDescriptions, with or without security.
        /// </summary>
        public static EndpointDescription? SelectEndpoint(
            ApplicationConfiguration configuration,
            Uri url,
            ArrayOf<EndpointDescription> endpoints,
            bool useSecurity,
            ITelemetryContext telemetry)
        {
            return SelectEndpoint(
                configuration,
                url,
                endpoints,
                useSecurity,
                telemetry,
                securityPolicies: null);
        }

        /// <summary>
        /// Select the best supported endpoint using the specified security policies.
        /// </summary>
        /// <returns>The best matching endpoint, or <c>null</c> if none matches.
        /// With <paramref name="useSecurity"/> set, an endpoint without
        /// message security is never returned, except an HTTPS endpoint with
        /// SecurityMode None when the discovery URL is HTTPS (TLS protects it)
        /// and no endpoint with message security matches. An endpoint of the
        /// OpenAPI mapping (REST) is never returned.</returns>
        public static EndpointDescription? SelectEndpoint(
            ApplicationConfiguration configuration,
            Uri url,
            ArrayOf<EndpointDescription> endpoints,
            bool useSecurity,
            ITelemetryContext telemetry,
            ISecurityPolicyRegistry? securityPolicies)
        {
            return SelectEndpoint(configuration, url, Enumerate(endpoints), useSecurity, telemetry, securityPolicies);

            static IEnumerable<EndpointDescription> Enumerate(ArrayOf<EndpointDescription> endpoints)
            {
                for (int ii = 0; ii < endpoints.Count; ii++)
                {
                    yield return endpoints[ii];
                }
            }
        }

        /// <summary>
        /// Select the best supported endpoint from the configuration returned
        /// by GetEndpoints2, with or without security.
        /// </summary>
        /// <remarks>
        /// The endpoints the configuration describes are looked at one after
        /// the other; only the selected one is returned. The list of all
        /// endpoints is never created.
        /// </remarks>
        /// <returns>The best matching endpoint, or <c>null</c> if none matches;
        /// see <see cref="SelectEndpoint(ApplicationConfiguration, Uri,
        /// ArrayOf{EndpointDescription}, bool, ITelemetryContext, ISecurityPolicyRegistry)"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// The configuration contains an index that is out of range.
        /// </exception>
        public static EndpointDescription? SelectEndpoint(
            ApplicationConfiguration configuration,
            Uri url,
            ServerEndpointConfiguration endpoints,
            bool useSecurity,
            ITelemetryContext telemetry,
            ISecurityPolicyRegistry? securityPolicies = null)
        {
            if (endpoints == null)
            {
                throw new ArgumentNullException(nameof(endpoints));
            }

            EndpointDescription? selectedEndpoint = SelectEndpoint(
                configuration,
                url,
                ServerEndpointConfigurations.Enumerate(endpoints, null, false),
                useSecurity,
                telemetry,
                securityPolicies);

            // the endpoints created from the configuration share parts of it.
            return selectedEndpoint == null ? null : CoreUtils.Clone(selectedEndpoint);
        }

        /// <summary>
        /// Gets the endpoints of the server with GetEndpoints2, or with
        /// GetEndpoints if the server does not support it, and selects the
        /// best one. The selected endpoint remembers what it was selected
        /// from, which is compared with the endpoints returned by CreateSession.
        /// </summary>
        private static async ValueTask<EndpointDescription?> DiscoverAndSelectEndpointAsync(
            ApplicationConfiguration application,
            DiscoveryClient client,
            Uri url,
            bool useSecurity,
            bool? useGetEndpoints2,
            ITelemetryContext telemetry,
            CancellationToken ct)
        {
            // the SecurityPolicies this client supports: an endpoint with another
            // one cannot be selected, and cannot be the target of a downgrade.
            ArrayOf<string> securityPolicyUris = ConfiguredEndpoint.GetDiscoverySecurityPolicyUris(application);

            (ServerEndpointConfiguration? configuration, ArrayOf<EndpointDescription> endpoints) =
                await client.DiscoverEndpointsAsync(
                    useGetEndpoints2 ?? application?.ClientConfiguration?.UseGetEndpoints2 ?? true,
                    securityPolicyUris,
                    ct).ConfigureAwait(false);

            EndpointDescription? selectedEndpoint;
            if (configuration != null)
            {
                selectedEndpoint = SelectEndpoint(application!, url, configuration, useSecurity, telemetry);
                if (selectedEndpoint != null)
                {
                    ConfiguredEndpoint.SetSelectionConfiguration(
                        selectedEndpoint,
                        configuration,
                        securityPolicyUris);
                }
            }
            else
            {
                selectedEndpoint = SelectEndpoint(application!, url, endpoints, useSecurity, telemetry);
                if (selectedEndpoint != null)
                {
                    ConfiguredEndpoint.SetSelectionEndpoints(selectedEndpoint, endpoints);
                }
            }

            return selectedEndpoint;
        }

        /// <summary>
        /// Selects the best supported endpoint from endpoints that are looked
        /// at one after the other.
        /// </summary>
        private static EndpointDescription? SelectEndpoint(
            ApplicationConfiguration configuration,
            Uri url,
            IEnumerable<EndpointDescription> endpoints,
            bool useSecurity,
            ITelemetryContext telemetry,
            ISecurityPolicyRegistry? securityPolicies)
        {
            ISecurityPolicyRegistry policies = securityPolicies ?? SecurityPolicies.Default;
            EndpointDescription? selectedEndpoint = null;
            EndpointDescription? firstEndpoint = null;
            bool tlsDiscovery = IsHttpsScheme(url.Scheme);

            // select the best endpoint to use based on the selected URL and the UseSecurity checkbox.
            foreach (EndpointDescription endpoint in endpoints)
            {
                // The first endpoint that may be used if none is selected. When
                // security was requested it is never a None endpoint over a
                // transport without TLS: the endpoints come over an unsecured
                // discovery channel, so doing so would let a rogue server silently
                // downgrade the connection. HTTPS endpoints are the exception: the
                // discovery ran over TLS and an HTTPS endpoint with SecurityMode None
                // is still TLS protected (Part 6, 7.4.1).
                if (firstEndpoint == null &&
                    !IsOpenApiEndpoint(endpoint) &&
                    endpoint.EndpointUrl?.StartsWith(url.Scheme, StringComparison.Ordinal) == true &&
                    (!useSecurity ||
                        IsSecureMode(endpoint.SecurityMode) ||
                        (tlsDiscovery && Utils.IsUriHttpsScheme(endpoint.EndpointUrl))))
                {
                    firstEndpoint = endpoint;
                }

                // A Session cannot be created over the OpenAPI mapping (Part 6
                // §G.3), a REST binding that shares the URL and the message
                // security mode of the binary HTTPS endpoint. Select by
                // TransportProfileUri (Part 4 §5.5.4) instead of by list order.
                if (IsOpenApiEndpoint(endpoint))
                {
                    continue;
                }

                // check for a match on the URL scheme.
                if (endpoint.EndpointUrl != null &&
                    endpoint.EndpointUrl.StartsWith(url.Scheme, StringComparison.Ordinal))
                {
                    // check if security was requested.
                    if (useSecurity)
                    {
                        if (!IsSecureMode(endpoint.SecurityMode))
                        {
                            continue;
                        }

                        if (configuration != null)
                        {
                            // skip unsupported security policies
                            if (!configuration.SecurityConfiguration.SupportedSecurityPolicies
                                    .Contains(p => p == endpoint.SecurityPolicyUri))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            // skip unsupported security policies, for backward compatibility only
                            // may contain policies for which no certificate is available
                            // SecurityPolicyUri is annotated nullable on EndpointDescription but is
                            // populated for any endpoint advertising security; downstream API takes
                            // a non-nullable string parameter.
                            if (policies.GetDisplayName(endpoint.SecurityPolicyUri!) == null)
                            {
                                continue;
                            }
                        }
                    }
                    else if (endpoint.SecurityMode != MessageSecurityMode.None)
                    {
                        continue;
                    }

                    // pick the first available endpoint by default.
                    selectedEndpoint ??= endpoint;

                    ILogger logger = telemetry.CreateLogger<DiscoveryClient>();

                    //Select endpoint if it has a higher calculated security level, than the previously selected one
                    // SecurityPolicyUri is populated for any endpoint reaching this code path
                    // (security mode != None); CalculateSecurityLevel takes a non-nullable string.
                    if (SecuredApplication.CalculateSecurityLevel(
                            endpoint.SecurityMode,
                            endpoint.SecurityPolicyUri!,
                            logger) >
                        SecuredApplication.CalculateSecurityLevel(
                            selectedEndpoint.SecurityMode,
                            selectedEndpoint.SecurityPolicyUri!,
                            logger))
                    {
                        selectedEndpoint = endpoint;
                    }
                }
            }

            // return the selected endpoint, or pick the first available one by default.
            return selectedEndpoint ?? firstEndpoint;
        }

        /// <summary>
        /// Whether the mode signs (and possibly encrypts) messages.
        /// </summary>
        private static bool IsSecureMode(MessageSecurityMode mode)
        {
            return mode is MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt;
        }

        /// <summary>
        /// Whether the endpoint uses the OpenAPI mapping (HTTPS or WSS)
        /// rather than a transport a Session can be created over.
        /// </summary>
        private static bool IsOpenApiEndpoint(EndpointDescription endpoint)
        {
            return Profiles.IsHttpsOpenApi(endpoint.TransportProfileUri) ||
                Profiles.IsWssOpenApi(endpoint.TransportProfileUri);
        }

        /// <summary>
        /// Whether the URI scheme is carried over TLS (https or opc.https).
        /// </summary>
        private static bool IsHttpsScheme(string scheme)
        {
            return string.Equals(scheme, Utils.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scheme, Utils.UriSchemeOpcHttps, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Convert the discoveryUrl to a Uri and modify endpoint as per connection scheme if required.
        /// </summary>
        public static Uri GetDiscoveryUrl(string discoveryUrl)
        {
            // needs to add the '/discovery' back onto non-UA TCP URLs.
            if (Utils.IsUriHttpRelatedScheme(discoveryUrl) &&
                !discoveryUrl.EndsWith(
                    ConfiguredEndpoint.DiscoverySuffix,
                    StringComparison.OrdinalIgnoreCase))
            {
                discoveryUrl += ConfiguredEndpoint.DiscoverySuffix;
            }

            // parse the selected URL.
            return new Uri(discoveryUrl);
        }
    }
}
