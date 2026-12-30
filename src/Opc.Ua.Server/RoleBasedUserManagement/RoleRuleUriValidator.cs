// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Validates the ApplicationUri and EndpointUrl arguments of the RoleType
    /// AddApplication and AddEndpoint Methods (OPC UA Part 18 §4.4.7 and §4.4.9),
    /// which return <c>Bad_InvalidArgument</c> for a malformed argument.
    /// </summary>
    internal static class RoleRuleUriValidator
    {
        /// <summary>
        /// Upper bound for an ApplicationUri or EndpointUrl stored in a role
        /// mapping rule. Real URIs are far shorter; the bound keeps arbitrary
        /// payloads out of the role configuration.
        /// </summary>
        public const int MaxUriLength = 2048;

        /// <summary>
        /// Returns <c>true</c> if <paramref name="applicationUri"/> is a non-empty,
        /// well-formed absolute URI with an explicit scheme (for example
        /// <c>urn:host:app</c> or <c>http://example.com/app</c>).
        /// </summary>
        public static bool IsValidApplicationUri(string? applicationUri)
        {
            return TryParseAbsolute(applicationUri, out _);
        }

        /// <summary>
        /// Returns <c>true</c> if <paramref name="endpointUrl"/> is a well-formed
        /// absolute URL that uses an OPC UA transport scheme and names a host.
        /// </summary>
        public static bool IsValidEndpointUrl(string? endpointUrl)
        {
            if (!TryParseAbsolute(endpointUrl, out Uri? uri) ||
                string.IsNullOrEmpty(uri!.Host))
            {
                return false;
            }

            switch (uri.Scheme.ToLowerInvariant())
            {
                case Utils.UriSchemeOpcTcp:
                case Utils.UriSchemeOpcTls:
                case Utils.UriSchemeOpcHttps:
                case Utils.UriSchemeHttps:
                case Utils.UriSchemeHttp:
                case Utils.UriSchemeOpcWss:
                case Utils.UriSchemeWss:
                case Utils.UriSchemeWs:
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryParseAbsolute(string? value, out Uri? uri)
        {
            uri = null;
            if (string.IsNullOrEmpty(value) || value!.Length > MaxUriLength)
            {
                return false;
            }

            // RFC 3986 URIs carry no whitespace or control characters.
            foreach (char c in value)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c))
                {
                    return false;
                }
            }

            // TryCreate repairs or tolerates malformed input such as the escape "%zz".
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                !uri.IsWellFormedOriginalString())
            {
                return false;
            }

            // Reject implicit file URIs (.NET parses "/path" on Unix and "C:\path"
            // on Windows as absolute): the scheme has to be written out.
            return value.StartsWith(uri.Scheme + ":", StringComparison.OrdinalIgnoreCase);
        }
    }
}
