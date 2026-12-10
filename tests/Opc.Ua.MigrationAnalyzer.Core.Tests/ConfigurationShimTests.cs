// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;
using NUnit.Framework;
using Opc.Ua.Configuration;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class ConfigurationShimTests
    {
        [Test]
        public void AddSecurityConfigurationBySubjectNameUsesTheOwnStore()
        {
            var application = new ApplicationInstance(NUnitTelemetryContext.Create())
            {
                ApplicationName = "ShimTest",
                ApplicationType = ApplicationType.Client
            };
            var builder = (ApplicationConfigurationBuilder)application.Build(
                "urn:localhost:ShimTest",
                "uri:opcfoundation.org:ShimTest");
            string pkiRoot = Path.Combine(Path.GetTempPath(), "shimtest", "pki");

            builder.AddSecurityConfiguration("CN=ShimTest", pkiRoot);

            SecurityConfiguration security = builder.ApplicationConfiguration.SecurityConfiguration;
            Assert.That(security.ApplicationCertificates.Count, Is.EqualTo(1));
            CertificateIdentifier certificate = security.ApplicationCertificates[0];
            Assert.Multiple(() =>
            {
                Assert.That(certificate.SubjectName, Is.EqualTo("CN=ShimTest"));
                Assert.That(certificate.StoreType, Is.EqualTo(CertificateStoreType.Directory));
                Assert.That(certificate.StorePath, Is.EqualTo(Path.Combine(pkiRoot, "own")));
                Assert.That(security.TrustedPeerCertificates.StorePath, Does.StartWith(pkiRoot));
            });
        }
    }
}
