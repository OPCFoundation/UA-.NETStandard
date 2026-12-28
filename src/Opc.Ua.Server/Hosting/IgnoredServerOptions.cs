// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Finds the options that have no effect because the configuration is loaded from
    /// <see cref="OpcUaServerOptions.ConfigurationFile"/> or
    /// <see cref="OpcUaServerOptions.ConfigurationStream"/>.
    /// </summary>
    internal static class IgnoredServerOptions
    {
        /// <summary>
        /// Returns the names of the options that only feed the configuration builder and
        /// differ from their default. An option explicitly set to its default cannot be
        /// told apart from one that was not set, so it is not returned.
        /// </summary>
        public static List<string> Find(OpcUaServerOptions options)
        {
            var defaults = new OpcUaServerOptions();
            var ignored = new List<string>();

            AddText(nameof(options.ApplicationName), options.ApplicationName, defaults.ApplicationName);
            AddText(nameof(options.ApplicationUri), options.ApplicationUri, defaults.ApplicationUri);
            AddText(nameof(options.ProductUri), options.ProductUri, defaults.ProductUri);
            AddText(nameof(options.SubjectName), options.SubjectName, defaults.SubjectName);
            Add(nameof(options.EndpointUrls), options.EndpointUrls.Count > 0);
            AddText(nameof(options.PkiRoot), options.PkiRoot, defaults.PkiRoot);
            Add(
                nameof(options.AutoAcceptUntrustedCertificates),
                options.AutoAcceptUntrustedCertificates != defaults.AutoAcceptUntrustedCertificates);
            Add(
                nameof(options.DiagnosticsEnabled),
                options.DiagnosticsEnabled != defaults.DiagnosticsEnabled);
            Add(
                nameof(options.MaxByteStringLength),
                options.MaxByteStringLength != defaults.MaxByteStringLength);
            Add(nameof(options.MaxStringLength), options.MaxStringLength != defaults.MaxStringLength);
            Add(nameof(options.MaxArrayLength), options.MaxArrayLength != defaults.MaxArrayLength);
            Add(nameof(options.MaxMessageSize), options.MaxMessageSize != defaults.MaxMessageSize);
            Add(
                nameof(options.OperationTimeoutMs),
                options.OperationTimeoutMs != defaults.OperationTimeoutMs);
            Add(
                nameof(options.IncludeSignAndEncryptPolicies),
                options.IncludeSignAndEncryptPolicies != defaults.IncludeSignAndEncryptPolicies);
            Add(
                nameof(options.IncludeUnsecurePolicyNone),
                options.IncludeUnsecurePolicyNone != defaults.IncludeUnsecurePolicyNone);
            Add(
                nameof(options.IncludeEccPolicies),
                options.IncludeEccPolicies != defaults.IncludeEccPolicies);
            Add(nameof(options.UserTokenPolicies), options.UserTokenPolicies.Count > 0);
            Add(
                nameof(options.RejectSHA1Certificates),
                options.RejectSHA1Certificates != defaults.RejectSHA1Certificates);
            Add(
                nameof(options.MinCertificateKeySize),
                options.MinCertificateKeySize != defaults.MinCertificateKeySize);
            AddText(
                nameof(options.RegistrationEndpointUrl),
                options.RegistrationEndpointUrl,
                defaults.RegistrationEndpointUrl);
            Add(nameof(options.ReverseConnect), options.ReverseConnect != null);
            Add(nameof(options.OperationLimits), options.OperationLimits != null);
            Add(nameof(options.ConfigureBuilder), options.ConfigureBuilder != null);
            return ignored;

            void Add(string name, bool isSet)
            {
                if (isSet)
                {
                    ignored.Add(name);
                }
            }

            void AddText(string name, string? value, string? defaultValue)
            {
                Add(name, !string.IsNullOrEmpty(value) && value != defaultValue);
            }
        }
    }
}
