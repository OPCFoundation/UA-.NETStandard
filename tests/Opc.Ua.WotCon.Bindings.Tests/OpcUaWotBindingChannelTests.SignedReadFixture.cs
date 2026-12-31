// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        private static async Task WithSignedReadPeerAsync(Func<ISession, SignedReadServer, Task> exercise)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var fixture = new ServerFixture<SignedReadServer>(t => new SignedReadServer(t))
            {
                AllNodeManagers = true
            };
            try
            {
                SignedReadServer server = await fixture.StartAsync(Path.Combine(pki, "server")).ConfigureAwait(false);
                var client = new ClientFixture(telemetry);
                await using (client.ConfigureAwait(false))
                {
                    await client.LoadClientConfigurationAsync(Path.Combine(pki, "client")).ConfigureAwait(false);
                    client.Config.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
                    await TrustSignedReadPeerAsync(fixture.Config, client.Config, telemetry).ConfigureAwait(false);
                    await TrustSignedReadPeerAsync(client.Config, fixture.Config, telemetry).ConfigureAwait(false);

                    EndpointDescription peer = server.GetEndpoints().Find(endpoint =>
                        endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                        endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                    Assert.That(peer.ServerCertificate.IsEmpty, Is.False);
                    var endpoint = new ConfiguredEndpoint(null, peer, EndpointConfiguration.Create(client.Config));
                    using ISession session = await client.ConnectAsync(endpoint).ConfigureAwait(false);
                    try
                    {
                        EndpointDescription connected = session.ConfiguredEndpoint.Description;
                        Assert.That(connected.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                        Assert.That(connected.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.Basic256Sha256));
                        Assert.That(connected.ServerCertificate, Is.EqualTo(peer.ServerCertificate));
                        await exercise(session, server).ConfigureAwait(false);
                    }
                    finally
                    {
                        await session.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, recursive: true);
                }
            }
        }

        private static async Task TrustSignedReadPeerAsync(
            ApplicationConfiguration receiver, ApplicationConfiguration peer, ITelemetryContext telemetry)
        {
            using CertificateEntryCollection certificates = peer.CertificateManager!.SnapshotApplicationCertificates();
            using ICertificateStore trust = receiver.SecurityConfiguration.TrustedPeerCertificates.OpenStore(telemetry);
            foreach (CertificateEntry certificate in certificates)
            {
                using var publicCertificate = Certificate.FromRawData(certificate.Certificate.RawData);
                await trust.AddAsync(publicCertificate).ConfigureAwait(false);
            }
            await receiver.CertificateManager!.UpdateAsync(receiver.SecurityConfiguration, receiver.ApplicationUri)
                .ConfigureAwait(false);
        }

        private static ValueTask<IWotBindingChannel> OpenSignedReadChannelAsync(WotCompiledForm form, ISession session)
        {
            var registry = new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [
                    new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                    {
                        SessionFactory = (_, _) => new ValueTask<ISession>(session),
                        DisposeSession = false
                    })
                ],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
            return registry.OpenChannelAsync(form);
        }

        private static bool IsAuthenticatedSignedRead(SecureChannelContext channel, RequestHeader header)
        {
            return channel.EndpointDescription?.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                channel.EndpointDescription.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                !channel.ClientChannelCertificate.IsEmpty &&
                !header.AuthenticationToken.IsNull;
        }

        private sealed partial class SignedReadServer(ITelemetryContext telemetry) : ReferenceServer(telemetry)
        {
            /// <summary>
            /// Inspects the stock Read response before encoding and optionally requests a native ServiceFault.
            /// </summary>
            public Func<SecureChannelContext, RequestHeader, ArrayOf<ReadValueId>, ReadResponse, ServiceResult?>?
                InjectReadResponse
            { get; set; }

            public override async ValueTask<ReadResponse> ReadAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                double maxAge,
                TimestampsToReturn timestampsToReturn,
                ArrayOf<ReadValueId> nodesToRead,
                RequestLifetime requestLifetime)
            {
                ReadResponse response = await base.ReadAsync(
                    secureChannelContext, requestHeader, maxAge, timestampsToReturn, nodesToRead, requestLifetime)
                    .ConfigureAwait(false);
                if (requestHeader is not null &&
                    InjectReadResponse?.Invoke(secureChannelContext, requestHeader, nodesToRead, response) is { } fault)
                {
                    (response as IPooledEncodeable)?.Reuse();
                    throw new ServiceResultException(fault);
                }
                return response;
            }
        }
    }
}
