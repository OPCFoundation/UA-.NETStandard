// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua
{
    /// <summary>
    /// Keeps the discovery endpoints an endpoint was selected from.
    /// </summary>
    public partial class ConfiguredEndpoint
    {
        /// <summary>
        /// Remembers the discovery endpoints <paramref name="selected"/> was
        /// selected from. A <see cref="ConfiguredEndpoint"/> created for the
        /// description adopts them as <see cref="DiscoveryEndpoints"/>, so the
        /// session compares them with the endpoints returned by CreateSession,
        /// and a later discovery update must return the same security options.
        /// </summary>
        /// <param name="selected">The selected endpoint description.</param>
        /// <param name="endpoints">The discovery endpoints it was selected from.</param>
        internal static void SetSelectionEndpoints(
            EndpointDescription selected,
            ArrayOf<EndpointDescription> endpoints)
        {
            if (selected == null || endpoints.IsEmpty)
            {
                return;
            }

            // kept on the description, so a clone of it keeps the list too.
            selected.SelectionEndpoints = endpoints;
        }

        /// <summary>
        /// Adopts the discovery endpoints the description was selected from.
        /// </summary>
        private void AdoptSelectionEndpoints(EndpointDescription description)
        {
            ArrayOf<EndpointDescription> selection = description.SelectionEndpoints;
            if (!selection.IsEmpty)
            {
                m_selectionEndpoints = selection;
                DiscoveryEndpoints = selection;
            }
        }

        /// <summary>
        /// Checks the endpoints of a discovery update against the endpoints the
        /// endpoint was selected from. The selection is only checked once: the
        /// updated list becomes <see cref="DiscoveryEndpoints"/> and is compared
        /// with the endpoints returned by CreateSession. Like that comparison
        /// (OPC 10000-4 §5.7.2.2), only the endpoints with the transport profile
        /// of the selected endpoint are compared, and
        /// <see cref="ClientConfiguration.VerifyServerEndpointsWithDiscovery"/>
        /// turns the check off. Only the endpoints of the selected Server
        /// application are compared, so this and every later update select
        /// their endpoint from that application (<see cref="m_checkedApplicationUri"/>,
        /// <see cref="SelectValidatedApplication"/>): an endpoint of another
        /// application was never compared with the selection.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The update offers different security options than the selection.
        /// </exception>
        private void ValidateAgainstSelectionEndpoints(
            ArrayOf<EndpointDescription> endpoints,
            ApplicationConfiguration? applicationConfiguration)
        {
            ArrayOf<EndpointDescription> selection = m_selectionEndpoints;
            if (selection.IsEmpty)
            {
                return;
            }

            if (applicationConfiguration?.ClientConfiguration?.VerifyServerEndpointsWithDiscovery == false)
            {
                m_selectionEndpoints = default;
                return;
            }

            string? transportProfileUri = m_description?.TransportProfileUri;
            string? applicationUri = m_description?.Server?.ApplicationUri;
            if (!HaveSameSecurityOptions(
                FilterByServerApplication(
                    FilterByTransportProfile(selection, transportProfileUri), applicationUri),
                FilterByServerApplication(
                    FilterByTransportProfile(endpoints, transportProfileUri), applicationUri)))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The endpoints returned by discovery do not match the endpoints " +
                    "the endpoint was selected from.");
            }

            m_selectionEndpoints = default;

            // kept for every later update: the selection is only compared once.
            m_checkedApplicationUri = applicationUri;
        }

        /// <summary>
        /// Restricts the endpoints a discovery update selects from to the Server
        /// application the selection check was made for. Without that, an update
        /// that keeps the checked entries and adds another application's could
        /// move the endpoint to that application, and CreateSession would then
        /// compare against a list that was never compared with the selection.
        /// No check (null) keeps every endpoint.
        /// </summary>
        private static ArrayOf<EndpointDescription> SelectValidatedApplication(
            ArrayOf<EndpointDescription> endpoints,
            string? validatedApplicationUri)
        {
            return FilterByServerApplication(endpoints, validatedApplicationUri);
        }

        /// <summary>
        /// Selects the endpoints with <paramref name="transportProfileUri"/>. OPC
        /// 10000-4 §5.7.2.2 compares only the EndpointDescriptions that match the
        /// transport profile of the current SecureChannel; a server may describe
        /// its endpoints on other transports differently. An unknown profile
        /// keeps every endpoint.
        /// </summary>
        internal static ArrayOf<EndpointDescription> FilterByTransportProfile(
            ArrayOf<EndpointDescription> endpoints,
            string? transportProfileUri)
        {
            if (string.IsNullOrEmpty(transportProfileUri) || endpoints.IsEmpty)
            {
                return endpoints;
            }

            var matching = new List<EndpointDescription>(endpoints.Count);
            for (int ii = 0; ii < endpoints.Count; ii++)
            {
                EndpointDescription? endpoint = endpoints[ii];
                if (endpoint != null &&
                    string.Equals(
                        endpoint.TransportProfileUri,
                        transportProfileUri,
                        System.StringComparison.Ordinal))
                {
                    matching.Add(endpoint);
                }
            }
            return matching.Count == endpoints.Count ? endpoints : matching.ToArray();
        }

        /// <summary>
        /// Selects the endpoints of the Server application
        /// <paramref name="applicationUri"/>: a discovery response may describe
        /// more than one Server, CreateSession returns the endpoints of one. An
        /// unknown application keeps every endpoint.
        /// </summary>
        internal static ArrayOf<EndpointDescription> FilterByServerApplication(
            ArrayOf<EndpointDescription> endpoints,
            string? applicationUri)
        {
            if (string.IsNullOrEmpty(applicationUri) || endpoints.IsEmpty)
            {
                return endpoints;
            }

            var matching = new List<EndpointDescription>(endpoints.Count);
            for (int ii = 0; ii < endpoints.Count; ii++)
            {
                EndpointDescription? endpoint = endpoints[ii];
                if (endpoint != null &&
                    string.Equals(
                        endpoint.Server?.ApplicationUri,
                        applicationUri,
                        System.StringComparison.Ordinal))
                {
                    matching.Add(endpoint);
                }
            }
            return matching.Count == endpoints.Count ? endpoints : matching.ToArray();
        }

        /// <summary>
        /// Compares the security mode, security policy, transport profile,
        /// security level and user token policies of two endpoint lists as
        /// sets, ignoring order and URLs: the same option listed once per host
        /// name or network interface counts once. Every option of each list
        /// must be in the other one.
        /// </summary>
        internal static bool HaveSameSecurityOptions(
            ArrayOf<EndpointDescription> first,
            ArrayOf<EndpointDescription> second)
        {
            return ContainsAllSecurityOptions(first, second) &&
                ContainsAllSecurityOptions(second, first);
        }

        private static bool ContainsAllSecurityOptions(
            ArrayOf<EndpointDescription> endpoints,
            ArrayOf<EndpointDescription> candidates)
        {
            for (int ii = 0; ii < endpoints.Count; ii++)
            {
                EndpointDescription? endpoint = endpoints[ii];
                if (endpoint == null)
                {
                    continue;
                }

                bool found = false;
                for (int jj = 0; jj < candidates.Count && !found; jj++)
                {
                    EndpointDescription? candidate = candidates[jj];
                    found = candidate != null &&
                        candidate.SecurityMode == endpoint.SecurityMode &&
                        candidate.SecurityLevel == endpoint.SecurityLevel &&
                        string.Equals(
                            candidate.SecurityPolicyUri,
                            endpoint.SecurityPolicyUri,
                            System.StringComparison.Ordinal) &&
                        string.Equals(
                            candidate.TransportProfileUri,
                            endpoint.TransportProfileUri,
                            System.StringComparison.Ordinal) &&
                        HaveSameUserTokenPolicies(candidate.UserIdentityTokens, endpoint.UserIdentityTokens);
                }

                if (!found)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Compares the user token policies of two endpoints, ignoring order:
        /// policy id, token type, security policy, issued token type and issuer.
        /// </summary>
        private static bool HaveSameUserTokenPolicies(
            ArrayOf<UserTokenPolicy> first,
            ArrayOf<UserTokenPolicy> second)
        {
            if (first.Count != second.Count)
            {
                return false;
            }

            var unmatched = new List<UserTokenPolicy?>(second.Count);
            for (int ii = 0; ii < second.Count; ii++)
            {
                unmatched.Add(second[ii]);
            }

            for (int ii = 0; ii < first.Count; ii++)
            {
                UserTokenPolicy? policy = first[ii];
                int match = unmatched.FindIndex(candidate =>
                    candidate != null &&
                    policy != null &&
                    candidate.TokenType == policy.TokenType &&
                    SameText(candidate.PolicyId, policy.PolicyId) &&
                    SameText(candidate.SecurityPolicyUri, policy.SecurityPolicyUri) &&
                    SameText(candidate.IssuedTokenType, policy.IssuedTokenType) &&
                    SameText(candidate.IssuerEndpointUrl, policy.IssuerEndpointUrl));
                if (match < 0)
                {
                    return false;
                }
                unmatched.RemoveAt(match);
            }

            return true;
        }

        private static bool SameText(string? first, string? second)
        {
            return string.Equals(first ?? string.Empty, second ?? string.Empty, System.StringComparison.Ordinal);
        }

        private ArrayOf<EndpointDescription> m_selectionEndpoints;

        /// <summary>
        /// The Server application the selection was checked for. Every later
        /// discovery update selects from this application only, also after a
        /// failed connect: the selection is compared once, so another
        /// application's endpoints were never compared with it.
        /// </summary>
        private string? m_checkedApplicationUri;
    }
}
