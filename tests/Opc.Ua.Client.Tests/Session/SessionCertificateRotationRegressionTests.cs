// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// Covers certificate selection and independent certificate lifetimes for managed and unmanaged sessions.
    /// </summary>
    [TestFixture]
    public sealed class SessionCertificateRotationRegressionTests
    {
        /// <summary>
        /// Verifies registry certificate and optional issuer references survive disposal of their original owners.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SessionCertificateUsesTheActiveRegistryAndRetainsItsOwnKeyAsync(bool sendChain)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate active = CertificateBuilder.Create("CN=ActiveSessionCertificate").CreateForRSA();
            using Certificate issuer = CertificateBuilder.Create("CN=SessionCertificateIssuer").CreateForRSA();
            using var issuers = new CertificateCollection { issuer };
            using var registered = new CertificateEntry(
                active,
                issuers,
                ObjectTypeIds.RsaSha256ApplicationCertificateType);
            var manager = new Mock<ICertificateManager>();
            manager.Setup(m => m.AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Basic256Sha256))
                .Returns(() => registered.AddRef());
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager.Object,
                SecurityConfiguration = new SecurityConfiguration { SendCertificateChain = sendChain }
            };

            using CertificateEntry loaded = await Session.LoadInstanceCertificateEntryAsync(
                configuration,
                SecurityPolicies.Basic256Sha256,
                telemetry,
                useCertificateRegistry: true).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(loaded.Certificate.Thumbprint, Is.EqualTo(active.Thumbprint));
                Assert.That(loaded.CertificateType, Is.EqualTo(ObjectTypeIds.RsaSha256ApplicationCertificateType));
                Assert.That(loaded.IssuerChain, Has.Count.EqualTo(sendChain ? 1 : 0));
                if (sendChain)
                {
                    Assert.That(loaded.IssuerChain[0].Thumbprint, Is.EqualTo(issuer.Thumbprint));
                }
            });
            registered.Dispose();
            issuers.Dispose();
            issuer.Dispose();
            active.Dispose();

            byte[] data = [1, 3, 5, 7];
            using RSA privateKey = loaded.Certificate.GetRSAPrivateKey()!;
            using RSA publicKey = loaded.Certificate.GetRSAPublicKey()!;
            byte[] signature = privateKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Assert.That(
                publicKey.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                Is.True);
            if (sendChain)
            {
                using RSA issuerKey = loaded.IssuerChain[0].GetRSAPublicKey()!;
                Assert.That(issuerKey.KeySize, Is.GreaterThanOrEqualTo(2048));
            }
            manager.Verify(
                m => m.AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Basic256Sha256),
                Times.Once);
        }

        /// <summary>
        /// Verifies a session without a channel manager loads its certificate from a store type
        /// that only a provider of the configuration's certificate manager can open.
        /// </summary>
        [Test]
        public async Task SessionCertificateLoadsFromProviderStoreOfTheCertificateManagerAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            const string storePath = "simhw:session-application";
            using var provider = new Core.TestFramework.SimulatedHardwareCertificateStoreProvider();
            using Certificate created = provider.GetStore(storePath).CreateRsaCertificate("CN=ProviderSessionCertificate");
            await using var manager = new CertificateManager(
                telemetry,
                [provider, new DirectoryStoreProvider(), new X509StoreProvider()]);
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager,
                SecurityConfiguration = new SecurityConfiguration
                {
                    SendCertificateChain = false,
                    ApplicationCertificates =
                    [
                        new CertificateIdentifier
                        {
                            StoreType = Core.TestFramework.SimulatedHardwareCertificateStore.StoreTypeName,
                            StorePath = storePath,
                            SubjectName = "CN=ProviderSessionCertificate",
                            CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
                        }
                    ]
                }
            };

            using CertificateEntry loaded = await Session.LoadInstanceCertificateEntryAsync(
                configuration,
                SecurityPolicies.Basic256Sha256,
                telemetry,
                useCertificateRegistry: false).ConfigureAwait(false);

            Assert.That(loaded.Certificate.Thumbprint, Is.EqualTo(created.Thumbprint));
            Assert.That(loaded.Certificate.HasPrivateKey, Is.True);
        }

        /// <summary>
        /// Verifies a cancelled certificate load never acquires a reference from the active registry.
        /// </summary>
        [Test]
        public async Task CancelledCertificateLoadDoesNotAcquireARegistryEntry()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var manager = new Mock<ICertificateManager>();
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager.Object
            };
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() => Session.LoadInstanceCertificateEntryAsync(
                configuration,
                SecurityPolicies.Basic256Sha256,
                telemetry,
                useCertificateRegistry: true,
                cancellation.Token));
            manager.Verify(m => m.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()), Times.Never);
        }

        /// <summary>
        /// Verifies an absent registry entry and configured certificate produce BadConfigurationError.
        /// </summary>
        [Test]
        public async Task MissingRegistryAndConfiguredCertificateIsAnExplicitConfigurationError()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var manager = new Mock<ICertificateManager>();
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager.Object
            };

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                () => Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    SecurityPolicies.Basic256Sha256,
                    telemetry,
                    useCertificateRegistry: true)))!;

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        /// <summary>
        /// Verifies an active public-only certificate is rejected with an explicit missing-private-key error.
        /// </summary>
        [Test]
        public async Task ActiveRegistryCertificateWithoutAPrivateKeyIsRejectedExplicitly()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate owner = CertificateBuilder.Create("CN=PublicSessionCertificate").CreateForRSA();
            using Certificate certificate = Utils.ParseCertificateBlob(owner.RawData, telemetry);
            using var issuers = new CertificateCollection();
            using var registered = new CertificateEntry(
                certificate,
                issuers,
                ObjectTypeIds.RsaSha256ApplicationCertificateType);
            var manager = new Mock<ICertificateManager>();
            manager.Setup(m => m.AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Basic256Sha256))
                .Returns(() => registered.AddRef());
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager.Object
            };

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                () => Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    SecurityPolicies.Basic256Sha256,
                    telemetry,
                    useCertificateRegistry: true)))!;

            Assert.Multiple(() =>
            {
                Assert.That(certificate.HasPrivateKey, Is.False);
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That(error.Message, Does.Contain("private key"));
            });
        }

        /// <summary>
        /// Verifies unmanaged loading uses the configured replacement rather than an older active registry certificate.
        /// </summary>
        [Test]
        public async Task UnmanagedCertificateLoadHonorsAnExplicitConfiguredStoreReplacementAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate active = CertificateBuilder.Create("CN=PreviouslyActiveClient").CreateForRSA();
            using Certificate replacement = CertificateBuilder.Create("CN=ConfiguredReplacementClient").CreateForRSA();
            using var issuers = new CertificateCollection();
            using var registered = new CertificateEntry(
                active,
                issuers,
                ObjectTypeIds.RsaSha256ApplicationCertificateType);
            var manager = new Mock<ICertificateManager>();
            manager.Setup(m => m.AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Basic256Sha256))
                .Returns(() => registered.AddRef());
            string path = Path.Combine(Path.GetTempPath(), "SessionCertificate-" + Guid.NewGuid().ToString("N"));
            var identifier = new CertificateIdentifier
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = path,
                Thumbprint = replacement.Thumbprint,
                SubjectName = replacement.Subject,
                CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
            };
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager.Object,
                SecurityConfiguration = new SecurityConfiguration { ApplicationCertificate = identifier }
            };
            try
            {
                using (ICertificateStore store = CertificateIdentifierResolver.OpenStore(identifier, telemetry)!)
                {
                    await store!.AddAsync(replacement).ConfigureAwait(false);
                }

                using CertificateEntry loaded = await Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    SecurityPolicies.Basic256Sha256,
                    telemetry).ConfigureAwait(false);

                Assert.That(loaded.Certificate.Thumbprint, Is.EqualTo(replacement.Thumbprint));
                manager.Verify(m => m.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()), Times.Never);
            }
            finally
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
        }

        /// <summary>
        /// Verifies an unmanaged load reuses the key the certificate manager
        /// loaded for the configured store, and that a replacement of the
        /// configured identifier and store is still loaded from that store.
        /// </summary>
        [Test]
        public async Task UnmanagedCertificateLoadReusesTheManagerKeyUntilTheConfiguredStoreIsReplacedAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate validated = CertificateBuilder.Create("CN=ValidatedClient").CreateForRSA();
            using Certificate replacement = CertificateBuilder.Create("CN=ReplacementClient").CreateForRSA();
            string validatedPath = Path.Combine(
                Path.GetTempPath(), "SessionCertificate-" + Guid.NewGuid().ToString("N"));
            string replacementPath = Path.Combine(
                Path.GetTempPath(), "SessionCertificate-" + Guid.NewGuid().ToString("N"));
            var validatedId = new CertificateIdentifier
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = validatedPath,
                Thumbprint = validated.Thumbprint,
                SubjectName = validated.Subject,
                CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
            };
            var replacementId = new CertificateIdentifier
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = replacementPath,
                Thumbprint = replacement.Thumbprint,
                SubjectName = replacement.Subject,
                CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
            };
            await using var manager = new CertificateManager(telemetry);
            var configuration = new ApplicationConfiguration(telemetry)
            {
                CertificateManager = manager,
                SecurityConfiguration = new SecurityConfiguration { ApplicationCertificate = validatedId }
            };
            try
            {
                using (ICertificateStore store = CertificateIdentifierResolver.OpenStore(validatedId, telemetry)!)
                {
                    await store!.AddAsync(validated).ConfigureAwait(false);
                }
                using (ICertificateStore store = CertificateIdentifierResolver.OpenStore(replacementId, telemetry)!)
                {
                    await store!.AddAsync(replacement).ConfigureAwait(false);
                }
                await manager.LoadApplicationCertificatesAsync(
                    configuration.SecurityConfiguration,
                    configuration.ApplicationUri).ConfigureAwait(false);
                using CertificateEntry managed = manager.AcquireApplicationCertificateByType(
                    ObjectTypeIds.RsaSha256ApplicationCertificateType)!;
                Assert.That(managed, Is.Not.Null);

                using (CertificateEntry reused = await Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    SecurityPolicies.Basic256Sha256,
                    telemetry).ConfigureAwait(false))
                {
                    Assert.That(reused.Certificate.Thumbprint, Is.EqualTo(validated.Thumbprint));
                    Assert.That(reused.Certificate.HasPrivateKey, Is.True);
                    Assert.That(X509Of(reused.Certificate), Is.SameAs(X509Of(managed.Certificate)));
                }

                configuration.SecurityConfiguration.ApplicationCertificate = replacementId;
                using CertificateEntry replaced = await Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    SecurityPolicies.Basic256Sha256,
                    telemetry).ConfigureAwait(false);

                Assert.That(replaced.Certificate.Thumbprint, Is.EqualTo(replacement.Thumbprint));
                Assert.That(replaced.Certificate.HasPrivateKey, Is.True);
                Assert.That(X509Of(replaced.Certificate), Is.Not.SameAs(X509Of(managed.Certificate)));
            }
            finally
            {
                foreach (string path in new[] { validatedPath, replacementPath })
                {
                    if (Directory.Exists(path))
                    {
                        Directory.Delete(path, true);
                    }
                }
            }
        }

        /// <summary>
        /// The wrapped X509 instance. It is internal to the certificates
        /// assembly; reuse shares it, a store load creates a new one.
        /// </summary>
        private static object X509Of(Certificate certificate)
        {
            return typeof(Certificate)
                .GetProperty("X509", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(certificate)!;
        }
    }
}
