// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET10_0_OR_GREATER
using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.Transport.Http;
using FdoOnboarding;
using Moq;
using NUnit.Framework;
using OnboardingClientSample;
using OnboardingRegistrar;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Gds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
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
        [TestCase("unauthorized-record", 0, false, false)]
        [TestCase("replacement-record", 0, false, false)]
        [TestCase("wrong-device", 0, false, false)]
        [TestCase("wrong-rendezvous", 0, false, false)]
        [TestCase("wrong-version", 0, false, false)]
        [TestCase("wrong-owner", 0, false, false)]
        [TestCase("cancel-done2", 1, true, false)]
        public async Task InstalledInitialCredentialUsesAdmissionAndAuthenticatedCompletionGates(
            string scenario, int expectedIssuance, bool expectedCommit, bool expectedInstallation)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            CancellationToken ct = timeout.Token;
            using var deviceCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            LoopbackFdoHost http = await LoopbackFdoHost.StartAsync(FdoBootstrap.MaxMessageSize, ct)
                .ConfigureAwait(false);
            await using var lifetime = http.ConfigureAwait(false);
            LoopbackFdoHost ownerHost = await LoopbackFdoHost.StartAsync(FdoBootstrap.MaxMessageSize, ct)
                .ConfigureAwait(false);
            await using var ownerLifetime = ownerHost.ConfigureAwait(false);
            using var bootstrap = new FdoBootstrap(http.Address, 101, ownerHost.Address);
            var (credential, voucher) = await bootstrap.ProvisionAsync(http, ct).ConfigureAwait(false);

            const string product = "urn:test:fdo11:product";
            const string application = "urn:test:fdo11:dca";
            const string subject = "CN=FDO 1.1 test";
            using Certificate issued = CertificateBuilder.Create(subject).CreateForRSA();
            ByteString csr = ByteString.From(DefaultCertificateFactory.Instance.CreateSigningRequest(issued));
            ByteString leaf = ByteString.From(issued.RawData.AsSpan());
            ByteString guid = ByteString.From(credential.DeviceGuid.Span);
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
                ByteString.From(voucher.EncodedVoucher.Span), bootstrap.OwnerKey,
                ByteString.From(bootstrap.ManufacturerTrust.Span), ByteString.From(bootstrap.AttestationRoot.Span),
                X509RevocationMode.NoCheck, policy, FdoBootstrap.MaxMessageSize);
            bool installed = false;
            bool committedBeforeDone2 = false;
            int to1Requests = 0;
            int to2Requests = 0;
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
                var lookupSession = new global::Fdo.Rendezvous.FdoDeviceRendezvousSession(
                    new global::Fdo.Rendezvous.FdoDeviceRendezvousOptions
                    {
                        ProtocolVersion = 101,
                        DeviceGuid = credential.DeviceGuid,
                        AttestationKey = bootstrap.DeviceKey,
                        MaxMessageSize = FdoBootstrap.MaxMessageSize,
                        UseProvisionalPairedProfile = false
                    });
                using var lookupRole = bootstrap.CreateLookup();
                using var lookup = FdoHttpServerSession.ForRendezvous(lookupRole, FdoBootstrap.MaxMessageSize);
                var redirect = await http.RunAsync(lookup,
                    token => FdoHttp.RunDeviceRendezvousAsync(lookupSession, http.Address,
                        FdoBootstrap.MaxMessageSize, token), ct).ConfigureAwait(false);
                var unconfigured = new Fdo11DeviceReuseSession(
                    credential, redirect, bootstrap.DeviceKey, metadata);
                Assert.That(async () => await ownerHost.RunAsync(owner, async token =>
                {
                    await FdoHttp.RunFdo11DeviceReuseAsync(unconfigured, ownerHost.Address, token)
                        .ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false), Throws.Exception);
            }
            else
            {
                DirectoryInfo root = Directory.CreateTempSubdirectory("fdo11-");
                try
                {
                    ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                    Fdo11SampleRecord record = await bootstrap.WriteInstalledRecordAsync(
                        credential, root.FullName, telemetry, ct).ConfigureAwait(false);
                    record = scenario switch
                    {
                        "unauthorized-record" => record with { AuthorizeReuse = false },
                        "replacement-record" => record with { State = "replacement-installed" },
                        "wrong-device" => record with { ExpectedDeviceGuid = new byte[16] },
                        "wrong-rendezvous" => record with { Rendezvous = record.Owner },
                        "wrong-owner" => record with { Owner = record.Rendezvous },
                        _ => record
                    };
                    string path = Path.Combine(root.FullName, $"{record.RecordId:N}.json");
                    byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
                        record, Fdo11SampleRecordJsonContext.Default.Fdo11SampleRecord);
                    await File.WriteAllBytesAsync(path, manifest, ct).ConfigureAwait(false);
                    var device = new Fdo11InstalledDeviceEnrollment(
                        new Fdo11SampleProvisioning(root.FullName, telemetry));
                    using var lookupRole = bootstrap.CreateLookup(scenario == "wrong-version" ? (ushort)200 : null);
                    using var lookup = FdoHttpServerSession.ForRendezvous(lookupRole, FdoBootstrap.MaxMessageSize);
                    if (scenario == "complete")
                    {
                        Assert.That(await RunAsync().ConfigureAwait(false), Is.EqualTo(leaf));
                    }
                    else
                    {
                        Exception caught = await Assert.CatchAsync(async () => await RunAsync().ConfigureAwait(false));
                        switch (scenario)
                        {
                            case "reject-leaf":
                                Assert.That(caught.Message, Is.EqualTo("The Device rejected the leaf."));
                                break;
                            case "unauthorized-record":
                            case "replacement-record":
                                Assert.That(caught, Is.TypeOf<InvalidDataException>());
                                break;
                            case "wrong-device":
                                Assert.That(caught, Is.TypeOf<CryptographicException>());
                                break;
                            case "wrong-rendezvous":
                                Assert.That(caught.Message, Does.Contain("absent from the installed record"));
                                break;
                            case "wrong-version":
                                Assert.That(caught.Message, Does.Contain("Rendezvous exchange failed"));
                                break;
                            case "wrong-owner":
                                Assert.That(caught.Message, Does.Contain("does not contain the admitted Owner"));
                                break;
                            case "cancel-done2":
                                Assert.That(deviceCancellation.IsCancellationRequested, Is.True);
                                Assert.That(ct.IsCancellationRequested, Is.False);
                                break;
                        }
                    }
                    int expectedTo1 = scenario switch
                    {
                        "unauthorized-record" or "replacement-record" or "wrong-device" or "wrong-rendezvous" => 0,
                        "wrong-version" => 1,
                        _ => 2
                    };
                    Assert.That(to1Requests, Is.EqualTo(expectedTo1));
                    if (expectedTo1 < 2 || scenario == "wrong-owner")
                    {
                        Assert.That(to2Requests, Is.Zero);
                    }
                    Assert.That((await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false)).AsSpan()
                        .SequenceEqual(manifest), Is.True);

                    Task<ByteString> RunAsync() => http.RunAsync(
                        (request, token) =>
                        {
                            Assert.That(request.Target, Does.StartWith("/fdo/101/msg/"));
                            to1Requests++;
                            return lookup.ProcessAsync(request, token);
                        },
                        lookup.ConfirmResponseSent, () => lookup.IsComplete,
                        token => new ValueTask<ByteString>(ownerHost.RunAsync(ProcessAsync, owner.ConfirmResponseSent,
                            () => owner.IsComplete, ownerToken => device.RunAsync(record.RecordId, metadata, csr,
                                (id, _) =>
                                {
                                    Assert.That(id, Is.EqualTo(guid));
                                    return ValueTask.FromResult(handler);
                                }, ownerToken), token)), deviceCancellation.Token);

                }
                finally
                {
                    root.Delete(recursive: true);
                }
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
                Assert.That(request.Target, Does.StartWith("/fdo/101/msg/"));
                to2Requests++;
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
                    if (scenario == "cancel-done2")
                    {
                        await deviceCancellation.CancelAsync().ConfigureAwait(false);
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
