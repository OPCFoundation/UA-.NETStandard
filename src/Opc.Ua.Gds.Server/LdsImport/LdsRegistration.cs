// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Opc.Ua.Gds.Server.Database;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// The validated, immutable registration of a Server on a LocalDiscoveryServer.
    /// </summary>
    internal sealed class LdsRegistration
    {
        /// <summary>
        /// The longest accepted ApplicationUri, ProductUri, name or DiscoveryUrl.
        /// </summary>
        internal const int MaxStringLength = 1024;

        /// <summary>
        /// The largest accepted number of DiscoveryUrls of a Server.
        /// </summary>
        internal const int MaxDiscoveryUrls = 32;

        /// <summary>
        /// The largest accepted number of ServerCapabilities of a Server.
        /// </summary>
        internal const int MaxCapabilities = 64;

        /// <summary>
        /// The longest accepted ServerCapability identifier.
        /// </summary>
        internal const int MaxCapabilityLength = 32;

        private LdsRegistration(ApplicationRecordDataType record, bool capabilitiesKnown)
        {
            m_record = record;
            CapabilitiesKnown = capabilitiesKnown;
            ApplicationUri = record.ApplicationUri!;
            Fingerprint = ComputeFingerprint(record, capabilitiesKnown);
        }

        /// <summary>
        /// The ApplicationUri of the Server.
        /// </summary>
        public string ApplicationUri { get; }

        /// <summary>
        /// Whether the LocalDiscoveryServer reported ServerCapabilities. The
        /// record holds <c>NA</c> otherwise.
        /// </summary>
        public bool CapabilitiesKnown { get; }

        /// <summary>
        /// Identifies the content of the registration.
        /// </summary>
        public string Fingerprint { get; }

        /// <summary>
        /// Validates the untrusted description of a Server.
        /// </summary>
        /// <param name="description">The description returned by FindServers.</param>
        /// <param name="capabilities">The ServerCapabilities returned by FindServersOnNetwork,
        /// empty if none are known.</param>
        /// <param name="registration">The registration, if the description is acceptable.</param>
        /// <returns><c>false</c> if the GDS does not accept the description.</returns>
        public static bool TryCreate(
            ApplicationDescription? description,
            IEnumerable<string> capabilities,
            [NotNullWhen(true)] out LdsRegistration? registration)
        {
            registration = null;
            if (description == null ||
                description.ApplicationType is not (ApplicationType.Server or ApplicationType.ClientAndServer) ||
                !IsAcceptable(description.ApplicationUri) ||
                !IsAcceptable(description.ProductUri) ||
                !IsAcceptable(description.ApplicationName.Text) ||
                (description.ApplicationName.Locale?.Length ?? 0) > MaxCapabilityLength ||
                description.DiscoveryUrls.Count is 0 or > MaxDiscoveryUrls)
            {
                return false;
            }
            foreach (string url in description.DiscoveryUrls)
            {
                if (!IsAcceptable(url))
                {
                    return false;
                }
            }

            // The identifiers are stored as a comma separated list.
            string[] known = [.. capabilities
                .Where(IsCapability)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal)
                .Take(MaxCapabilities)];
            if (known.Length > 1)
            {
                // OPC 10000-12 Annex D: NA cannot be combined with other identifiers.
                known = [.. known.Where(c => c != NoCapabilityInformation)];
            }
            bool capabilitiesKnown = known.Length > 0 && known[0] != NoCapabilityInformation;

            var record = new ApplicationRecordDataType
            {
                ApplicationUri = description.ApplicationUri,
                ApplicationType = description.ApplicationType,
                ApplicationNames = [description.ApplicationName],
                ProductUri = description.ProductUri,
                DiscoveryUrls = [.. description.DiscoveryUrls.ToArray()!.Distinct(StringComparer.Ordinal)],
                ServerCapabilities = capabilitiesKnown ? known.ToArrayOf() : [NoCapabilityInformation]
            };
            try
            {
                ApplicationsDatabaseBase.ValidateApplication(record);
            }
            catch (ArgumentException)
            {
                return false;
            }
            registration = new LdsRegistration(record, capabilitiesKnown);
            return true;
        }

        /// <summary>
        /// Returns a new record with the content of the registration.
        /// </summary>
        /// <param name="applicationId">The id of the existing record, or a null NodeId.</param>
        /// <param name="existing">The existing record, whose ServerCapabilities are kept
        /// when the LocalDiscoveryServer did not report any.</param>
        public ApplicationRecordDataType ToRecord(
            NodeId applicationId,
            ApplicationRecordDataType? existing = null)
        {
            return new ApplicationRecordDataType
            {
                ApplicationId = applicationId,
                ApplicationUri = m_record.ApplicationUri,
                ApplicationType = m_record.ApplicationType,
                ApplicationNames = m_record.ApplicationNames,
                ProductUri = m_record.ProductUri,
                DiscoveryUrls = m_record.DiscoveryUrls,
                ServerCapabilities = existing != null && !CapabilitiesKnown
                    ? existing.ServerCapabilities
                    : m_record.ServerCapabilities
            };
        }

        /// <summary>
        /// Whether a record of the GDS has the content of the registration.
        /// </summary>
        public bool Matches(ApplicationRecordDataType record)
        {
            LocalizedText name = m_record.ApplicationNames[0];
            return record.ApplicationType == m_record.ApplicationType &&
                string.Equals(record.ProductUri, m_record.ProductUri, StringComparison.Ordinal) &&
                record.ApplicationNames.ToArray()!.Any(n => IsSameName(n, name)) &&
                IsSameSet(record.DiscoveryUrls, m_record.DiscoveryUrls) &&
                (!CapabilitiesKnown || IsSameSet(record.ServerCapabilities, m_record.ServerCapabilities));
        }

        private static bool IsSameName(LocalizedText left, LocalizedText right)
        {
            return string.Equals(left.Text, right.Text, StringComparison.Ordinal) &&
                string.Equals(left.Locale ?? string.Empty, right.Locale ?? string.Empty, StringComparison.Ordinal);
        }

        private static bool IsSameSet(ArrayOf<string> left, ArrayOf<string> right)
        {
            return ToSet(left).SetEquals(ToSet(right));

            static HashSet<string> ToSet(ArrayOf<string> values)
            {
                return new HashSet<string>(
                    (values.ToArray() ?? []).Where(v => !string.IsNullOrEmpty(v)),
                    StringComparer.Ordinal);
            }
        }

        private static bool IsAcceptable([NotNullWhen(true)] string? value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                value!.Length <= MaxStringLength &&
                !value.Any(char.IsControl);
        }

        private static bool IsCapability(string? value)
        {
            return !string.IsNullOrEmpty(value) &&
                value!.Length <= MaxCapabilityLength &&
                value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
        }

        /// <summary>
        /// Identifies the content of a record of the GDS, whatever the order
        /// its lists are returned in.
        /// </summary>
        internal static string ComputeFingerprint(ApplicationRecordDataType record)
        {
            return ComputeFingerprint(record, true);
        }

        private static string ComputeFingerprint(ApplicationRecordDataType record, bool capabilitiesKnown)
        {
            // Every field is preceded by its length, so different records
            // cannot produce the same text.
            var text = new StringBuilder();
            Append(record.ApplicationUri);
            Append(record.ProductUri);
            Append(((int)record.ApplicationType).ToString(CultureInfo.InvariantCulture));
            foreach (LocalizedText name in (record.ApplicationNames.ToArray() ?? [])
                .OrderBy(n => n.Locale ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(n => n.Text ?? string.Empty, StringComparer.Ordinal))
            {
                Append(name.Locale ?? string.Empty);
                Append(name.Text ?? string.Empty);
            }
            Append(null);
            foreach (string url in (record.DiscoveryUrls.ToArray() ?? []).OrderBy(u => u, StringComparer.Ordinal))
            {
                Append(url);
            }
            Append(null);
            if (capabilitiesKnown)
            {
                foreach (string capability in (record.ServerCapabilities.ToArray() ?? [])
                    .OrderBy(c => c, StringComparer.Ordinal))
                {
                    Append(capability);
                }
            }
            byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
#if NET8_0_OR_GREATER
            return Convert.ToBase64String(SHA256.HashData(bytes));
#else
            using var sha256 = SHA256.Create();
            return Convert.ToBase64String(sha256.ComputeHash(bytes));
#endif

            void Append(string? value)
            {
                // The fingerprint is stored, so it must not depend on the culture.
                text.Append((value?.Length ?? -1).ToString(CultureInfo.InvariantCulture))
                    .Append(':')
                    .Append(value);
            }
        }

        /// <summary>
        /// OPC 10000-12 Annex D: no capability information is available.
        /// </summary>
        private const string NoCapabilityInformation = "NA";

        private readonly ApplicationRecordDataType m_record;
    }
}
