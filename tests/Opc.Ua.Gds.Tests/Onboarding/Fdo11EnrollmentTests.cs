// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.Transport.Http;
using FdoOnboarding;
using Moq;
using NUnit.Framework;
using OnboardingRegistrar;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Gds.Server;
using Opc.Ua.Security.Certificates;
using CoreObjectTypeIds = Opc.Ua.ObjectTypeIds;

namespace Opc.Ua.Gds.Tests.Onboarding
{
    /// <summary>
    /// Verifies the FDO 1.1 handoff over the preview's HTTP bindings.
    /// </summary>
    [TestFixture]
    [Category("Onboarding")]
    public sealed class Fdo11EnrollmentTests
    {
        /// <summary>
        /// Separates a valid Owner commit from receipt of Done2 and installation on the Device.
        /// </summary>
        [TestCase("complete", 1, true, true)]
        [TestCase("reject-leaf", 1, false, false)]
        [TestCase("lose-done2", 1, true, false)]
        [TestCase("wrong-attestation", 0, false, false)]
        [TestCase("missing-module", 0, false, false)]
        public async Task InitialEnrollmentUsesTheAuthenticatedCompletionGates(
            string scenario, int expectedIssuance, bool expectedCommit, bool expectedInstallation)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CancellationToken ct = timeout.Token;
            LoopbackFdoHost http = await LoopbackFdoHost.StartAsync(FdoBootstrap.MaxMessageSize, ct)
                .ConfigureAwait(false);
            await using var lifetime = http.ConfigureAwait(false);
            using var bootstrap = new FdoBootstrap(http.Address, 101);
            BootstrappedDevice initialized = await bootstrap.RunAsync(http, ct).ConfigureAwait(false);

            const string product = "urn:test:fdo11:product";
            const string application = "urn:test:fdo11:dca";
            const string subject = "CN=FDO 1.1 test";
            using Certificate issued = CertificateBuilder.Create(subject).CreateForRSA();
            ByteString csr = ByteString.From(DefaultCertificateFactory.Instance.CreateSigningRequest(issued));
            ByteString leaf = ByteString.From(issued.RawData.AsSpan());
            ByteString guid = ByteString.From(initialized.Credential.DeviceGuid.Span);
            ByteString pin = ByteString.From(scenario == "wrong-attestation"
                ? new byte[SHA256.HashSizeInBytes]
                : SHA256.HashData(bootstrap.Attestation.Span));
            var issuer = new Mock<ICertificateGroupWithAuthenticatedSigningRequest>(MockBehavior.Strict);
            issuer.Setup(group => group.SigningRequestForAuthenticatedEvidenceAsync(
                    CoreObjectTypeIds.RsaSha256ApplicationCertificateType, subject, application, product,
                    It.Is<ArrayOf<string>>(uris => uris.Count == 0),
                    It.Is<ArrayOf<string>>(domains => domains.Count == 0), csr, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => issued.AddRef());
            using var receipts = new InMemoryFdoEnrollmentReceiptStore();
            var policy = new FdoRegistrarEnrollmentPolicy(receipts, new PullRegistrarPolicy(product, application),
                product, application, subject, guid, pin, issuer.Object);
            using var owner = new Fdo11OwnerEnrollment(
                ByteString.From(initialized.Voucher.EncodedVoucher.Span), bootstrap.OwnerKey,
                ByteString.From(bootstrap.ManufacturerTrust.Span), ByteString.From(bootstrap.AttestationRoot.Span),
                X509RevocationMode.NoCheck, policy, FdoBootstrap.MaxMessageSize);
            bool installed = false;
            bool committedBeforeDone2 = false;
            var handler = new FdoDeviceEnrollmentHandler(guid, csr,
                async (received, token) =>
                {
                    Assert.That(received, Is.EqualTo(leaf));
                    await AssertDeniedAsync(policy, leaf, [product, application]).ConfigureAwait(false);
                    if (scenario == "reject-leaf")
                    {
                        throw new InvalidOperationException("The Device rejected the leaf.");
                    }
                    token.ThrowIfCancellationRequested();
                },
                (received, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    Assert.That(received, Is.EqualTo(leaf));
                    installed = true;
                    return ValueTask.CompletedTask;
                });
            var metadata = new FdoDeviceMetadata("test", "test", "1", "opcua-dca", ":", "test");
            if (scenario == "missing-module")
            {
                var unconfigured = new Fdo11DeviceReuseSession(
                    initialized.Credential, initialized.Redirect, bootstrap.DeviceKey, metadata);
                Assert.That(async () => await http.RunAsync(owner, async token =>
                {
                    await FdoHttp.RunFdo11DeviceReuseAsync(unconfigured, http.Address, token).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false), Throws.Exception);
            }
            else
            {
                var device = new Fdo11DeviceEnrollment(
                    initialized.Credential, initialized.Redirect, bootstrap.DeviceKey, metadata, csr, handler);
                if (scenario == "complete")
                {
                    Assert.That(await RunAsync().ConfigureAwait(false), Is.EqualTo(leaf));
                }
                else
                {
                    Exception caught = await Assert.CatchAsync(async () => await RunAsync().ConfigureAwait(false));
                    if (scenario == "reject-leaf")
                    {
                        Assert.That(caught.Message, Is.EqualTo("The Device rejected the leaf."));
                    }
                }

                Task<ByteString> RunAsync() => http.RunAsync(ProcessAsync, owner.ConfirmResponseSent,
                    () => owner.IsComplete, token => device.RunAsync(http.Address, ct: token), ct);
            }

            Assert.That(committedBeforeDone2, Is.EqualTo(expectedCommit));
            Assert.That(installed, Is.EqualTo(expectedInstallation));
            if (expectedCommit)
            {
                Assert.That((await policy.EvaluateAsync(leaf, [product, application], ct).ConfigureAwait(false))
                    .ProductInstanceUri, Is.EqualTo(product));
            }
            else
            {
                await AssertDeniedAsync(policy, leaf, [product, application]).ConfigureAwait(false);
            }
            if (expectedIssuance != 0 && !expectedInstallation)
            {
                ServiceResultException retained = await Assert.ThrowsAsync<ServiceResultException>(
                    () => policy.AuthorizeAndIssueAsync(Guid.NewGuid(), guid,
                        ByteString.From(bootstrap.Attestation.Span), csr, ct).AsTask());
                Assert.That(retained.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            }
            Assert.That(issuer.Invocations, Has.Count.EqualTo(expectedIssuance));

            async ValueTask<FdoHttpServerResponse> ProcessAsync(FdoHttpServerRequest request, CancellationToken token)
            {
                FdoHttpServerResponse response = await owner.ProcessAsync(request, token).ConfigureAwait(false);
                if (response.MessageType == (ushort)FdoTo2MessageType.Done2)
                {
                    committedBeforeDone2 =
                        (await policy.EvaluateAsync(leaf, [product, application], token).ConfigureAwait(false))
                        .ProductInstanceUri == product;
                    if (scenario == "lose-done2")
                    {
                        throw new InvalidOperationException("Done2 was not sent.");
                    }
                }
                return response;
            }
        }

        /// <summary>
        /// Verifies that an uncommitted issuance is not eligible for registrar admission.
        /// </summary>
        private static async Task AssertDeniedAsync(
            FdoRegistrarEnrollmentPolicy policy, ByteString leaf, ArrayOf<string> uris)
        {
            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                () => policy.EvaluateAsync(leaf, uris).AsTask());
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }
    }
}
#endif
