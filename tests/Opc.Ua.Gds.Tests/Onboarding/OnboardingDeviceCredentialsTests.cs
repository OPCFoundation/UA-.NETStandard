// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using OnboardingClientSample;
using OnboardingDevice;
using OnboardingRegistrar;
using Opc.Ua.Gds.Client;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using CoreObjectTypeIds = Opc.Ua.ObjectTypeIds;
using ValidationOptions = Opc.Ua.Security.Certificates.CertificateValidationOptions;

namespace Opc.Ua.Gds.Tests.Onboarding
{
    /// <summary>
    /// Exercises the sample's actual key-selection and pre-installation checks without opening stores or sockets.
    /// </summary>
    [TestFixture]
    [Category("Onboarding")]
    public sealed class OnboardingDeviceCredentialsTests
    {
        /// <summary>
        /// Creates a private identity and strict host-owned certificate dependencies for each test.
        /// </summary>
        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_identity = CreateIdentity(kApplicationUri);
            m_provider = new Mock<ICertificateProvider>(MockBehavior.Strict);
            m_manager = new Mock<ICertificateManager>(MockBehavior.Strict);
            m_manager.SetupGet(m => m.CertificateProvider).Returns(m_provider.Object);
            m_identifier = new CertificateIdentifier
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = "sample-store-not-opened",
                CertificateType = CoreObjectTypeIds.RsaSha256ApplicationCertificateType,
                RawData = m_identity.RawData
            };
            m_configuration = new ApplicationConfiguration(m_telemetry)
            {
                ApplicationUri = kApplicationUri,
                CertificateManager = m_manager.Object,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificates = [m_identifier]
                }
            };
            m_credentials = new OnboardingDeviceCredentials(m_configuration, m_telemetry);
        }

        /// <summary>
        /// Releases the fixture-owned key; production code must not dispose this handle.
        /// </summary>
        [TearDown]
        public void TearDown()
        {
            m_identity.Dispose();
        }

        /// <summary>
        /// Missing configuration, telemetry, or a host-owned manager cannot create a usable provider.
        /// </summary>
        [Test]
        public void ConstructorRejectsMissingHostDependencies()
        {
            Assert.That(() => new OnboardingDeviceCredentials(null!, m_telemetry),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("configuration"));
            Assert.That(() => new OnboardingDeviceCredentials(m_configuration, null!),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("telemetry"));
            m_configuration.CertificateManager = null!;
            Assert.That(() => new OnboardingDeviceCredentials(m_configuration, m_telemetry),
                Throws.TypeOf<ServiceResultException>().With.Property("StatusCode")
                    .EqualTo(StatusCodes.BadConfigurationError));
        }

        /// <summary>
        /// Missing profile and credential objects report explicit argument errors rather than dereferencing null.
        /// </summary>
        [Test]
        public async Task CredentialOperationsRejectMissingArgumentsAsync()
        {
            ArgumentNullException? profileError = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await m_credentials.CreateSigningRequestAsync(s_applicationId, null!).ConfigureAwait(false));
            ArgumentNullException? credentialsError = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
                await m_credentials.InstallAsync(s_applicationId, null!).ConfigureAwait(false));

            Assert.That(profileError!.ParamName, Is.EqualTo("profile"));
            Assert.That(credentialsError!.ParamName, Is.EqualTo("credentials"));
            m_manager.VerifyNoOtherCalls();
        }

        /// <summary>
        /// A registrar may select only an exact certificate whose private key is available in this device.
        /// </summary>
        [Test]
        public async Task ActivateSelectsExactLocalKeyAndClearsInlineCertificateAsync()
        {
            using var cancellation = new CancellationTokenSource();
            m_provider.Setup(p => p.GetPrivateKeyCertificateAsync(
                    It.Is<CertificateIdentifier>(i =>
                        i.Thumbprint == m_identity.Thumbprint &&
                        i.StorePath == m_identifier.StorePath &&
                        i.StoreType == m_identifier.StoreType),
                    null, null, cancellation.Token))
                .Returns(() => new ValueTask<Certificate?>(m_identity.AddRef()));
            m_manager.Setup(m => m.UpdateApplicationCertificateAsync(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType,
                    It.Is<Certificate>(c => c.Thumbprint == m_identity.Thumbprint && c.HasPrivateKey),
                    null, cancellation.Token))
                .Returns(Task.CompletedTask);

            await m_credentials.ActivateAsync(Encoded(m_identity), cancellation.Token).ConfigureAwait(false);

            Assert.That(m_identifier.RawData, Is.Null);
            Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
            Assert.That(m_identifier.SubjectName, Is.EqualTo(m_identity.Subject));
            Assert.That(m_identity.HasPrivateKey, Is.True);
            m_provider.VerifyAll();
            m_manager.Verify(m => m.UpdateApplicationCertificateAsync(
                CoreObjectTypeIds.RsaSha256ApplicationCertificateType, It.IsAny<Certificate>(),
                null, cancellation.Token), Times.Once);
        }

        /// <summary>
        /// A missing key, public-only certificate, or different key cannot alter the configured active identity.
        /// </summary>
        [TestCase("missing")]
        [TestCase("public-only")]
        [TestCase("different")]
        public async Task ActivateRejectsUnavailableOrDifferentLocalCredentialAsync(string localCredential)
        {
            using Certificate other = CreateIdentity(kApplicationUri);
            m_provider.Setup(p => p.GetPrivateKeyCertificateAsync(
                    It.IsAny<CertificateIdentifier>(), null, null, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Certificate?>(localCredential switch
                {
                    "missing" => null,
                    "public-only" => Certificate.FromRawData(m_identity.RawData),
                    _ => other.AddRef()
                }));
            byte[] original = m_identifier.RawData!;

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.ActivateAsync(Encoded(m_identity)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(m_identifier.RawData, Is.SameAs(original));
            Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
            m_manager.Verify(m => m.UpdateApplicationCertificateAsync(
                It.IsAny<NodeId>(), It.IsAny<Certificate>(), It.IsAny<CertificateCollection>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// The generated request proves possession of the existing device key rather than generating a replacement.
        /// </summary>
        [Test]
        public async Task SigningRequestIsSignedByExistingDeviceKeyAndBindsOneApplicationAsync()
        {
            SetupActiveKey();
            ByteString encoded = await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile)
                .ConfigureAwait(false);
            var request = new Pkcs10CertificationRequest(encoded.ToArray());
            AsnReader sequence = new AsnReader(encoded.Memory, AsnEncodingRules.DER).ReadSequence();
            sequence.ReadEncodedValue();
            sequence.ReadSequence();
            byte[] signature = sequence.ReadBitString(out int unusedBits);
            using RSA publicKey = m_identity.GetRSAPublicKey()!;

            Assert.That(unusedBits, Is.Zero);
            Assert.That(request.Verify(), Is.True);
            Assert.That(request.Subject.RawData, Is.EqualTo(m_identity.SubjectName.RawData));
            Assert.That(publicKey.VerifyData(
                request.GetCertificationRequestInfo(), signature, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1), Is.True);
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.CreateSigningRequestAsync(new NodeId("other-device", 0), s_profile)
                    .ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            m_manager.Verify(m => m.AcquireApplicationCertificateByType(
                CoreObjectTypeIds.RsaSha256ApplicationCertificateType), Times.Once);
        }

        /// <summary>
        /// Unsupported certificate types and null application identifiers do not access the device key.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task SigningRequestRejectsInvalidApplicationOrCertificateTypeAsync(bool nullApplication)
        {
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.CreateSigningRequestAsync(
                    nullApplication ? NodeId.Null : s_applicationId,
                    nullApplication ? s_profile : s_profile with { CertificateTypeId = new NodeId("unsupported", 0) })
                    .ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            m_manager.Verify(m => m.AcquireApplicationCertificateByType(It.IsAny<NodeId>()), Times.Never);
        }

        /// <summary>
        /// A recreated provider can restore its application/profile binding without issuing a replacement CSR.
        /// </summary>
        [Test]
        public async Task RestoredSigningRequestProvesOriginalKeyAndRetainsProfileAsync()
        {
            SetupActiveKey();
            await m_credentials.RestoreSigningRequestAsync(s_applicationId, s_profile, Encoded(m_identity))
                .ConfigureAwait(false);
            PullDcaCertificateProfile changed = s_profile with { CertificateGroupId = new NodeId("other-group", 0) };

            ServiceResultException? mismatch = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.CreateSigningRequestAsync(s_applicationId, changed).ConfigureAwait(false));
            Assert.That(mismatch!.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            var restored = new PullDcaCredentials(default, [], CompleteTrustList());
            await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(new NodeId("other-application", 0), restored).ConfigureAwait(false));
            using Certificate wrongUri = CreateIdentity("urn:other:application");
            ServiceResultException? certificateError = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(wrongUri), [], CompleteTrustList())).ConfigureAwait(false));
            Assert.That(certificateError!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
            m_manager.Verify(m => m.AcquireApplicationCertificateByType(
                CoreObjectTypeIds.RsaSha256ApplicationCertificateType), Times.Once);
            VerifyNoInstallation();
        }

        /// <summary>
        /// A retained checkpoint with another key cannot restore the binding or permit credential installation.
        /// </summary>
        [Test]
        public async Task RestorationRejectsDifferentRetainedKeyBeforeBindingApplicationAsync()
        {
            SetupActiveKey();
            using Certificate other = CreateIdentity(kApplicationUri);

            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await m_credentials.RestoreSigningRequestAsync(s_applicationId, s_profile, Encoded(other))
                    .ConfigureAwait(false));
            ServiceResultException? unbound = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(m_identity), [], CompleteTrustList())).ConfigureAwait(false));

            Assert.That(unbound!.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            VerifyNoInstallation();
        }

        /// <summary>
        /// Installation cannot precede a CSR or target an application other than the one bound to that CSR.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task InstallationRejectsMissingOrDifferentRequestBeforeUsingCertificateAsync(bool requestStarted)
        {
            if (requestStarted)
            {
                SetupActiveKey();
                await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            }
            var received = new PullDcaCredentials(default, [], new TrustListDataType());

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(
                    requestStarted ? new NodeId("other-device", 0) : s_applicationId, received).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            VerifyNoInstallation();
        }

        /// <summary>
        /// A certificate for a different application URI must not reach trust validation or installation.
        /// </summary>
        [Test]
        public async Task InstallationRejectsDifferentApplicationUriAsync()
        {
            SetupActiveKey();
            await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            using Certificate other = CreateIdentity("urn:other-device");

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(other), [], CompleteTrustList())).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
            VerifyNoInstallation();
        }

        /// <summary>
        /// Matching the application URI is insufficient when the issued public key differs from the device key.
        /// </summary>
        [Test]
        public async Task InstallationRejectsDifferentPublicKeyBeforeTrustValidationAsync()
        {
            SetupActiveKey();
            await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            using Certificate other = CreateIdentity(kApplicationUri);

            await Assert.ThrowsAsync<NotSupportedException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(other), [], CompleteTrustList())).ConfigureAwait(false));

            VerifyNoInstallation();
        }

        /// <summary>
        /// An incomplete trust-list download cannot replace any current peer trust.
        /// </summary>
        [Test]
        public async Task InstallationRejectsPartialTrustListAsync()
        {
            SetupActiveKey();
            await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            TrustListDataType trust = CompleteTrustList();
            trust.SpecifiedLists = (uint)TrustListMasks.TrustedCertificates;

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(m_identity), [], trust)).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNoInstallation();
        }

        /// <summary>
        /// Received trust is isolated from ambient trust and validation failure prevents every installation effect.
        /// </summary>
        [Test]
        public async Task InstallationUsesReceivedTrustWithoutAcceptingValidationErrorsAsync()
        {
            SetupActiveKey();
            await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            using Certificate authority = CreateIdentity("urn:sample:authority");
            TrustListDataType trust = CompleteTrustList();
            trust.TrustedCertificates = [Encoded(authority)];
            trust.IssuerCertificates = [Encoded(m_identity)];
            using var cancellation = new CancellationTokenSource();
            m_manager.Setup(m => m.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), cancellation.Token))
                .Callback<CertificateCollection, TrustListIdentifier?, ValidationOptions?, CancellationToken>(
                    (chain, _, options, _) =>
                    {
                        Assert.That(chain[0].RawData, Is.EqualTo(m_identity.RawData));
                        Assert.That(options!.TrustScope!.TrustedCertificates, Is.EqualTo(trust.TrustedCertificates));
                        Assert.That(options.TrustScope.IssuerCertificates, Is.EqualTo(trust.IssuerCertificates));
                        Assert.That(options.RejectUnknownRevocationStatus, Is.True);
                        Assert.That(options.RejectSHA1SignedCertificates, Is.True);
                        Assert.That(options.MinimumCertificateKeySize, Is.EqualTo((ushort)2048));
                        Assert.That(options.AutoAcceptUntrustedCertificates, Is.False);
                        Assert.That(options.RecordRejectedCertificates, Is.False);
                        Assert.That(options.AcceptError!(m_identity,
                            new ServiceResult(StatusCodes.BadCertificateUntrusted)), Is.False);
                    })
                .ReturnsAsync(new CertificateValidationResult(false, StatusCodes.BadCertificateUntrusted, [], false));

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(Encoded(m_identity), [], trust), cancellation.Token).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            m_manager.Verify(m => m.ValidateAsync(
                It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                It.IsAny<ValidationOptions>(), cancellation.Token), Times.Once);
            VerifyNoInstallation(verifyNoValidation: false);
        }

        [Test]
        public async Task KeyPairInstallationRejectsStoreThatCannotReloadPrivateKeyAsync()
        {
            var store = new Mock<ICertificateStore>(MockBehavior.Strict);
            store.Setup(s => s.Open(m_identifier.StorePath!, false));
            store.Setup(s => s.Dispose());
            store.Setup(s => s.FindByThumbprintAsync(m_identity.Thumbprint, CancellationToken.None))
                .ReturnsAsync(() => new CertificateCollection());
            store.Setup(s => s.AddAsync(It.IsAny<Certificate>(), It.IsAny<char[]>(), CancellationToken.None))
                .Returns(Task.CompletedTask);
            store.Setup(s => s.LoadPrivateKeyAsync(
                    m_identity.Thumbprint, null, null, CoreObjectTypeIds.RsaSha256ApplicationCertificateType,
                    It.IsAny<char[]>(), CancellationToken.None))
                .ReturnsAsync((Certificate?)null);
            var provider = new Mock<ICertificateStoreProvider>(MockBehavior.Strict);
            provider.SetupGet(p => p.StoreTypeName).Returns("SampleCredentialStore");
            provider.Setup(p => p.CreateStore(m_telemetry)).Returns(store.Object);
            m_identifier.StoreType = "SampleCredentialStore";
            m_credentials = new OnboardingDeviceCredentials(m_configuration, m_telemetry, [provider.Object]);
            m_manager.Setup(m => m.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), CancellationToken.None))
                .ReturnsAsync(CertificateValidationResult.Success);
            var credentials = new PullDcaCredentials(Encoded(m_identity), [], CompleteTrustList());
            byte[] pfx = m_identity.Export(X509ContentType.Pfx);
            try
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_credentials.InstallNewKeyPairAsync(s_applicationId, s_profile, credentials,
                        ByteString.From(pfx)).ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
                store.Verify(s => s.AddAsync(It.IsAny<Certificate>(), It.IsAny<char[]>(), CancellationToken.None),
                    Times.Once);
                VerifyNoInstallation(verifyNoValidation: false);
            }
            finally
            {
                CryptoUtils.ZeroMemory(pfx);
            }
        }

        /// <summary>
        /// Certificate storage precedes trust replacement and activation; each failure stops subsequent effects.
        /// </summary>
        [TestCase("none")]
        [TestCase("certificate-store")]
        [TestCase("trust-list")]
        [TestCase("activation")]
        public async Task InstallationOrdersEffectsAndClearsPasswordAfterStorageAsync(string failureStage)
        {
            SetupActiveKey();
            var effects = new List<string>();
            char[] password = "test-store-password".ToCharArray();
            var passwordProvider = new Mock<ICertificatePasswordProvider>(MockBehavior.Strict);
            passwordProvider.Setup(p => p.GetPassword(m_identifier)).Returns(password);
            m_configuration.SecurityConfiguration.CertificatePasswordProvider = passwordProvider.Object;
            using var cancellation = new CancellationTokenSource();
            using Certificate authority = CreateIdentity("urn:sample:authority");
            TrustListDataType received = CompleteTrustList();
            received.TrustedCertificates = [Encoded(authority)];
            var failure = new InvalidOperationException("Simulated installation failure.");
            var store = new Mock<ICertificateStore>(MockBehavior.Strict);
            string storePath = m_identifier.StorePath ??
                throw new AssertionException("The application certificate store must have a path.");
            store.Setup(s => s.Open(storePath, false));
            store.Setup(s => s.Dispose());
            store.Setup(s => s.AddAsync(It.IsAny<Certificate>(), password, cancellation.Token))
                .Callback<Certificate, char[]?, CancellationToken>((certificate, actualPassword, _) =>
                {
                    Assert.That(certificate.RawData, Is.EqualTo(m_identity.RawData));
                    Assert.That(certificate.HasPrivateKey, Is.True);
                    Assert.That(actualPassword, Is.EqualTo("test-store-password".ToCharArray()));
                    effects.Add("certificate-store");
                })
                .Returns(() => failureStage == "certificate-store"
                    ? Task.FromException(failure) : Task.CompletedTask);
            var storeProvider = new Mock<ICertificateStoreProvider>(MockBehavior.Strict);
            storeProvider.SetupGet(p => p.StoreTypeName).Returns("SampleCredentialStore");
            storeProvider.Setup(p => p.CreateStore(m_telemetry)).Returns(store.Object);
            m_identifier.StoreType = "SampleCredentialStore";
            m_credentials = new OnboardingDeviceCredentials(
                m_configuration, m_telemetry, [storeProvider.Object]);
            await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile).ConfigureAwait(false);
            m_manager.Setup(m => m.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), cancellation.Token))
                .ReturnsAsync(CertificateValidationResult.Success);
            m_manager.Setup(m => m.WriteTrustListAsync(
                    TrustListIdentifier.Peers, It.IsAny<TrustListData>(), TrustListMasks.All, cancellation.Token))
                .Callback<TrustListIdentifier, TrustListData, TrustListMasks, CancellationToken>(
                    (_, trust, _, _) =>
                    {
                        Assert.That(trust.TrustedCertificates, Has.Count.EqualTo(1));
                        Assert.That(trust.TrustedCertificates[0].RawData, Is.EqualTo(authority.RawData));
                        effects.Add("trust-list");
                    })
                .Returns(() => failureStage == "trust-list" ? Task.FromException(failure) : Task.CompletedTask);
            m_manager.Setup(m => m.UpdateApplicationCertificateAsync(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType,
                    It.IsAny<Certificate>(), It.IsAny<CertificateCollection>(), cancellation.Token))
                .Callback<NodeId, Certificate, CertificateCollection?, CancellationToken>(
                    (_, certificate, issuers, _) =>
                    {
                        Assert.That(certificate.HasPrivateKey, Is.True);
                        Assert.That(certificate.RawData, Is.EqualTo(m_identity.RawData));
                        Assert.That(issuers!, Has.Count.EqualTo(1));
                        Assert.That(issuers[0].RawData, Is.EqualTo(authority.RawData));
                        effects.Add("activation");
                    })
                .Returns(() => failureStage == "activation" ? Task.FromException(failure) : Task.CompletedTask);
            var credentials = new PullDcaCredentials(Encoded(m_identity), [Encoded(authority)], received);

            if (failureStage == "none")
            {
                await m_credentials.InstallAsync(s_applicationId, credentials, cancellation.Token)
                    .ConfigureAwait(false);
                Assert.That(m_identifier.RawData, Is.Null);
                Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
                Assert.That(m_identifier.SubjectName, Is.EqualTo(m_identity.Subject));
            }
            else
            {
                InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await m_credentials.InstallAsync(s_applicationId, credentials, cancellation.Token)
                        .ConfigureAwait(false));
                Assert.That(error, Is.SameAs(failure));
                Assert.That(m_identifier.RawData, Is.EqualTo(m_identity.RawData));
                Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
            }
            string[] expected = failureStage switch
            {
                "certificate-store" => ["certificate-store"],
                "trust-list" => ["certificate-store", "trust-list"],
                _ => ["certificate-store", "trust-list", "activation"]
            };
            Assert.That(effects, Is.EqualTo(expected));
            Assert.That(password, Is.All.EqualTo('\0'));
            Assert.That(m_identity.HasPrivateKey, Is.True);
            store.Verify(s => s.Dispose(), Times.Once);
            store.Verify(s => s.AddAsync(It.IsAny<Certificate>(), password, cancellation.Token), Times.Once);
            storeProvider.Verify(p => p.CreateStore(m_telemetry), Times.Once);
        }

        /// <summary>
        /// External validation uses the host's enrollment trust without storing or activating the leaf.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ExternalValidationRequiresEnrollmentTrustWithoutInstallation(bool trusted)
        {
            using Certificate anchor = CertificateBuilder.Create("CN=Sample Enrollment CA")
                .SetCAConstraint().SetRSAKeySize(2048).CreateForRSA();
            var scope = new CertificateValidationScope([Encoded(anchor)]);
            var storeProvider = new Mock<ICertificateStoreProvider>(MockBehavior.Strict);
            m_credentials = new OnboardingDeviceCredentials(m_configuration, m_telemetry, [storeProvider.Object]);
            m_manager.Setup(m => m.ValidateAsync(
                    It.Is<CertificateCollection>(chain => chain.Count == 1 &&
                        chain[0].Thumbprint == m_identity.Thumbprint &&
                        !chain[0].HasPrivateKey),
                    TrustListIdentifier.Peers,
                    It.Is<ValidationOptions>(options => options.TrustScope == scope &&
                        options.RejectUnknownRevocationStatus == true &&
                        options.AutoAcceptUntrustedCertificates == false &&
                        !options.RecordRejectedCertificates),
                    CancellationToken.None))
                .ReturnsAsync(trusted
                    ? CertificateValidationResult.Success
                    : new CertificateValidationResult(false, StatusCodes.BadCertificateUntrusted, [], false));

            if (trusted)
            {
                await m_credentials.ValidateExternalCredentialAsync(Encoded(m_identity), m_identity, scope)
                    .ConfigureAwait(false);
            }
            else
            {
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() =>
                    m_credentials.ValidateExternalCredentialAsync(Encoded(m_identity), m_identity, scope).AsTask());
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            }

            m_manager.Verify(m => m.ValidateAsync(
                It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                It.IsAny<ValidationOptions>(), CancellationToken.None), Times.Once);
            VerifyNoInstallation(verifyNoValidation: false);
            storeProvider.Verify(value => value.CreateStore(It.IsAny<ITelemetryContext>()), Times.Never);
        }

        /// <summary>
        /// A leaf with the expected URI still requires its exact retained private key.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ExternalValidationRejectsMissingOrDifferentRequestKey(bool matchesPublicKey)
        {
            using Certificate retained = matchesPublicKey
                ? Certificate.FromRawData(m_identity.RawData)
                : CreateIdentity(kApplicationUri);
            var scope = new CertificateValidationScope([Encoded(m_identity)]);

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() =>
                m_credentials.ValidateExternalCredentialAsync(Encoded(m_identity), retained, scope).AsTask());

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNoInstallation();
        }

        /// <summary>
        /// An enrollment trust anchor is not an application leaf, even when the Device holds its key.
        /// </summary>
        [Test]
        public async Task ExternalValidationRejectsCertificateAuthorityAsLeaf()
        {
            using Certificate authority = CertificateBuilder.Create("CN=Sample Enrollment CA")
                .SetCAConstraint()
                .AddExtension(new X509SubjectAltNameExtension(kApplicationUri, ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
            ByteString encoded = Encoded(authority);

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() =>
                m_credentials.ValidateExternalCredentialAsync(
                    encoded, authority, new CertificateValidationScope([encoded])).AsTask());

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            VerifyNoInstallation();
        }

        /// <summary>
        /// External credentials activate only after their stored private key is verified, without changing peer trust.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ExternalInstallationVerifiesStoredKeyWithoutReplacingPeerTrust(bool retainsKey)
        {
            const string storeType = "SampleExternalCredentialStore";
            NodeId type = CoreObjectTypeIds.RsaSha256ApplicationCertificateType;
            using var issuers = new CertificateCollection();
            var store = new Mock<ICertificateStore>(MockBehavior.Strict);
            store.Setup(value => value.Open(m_identifier.StorePath!, false));
            store.Setup(value => value.Dispose());
            store.Setup(value => value.FindByThumbprintAsync(m_identity.Thumbprint, CancellationToken.None))
                .ReturnsAsync(() => new CertificateCollection());

            var sequence = new MockSequence();
            store.InSequence(sequence)
                .Setup(value => value.AddAsync(It.Is<Certificate>(leaf =>
                    leaf.HasPrivateKey && leaf.Thumbprint == m_identity.Thumbprint),
                    It.IsAny<char[]>(), CancellationToken.None))
                .Returns(Task.CompletedTask);
            store.InSequence(sequence)
                .Setup(value => value.LoadPrivateKeyAsync(
                    m_identity.Thumbprint, null, null, type, It.IsAny<char[]>(), CancellationToken.None))
                .ReturnsAsync(() => retainsKey ? m_identity.AddRef() : null);
            if (retainsKey)
            {
                m_manager.InSequence(sequence)
                    .Setup(value => value.UpdateApplicationCertificateAsync(
                        type, It.Is<Certificate>(leaf => leaf.HasPrivateKey), issuers, CancellationToken.None))
                    .Returns(Task.CompletedTask);
            }

            var provider = new Mock<ICertificateStoreProvider>(MockBehavior.Strict);
            provider.SetupGet(value => value.StoreTypeName).Returns(storeType);
            provider.Setup(value => value.CreateStore(m_telemetry)).Returns(store.Object);
            m_identifier.StoreType = storeType;
            m_credentials = new OnboardingDeviceCredentials(m_configuration, m_telemetry, [provider.Object]);

            if (retainsKey)
            {
                await m_credentials.InstallCompletedExternalCredentialAsync(Encoded(m_identity), m_identity, issuers)
                    .ConfigureAwait(false);
                Assert.That(m_identifier.RawData, Is.Null);
                Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
                m_manager.Verify(value => value.UpdateApplicationCertificateAsync(
                    type, It.IsAny<Certificate>(), issuers, CancellationToken.None), Times.Once);
            }
            else
            {
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() =>
                    m_credentials.InstallCompletedExternalCredentialAsync(
                        Encoded(m_identity), m_identity, issuers).AsTask());
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
                Assert.That(m_identifier.RawData, Is.EqualTo(m_identity.RawData));
                VerifyNoInstallation();
            }

            m_manager.Verify(value => value.WriteTrustListAsync(
                It.IsAny<TrustListIdentifier>(), It.IsAny<TrustListData>(),
                It.IsAny<TrustListMasks>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Cancellation is observed before key lookup, request creation, or installation side effects.
        /// </summary>
        [Test]
        public async Task CancellationPreventsAllCredentialOperationsAsync()
        {
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await m_credentials.ActivateAsync(default, cancellation.Token).ConfigureAwait(false));
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await m_credentials.CreateSigningRequestAsync(s_applicationId, s_profile, cancellation.Token)
                    .ConfigureAwait(false));
            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await m_credentials.InstallAsync(s_applicationId,
                    new PullDcaCredentials(default, [], CompleteTrustList()), cancellation.Token)
                    .ConfigureAwait(false));
            m_provider.VerifyNoOtherCalls();
            m_manager.VerifyNoOtherCalls();
        }

        /// <summary>
        /// A received certificate that is not applied remains pending without replacing the active identity.
        /// </summary>
        [Test]
        public async Task ReceivedPullReceiptWithDifferentActiveCertificateDoesNotPromoteAsync()
        {
            SetupActiveKey();
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.IsAny<CertificateIdentifier>(), It.IsAny<ICertificatePasswordProvider>(), null,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<Certificate?>((Certificate?)null));
            using Certificate issued = CreateIdentity(kApplicationUri);
            var checkpoint = new DevicePullJournalCheckpoint(
                DevicePullJournalStage.Received, CreatePullBinding(issued), null,
                new PullDcaCredentials(Encoded(issued), [], CompleteTrustList()));

            bool installed = await m_credentials.RecoverAppliedPullReceiptAsync(
                checkpoint, CancellationToken.None).ConfigureAwait(false);

            Assert.That(installed, Is.False);
            VerifyNoInstallation();
        }

        /// <summary>
        /// An installed receipt whose certificate is no longer applied reports the mismatch without reinstalling it.
        /// </summary>
        [Test]
        public async Task InstalledPullReceiptWithDifferentActiveCertificateIsRejectedAsync()
        {
            SetupActiveKey();
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.IsAny<CertificateIdentifier>(), It.IsAny<ICertificatePasswordProvider>(), null,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<Certificate?>((Certificate?)null));
            using Certificate issued = CreateIdentity(kApplicationUri);
            var checkpoint = new DevicePullJournalCheckpoint(
                DevicePullJournalStage.Installed, CreatePullBinding(issued), null,
                new PullDcaCredentials(Encoded(issued), [], CompleteTrustList()));

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.RecoverAppliedPullReceiptAsync(
                    checkpoint, CancellationToken.None).ConfigureAwait(false));

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            VerifyNoInstallation();
        }

        /// <summary>
        /// A receipt cannot recover an installed certificate belonging to a different retained signing key.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PullReceiptWithDifferentSigningKeyIsRejectedBeforeStoreAccessAsync(
            bool installed)
        {
            using Certificate issued = CreateIdentity(kApplicationUri);
            var checkpoint = new DevicePullJournalCheckpoint(
                installed ? DevicePullJournalStage.Installed : DevicePullJournalStage.Received,
                CreatePullBinding(m_identity), null,
                new PullDcaCredentials(Encoded(issued), [], CompleteTrustList()));

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.RecoverAppliedPullReceiptAsync(
                    checkpoint, CancellationToken.None).ConfigureAwait(false));

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            m_provider.VerifyNoOtherCalls();
            m_manager.VerifyNoOtherCalls();
            VerifyNoInstallation();
        }

        /// <summary>
        /// Recovery rejects a missing, public-only, or replaced persisted identity
        /// even when its cached identity matches.
        /// </summary>
        [TestCase(false, "missing")]
        [TestCase(true, "missing")]
        [TestCase(false, "public-only")]
        [TestCase(true, "public-only")]
        [TestCase(false, "replaced")]
        [TestCase(true, "replaced")]
        public async Task CachedPullIdentityWithoutMatchingPersistedKeyDoesNotPromoteAsync(
            bool installed,
            string persistedIdentity)
        {
            SetupActiveKey();
            using Certificate replacement = CreateIdentity(kApplicationUri);
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.Is<CertificateIdentifier>(identifier =>
                        identifier.StoreType == m_identifier.StoreType &&
                        identifier.StorePath == m_identifier.StorePath &&
                        identifier.Thumbprint == m_identity.Thumbprint),
                    It.IsAny<ICertificatePasswordProvider>(), null, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Certificate?>(persistedIdentity switch
                {
                    "missing" => null,
                    "public-only" => Certificate.FromRawData(m_identity.RawData),
                    _ => replacement.AddRef()
                }));
            var checkpoint = new DevicePullJournalCheckpoint(
                installed ? DevicePullJournalStage.Installed : DevicePullJournalStage.Received,
                CreatePullBinding(m_identity), null,
                new PullDcaCredentials(Encoded(m_identity), [], CompleteTrustList()));

            if (installed)
            {
                ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_credentials.RecoverAppliedPullReceiptAsync(checkpoint, CancellationToken.None)
                        .ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            }
            else
            {
                bool promoted = await m_credentials.RecoverAppliedPullReceiptAsync(checkpoint, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(promoted, Is.False);
            }

            m_provider.Verify(value => value.GetPrivateKeyCertificateAsync(
                It.IsAny<CertificateIdentifier>(), It.IsAny<ICertificatePasswordProvider>(), null,
                It.IsAny<CancellationToken>()), Times.Exactly(2));
            VerifyNoInstallation();
        }

        /// <summary>
        /// A matching cached and persisted identity cannot authorize recovery when any received trust set differs.
        /// </summary>
        [TestCase("trusted-certificates")]
        [TestCase("issuer-certificates")]
        [TestCase("trusted-crls")]
        [TestCase("issuer-crls")]
        public async Task CachedPullIdentityWithDifferentTrustSetDoesNotPromoteAsync(string trustSet)
        {
            SetupActiveKey();
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.Is<CertificateIdentifier>(identifier => identifier.Thumbprint == m_identity.Thumbprint),
                    It.IsAny<ICertificatePasswordProvider>(), null, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Certificate?>(m_identity.AddRef()));
            m_manager.Setup(value => value.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CertificateValidationResult.Success);
            m_manager.Setup(value => value.ReadTrustListAsync(
                    TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new TrustListData());
            TrustListDataType expected = CompleteTrustList();
            ByteString certificate = Encoded(m_identity);
            var crl = ByteString.From(CrlBuilder.Create(m_identity.SubjectName)
                .SetThisUpdate(DateTime.UtcNow.AddMinutes(-1))
                .SetNextUpdate(DateTime.UtcNow.AddDays(1))
                .CreateForRSA(m_identity).RawData.AsSpan());
            switch (trustSet)
            {
                case "trusted-certificates":
                    expected.TrustedCertificates = [certificate];
                    break;
                case "issuer-certificates":
                    expected.IssuerCertificates = [certificate];
                    break;
                case "trusted-crls":
                    expected.TrustedCrls = [crl];
                    break;
                case "issuer-crls":
                    expected.IssuerCrls = [crl];
                    break;
            }
            var checkpoint = new DevicePullJournalCheckpoint(
                DevicePullJournalStage.Received, CreatePullBinding(m_identity), null,
                new PullDcaCredentials(certificate, [], expected));

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.RecoverAppliedPullReceiptAsync(checkpoint, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            m_manager.Verify(value => value.ReadTrustListAsync(
                TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()), Times.Exactly(2));
            VerifyNoInstallation(verifyNoValidation: false);
        }

        /// <summary>
        /// Exact persisted credentials promote the receipt and resume activation only when the cache is not applied.
        /// </summary>
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, false, true)]
        [TestCase(true, false, true)]
        public async Task ExactPersistedPullCredentialsRecoverWithoutStoreWritesAsync(
            bool alreadyInstalled,
            bool alreadyActive,
            bool activationInterrupted)
        {
            const string registrarUri = "urn:sample:registrar";
            using Certificate authority = CertificateBuilder.Create("CN=Recovery registrar")
                .SetCAConstraint()
                .AddExtension(new X509SubjectAltNameExtension(registrarUri, ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
            byte[] csr = DefaultCertificateFactory.Instance.CreateSigningRequest(m_identity);
            var request = new Pkcs10CertificationRequest(csr);
            using Certificate issued = CertificateBuilder.Create(request.Subject)
                .AddExtension(new X509SubjectAltNameExtension(kApplicationUri, ["localhost"]))
                .SetIssuer(authority)
                .SetRSAPublicKey(request.SubjectPublicKeyInfo)
                .CreateForRSA();
            using Certificate paired = DefaultCertificateFactory.Instance.CreateWithPrivateKey(issued, m_identity);
            IX509CRL trustedCrl = CrlBuilder.Create(authority.SubjectName)
                .SetThisUpdate(DateTime.UtcNow.AddMinutes(-1))
                .SetNextUpdate(DateTime.UtcNow.AddDays(1))
                .CreateForRSA(authority);
            IX509CRL issuerCrl = CrlBuilder.Create(authority.SubjectName)
                .SetThisUpdate(DateTime.UtcNow.AddMinutes(-2))
                .SetNextUpdate(DateTime.UtcNow.AddDays(2))
                .CreateForRSA(authority);
            var credentials = new PullDcaCredentials(Encoded(issued), [Encoded(authority)],
                new TrustListDataType
                {
                    SpecifiedLists = (uint)TrustListMasks.All,
                    TrustedCertificates = [Encoded(authority)],
                    IssuerCertificates = [Encoded(authority)],
                    TrustedCrls = [ByteString.From(trustedCrl.RawData.AsSpan())],
                    IssuerCrls = [ByteString.From(issuerCrl.RawData.AsSpan())]
                });
            bool activated = alreadyActive;
            int activationCalls = 0;
            var interruption = new InvalidOperationException("Activation did not complete.");
            m_manager.Setup(value => value.AcquireApplicationCertificateByType(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType))
                .Returns(() =>
                {
                    using var issuers = new CertificateCollection();
                    if (!activated)
                    {
                        return new CertificateEntry(
                            m_identity, issuers, CoreObjectTypeIds.RsaSha256ApplicationCertificateType);
                    }
                    issuers.Add(authority);
                    return new CertificateEntry(
                        paired, issuers, CoreObjectTypeIds.RsaSha256ApplicationCertificateType);
                });
            if (!alreadyActive)
            {
                m_manager.Setup(value => value.UpdateApplicationCertificateAsync(
                        CoreObjectTypeIds.RsaSha256ApplicationCertificateType,
                        It.IsAny<Certificate>(), It.IsAny<CertificateCollection>(),
                        It.IsAny<CancellationToken>()))
                    .Callback<NodeId, Certificate, CertificateCollection?, CancellationToken>((_, value, chain, _) =>
                    {
                        Assert.That(value.RawData, Is.EqualTo(issued.RawData));
                        Assert.That(value.HasPrivateKey, Is.True);
                        Assert.That(chain, Has.Count.EqualTo(1));
                        Assert.That(chain![0].RawData, Is.EqualTo(authority.RawData));
                        activationCalls++;
                        if (activationInterrupted && activationCalls == 1)
                        {
                            throw interruption;
                        }
                        activated = true;
                    })
                    .Returns(Task.CompletedTask);
            }
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.Is<CertificateIdentifier>(identifier =>
                        identifier.StoreType == m_identifier.StoreType &&
                        identifier.StorePath == m_identifier.StorePath &&
                        identifier.Thumbprint == issued.Thumbprint),
                    It.IsAny<ICertificatePasswordProvider>(), null, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Certificate?>(paired.AddRef()));
            m_manager.Setup(value => value.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CertificateValidationResult.Success);
            m_manager.Setup(value => value.ReadTrustListAsync(
                    TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new TrustListData
                {
                    TrustedCertificates = new CertificateCollection { authority },
                    IssuerCertificates = new CertificateCollection { authority },
                    TrustedCrls = [new X509CRL(trustedCrl)],
                    IssuerCrls = [new X509CRL(issuerCrl)]
                });
            string directory = Path.Combine(
                Path.GetTempPath(), nameof(OnboardingDeviceCredentialsTests), Guid.NewGuid().ToString("N"));
            try
            {
                using var files = new PushRegistrarCheckpointFiles(directory);
                var journal = new DevicePullJournal(files, kApplicationUri, registrarUri, m_telemetry);
                PullDcaSigningBinding binding = CreatePullBinding(m_identity) with
                {
                    RequestId = NodeId.Null,
                    SigningRequest = ByteString.From(csr.AsSpan()),
                    RegistrarChannelCertificate = Encoded(authority)
                };
                await journal.RecordDispatchAsync(binding).ConfigureAwait(false);
                binding = binding with { RequestId = new NodeId(3u) };
                await journal.RecordStartedAsync(binding).ConfigureAwait(false);
                await journal.GetOrCreateAsync(binding.Registrar, binding.ApplicationId, binding.RequestId,
                    binding.Profile, _ => new ValueTask<PullDcaCertificateReceipt>(
                        new PullDcaCertificateReceipt(credentials.Certificate, credentials.IssuerCertificates)))
                    .ConfigureAwait(false);
                await journal.RecordReceivedAsync(binding, credentials).ConfigureAwait(false);
                if (alreadyInstalled)
                {
                    await journal.RecordInstalledAsync(
                        binding.AttemptId, Encoded(authority), credentials).ConfigureAwait(false);
                }
                m_credentials.UsePullJournal(journal);
                DevicePullJournalCheckpoint checkpoint = (await journal.ReadAsync().ConfigureAwait(false))!;

                if (activationInterrupted)
                {
                    InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(
                        async () => await m_credentials.RecoverAppliedPullReceiptAsync(
                            checkpoint, CancellationToken.None)
                            .ConfigureAwait(false)).ConfigureAwait(false);
                    Assert.That(failure, Is.SameAs(interruption));
                    Assert.That(activated, Is.False);
                    Assert.That(m_identifier.RawData, Is.EqualTo(m_identity.RawData));
                    DevicePullJournalCheckpoint interrupted = (await journal.ReadAsync().ConfigureAwait(false))!;
                    Assert.That(interrupted.Stage, Is.EqualTo(checkpoint.Stage));
                    Assert.That(interrupted.Binding.AttemptId, Is.EqualTo(binding.AttemptId));
                    Assert.That(interrupted.Credentials!.Certificate, Is.EqualTo(credentials.Certificate));
                }
                bool recovered = await m_credentials.RecoverAppliedPullReceiptAsync(checkpoint, CancellationToken.None)
                    .ConfigureAwait(false);
                DevicePullJournalCheckpoint retained = (await journal.ReadAsync().ConfigureAwait(false))!;

                Assert.That(recovered, Is.True);
                Assert.That(retained.Stage, Is.EqualTo(DevicePullJournalStage.Installed));
                Assert.That(retained.Binding.AttemptId, Is.EqualTo(binding.AttemptId));
                PullDcaCredentials retainedCredentials = retained.Credentials ??
                    throw new AssertionException("The installed journal lost its credentials.");
                Assert.That(retainedCredentials.Certificate, Is.EqualTo(credentials.Certificate));
                Assert.That(retainedCredentials.IssuerCertificates, Is.EqualTo(credentials.IssuerCertificates));
                Assert.That(retainedCredentials.TrustList.TrustedCertificates,
                    Is.EqualTo(credentials.TrustList.TrustedCertificates));
                Assert.That(retainedCredentials.TrustList.IssuerCertificates,
                    Is.EqualTo(credentials.TrustList.IssuerCertificates));
                Assert.That(retainedCredentials.TrustList.TrustedCrls,
                    Is.EqualTo(credentials.TrustList.TrustedCrls));
                Assert.That(retainedCredentials.TrustList.IssuerCrls,
                    Is.EqualTo(credentials.TrustList.IssuerCrls));
                m_provider.VerifyAll();
                m_manager.Verify(value => value.ReadTrustListAsync(
                    TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()),
                    Times.Exactly(alreadyActive ? 1 : activationInterrupted ? 3 : 2));
                m_manager.Verify(value => value.UpdateApplicationCertificateAsync(
                    It.IsAny<NodeId>(), It.IsAny<Certificate>(), It.IsAny<CertificateCollection>(),
                    It.IsAny<CancellationToken>()),
                    Times.Exactly(alreadyActive ? 0 : activationInterrupted ? 2 : 1));
                m_manager.Verify(value => value.WriteTrustListAsync(
                    It.IsAny<TrustListIdentifier>(), It.IsAny<TrustListData>(),
                    It.IsAny<TrustListMasks>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(activated, Is.True);
                Assert.That(m_identifier.RawData, alreadyActive ? Is.EqualTo(m_identity.RawData) : Is.Null);
                Assert.That(m_identifier.Thumbprint,
                    Is.EqualTo(alreadyActive ? m_identity.Thumbprint : issued.Thumbprint));
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        /// <summary>
        /// A persisted issued key pair cannot authorize recovery while the complete trust stores differ.
        /// </summary>
        [Test]
        public async Task PullRecoveryWithPersistedKeyAndDifferentTrustDoesNotReplaceTrustAsync()
        {
            SetupActiveKey();
            using Certificate issued = CreateIdentity(kApplicationUri);
            m_provider.Setup(value => value.GetPrivateKeyCertificateAsync(
                    It.IsAny<CertificateIdentifier>(), It.IsAny<ICertificatePasswordProvider>(), null,
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Certificate?>(issued.AddRef()));
            m_manager.Setup(value => value.ValidateAsync(
                    It.IsAny<CertificateCollection>(), TrustListIdentifier.Peers,
                    It.IsAny<ValidationOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CertificateValidationResult.Success);
            m_manager.Setup(value => value.ReadTrustListAsync(
                    TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new TrustListData());
            TrustListDataType expected = CompleteTrustList();
            expected.TrustedCertificates = [Encoded(issued)];
            var checkpoint = new DevicePullJournalCheckpoint(
                DevicePullJournalStage.Received, CreatePullBinding(issued), null,
                new PullDcaCredentials(Encoded(issued), [], expected));

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.RecoverAppliedPullReceiptAsync(
                    checkpoint, CancellationToken.None).ConfigureAwait(false));

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            m_provider.VerifyAll();
            m_manager.Verify(value => value.ReadTrustListAsync(
                TrustListIdentifier.Peers, TrustListMasks.All, It.IsAny<CancellationToken>()), Times.Once);
            VerifyNoInstallation(verifyNoValidation: false);
        }

        /// <summary>
        /// Receipt recovery checks the issued certificate's application URI before consulting stores.
        /// </summary>
        [Test]
        public async Task PullRecoveryWithDifferentApplicationUriIsRejectedBeforeStoreAccessAsync()
        {
            using Certificate issued = CreateIdentity("urn:other:application");
            var checkpoint = new DevicePullJournalCheckpoint(
                DevicePullJournalStage.Received, CreatePullBinding(issued), null,
                new PullDcaCredentials(Encoded(issued), [], CompleteTrustList()));

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_credentials.RecoverAppliedPullReceiptAsync(
                    checkpoint, CancellationToken.None).ConfigureAwait(false));

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
            m_provider.VerifyNoOtherCalls();
            m_manager.VerifyNoOtherCalls();
            VerifyNoInstallation();
        }

        /// <summary>
        /// Creates complete public request evidence for local recovery checks without a transport.
        /// </summary>
        private PullDcaSigningBinding CreatePullBinding(Certificate signingKey)
        {
            return new PullDcaSigningBinding(
                new PullDcaRegistrar(new Uri("opc.tcp://registrar.example:4840"),
                    new NodeId(1u), new NodeId(2u)),
                s_applicationId, new NodeId(3u), s_profile, default,
                Encoded(signingKey), Encoded(m_identity), Encoded(m_identity),
                "urn:sample:registrar", [Namespaces.OpcUa], Guid.NewGuid());
        }

        /// <summary>
        /// Supplies a separately owned entry for each production acquisition.
        /// </summary>
        private void SetupActiveKey()
        {
            m_manager.Setup(m => m.AcquireApplicationCertificateByType(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType))
                .Returns(() =>
                {
                    using var issuers = new CertificateCollection();
                    return new CertificateEntry(
                        m_identity, issuers, CoreObjectTypeIds.RsaSha256ApplicationCertificateType);
                });
        }

        /// <summary>
        /// Reject paths must not publish certificate or trust updates.
        /// </summary>
        private void VerifyNoInstallation(bool verifyNoValidation = true)
        {
            m_manager.Verify(m => m.WriteTrustListAsync(
                It.IsAny<TrustListIdentifier>(), It.IsAny<TrustListData>(),
                It.IsAny<TrustListMasks>(), It.IsAny<CancellationToken>()), Times.Never);
            m_manager.Verify(m => m.UpdateApplicationCertificateAsync(
                It.IsAny<NodeId>(), It.IsAny<Certificate>(), It.IsAny<CertificateCollection>(),
                It.IsAny<CancellationToken>()), Times.Never);
            if (verifyNoValidation)
            {
                m_manager.Verify(m => m.ValidateAsync(
                    It.IsAny<CertificateCollection>(), It.IsAny<TrustListIdentifier>(),
                    It.IsAny<ValidationOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            }
            Assert.That(m_identifier.RawData, Is.EqualTo(m_identity.RawData));
            Assert.That(m_identifier.Thumbprint, Is.EqualTo(m_identity.Thumbprint));
        }

        /// <summary>
        /// Creates an application certificate with a real exportable RSA private key.
        /// </summary>
        private static Certificate CreateIdentity(string applicationUri)
        {
            return CertificateBuilder.Create("CN=Sample DCA")
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(TimeSpan.FromDays(2))
                .AddExtension(new X509SubjectAltNameExtension(applicationUri, ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        /// <summary>
        /// Copies the certificate bytes independently from the fixture's handle.
        /// </summary>
        private static ByteString Encoded(Certificate certificate)
        {
            return ByteString.From(certificate.RawData.AsSpan());
        }

        /// <summary>
        /// Represents a downloaded trust list with all standard sections present.
        /// </summary>
        private static TrustListDataType CompleteTrustList()
        {
            return new TrustListDataType { SpecifiedLists = (uint)TrustListMasks.All };
        }

        /// <summary>The application URI installed on this device.</summary>
        private const string kApplicationUri = "urn:sample:onboarding:dca";

        /// <summary>The registrar-assigned DCA application identifier.</summary>
        private static readonly NodeId s_applicationId = new("sample-dca", 0);

        /// <summary>The sample's supported credential profile.</summary>
        private static readonly PullDcaCertificateProfile s_profile = new(
            new NodeId("default-group", 0), CoreObjectTypeIds.RsaSha256ApplicationCertificateType);

        /// <summary>The fixture-owned private identity.</summary>
        private Certificate m_identity = null!;

        /// <summary>The strict on-demand key provider.</summary>
        private Mock<ICertificateProvider> m_provider = null!;

        /// <summary>The strict manager observing installation side effects.</summary>
        private Mock<ICertificateManager> m_manager = null!;

        /// <summary>The configured application certificate identifier.</summary>
        private CertificateIdentifier m_identifier = null!;

        /// <summary>The host-owned sample configuration.</summary>
        private ApplicationConfiguration m_configuration = null!;

        /// <summary>The sample implementation under test.</summary>
        private OnboardingDeviceCredentials m_credentials = null!;

        /// <summary>The test's telemetry context.</summary>
        private ITelemetryContext m_telemetry = null!;
    }
}
