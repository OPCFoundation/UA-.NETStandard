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

        [Test]
        public void AddSecurityConfigurationKeepsAnOwnLeafPath()
        {
            ApplicationConfigurationBuilder builder = CreateBuilder();
            string ownPath = Path.Combine(Path.GetTempPath(), "shimtest", "pki", "own") + Path.DirectorySeparatorChar;

            builder.AddSecurityConfiguration("CN=ShimTest", ownPath);

            CertificateIdentifier certificate =
                builder.ApplicationConfiguration.SecurityConfiguration.ApplicationCertificates[0];
            Assert.That(certificate.StorePath, Is.EqualTo(ownPath));
        }

        [Test]
        public void AddSecurityConfigurationWithoutRootUsesTheDefaultRoot()
        {
            ApplicationConfigurationBuilder builder = CreateBuilder();

            builder.AddSecurityConfiguration("CN=ShimTest");

            CertificateIdentifier certificate =
                builder.ApplicationConfiguration.SecurityConfiguration.ApplicationCertificates[0];
            Assert.That(certificate.StoreType, Is.EqualTo(CertificateStoreType.Directory));
            Assert.That(certificate.StorePath, Does.EndWith("own"));
        }

        [Test]
        public void AddSecurityConfigurationWithX509StoreUsesTheUserStore()
        {
            ApplicationConfigurationBuilder builder = CreateBuilder();

            builder.AddSecurityConfiguration("CN=ShimTest", CertificateStoreType.X509Store);

            CertificateIdentifier certificate =
                builder.ApplicationConfiguration.SecurityConfiguration.ApplicationCertificates[0];
            Assert.That(certificate.StoreType, Is.EqualTo(CertificateStoreType.X509Store));
            Assert.That(certificate.StorePath, Does.StartWith(CertificateStoreIdentifier.CurrentUser));
        }

        private static ApplicationConfigurationBuilder CreateBuilder()
        {
            var application = new ApplicationInstance(NUnitTelemetryContext.Create())
            {
                ApplicationName = "ShimTest",
                ApplicationType = ApplicationType.Client
            };
            return (ApplicationConfigurationBuilder)application.Build(
                "urn:localhost:ShimTest",
                "uri:opcfoundation.org:ShimTest");
        }
    }
}
