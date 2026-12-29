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
    /// Services cannot disagree, and a Client expands it again wherever an
    /// <see cref="EndpointDescription"/> is needed.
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
        /// Expands the factored representation to the list of endpoints it
        /// describes (OPC 10000-4, 5.5.5).
        /// </summary>
        /// <param name="configuration">The configuration returned by GetEndpoints2.</param>
        /// <returns>The endpoints, in the order defined by the configuration.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// The configuration contains an index that is out of range.
        /// </exception>
        public static ArrayOf<EndpointDescription> ToEndpointDescriptions(
            this ServerEndpointConfiguration configuration)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            var endpoints = new List<EndpointDescription>();

            foreach (EndpointGroup group in configuration.Endpoints)
            {
                if (group == null)
                {
                    continue;
                }

                foreach (uint index in group.SecurityConfigurations)
                {
                    if (index >= (uint)configuration.SecurityConfigurations.Count)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadDecodingError,
                            "The SecurityConfiguration index {0} is out of range.",
                            index);
                    }

                    EndpointSecurityConfiguration security = configuration.SecurityConfigurations[(int)index];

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

                    foreach (MessageSecurityMode mode in security.SecurityModes)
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

                        endpoints.Add(new EndpointDescription
                        {
                            EndpointUrl = group.EndpointUrl,
                            Server = configuration.Server,
                            ServerCertificate = certificate,
                            SecurityMode = mode,
                            SecurityPolicyUri = security.SecurityPolicyUri,
                            UserIdentityTokens = [.. tokens],
                            TransportProfileUri = group.TransportProfileUri,
                            SecurityLevel = security.SecurityLevel
                        });
                    }
                }
            }

            return [.. endpoints];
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

            ArrayOf<EndpointDescription> expanded = configuration.ToEndpointDescriptions();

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
