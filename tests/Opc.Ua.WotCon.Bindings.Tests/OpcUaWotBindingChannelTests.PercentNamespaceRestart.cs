// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Reacquires a retired observation on the same trusted endpoint after native namespace reordering.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-WOTB-PROTOCOL-013")]
        public async Task PercentObserveRetranslatesAfterTrustedPeerNamespaceRestartAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string serverPki = Path.Combine(pki, "server");
            bool restarted = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var fixture = new ServerFixture<MonitoringRequestServer>(context => new MonitoringRequestServer(context)
            {
                RegisterTestDataNamespaceFirst = restarted,
                TrackNativeAnalogPath = true
            })
            {
                AllNodeManagers = true,
                StartupCancellationToken = timeout.Token
            };
            try
            {
                await using var client = new ClientFixture(telemetry);
                await client.LoadClientConfigurationAsync(Path.Combine(pki, "client")).ConfigureAwait(false);
                client.Config.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
                if (client.Config.CertificateManager is not CertificateManager manager)
                {
                    throw new InvalidOperationException("The client fixture has no configurable certificate manager.");
                }
                manager.AutoAcceptUntrustedCertificates = false;
                await fixture.LoadConfigurationAsync(serverPki).ConfigureAwait(false);
                using Certificate clientCertificate = await client.Config.SecurityConfiguration
                    .FindApplicationCertificateAsync(SecurityPolicies.Basic256Sha256, false, telemetry)
                    .ConfigureAwait(false) ??
                    throw new InvalidOperationException("The client has no certificate.");
                await TrustRestartPeerAsync(fixture.Config, ByteString.From(clientCertificate.RawData), telemetry)
                    .ConfigureAwait(false);

                MonitoringRequestServer first = await fixture.StartAsync(serverPki).ConfigureAwait(false);
                int port = fixture.Port;
                EndpointDescription approved = first.GetEndpoints().Find(IsPercentPeer);
                await TrustRestartPeerAsync(client.Config, approved.ServerCertificate, telemetry)
                    .ConfigureAwait(false);
                var endpoint = new ConfiguredEndpoint(null, approved, EndpointConfiguration.Create(client.Config))
                {
                    UpdateBeforeConnect = false
                };
                await using ManagedSession session = await new ManagedSessionBuilder(client.Config, telemetry)
                    .UseEndpoint(endpoint)
                    .WithCheckDomain()
                    .UseSubscriptionEngine(ClassicSubscriptionEngineFactory.Instance)
                    .ConnectAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    AssertEndpoint(approved, session.ConfiguredEndpoint.Description);
                    await ExerciseNamespaceRestartAsync(session, first, approved, RestartAsync, timeout.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }

                async Task<MonitoringRequestServer> RestartAsync()
                {
                    await fixture.StopAsync().ConfigureAwait(false);
                    restarted = true;
                    MonitoringRequestServer next = await fixture.StartAsync(serverPki, port).ConfigureAwait(false);
                    Assert.That(fixture.Port, Is.EqualTo(port));
                    AssertEndpoint(approved, next.GetEndpoints().Find(IsPercentPeer));
                    return next;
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

        private async Task ExerciseNamespaceRestartAsync(
            ManagedSession session,
            MonitoringRequestServer first,
            EndpointDescription approved,
            Func<Task<MonitoringRequestServer>> restart,
            CancellationToken ct)
        {
            NodeId sessionId = session.SessionId;
            ushort firstIndex = await ReadNativeReferenceIndexAsync(session, referenceFirst: true)
                .ConfigureAwait(false);
            string[] originalNamespaces = session.NamespaceUris.ToArray();
            var firstNode = new NodeId(PercentAnalogNodeIdentifier, firstIndex);
            await WritePercentFixtureAsync(firstNode, Variant.From(31f), session: session, ct: ct)
                .ConfigureAwait(false);
            using var clock = new PathClock();
            WotProtocolBinderRegistry registry = CreateNamespaceRestartRegistry(session, approved, clock);
            WotCompiledForm form = CreateNamespaceRestartForm(registry, approved.EndpointUrl!);
            var delivered = Channel.CreateUnbounded<WotNotification>();

            await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, ct).ConfigureAwait(false);
            // Classic recovery can replay the old numeric id before WoT remaps it.
            await using (IWotSubscription observation = await channel.ObserveAsync(
                notification => delivered.Writer.TryWrite(notification), ct).ConfigureAwait(false))
            {
                WotNotification before = await delivered.Reader.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(before.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(before.Value.WrappedValue, Is.EqualTo(Variant.From(31f)));
                Assert.That(before.Context?.NamespaceUris.GetString(firstIndex), Is.EqualTo(ReferenceServerNamespace));
                AssertNamespaceRestartReceipt(first, session, firstNode);
            }
            Assert.That(session.Subscriptions, Is.Empty);

            MonitoringRequestServer next = await restart().ConfigureAwait(false);
            await session.ReconnectAsync(null, null, ct).ConfigureAwait(false);
            Assert.That(session.SessionId, Is.Not.EqualTo(sessionId));
            AssertEndpoint(approved, session.ConfiguredEndpoint.Description);
            ushort nextIndex = await ReadNativeReferenceIndexAsync(session, referenceFirst: false)
                .ConfigureAwait(false);
            Assert.That(nextIndex, Is.Not.EqualTo(firstIndex));
            Assert.That(session.NamespaceUris.ToArray(), Is.EquivalentTo(originalNamespaces));
            Assert.That(next.RequestsStarted, Is.Zero);
            Assert.That(next.SubscriptionRequestsStarted, Is.Zero);
            Assert.That(next.NativeAnalogPaths, Is.Empty);

            var nextNode = new NodeId(PercentAnalogNodeIdentifier, nextIndex);
            await WritePercentFixtureAsync(nextNode, Variant.From(62f), session: session, ct: ct)
                .ConfigureAwait(false);
            var reacquired = Channel.CreateUnbounded<WotNotification>();
            await using IWotSubscription replacement = await channel.ObserveAsync(
                notification => reacquired.Writer.TryWrite(notification), ct).ConfigureAwait(false);
            WotNotification sample = await reacquired.Reader.ReadAsync(ct).ConfigureAwait(false);
            Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
            Assert.That(sample.Value.WrappedValue, Is.EqualTo(Variant.From(62f)));
            Assert.That(sample.Context?.NamespaceUris.GetString(nextIndex), Is.EqualTo(ReferenceServerNamespace));
            Assert.That(delivered.Reader.TryRead(out _), Is.False);
            Assert.That(next.Items, Has.Count.EqualTo(1));
            Assert.That(next.NativeAnalogPaths, Has.Count.EqualTo(1));
            AssertNamespaceRestartReceipt(next, session, nextNode);
        }

        private static void AssertNamespaceRestartReceipt(
            MonitoringRequestServer server, ManagedSession session, NodeId node)
        {
            ushort ns = node.NamespaceIndex;
            var receipt = server.NativeAnalogPaths.Last();
            Assert.That(receipt.Authenticated, Is.True);
            Assert.That(receipt.Path.StartingNode, Is.EqualTo(new NodeId("DataAccess_AnalogType", ns)));
            Assert.That(receipt.Path.RelativePath.Elements[0].TargetName,
                Is.EqualTo(new QualifiedName(PercentAnalogNodeIdentifier, ns)));
            Assert.That(receipt.Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
            Assert.That(receipt.Result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
            Assert.That(ExpandedNodeId.ToNodeId(receipt.Result.Targets[0].TargetId, session.NamespaceUris),
                Is.EqualTo(node));
            Assert.That(server.PercentRangeReads.Last().Range, Is.EqualTo(new NodeId(PercentRangeNodeIdentifier, ns)));
            var item = server.Items.Last();
            Assert.That(item.Request.ItemToMonitor.NodeId, Is.EqualTo(node));
            Assert.That(item.Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
            AssertPercentFilter(item.Request);
        }

        private static WotProtocolBinderRegistry CreateNamespaceRestartRegistry(
            ManagedSession session, EndpointDescription approved, PathClock clock)
        {
            return new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    EndpointDiscovery = (_, _) => new ValueTask<ArrayOf<EndpointDescription>>([approved]),
                    SelectedEndpointSessionFactory = (selected, request, _) =>
                    {
                        if (!SameEndpoint(approved, selected) ||
                            !SameEndpoint(approved, session.ConfiguredEndpoint.Description) ||
                            new Uri(request.EndpointUrl) != new Uri(approved.EndpointUrl!))
                        {
                            throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
                        }
                        return new ValueTask<ISession>(session);
                    },
                    DisposeSession = false,
                    EnablePercentDeadband = true,
                    RequirePercentDeadbandRangeWitness = true,
                    TimeProvider = clock
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
        }

        private static WotCompiledForm CreateNamespaceRestartForm(WotProtocolBinderRegistry registry, string endpoint)
        {
            string document = $$"""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "route": "{{ReferenceServerNamespace}}" }],
                  "title": "Restarted authenticated Percent peer",
                  "uav:browsePathAnchor": "nsu={{ReferenceServerNamespace}};s=DataAccess_AnalogType",
                  "securityDefinitions": {
                    "channel": { "scheme": "uav:channelsec", "uav:securityMode": "SignAndEncrypt",
                      "uav:securityPolicy": "Basic256Sha256" }
                  },
                  "security": ["channel"],
                  "properties": {
                    "path": { "type": "number", "minimum": 0, "maximum": 100, "uav:percentDeadband": 5,
                      "forms": [{ "href": "{{endpoint}}", "op": "observeproperty",
                        "uav:browsePath": "route:{{PercentAnalogNodeIdentifier}}" }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "percent-namespace-restart", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            return plan.CompiledForms.Single();
        }

        private static async Task TrustRestartPeerAsync(
            ApplicationConfiguration configuration, ByteString rawData, ITelemetryContext telemetry)
        {
            using var certificate = Certificate.FromRawData(rawData);
            using ICertificateStore store = configuration.SecurityConfiguration.TrustedPeerCertificates
                .OpenStore(telemetry) ??
                throw new InvalidOperationException("The fixture has no trust store.");
            await store.AddAsync(certificate).ConfigureAwait(false);
        }
    }
}
