// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Writes a Thing Description with the WoT Binding's Server document identity when applicable.
    /// </summary>
    public static class WotThingDescriptionExport
    {
        /// <summary>
        /// Writes a Thing Description without replacing an authored root ID or any native identifier.
        /// </summary>
        /// <param name="writer">The destination JSON writer.</param>
        /// <param name="description">The Thing Description root object.</param>
        /// <param name="describesServer">Whether the subject is a Server application rather than a Node.</param>
        /// <param name="describedServerApplicationUris">
        /// The exact trusted ApplicationUri assertions for the described Server, including conflicting candidates.
        /// </param>
        /// <param name="otherServerApplicationUris">
        /// ApplicationUris asserted by known distinct application instances in the producer's identity scope.
        /// </param>
        /// <param name="diagnostic">The reason no output was written, if identity generation was refused.</param>
        /// <returns>Whether the description was written.</returns>
        /// <remarks>
        /// The producer establishes trust and distinguishes instances before calling. The helper does not infer a
        /// subject from Forms or native NodeIds. Identity assertions are needed only to generate a Server root ID.
        /// </remarks>
        public static bool TryWrite(
            Utf8JsonWriter writer,
            JsonElement description,
            bool describesServer,
            ArrayOf<string?> describedServerApplicationUris,
            ArrayOf<string> otherServerApplicationUris,
            [NotNullWhen(false)] out WotDiagnostic? diagnostic)
        {
            if (writer is null)
            {
                throw new ArgumentNullException(nameof(writer));
            }
            if (description.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("The Thing Description must be a JSON object.", nameof(description));
            }
            if (!describesServer || description.TryGetProperty("id", out _))
            {
                description.WriteTo(writer);
                diagnostic = null;
                return true;
            }

            string? applicationUri = null;
            foreach (string? candidate in describedServerApplicationUris)
            {
                if (candidate is null or "")
                {
                    return Refuse("The described Server's ApplicationUri is missing.", out diagnostic);
                }
                if (!IsValidApplicationUri(candidate))
                {
                    return Refuse("The described Server's ApplicationUri is invalid.", out diagnostic);
                }
                if (applicationUri is not null && !string.Equals(applicationUri, candidate, StringComparison.Ordinal))
                {
                    return Refuse("The described Server has conflicting ApplicationUri assertions.", out diagnostic);
                }
                applicationUri = candidate;
            }
            if (applicationUri is null)
            {
                return Refuse("The described Server's ApplicationUri is missing.", out diagnostic);
            }
            foreach (string other in otherServerApplicationUris)
            {
                if (string.Equals(applicationUri, other, StringComparison.Ordinal))
                {
                    return Refuse("Distinct Server instances assert the same ApplicationUri.", out diagnostic);
                }
            }

            string id = EncodeServerId(applicationUri);
            writer.WriteStartObject();
            writer.WriteString("id", id);
            foreach (JsonProperty property in description.EnumerateObject())
            {
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
            diagnostic = null;
            return true;
        }

        private static bool IsValidApplicationUri(string value)
        {
            int schemeEnd = value.IndexOf(':', StringComparison.Ordinal);
            if (schemeEnd <= 0 || schemeEnd == value.Length - 1 || !Uri.CheckSchemeName(value[..schemeEnd]))
            {
                return false;
            }
            char[]? ascii = null;
            for (int i = 0; i < value.Length; i++)
            {
                char codeUnit = value[i];
                if (codeUnit is <= ' ' or (>= '\u007f' and < '\u00a0'))
                {
                    return false;
                }
                if (codeUnit < '\u007f')
                {
                    continue;
                }

                // .NET Framework can parse raw Unicode but reject it in IsWellFormedUriString.
                ascii ??= value.ToCharArray();
                ascii[i] = 'x';
                if (char.IsSurrogate(codeUnit))
                {
                    if (!char.IsSurrogatePair(value, i))
                    {
                        return false;
                    }
                    ascii[++i] = 'x';
                }
            }
            return ascii is null
                ? Uri.IsWellFormedUriString(value, UriKind.Absolute)
                : Uri.TryCreate(value, UriKind.Absolute, out _) &&
                    Uri.IsWellFormedUriString(new string(ascii), UriKind.Absolute);
        }

        private static string EncodeServerId(string applicationUri)
        {
            var encoded = new StringBuilder("urn:opcua:wot:server:");
            foreach (byte octet in Encoding.UTF8.GetBytes(applicationUri))
            {
                if (octet is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or
                    (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
                {
                    encoded.Append((char)octet);
                }
                else
                {
                    const string hex = "0123456789ABCDEF";
                    encoded.Append('%').Append(hex[octet >> 4]).Append(hex[octet & 15]);
                }
            }
            return encoded.ToString();
        }

        private static bool Refuse(string message, out WotDiagnostic diagnostic)
        {
            diagnostic = new WotDiagnostic(
                WotDiagnosticSeverity.Error, WotDiagnosticCode.ValidationError, message,
                WotLocation.FromPointer("/id"));
            return false;
        }
    }
}
