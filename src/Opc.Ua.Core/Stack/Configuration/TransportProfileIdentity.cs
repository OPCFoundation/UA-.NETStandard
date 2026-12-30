// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Resolves transport profile identities consistently from explicit profiles or endpoint URL schemes.
    /// </summary>
    internal static class TransportProfileIdentity
    {
        /// <summary>
        /// The scheme that selects the channel for JSON messages on a WebSocket. No URL has it.
        /// </summary>
        public const string UriSchemeOpcWssJson = "opc.wss+json";

        /// <summary>
        /// Normalizes an explicit profile or infers one from the URL scheme and requested message encoding.
        /// </summary>
        public static string GetEffective(string? profile, string endpointUrl, bool binaryEncoding = true)
        {
            if (!string.IsNullOrEmpty(profile))
            {
                return Profiles.NormalizeUri(profile);
            }
            if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out Uri? uri))
            {
                return string.Empty;
            }
            return uri.Scheme switch
            {
                Utils.UriSchemeOpcTcp => Profiles.UaTcpTransport,
                Utils.UriSchemeHttps or Utils.UriSchemeOpcHttps =>
                    binaryEncoding ? Profiles.HttpsBinaryTransport : Profiles.HttpsJsonTransport,
                Utils.UriSchemeOpcHttpsWebApi => Profiles.HttpsOpenApiTransport,
                Utils.UriSchemeOpcWss =>
                    binaryEncoding ? Profiles.UaWssTransport : Profiles.UaWssJsonTransport,
                Utils.UriSchemeOpcWssOpenApi => Profiles.WssOpenApiTransport,
                _ => string.Empty
            };
        }

        /// <summary>
        /// Returns the scheme that selects the transport channel for an endpoint. It is the one of
        /// the profile, whatever the scheme of the URL is, or that of the URL for other profiles.
        /// </summary>
        /// <param name="profile">The TransportProfileUri of the endpoint.</param>
        /// <param name="endpointUrl">The URL of the endpoint.</param>
        public static string GetUriScheme(string? profile, Uri endpointUrl)
        {
            return profile switch
            {
                Profiles.UaTcpTransport => Utils.UriSchemeOpcTcp,
                Profiles.HttpsBinaryTransport => Utils.UriSchemeOpcHttps,
                Profiles.HttpsJsonTransport => Utils.UriSchemeOpcHttps,
                Profiles.HttpsOpenApiTransport => Utils.UriSchemeOpcHttpsWebApi,
                Profiles.UaWssTransport => Utils.UriSchemeOpcWss,
                Profiles.UaWssJsonTransport => UriSchemeOpcWssJson,
                Profiles.WssOpenApiTransport => Utils.UriSchemeOpcWssOpenApi,
                _ => endpointUrl.Scheme
            };
        }

        /// <summary>
        /// Determines whether a profile selects one of the supported HTTPS transports.
        /// </summary>
        public static bool IsHttps(string? profile)
        {
            return profile is Profiles.HttpsBinaryTransport or Profiles.HttpsJsonTransport or Profiles.HttpsOpenApiTransport;
        }
    }
}
