// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using StringWithQualityHeaderValue = Microsoft.Net.Http.Headers.StringWithQualityHeaderValue;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Reads what the headers of an HTTPS request say about a request without a Session
    /// (OPC 10000-6 §7.4.2).
    /// </summary>
    internal static class HttpsRequestHeaders
    {
        /// <summary>
        /// Returns the locales of the Accept-Language header, those with the highest quality
        /// first and equal ones in their order. Those that are not acceptable (quality 0) and
        /// the wildcard, which names no locale, are left out.
        /// </summary>
        /// <param name="request">The HTTPS request.</param>
        /// <returns>The locales; null if the request has no such header or a malformed one.</returns>
        public static ArrayOf<string?> GetLocaleIds(HttpRequest request)
        {
            if (!request.Headers.TryGetValue(HeaderNames.AcceptLanguage, out StringValues values) ||
                !StringWithQualityHeaderValue.TryParseStrictList(
                    values,
                    out IList<StringWithQualityHeaderValue>? languages))
            {
                return default;
            }
            return languages
                .Where(language => language.Quality != 0 && language.Value != "*")
                .OrderByDescending(language => language.Quality ?? 1)
                .Select(language => (string?)language.Value.ToString())
                .ToArray();
        }

        /// <summary>
        /// Returns the user name and password of the Basic scheme in the Authorization header.
        /// They are not checked.
        /// </summary>
        /// <param name="request">The HTTPS request.</param>
        /// <returns>The credentials, with an empty user name if they are malformed; or
        /// <c>null</c> if the header has no Basic scheme.</returns>
        public static UserNameIdentityTokenHandler? GetBasicCredentials(HttpRequest request)
        {
            if (!request.Headers.TryGetValue(HeaderNames.Authorization, out StringValues values))
            {
                return null;
            }
            foreach (string? value in values)
            {
                if (AuthenticationHeaderValue.TryParse(value, out AuthenticationHeaderValue? header) &&
                    string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
                {
                    return DecodeBasicCredentials(header.Parameter);
                }
            }
            return null;
        }

        /// <summary>
        /// Decodes the Base64 encoded "user:password" of RFC 7617. Only the user name cannot
        /// contain a colon.
        /// </summary>
        private static UserNameIdentityTokenHandler DecodeBasicCredentials(string? parameter)
        {
            byte[] credentials;
            try
            {
                credentials = Convert.FromBase64String(parameter ?? string.Empty);
            }
            catch (FormatException)
            {
                credentials = [];
            }

            try
            {
                int separator = Array.IndexOf(credentials, (byte)':');
                return separator < 0
                    ? new UserNameIdentityTokenHandler(string.Empty, default)
                    : new UserNameIdentityTokenHandler(
                        Encoding.UTF8.GetString(credentials, 0, separator),
                        credentials.AsSpan(separator + 1));
            }
            finally
            {
                CryptoUtils.ZeroMemory(credentials);
            }
        }
    }
}
