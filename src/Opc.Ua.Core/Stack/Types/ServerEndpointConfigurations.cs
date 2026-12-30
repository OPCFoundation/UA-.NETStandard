// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Opc.Ua
{
    /// <summary>
    /// Converts between the list of <see cref="EndpointDescription"/> returned
    /// by GetEndpoints and the <see cref="ServerEndpointConfiguration"/>
    /// returned by GetEndpoints2 (OPC 10000-4, 5.5.5).
    /// </summary>
    /// <remarks>
    /// GetEndpoints2 returns the same information as GetEndpoints without
    /// repeating the certificates, the user token policies and the security
    /// settings that are common to many endpoints. A Server creates the
    /// structure from the endpoints it returns from GetEndpoints, so the two
    /// Services cannot disagree. A Client uses the structure as it is, or
    /// creates the endpoints it can use with a <see cref="ServerEndpointFilter"/>.
    /// </remarks>
    public static class ServerEndpointConfigurations
    {
        /// <summary>
        /// Creates the factored representation of a list of endpoints.
        /// </summary>
        /// <param name="endpoints">The endpoints returned by GetEndpoints.</param>
        /// <param name="securityPolicyUris">
        /// The SecurityPolicies to include. All are included if the list is empty.
        /// </param>
        /// <returns>
        /// The configuration. Its <see cref="ServerEndpointConfiguration.Endpoints"/>
        /// list is empty if no endpoint meets the criteria.
        /// </returns>
        public static ServerEndpointConfiguration Create(
            ArrayOf<EndpointDescription> endpoints,
            ArrayOf<string> securityPolicyUris = default)
        {
            ApplicationDescription? server = null;
            var certificates = new List<ByteString>();
            var certificateIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            var tokenPolicies = new List<UserTokenPolicy>();
            var tokenPolicyIndex = new Dictionary<string, uint>(StringComparer.Ordinal);
            var configurations = new List<EndpointSecurityConfiguration>();
            var configurationModes = new List<List<MessageSecurityMode>>();
            var configurationIndex = new Dictionary<string, uint>(StringComparer.Ordinal);
            var groups = new List<EndpointGroup>();
            var groupConfigurations = new List<List<uint>>();
            var groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint == null || !IsSelected(endpoint.SecurityPolicyUri, securityPolicyUris))
                {
                    continue;
                }

                server ??= endpoint.Server;

                // the certificate is stored once and referenced by index.
                int certificate = -1;
                byte[]? certificateData = endpoint.ServerCertificate.ToArray();
                if (certificateData != null && certificateData.Length > 0)
                {
                    string certificateKey = Convert.ToBase64String(certificateData);
                    if (!certificateIndex.TryGetValue(certificateKey, out certificate))
                    {
                        certificate = certificates.Count;
                        certificates.Add(endpoint.ServerCertificate);
                        certificateIndex.Add(certificateKey, certificate);
                    }
                }

                // each user token policy is stored once without its SecurityPolicyUri,
                // which is carried by the reference.
                var references = new List<UserTokenPolicyReference>();
                var configurationKey = new StringBuilder()
                    .Append(endpoint.SecurityPolicyUri).Append('|')
                    .Append(certificate).Append('|')
                    .Append(endpoint.SecurityLevel);

                foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
                {
                    if (policy == null)
                    {
                        continue;
                    }

                    string policyKey = string.Join(
                        "|",
                        policy.PolicyId,
                        ((int)policy.TokenType).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        policy.IssuedTokenType,
                        policy.IssuerEndpointUrl);

                    if (!tokenPolicyIndex.TryGetValue(policyKey, out uint index))
                    {
                        index = (uint)tokenPolicies.Count;
                        tokenPolicies.Add(new UserTokenPolicy
                        {
                            PolicyId = policy.PolicyId,
                            TokenType = policy.TokenType,
                            IssuedTokenType = policy.IssuedTokenType,
                            IssuerEndpointUrl = policy.IssuerEndpointUrl,
                            SecurityPolicyUri = null
                        });
                        tokenPolicyIndex.Add(policyKey, index);
                    }

                    references.Add(new UserTokenPolicyReference
                    {
                        Policy = index,
                        SecurityPolicyUri = policy.SecurityPolicyUri
                    });

                    configurationKey
                        .Append('|').Append(index)
                        .Append('=').Append(policy.SecurityPolicyUri);
                }

                // endpoints that differ only in the SecurityMode share a configuration.
                string key = configurationKey.ToString();
                if (!configurationIndex.TryGetValue(key, out uint configuration))
                {
                    configuration = (uint)configurations.Count;
                    configurations.Add(new EndpointSecurityConfiguration
                    {
                        SecurityPolicyUri = endpoint.SecurityPolicyUri,
                        ServerCertificate = certificate,
                        UserTokenPolicies = [.. references],
                        SecurityLevel = endpoint.SecurityLevel
                    });
                    configurationModes.Add([]);
                    configurationIndex.Add(key, configuration);
                }

                List<MessageSecurityMode> modes = configurationModes[(int)configuration];
                if (!modes.Contains(endpoint.SecurityMode))
                {
                    modes.Add(endpoint.SecurityMode);
                }

                string groupKey = endpoint.EndpointUrl + "|" + endpoint.TransportProfileUri;
                if (!groupIndex.TryGetValue(groupKey, out int group))
                {
                    group = groups.Count;
                    groups.Add(new EndpointGroup
                    {
                        EndpointUrl = endpoint.EndpointUrl,
                        TransportProfileUri = endpoint.TransportProfileUri
                    });
                    groupConfigurations.Add([]);
                    groupIndex.Add(groupKey, group);
                }

                if (!groupConfigurations[group].Contains(configuration))
                {
                    groupConfigurations[group].Add(configuration);
                }
            }

            for (int ii = 0; ii < configurations.Count; ii++)
            {
                configurations[ii].SecurityModes = [.. configurationModes[ii]];
            }

            for (int ii = 0; ii < groups.Count; ii++)
            {
                groups[ii].SecurityConfigurations = [.. groupConfigurations[ii]];
            }

            var result = new ServerEndpointConfiguration
            {
                Server = server ?? new ApplicationDescription(),
                ServerCertificates = [.. certificates],
                UserTokenPolicies = [.. tokenPolicies],
                SecurityConfigurations = [.. configurations],
                Endpoints = [.. groups]
            };

            // A configuration lists every mode it was seen with. That is only an
            // exact representation if each group that uses the configuration
            // offers all of those modes; otherwise fall back to one configuration
            // per endpoint.
            if (!IsExact(result, endpoints, securityPolicyUris))
            {
                return CreateWithoutSharedModes(endpoints, securityPolicyUris);
            }

            return result;
        }

        /// <summary>
        /// Creates the endpoints that the factored representation describes
        /// and that match a filter (OPC 10000-4, 5.5.5).
        /// </summary>
        /// <remarks>
        /// <para>
        /// The representation exists because the list of all endpoints is too
        /// large, and it is received from a Server that is not authenticated
        /// yet. Use it as it is where possible; this method is for code that
        /// needs <see cref="EndpointDescription"/> objects and names the
        /// combinations it can use with the filter.
        /// </para>
        /// <para>
        /// A SecurityConfiguration that a group lists more than once and a
        /// SecurityMode that a SecurityConfiguration lists more than once are
        /// used once; a SecurityMode other than None, Sign and SignAndEncrypt
        /// is ignored. The endpoints of a SecurityConfiguration share one list
        /// of user token policies.
        /// </para>
        /// </remarks>
        /// <param name="configuration">The configuration returned by GetEndpoints2.</param>
        /// <param name="filter">The endpoints to create and their largest number.</param>
        /// <returns>The endpoints, in the order defined by the configuration.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="configuration"/> or <paramref name="filter"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ServiceResultException">
        /// The configuration contains an index that is out of range, or
        /// describes more matching endpoints than
        /// <see cref="ServerEndpointFilter.MaxEndpoints"/>.
        /// </exception>
        public static ArrayOf<EndpointDescription> ToEndpointDescriptions(
            this ServerEndpointConfiguration configuration,
            ServerEndpointFilter filter)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            if (filter == null)
            {
                throw new ArgumentNullException(nameof(filter));
            }

            return Expand(configuration, filter, filter.MaxEndpoints);
        }

        /// <summary>
        /// Creates the endpoints that match the filter, or all of them without one.
        /// </summary>
        private static ArrayOf<EndpointDescription> Expand(
            ServerEndpointConfiguration configuration,
            ServerEndpointFilter? filter,
            int maxEndpoints)
        {
            return Collect(Enumerate(configuration, filter, false), maxEndpoints);
        }

        /// <summary>
        /// Creates the security options a configuration describes for the
        /// SecurityPolicies in <paramref name="securityPolicyUris"/>: one
        /// endpoint for each transport profile, SecurityConfiguration and
        /// SecurityMode, whatever the number of addresses. The endpoints
        /// returned by CreateSession are compared with them.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The configuration contains an index that is out of range or
        /// describes more than <see cref="ServerEndpointFilter.DefaultMaxEndpoints"/>
        /// security options.
        /// </exception>
        internal static ArrayOf<EndpointDescription> ToSecurityOptions(
            this ServerEndpointConfiguration configuration,
            ArrayOf<string> securityPolicyUris)
        {
            var filter = new ServerEndpointFilter { SecurityPolicyUris = securityPolicyUris };
            return Collect(Enumerate(configuration, filter, true), filter.MaxEndpoints);
        }

        private static ArrayOf<EndpointDescription> Collect(
            IEnumerable<EndpointDescription> source,
            int maxEndpoints)
        {
            var endpoints = new List<EndpointDescription>();

            foreach (EndpointDescription endpoint in source)
            {
                if (endpoints.Count >= maxEndpoints)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "The ServerEndpointConfiguration describes more than {0} endpoints " +
                        "that match the filter.",
                        maxEndpoints);
                }

                endpoints.Add(endpoint);
            }

            return [.. endpoints];
        }

        /// <summary>
        /// Creates the endpoints that match the filter one after the other, so
        /// a caller that looks for one endpoint never holds the list.
        /// </summary>
        /// <param name="configuration">The configuration returned by GetEndpoints2.</param>
        /// <param name="filter">The endpoints to create, or null for all.</param>
        /// <param name="securityOptionsOnly">
        /// True to create one endpoint for a transport profile, a
        /// SecurityConfiguration and a SecurityMode instead of one for each address.
        /// </param>
        internal static IEnumerable<EndpointDescription> Enumerate(
            ServerEndpointConfiguration configuration,
            ServerEndpointFilter? filter,
            bool securityOptionsOnly)
        {
            var tokens = new Dictionary<uint, ArrayOf<UserTokenPolicy>>();
            var usedConfigurations = new HashSet<uint>();
            var usedOptions = new HashSet<(string?, uint)>();

            // indexed: an enumerator of an ArrayOf cannot be kept across a yield.
            ArrayOf<EndpointGroup> groups = configuration.Endpoints;
            for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                EndpointGroup group = groups[groupIndex];
                if (group == null ||
                    (filter != null && !filter.Matches(group.EndpointUrl, group.TransportProfileUri)))
                {
                    continue;
                }

                usedConfigurations.Clear();

                ArrayOf<uint> indexes = group.SecurityConfigurations;
                for (int ii = 0; ii < indexes.Count; ii++)
                {
                    uint index = indexes[ii];
                    if (index >= (uint)configuration.SecurityConfigurations.Count)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "The SecurityConfiguration index {0} is out of range.",
                            index);
                    }

                    // an index that is repeated does not describe another endpoint.
                    if (!usedConfigurations.Add(index) ||
                        (securityOptionsOnly && !usedOptions.Add((group.TransportProfileUri, index))))
                    {
                        continue;
                    }

                    EndpointSecurityConfiguration security = configuration.SecurityConfigurations[(int)index];

                    if (security == null ||
                        (filter != null && !filter.Matches(security.SecurityPolicyUri)))
                    {
                        continue;
                    }

                    ByteString certificate = default;
                    if (security.ServerCertificate >= 0)
                    {
                        if (security.ServerCertificate >= configuration.ServerCertificates.Count)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadDecodingError,
                                "The ServerCertificate index {0} is out of range.",
                                security.ServerCertificate);
                        }

                        certificate = configuration.ServerCertificates[security.ServerCertificate];
                    }

                    // None, Sign and SignAndEncrypt, each once.
                    int usedModes = 0;

                    ArrayOf<MessageSecurityMode> modes = security.SecurityModes;
                    for (int jj = 0; jj < modes.Count; jj++)
                    {
                        MessageSecurityMode mode = modes[jj];
                        if (mode is not (MessageSecurityMode.None or
                            MessageSecurityMode.Sign or
                            MessageSecurityMode.SignAndEncrypt))
                        {
                            continue;
                        }

                        int bit = 1 << (int)mode;
                        if ((usedModes & bit) != 0)
                        {
                            continue;
                        }

                        usedModes |= bit;

                        if (filter != null && !filter.Matches(mode))
                        {
                            continue;
                        }

                        // created once for all endpoints of the SecurityConfiguration.
                        if (!tokens.TryGetValue(index, out ArrayOf<UserTokenPolicy> userIdentityTokens))
                        {
                            userIdentityTokens = GetUserTokenPolicies(configuration, security);
                            tokens.Add(index, userIdentityTokens);
                        }

                        yield return new EndpointDescription
                        {
                            EndpointUrl = group.EndpointUrl,
                            Server = configuration.Server,
                            ServerCertificate = certificate,
                            SecurityMode = mode,
                            SecurityPolicyUri = security.SecurityPolicyUri,
                            UserIdentityTokens = userIdentityTokens,
                            TransportProfileUri = group.TransportProfileUri,
                            SecurityLevel = security.SecurityLevel
                        };
                    }
                }
            }
        }

        /// <summary>
        /// Creates the user token policies of a SecurityConfiguration.
        /// </summary>
        private static ArrayOf<UserTokenPolicy> GetUserTokenPolicies(
            ServerEndpointConfiguration configuration,
            EndpointSecurityConfiguration security)
        {
            var tokens = new List<UserTokenPolicy>();

            foreach (UserTokenPolicyReference reference in security.UserTokenPolicies)
            {
                if (reference == null)
                {
                    continue;
                }

                if (reference.Policy >= (uint)configuration.UserTokenPolicies.Count)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadDecodingError,
                        "The UserTokenPolicy index {0} is out of range.",
                        reference.Policy);
                }

                UserTokenPolicy policy = configuration.UserTokenPolicies[(int)reference.Policy];

                tokens.Add(new UserTokenPolicy
                {
                    PolicyId = policy.PolicyId,
                    TokenType = policy.TokenType,
                    IssuedTokenType = policy.IssuedTokenType,
                    IssuerEndpointUrl = policy.IssuerEndpointUrl,
                    // the reference overrides the value in the policy.
                    SecurityPolicyUri = string.IsNullOrEmpty(reference.SecurityPolicyUri)
                        ? policy.SecurityPolicyUri
                        : reference.SecurityPolicyUri
                });
            }

            return [.. tokens];
        }

        /// <summary>
        /// Creates a configuration in which every endpoint has its own
        /// SecurityConfiguration with a single SecurityMode.
        /// </summary>
        private static ServerEndpointConfiguration CreateWithoutSharedModes(
            ArrayOf<EndpointDescription> endpoints,
            ArrayOf<string> securityPolicyUris)
        {
            var shared = new ServerEndpointConfiguration();
            ApplicationDescription? server = null;
            var certificates = new List<ByteString>();
            var tokenPolicies = new List<UserTokenPolicy>();
            var configurations = new List<EndpointSecurityConfiguration>();
            var groups = new List<EndpointGroup>();

            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint == null || !IsSelected(endpoint.SecurityPolicyUri, securityPolicyUris))
                {
                    continue;
                }

                server ??= endpoint.Server;

                int certificate = -1;
                byte[]? certificateData = endpoint.ServerCertificate.ToArray();
                if (certificateData != null && certificateData.Length > 0)
                {
                    certificate = certificates.Count;
                    certificates.Add(endpoint.ServerCertificate);
                }

                var references = new List<UserTokenPolicyReference>();
                foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
                {
                    if (policy == null)
                    {
                        continue;
                    }

                    references.Add(new UserTokenPolicyReference
                    {
                        Policy = (uint)tokenPolicies.Count,
                        SecurityPolicyUri = policy.SecurityPolicyUri
                    });
                    tokenPolicies.Add(policy);
                }

                groups.Add(new EndpointGroup
                {
                    EndpointUrl = endpoint.EndpointUrl,
                    TransportProfileUri = endpoint.TransportProfileUri,
                    SecurityConfigurations = [(uint)configurations.Count]
                });

                configurations.Add(new EndpointSecurityConfiguration
                {
                    SecurityPolicyUri = endpoint.SecurityPolicyUri,
                    SecurityModes = [endpoint.SecurityMode],
                    ServerCertificate = certificate,
                    UserTokenPolicies = [.. references],
                    SecurityLevel = endpoint.SecurityLevel
                });
            }

            shared.Server = server ?? new ApplicationDescription();
            shared.ServerCertificates = [.. certificates];
            shared.UserTokenPolicies = [.. tokenPolicies];
            shared.SecurityConfigurations = [.. configurations];
            shared.Endpoints = [.. groups];
            return shared;
        }

        /// <summary>
        /// Checks that the configuration expands to exactly the selected endpoints.
        /// </summary>
        private static bool IsExact(
            ServerEndpointConfiguration configuration,
            ArrayOf<EndpointDescription> endpoints,
            ArrayOf<string> securityPolicyUris)
        {
            var expected = new Dictionary<string, int>(StringComparer.Ordinal);
            int count = 0;

            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint == null || !IsSelected(endpoint.SecurityPolicyUri, securityPolicyUris))
                {
                    continue;
                }

                string key = GetKey(endpoint);
                expected[key] = expected.TryGetValue(key, out int existing) ? existing + 1 : 1;
                count++;
            }

            // the endpoints of this Server: no filter and no limit.
            ArrayOf<EndpointDescription> expanded = Expand(configuration, null, int.MaxValue);

            // duplicates in the input collapse to one entry when factored.
            if (expanded.Count > count)
            {
                return false;
            }

            foreach (EndpointDescription endpoint in expanded)
            {
                if (!expected.ContainsKey(GetKey(endpoint)))
                {
                    return false;
                }
            }

            var produced = new HashSet<string>(StringComparer.Ordinal);
            foreach (EndpointDescription endpoint in expanded)
            {
                produced.Add(GetKey(endpoint));
            }

            return produced.Count == expected.Count;
        }

        private static string GetKey(EndpointDescription endpoint)
        {
            byte[]? certificate = endpoint.ServerCertificate.ToArray();

            var key = new StringBuilder()
                .Append(endpoint.EndpointUrl).Append('|')
                .Append(endpoint.TransportProfileUri).Append('|')
                .Append(endpoint.SecurityPolicyUri).Append('|')
                .Append((int)endpoint.SecurityMode).Append('|')
                .Append(endpoint.SecurityLevel).Append('|')
                .Append(certificate != null ? Convert.ToBase64String(certificate) : string.Empty);

            foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
            {
                if (policy == null)
                {
                    continue;
                }

                key.Append('|').Append(policy.PolicyId)
                    .Append(',').Append((int)policy.TokenType)
                    .Append(',').Append(policy.IssuedTokenType)
                    .Append(',').Append(policy.IssuerEndpointUrl)
                    .Append(',').Append(policy.SecurityPolicyUri);
            }

            return key.ToString();
        }

        private static bool IsSelected(string? securityPolicyUri, ArrayOf<string> securityPolicyUris)
        {
            if (securityPolicyUris.Count == 0)
            {
                return true;
            }

            foreach (string uri in securityPolicyUris)
            {
                if (string.Equals(uri, securityPolicyUri, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
