// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Configuration.Tests
{
    /// <summary>
    /// A server configured without an explicit list of SecurityPolicies gets
    /// secure defaults: SecurityPolicy None is disabled, the obsolete policies
    /// (Basic128Rsa15, Basic256) are not enabled, and every endpoint requires
    /// signing and encryption. Enabling None or the obsolete policies needs an
    /// explicit administrative step.
    /// </summary>
    [TestFixture]
    [Category("Configuration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class SecurityPolicyDefaultsComplianceTests
    {
        private const string ApplicationUri = "urn:localhost:opcfoundation.org:SecurityDefaults";
        private const string ProductUri = "http://opcfoundation.org/UA/SecurityDefaults";
        private const string EndpointUrl = "opc.tcp://localhost:52001";

        [Test]
        [Property("Compliance", "Security None | 000")]
        [Property("Compliance", "Security Policy Required | 003")]
        [Property("Compliance", "Security Administration | 005")]
        public async Task DefaultServerSecurityRequiresSignAndEncryptWithoutObsoletePoliciesAsync()
        {
            string pkiRoot = Path.GetTempPath() + Path.GetRandomFileName() + Path.DirectorySeparatorChar;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var application = new ApplicationInstance(telemetry) { ApplicationName = "SecurityDefaults" };
            try
            {
                await using (application.ConfigureAwait(false))
                {
                    ArrayOf<CertificateIdentifier> certificates =
                        ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                            "CN=SecurityDefaults, O=OPC Foundation",
                            CertificateStoreType.Directory,
                            pkiRoot);
                    ApplicationConfiguration configuration = await application
                        .Build(ApplicationUri, ProductUri)
                        .AsServer([EndpointUrl])
                        .AddSecurityConfiguration(certificates, pkiRoot)
                        .CreateAsync()
                        .ConfigureAwait(false);

                    ServerSecurityPolicy[] policies = configuration.ServerConfiguration!.SecurityPolicies.ToArray()!;
                    string[] uris = policies.Select(p => p.SecurityPolicyUri).ToArray();
                    Assert.That(policies, Is.Not.Empty);
                    Assert.That(uris, Does.Not.Contain(SecurityPolicies.None));
                    Assert.That(uris, Does.Not.Contain(SecurityPolicies.Basic128Rsa15));
                    Assert.That(uris, Does.Not.Contain(SecurityPolicies.Basic256));
                    Assert.That(uris, Does.Contain(SecurityPolicies.Basic256Sha256));
                    Assert.That(
                        policies.Select(p => p.SecurityMode).Distinct(),
                        Is.EquivalentTo(new[] { MessageSecurityMode.SignAndEncrypt }));
                }
            }
            finally
            {
                try
                {
                    Directory.Delete(pkiRoot, true);
                }
                catch
                {
                    // best effort cleanup
                }
            }
        }
    }
}
