// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Server.Tests.Hosting
{
    /// <summary>
    /// Verifies which <see cref="OpcUaServerOptions"/> are reported as ignored when the
    /// configuration is loaded from a document.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Hosting")]
    [Parallelizable(ParallelScope.All)]
    public sealed class IgnoredServerOptionsTests
    {
        [TestCaseSource(nameof(IgnoredNames))]
        public void ChangedBuilderOptionIsReported(string name)
        {
            var options = new OpcUaServerOptions();
            s_ignored[name](options);

            Assert.That(IgnoredServerOptions.Find(options), Is.EqualTo(new[] { name }));
        }

        [TestCaseSource(nameof(AppliedNames))]
        public void OptionAppliedToTheHostedServerIsNotReported(string name)
        {
            var options = new OpcUaServerOptions();
            s_applied[name](options);

            Assert.That(IgnoredServerOptions.Find(options), Is.Empty);
        }

        [Test]
        public void DefaultOptionsReportNothing()
        {
            Assert.That(IgnoredServerOptions.Find(new OpcUaServerOptions()), Is.Empty);
        }

        [Test]
        public void EmptyTextOptionsReportNothing()
        {
            var options = new OpcUaServerOptions
            {
                ApplicationName = string.Empty,
                RegistrationEndpointUrl = string.Empty
            };

            Assert.That(IgnoredServerOptions.Find(options), Is.Empty);
        }

        /// <summary>
        /// A new option must be classified here, and in <see cref="IgnoredServerOptions"/>
        /// when a configuration document makes it ineffective.
        /// </summary>
        [Test]
        public void EveryOptionIsClassified()
        {
            Assert.That(
                s_ignored.Keys.Concat(s_applied.Keys),
                Is.EquivalentTo(typeof(OpcUaServerOptions).GetProperties().Select(p => p.Name)));
        }

        private static IEnumerable<string> IgnoredNames => s_ignored.Keys;

        private static IEnumerable<string> AppliedNames => s_applied.Keys;

        private static readonly Dictionary<string, Action<OpcUaServerOptions>> s_ignored = new()
        {
            [nameof(OpcUaServerOptions.ApplicationName)] = o => o.ApplicationName = "Other",
            [nameof(OpcUaServerOptions.ApplicationUri)] = o => o.ApplicationUri = "urn:other",
            [nameof(OpcUaServerOptions.ProductUri)] = o => o.ProductUri = "uri:other",
            [nameof(OpcUaServerOptions.SubjectName)] = o => o.SubjectName = "CN=Other",
            [nameof(OpcUaServerOptions.EndpointUrls)] = o => o.EndpointUrls.Add("opc.tcp://localhost:4840"),
            [nameof(OpcUaServerOptions.PkiRoot)] = o => o.PkiRoot = "pki",
            [nameof(OpcUaServerOptions.AutoAcceptUntrustedCertificates)] =
                o => o.AutoAcceptUntrustedCertificates = true,
            [nameof(OpcUaServerOptions.DiagnosticsEnabled)] = o => o.DiagnosticsEnabled = false,
            [nameof(OpcUaServerOptions.MaxByteStringLength)] = o => o.MaxByteStringLength = 1,
            [nameof(OpcUaServerOptions.MaxStringLength)] = o => o.MaxStringLength = 1,
            [nameof(OpcUaServerOptions.MaxArrayLength)] = o => o.MaxArrayLength = 1,
            [nameof(OpcUaServerOptions.MaxMessageSize)] = o => o.MaxMessageSize = 1,
            [nameof(OpcUaServerOptions.OperationTimeoutMs)] = o => o.OperationTimeoutMs = 1,
            [nameof(OpcUaServerOptions.IncludeSignAndEncryptPolicies)] =
                o => o.IncludeSignAndEncryptPolicies = false,
            [nameof(OpcUaServerOptions.IncludeUnsecurePolicyNone)] = o => o.IncludeUnsecurePolicyNone = true,
            [nameof(OpcUaServerOptions.IncludeEccPolicies)] = o => o.IncludeEccPolicies = true,
            [nameof(OpcUaServerOptions.UserTokenPolicies)] =
                o => o.UserTokenPolicies.Add(new OpcUaUserTokenPolicy()),
            [nameof(OpcUaServerOptions.RejectSHA1Certificates)] = o => o.RejectSHA1Certificates = false,
            [nameof(OpcUaServerOptions.MinCertificateKeySize)] = o => o.MinCertificateKeySize = 4096,
            [nameof(OpcUaServerOptions.RegistrationEndpointUrl)] =
                o => o.RegistrationEndpointUrl = "opc.tcp://localhost:4840",
            [nameof(OpcUaServerOptions.ReverseConnect)] = o => o.ReverseConnect = new ServerReverseConnectOptions(),
            [nameof(OpcUaServerOptions.OperationLimits)] = o => o.OperationLimits = new OperationLimitsOptions(),
            [nameof(OpcUaServerOptions.ConfigureBuilder)] = o => o.ConfigureBuilder = _ => { }
        };

        private static readonly Dictionary<string, Action<OpcUaServerOptions>> s_applied = new()
        {
            [nameof(OpcUaServerOptions.ConfigurationFile)] = o => o.ConfigurationFile = "Server.Config.xml",
            [nameof(OpcUaServerOptions.ConfigurationStream)] = o => o.ConfigurationStream = Stream.Null,
            [nameof(OpcUaServerOptions.ConfigureLoadedConfiguration)] =
                o => o.ConfigureLoadedConfiguration = _ => { },
            [nameof(OpcUaServerOptions.ServeClientsDuringStartupTasks)] =
                o => o.ServeClientsDuringStartupTasks = true,
            [nameof(OpcUaServerOptions.AnonymousAccess)] = o => o.AnonymousAccess = AnonymousAccess.Unrestricted,
            [nameof(OpcUaServerOptions.Identity)] = o => o.Identity = new OpcUaServerIdentityOptions(),
            [nameof(OpcUaServerOptions.ConfigureRateLimits)] = o => o.ConfigureRateLimits = _ => { },
            [nameof(OpcUaServerOptions.ResourceIsolation)] =
                o => o.ResourceIsolation = new ServerResourceIsolationOptions()
        };
    }
}
