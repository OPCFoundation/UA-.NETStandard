// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using FdoOnboarding;
using Moq;
using NUnit.Framework;
using OnboardingRegistrar;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Onboarding;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using CoreObjectTypeIds = Opc.Ua.ObjectTypeIds;

namespace Opc.Ua.Gds.Tests.Onboarding
{
    /// <summary>
    /// Exercises the sample's durable eligibility check independently of certificate trust and the FDO transport.
    /// </summary>
    [TestFixture]
    [Category("Onboarding")]
    public sealed class FdoRegistrarEnrollmentPolicyTests
    {
        /// <summary>
        /// A staged first publication cannot be mistaken for an unused enrollment.
        /// </summary>
        [Test]
        public async Task OrphanedStagingFileBlocksNewIssuance()
        {
            string directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(Path.Combine(directory, "enrollment.bin.pending"), [1])
                    .ConfigureAwait(false);
                using var store = new FileFdoEnrollmentReceiptStore(directory);
                bool invoked = false;
                await Assert.ThrowsAsync<InvalidDataException>(() => store.CreateAsync(_ =>
                {
                    invoked = true;
                    return ValueTask.FromResult(s_csr);
                }).AsTask());
                Assert.That(invoked, Is.False);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// The voucher handle checks registry material on each operation rather than caching stale bytes.
        /// </summary>
        [Test]
        public async Task VoucherHandleRejectsMissingOrWrongSizedSecret()
        {
            var secrets = new InMemorySecretStore();
            var id = new SecretIdentifier("test-voucher", secrets.StoreType);
            var handle = new SecretStoreFdoVoucherHandle(
                new SecretRegistry(secrets), id, FdoDeviceHmacAlgorithm.HmacSha256);
            await Assert.ThrowsAsync<ServiceResultException>(() => handle.ComputeAsync(default, default).AsTask());
            await secrets.SetAsync(id, new byte[31]).ConfigureAwait(false);
            await Assert.ThrowsAsync<ServiceResultException>(() => handle.ComputeAsync(default, default).AsTask());
            byte[] key = new byte[32];
            byte[] payload = [1, 2, 3];
            await secrets.SetAsync(id, key).ConfigureAwait(false);
            ReadOnlyMemory<byte> result = await handle.ComputeAsync(payload, default).ConfigureAwait(false);
            Assert.That(result.ToArray(), Is.EqualTo(HMACSHA256.HashData(key, payload)));
            await secrets.RemoveAsync(id).ConfigureAwait(false);
            await Assert.ThrowsAsync<ServiceResultException>(() => handle.ComputeAsync(default, default).AsTask());
        }

        /// <summary>
        /// A failed signing outcome leaves a restart fence without admitting the device.
        /// </summary>
        [Test]
        public async Task UncertainSigningBlocksNewIssuanceAfterRestart()
        {
            string directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                var error = new InvalidOperationException("Signing outcome unknown.");
                var issuer = new Mock<ICertificateGroupWithAuthenticatedSigningRequest>(MockBehavior.Strict);
                issuer.Setup(group => group.SigningRequestForAuthenticatedEvidenceAsync(
                        CoreObjectTypeIds.RsaSha256ApplicationCertificateType, Subject, Application, Product,
                        It.IsAny<ArrayOf<string>>(), It.IsAny<ArrayOf<string>>(), s_csr, CancellationToken.None))
                    .ThrowsAsync(error);
                Guid run = Guid.NewGuid();
                using (var store = new FileFdoEnrollmentReceiptStore(directory))
                {
                    FdoRegistrarEnrollmentPolicy policy = CreatePolicy(store, issuer.Object);
                    Assert.That(await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        policy.AuthorizeAndIssueAsync(run, s_device, s_attestation, s_csr).AsTask()),
                        Is.SameAs(error));
                }
                using var reopened = new FileFdoEnrollmentReceiptStore(directory);
                FdoRegistrarEnrollmentPolicy restarted = CreatePolicy(reopened, issuer.Object);
                ServiceResultException blocked = await Assert.ThrowsAsync<ServiceResultException>(() =>
                    restarted.AuthorizeAndIssueAsync(Guid.NewGuid(), s_device, s_attestation, s_csr).AsTask());
                Assert.That(blocked.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                await AssertDeniedAsync(restarted, s_otherCertificate, [Product, Application]).ConfigureAwait(false);
                issuer.VerifyAll();
                Assert.That(issuer.Invocations, Has.Count.EqualTo(1));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// In-memory enrollment storage admits one issuance and changes only the matching receipt.
        /// </summary>
        [Test]
        public async Task InMemoryReceiptStoreSerializesCreationAndChecksReplacement()
        {
            using var store = new InMemoryFdoEnrollmentReceiptStore();
            Assert.That((await store.ReadAsync().ConfigureAwait(false)).IsNull, Is.True);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ByteString pending = ByteString.From([1]);
            ByteString committed = ByteString.From([2]);
            Task first = store.CreateAsync(async token =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                return pending;
            }).AsTask();
            await entered.Task.ConfigureAwait(false);
            bool competingFactoryCalled = false;
            Task second = store.CreateAsync(_ =>
            {
                competingFactoryCalled = true;
                return ValueTask.FromResult(committed);
            }).AsTask();
            release.SetResult();
            await first.ConfigureAwait(false);
            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(() => second);
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(competingFactoryCalled, Is.False);
            Assert.That(await store.TryReplaceAsync(committed, pending).ConfigureAwait(false), Is.False);
            Assert.That(await store.TryReplaceAsync(pending, committed).ConfigureAwait(false), Is.True);
            Assert.That(await store.ReadAsync().ConfigureAwait(false), Is.EqualTo(committed));
        }

        /// <summary>
        /// Issuance alone cannot admit a certificate; only the exact committed leaf and approved identities qualify.
        /// </summary>
        [Test]
        public async Task OnlyCommittedMatchingCertificateIsAdmittedAfterRestart()
        {
            string directory = Path.Combine(Path.GetTempPath(), "fdo-admission-" + Guid.NewGuid().ToString("N"));
            Guid run = Guid.NewGuid();
            try
            {
                using Certificate issued = CertificateBuilder.Create(Subject).CreateForRSA();
                Mock<ICertificateGroupWithAuthenticatedSigningRequest> issuer = CreateIssuer(issued);
                ByteString certificate;
                using (var receipts = new FileFdoEnrollmentReceiptStore(directory))
                {
                    FdoRegistrarEnrollmentPolicy policy = CreatePolicy(receipts, issuer.Object);
                    certificate = await policy.AuthorizeAndIssueAsync(run, s_device, s_attestation, s_csr)
                        .ConfigureAwait(false);
                    Assert.That(certificate, Is.EqualTo(ByteString.From(issued.RawData.AsSpan())));
                    await AssertDeniedAsync(policy, certificate, [Product, Application]).ConfigureAwait(false);
                }

                using (var receipts = new FileFdoEnrollmentReceiptStore(directory))
                {
                    FdoRegistrarEnrollmentPolicy policy = CreatePolicy(receipts, issuer.Object);
                    await AssertDeniedAsync(policy, certificate, [Product, Application]).ConfigureAwait(false);
                    await policy.CommitAsync(run, s_device, s_attestation, s_csr, certificate)
                        .ConfigureAwait(false);
                    await policy.CommitAsync(run, s_device, s_attestation, s_csr, certificate)
                        .ConfigureAwait(false);
                }

                using (var receipts = new FileFdoEnrollmentReceiptStore(directory))
                {
                    FdoRegistrarEnrollmentPolicy restarted = CreatePolicy(receipts, issuer.Object);
                    ServiceResultException blocked = await Assert.ThrowsAsync<ServiceResultException>(() =>
                        restarted.AuthorizeAndIssueAsync(Guid.NewGuid(), s_device, s_attestation, s_csr).AsTask());
                    Assert.That(blocked.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                    await AssertDeniedAsync(restarted, s_otherCertificate, [Product, Application])
                        .ConfigureAwait(false);
                    await AssertDeniedAsync(restarted, certificate, [Product]).ConfigureAwait(false);
                    DeviceRegistrarExternalAuthenticationResult decision = await restarted.EvaluateAsync(
                        certificate, [Product, Application]).ConfigureAwait(false);
                    Assert.That(decision.ProductInstanceUri, Is.EqualTo(Product));
                    Assert.That(decision.Decision.Application.ApplicationUri, Is.EqualTo(Application));
                }

                using var changedReceipts = new FileFdoEnrollmentReceiptStore(directory);
                var changedApproval = new FdoRegistrarEnrollmentPolicy(
                    changedReceipts, new PullRegistrarPolicy(Product, Application), Product, Application, Subject,
                    s_device, ByteString.From(SHA256.HashData(s_otherCertificate.Span)), issuer.Object);
                await AssertDeniedAsync(changedApproval, certificate, [Product, Application]).ConfigureAwait(false);
                issuer.VerifyAll();
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// A commit cannot invent, change, or replace a retained issuance.
        /// </summary>
        [Test]
        public async Task CommitRejectsAbsentOrChangedIssuance()
        {
            string directory = Path.Combine(Path.GetTempPath(), "fdo-admission-" + Guid.NewGuid().ToString("N"));
            Guid run = Guid.NewGuid();
            try
            {
                using Certificate issued = CertificateBuilder.Create(Subject).CreateForRSA();
                Mock<ICertificateGroupWithAuthenticatedSigningRequest> issuer = CreateIssuer(issued);
                using var receipts = new FdoSampleReceiptStore(directory, Product, Application);
                FdoRegistrarEnrollmentPolicy policy = CreatePolicy(receipts, issuer.Object);
                ServiceResultException absent = await Assert.ThrowsAsync<ServiceResultException>(
                    () => policy.CommitAsync(run, s_device, s_attestation, s_csr, s_otherCertificate).AsTask());
                Assert.That(absent.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));

                ByteString certificate = await policy.AuthorizeAndIssueAsync(run, s_device, s_attestation, s_csr)
                    .ConfigureAwait(false);
                ServiceResultException changed = await Assert.ThrowsAsync<ServiceResultException>(
                    () => policy.CommitAsync(run, s_device, s_attestation, s_csr, s_otherCertificate).AsTask());
                Assert.That(changed.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                ServiceResultException competing = await Assert.ThrowsAsync<ServiceResultException>(
                    () => policy.AuthorizeAndIssueAsync(Guid.NewGuid(), s_device, s_attestation, s_csr).AsTask());
                Assert.That(competing.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                await AssertDeniedAsync(policy, certificate, [Product, Application]).ConfigureAwait(false);
                issuer.Verify(group => group.SigningRequestForAuthenticatedEvidenceAsync(
                    It.IsAny<NodeId>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<ArrayOf<string>>(), It.IsAny<ArrayOf<string>>(), It.IsAny<ByteString>(),
                    It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// The trusted protocol evidence must match both parts of the operator's Device approval before signing.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task UnapprovedDeviceCannotReachTheIssuer(bool wrongGuid)
        {
            string directory = Path.Combine(Path.GetTempPath(), "fdo-admission-" + Guid.NewGuid().ToString("N"));
            byte[] alternateGuid = s_device.ToArray();
            alternateGuid[0] = 1;
            ByteString device = wrongGuid ? ByteString.From(alternateGuid) : s_device;
            ByteString attestation = wrongGuid ? s_attestation : s_otherCertificate;
            try
            {
                var issuer = new Mock<ICertificateGroupWithAuthenticatedSigningRequest>(MockBehavior.Strict);
                using var receipts = new FdoSampleReceiptStore(directory, Product, Application);
                FdoRegistrarEnrollmentPolicy policy = CreatePolicy(receipts, issuer.Object);

                ServiceResultException denied = await Assert.ThrowsAsync<ServiceResultException>(
                    () => policy.AuthorizeAndIssueAsync(Guid.NewGuid(), device, attestation, s_csr).AsTask());

                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                issuer.VerifyNoOtherCalls();
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// A real issuer and its trust list accept the sample DCA only after the matched receipt is committed.
        /// </summary>
        [Test]
        public async Task RealIssuerCredentialRequiresCommittedEnrollmentForRegistrarAdmission()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string directory = Path.Combine(Path.GetTempPath(), "fdo-issuer-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var configuration = new CertificateGroupConfiguration
                {
                    SubjectName = "CN=FDO External Test CA",
                    BaseStorePath = directory,
                    CertificateTypes = [nameof(CoreObjectTypeIds.RsaSha256ApplicationCertificateType)]
                };
                using var factory = new CertificateGroup(telemetry);
                using ICertificateGroup group = factory.Create(Path.Combine(directory, "authorities"), configuration);
                await group.InitAsync().ConfigureAwait(false);
                var issuer = (ICertificateGroupWithAuthenticatedSigningRequest)group;
                using var receipts = new FdoSampleReceiptStore(Path.Combine(directory, "receipts"), Product, Application);
                FdoRegistrarEnrollmentPolicy policy = CreatePolicy(receipts, issuer);
                using Certificate deviceKey = CertificateBuilder.Create("CN=Unapproved CSR Subject").CreateForRSA();
                ByteString csr = ByteString.From(DefaultCertificateFactory.Instance.CreateSigningRequest(deviceKey));
                Guid run = Guid.NewGuid();
                ByteString der = await policy.AuthorizeAndIssueAsync(run, s_device, s_attestation, csr)
                    .ConfigureAwait(false);
                using Certificate issued = Certificate.FromRawData(der.ToArray());
                Assert.That(issued.Subject, Is.EqualTo(Subject));

                await using var certificates = new CertificateManager(telemetry);
                certificates.RegisterTrustList(
                    ExternalAuthenticationProvider.AuthenticationAuthorities, configuration.TrustedListPath);
                var provider = new ExternalAuthenticationProvider(certificates, policy);

                ServiceResultException denied = await Assert.ThrowsAsync<ServiceResultException>(
                    () => provider.EvaluateAsync(der).AsTask());
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                await policy.CommitAsync(run, s_device, s_attestation, csr, der).ConfigureAwait(false);
                DeviceRegistrarExternalAuthenticationResult? admitted = await provider.EvaluateAsync(der)
                    .ConfigureAwait(false);
                Assert.That(admitted, Is.Not.Null);
                Assert.That(admitted!.ProductInstanceUri, Is.EqualTo(Product));
                Assert.That(admitted.Decision.Application.ApplicationUri, Is.EqualTo(Application));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        /// <summary>
        /// Constructs the policy with the operator's approved Device and issuance identity.
        /// </summary>
        private static FdoRegistrarEnrollmentPolicy CreatePolicy(
            IFdoEnrollmentReceiptStore receipts,
            ICertificateGroupWithAuthenticatedSigningRequest issuer)
        {
            return new FdoRegistrarEnrollmentPolicy(
                receipts, new PullRegistrarPolicy(Product, Application), Product, Application, Subject,
                s_device, ByteString.From(SHA256.HashData(s_attestation.Span)), issuer);
        }

        /// <summary>
        /// Accepts only the exact authenticated CSR and the operator-selected certificate identity.
        /// </summary>
        private static Mock<ICertificateGroupWithAuthenticatedSigningRequest> CreateIssuer(Certificate issued)
        {
            var issuer = new Mock<ICertificateGroupWithAuthenticatedSigningRequest>(MockBehavior.Strict);
            issuer.Setup(group => group.SigningRequestForAuthenticatedEvidenceAsync(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType, Subject, Application, Product,
                    It.Is<ArrayOf<string>>(uris => uris.Count == 0),
                    It.Is<ArrayOf<string>>(domains => domains.Count == 0), s_csr, CancellationToken.None))
                .ReturnsAsync(() => issued.AddRef());
            return issuer;
        }

        /// <summary>
        /// Confirms the policy denies admission rather than selecting another authentication path.
        /// </summary>
        private static async Task AssertDeniedAsync(
            FdoRegistrarEnrollmentPolicy policy, ByteString certificate, ArrayOf<string> certificateUris)
        {
            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                () => policy.EvaluateAsync(certificate, certificateUris).AsTask());
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>The explicitly approved product instance.</summary>
        private const string Product = "urn:sample:product";

        /// <summary>The explicitly approved DCA application.</summary>
        private const string Application = "urn:sample:dca";

        /// <summary>The operator-approved DCA certificate subject.</summary>
        private const string Subject = "CN=Sample DCA";

        /// <summary>The wire-order Device GUID.</summary>
        private static readonly ByteString s_device = ByteString.From(new byte[16]);

        /// <summary>Attestation bytes already checked by the role.</summary>
        private static readonly ByteString s_attestation = ByteString.From(new byte[] { 1 });

        /// <summary>Request bytes already checked by the role.</summary>
        private static readonly ByteString s_csr = ByteString.From(new byte[] { 2 });

        /// <summary>A different leaf presented to the policy.</summary>
        private static readonly ByteString s_otherCertificate = ByteString.From(new byte[] { 4 });
    }
}
#endif
