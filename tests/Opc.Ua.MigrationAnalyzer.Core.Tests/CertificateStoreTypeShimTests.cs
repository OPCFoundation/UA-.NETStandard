// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class CertificateStoreTypeShimTests
    {
        [Test]
        public void RegistryLookupsFindNoStoreType()
        {
            Assert.Multiple(() =>
            {
                Assert.That(CertificateStoreType.GetCertificateStoreTypeByName("Vault"), Is.Null);
                Assert.That(CertificateStoreType.RegisteredStoreTypeNames, Is.Empty);
            });
        }

        [Test]
        public void GetCertificateStoreTypeByNameRejectsNull()
        {
            Assert.That(
                () => CertificateStoreType.GetCertificateStoreTypeByName(null!),
                Throws.ArgumentNullException);
        }

        [Test]
        public void ToCertificateStoreProviderForwardsToTheStoreType()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var store = new Mock<ICertificateStore>();
            var storeType = new Mock<ICertificateStoreType>();
            storeType.Setup(value => value.SupportsStorePath("vault:pki")).Returns(true);
            storeType.Setup(value => value.CreateStore(telemetry)).Returns(store.Object);

            ICertificateStoreProvider provider = storeType.Object.ToCertificateStoreProvider("Vault");

            Assert.Multiple(() =>
            {
                Assert.That(provider.StoreTypeName, Is.EqualTo("Vault"));
                Assert.That(provider.SupportsStorePath("vault:pki"), Is.True);
                Assert.That(provider.SupportsStorePath("other"), Is.False);
                Assert.That(provider.CreateStore(telemetry), Is.SameAs(store.Object));
            });
        }

        [Test]
        public void ToCertificateStoreProviderOpensAStoreThroughTheCertificateManager()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var store = new Mock<ICertificateStore>();
            var storeType = new Mock<ICertificateStoreType>();
            storeType.Setup(value => value.SupportsStorePath(It.IsAny<string>()))
                .Returns<string>(path => path.StartsWith("vault:", StringComparison.Ordinal));
            storeType.Setup(value => value.CreateStore(It.IsAny<ITelemetryContext>())).Returns(store.Object);
            using var manager = new CertificateManager(
                telemetry,
                [storeType.Object.ToCertificateStoreProvider("Vault")]);
            var identifier = new CertificateStoreIdentifier("vault:pki", "Vault");

            using ICertificateStore? opened = identifier.OpenStore(telemetry, manager);

            Assert.That(opened, Is.SameAs(store.Object));
            store.Verify(value => value.Open("vault:pki", It.IsAny<bool>()), Times.Once);
        }

        [Test]
        public void ToCertificateStoreProviderRequiresAName()
        {
            var storeType = new Mock<ICertificateStoreType>();

            Assert.That(
                () => storeType.Object.ToCertificateStoreProvider(string.Empty),
                Throws.ArgumentException);
        }
    }
}
