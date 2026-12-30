// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Selects the endpoints to create from a
    /// <see cref="ServerEndpointConfiguration"/> and limits how many are created.
    /// </summary>
    /// <remarks>
    /// GetEndpoints2 (OPC 10000-4, 5.5.5) exists because the number of
    /// combinations of addresses, transports, SecurityPolicies and
    /// SecurityModes is too large to return as a list. An application that
    /// still needs a list of <see cref="EndpointDescription"/> names the
    /// combinations it can use; a criterion that is not set matches everything.
    /// </remarks>
    public sealed class ServerEndpointFilter
    {
        /// <summary>
        /// The default for <see cref="MaxEndpoints"/>.
        /// </summary>
        public const int DefaultMaxEndpoints = 1024;

        /// <summary>
        /// The scheme of the EndpointUrl, for example <c>opc.tcp</c>.
        /// </summary>
        public string? EndpointUrlScheme { get; set; }

        /// <summary>
        /// The transport profiles of the endpoints.
        /// </summary>
        public ArrayOf<string> TransportProfileUris { get; set; }

        /// <summary>
        /// The SecurityPolicies of the endpoints.
        /// </summary>
        public ArrayOf<string> SecurityPolicyUris { get; set; }

        /// <summary>
        /// The SecurityModes of the endpoints.
        /// </summary>
        public ArrayOf<MessageSecurityMode> SecurityModes { get; set; }

        /// <summary>
        /// The largest number of endpoints to create. A configuration that
        /// describes more endpoints that match is rejected with
        /// <see cref="StatusCodes.BadEncodingLimitsExceeded"/> instead of
        /// returning a part of them.
        /// </summary>
        public int MaxEndpoints { get; set; } = DefaultMaxEndpoints;

        /// <summary>
        /// Whether the address and the transport match.
        /// </summary>
        internal bool Matches(string? endpointUrl, string? transportProfileUri)
        {
            string? scheme = EndpointUrlScheme;
            if (!string.IsNullOrEmpty(scheme) &&
                (endpointUrl == null ||
                    endpointUrl.Length <= scheme!.Length ||
                    endpointUrl[scheme.Length] != ':' ||
                    !endpointUrl.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            return Contains(TransportProfileUris, transportProfileUri);
        }

        /// <summary>
        /// Whether the SecurityPolicy matches.
        /// </summary>
        internal bool Matches(string? securityPolicyUri)
        {
            return Contains(SecurityPolicyUris, securityPolicyUri);
        }

        /// <summary>
        /// Whether the SecurityMode matches.
        /// </summary>
        internal bool Matches(MessageSecurityMode securityMode)
        {
            ArrayOf<MessageSecurityMode> modes = SecurityModes;
            if (modes.Count == 0)
            {
                return true;
            }

            for (int ii = 0; ii < modes.Count; ii++)
            {
                if (modes[ii] == securityMode)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the endpoint matches every criterion.
        /// </summary>
        internal bool Matches(EndpointDescription endpoint)
        {
            return Matches(endpoint.EndpointUrl, endpoint.TransportProfileUri) &&
                Matches(endpoint.SecurityPolicyUri) &&
                Matches(endpoint.SecurityMode);
        }

        private static bool Contains(ArrayOf<string> uris, string? uri)
        {
            if (uris.Count == 0)
            {
                return true;
            }

            for (int ii = 0; ii < uris.Count; ii++)
            {
                if (string.Equals(uris[ii], uri, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
