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
using Opc.Ua.Server.TestFramework;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Resolves the same portable path on authenticated peers with different namespace indices.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-013")]
        public Task PercentObserveUsesEachAuthorizedPeersNativeNamespaceOrderAsync()
        {
            return WithAuthenticatedPercentPeerAsync(ExerciseIndependentPercentPeerAsync);
        }

        private async Task ExerciseIndependentPercentPeerAsync(ISession first)
        {
            var firstServer = (MonitoringRequestServer)m_serverFixture.Server;
            var secondFixture = new ServerFixture<MonitoringRequestServer>(
                telemetry => new MonitoringRequestServer(telemetry) { RegisterTestDataNamespaceFirst = true })
            {
                UriScheme = "opc.tcp",
                AllNodeManagers = true,
                AutoAccept = true
            };
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                await secondFixture.StartAsync(pki).ConfigureAwait(false);
                ArrayOf<EndpointDescription> endpoints = secondFixture.Server.GetEndpoints();
                Uri secondUrl = new UriBuilder("opc.tcp", "localhost", secondFixture.Port).Uri;
                using ISession second = await m_clientFixture.ConnectAsync(
                    secondUrl, SecurityPolicies.Basic256Sha256, endpoints).ConfigureAwait(false);
                try
                {
                    await VerifyAuthorizedPercentSwitchAsync(first, firstServer, second, secondFixture.Server)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await second.CloseAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await secondFixture.StopAsync().ConfigureAwait(false);
            }
        }

        private async Task VerifyAuthorizedPercentSwitchAsync(
            ISession first, MonitoringRequestServer firstServer, ISession second, MonitoringRequestServer secondServer)
        {
            EndpointDescription firstPeer = firstServer.GetEndpoints().Find(IsPercentPeer);
            EndpointDescription secondPeer = secondServer.GetEndpoints().Find(IsPercentPeer);
            AssertEndpoint(firstPeer, first.ConfiguredEndpoint.Description);
            AssertEndpoint(secondPeer, second.ConfiguredEndpoint.Description);
            Assert.That(secondPeer.Server.ApplicationUri, Is.Not.EqualTo(firstPeer.Server.ApplicationUri));
            Assert.That(secondPeer.ServerCertificate, Is.Not.EqualTo(firstPeer.ServerCertificate));

            ushort firstIndex = await ReadNativeReferenceIndexAsync(first, referenceFirst: true).ConfigureAwait(false);
            ushort secondIndex = await ReadNativeReferenceIndexAsync(second, referenceFirst: false)
                .ConfigureAwait(false);
            Assert.That(secondIndex, Is.Not.EqualTo(firstIndex));
            var firstNode = new NodeId(PercentAnalogNodeIdentifier, firstIndex);
            var secondNode = new NodeId(PercentAnalogNodeIdentifier, secondIndex);
            DataValue oldFirstValue = await first.ReadValueAsync(firstNode).ConfigureAwait(false);
            DataValue oldSecondValue = await second.ReadValueAsync(secondNode).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var clock = new PathClock();
            bool offerUnrelatedEndpoint = false;
            int refusedProposals = 0;
            var registry = new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    EndpointDiscovery = (url, _) => new ValueTask<ArrayOf<EndpointDescription>>(
                        [offerUnrelatedEndpoint || new Uri(url).Port == new Uri(secondPeer.EndpointUrl!).Port
                            ? secondPeer : firstPeer]),
                    SelectedEndpointSessionFactory = (selected, request, _) =>
                    {
                        bool useSecond = new Uri(request.EndpointUrl).Port == new Uri(secondPeer.EndpointUrl!).Port;
                        EndpointDescription approved = useSecond ? secondPeer : firstPeer;
                        if (!SameEndpoint(approved, selected))
                        {
                            refusedProposals++;
                            throw new ServiceResultException(
                                StatusCodes.BadSecurityChecksFailed,
                                "The selected endpoint is not approved for this form.");
                        }
                        ISession session = useSecond ? second : first;
                        AssertEndpoint(approved, session.ConfiguredEndpoint.Description);
                        return new ValueTask<ISession>(session);
                    },
                    DisposeSession = false,
                    EnablePercentDeadband = true,
                    RequirePercentDeadbandRangeWitness = true,
                    TimeProvider = clock
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
            (WotCompiledForm firstForm, WotCompiledForm secondForm) = CreateIndependentPercentForms(
                registry, firstPeer.EndpointUrl!, secondPeer.EndpointUrl!);
            var firstNotifications = Channel.CreateUnbounded<WotNotification>();

            firstServer.TrackNativeAnalogPath = true;
            secondServer.TrackNativeAnalogPath = true;
            try
            {
                await WritePercentFixtureAsync(firstNode, Variant.From(31f), session: first, ct: timeout.Token)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(secondNode, Variant.From(62f), session: second, ct: timeout.Token)
                    .ConfigureAwait(false);
                MonitoredItem old = await ObserveOnPeerAsync(firstForm, first, firstServer, firstIndex, 31,
                    firstNotifications.Reader, firstNotifications.Writer).ConfigureAwait(false);
                var secondNotifications = Channel.CreateUnbounded<WotNotification>();
                await ObserveOnPeerAsync(
                    secondForm, second, secondServer, secondIndex, 62,
                    secondNotifications.Reader, secondNotifications.Writer, whileReporting: () =>
                    {
                        old.SaveValueInCache(new MonitoredItemNotification
                        {
                            ClientHandle = old.ClientHandle,
                            Value = new DataValue(Variant.From(99f))
                        });
                        Assert.That(firstNotifications.Reader.TryRead(out _), Is.False);
                        Assert.That(secondNotifications.Reader.TryRead(out _), Is.False);
                    }).ConfigureAwait(false);

                int firstRequests = firstServer.RequestsStarted;
                int secondRequests = secondServer.RequestsStarted;
                int firstSubscriptions = firstServer.SubscriptionRequestsStarted;
                int secondSubscriptions = secondServer.SubscriptionRequestsStarted;
                int firstReads = firstServer.PercentRangeReads.Count;
                int secondReads = secondServer.PercentRangeReads.Count;
                offerUnrelatedEndpoint = true;
                ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    await using IWotBindingChannel unexpected = await registry.OpenChannelAsync(
                        firstForm, timeout.Token).ConfigureAwait(false);
                });
                Assert.That(refusal!.StatusCode.Code, Is.EqualTo(StatusCodes.BadSecurityChecksFailed.Code));
                Assert.That(refusedProposals, Is.EqualTo(1));
                Assert.That(firstServer.RequestsStarted, Is.EqualTo(firstRequests));
                Assert.That(secondServer.RequestsStarted, Is.EqualTo(secondRequests));
                Assert.That(firstServer.SubscriptionRequestsStarted, Is.EqualTo(firstSubscriptions));
                Assert.That(secondServer.SubscriptionRequestsStarted, Is.EqualTo(secondSubscriptions));
                Assert.That(firstServer.NativeAnalogPaths, Has.Count.EqualTo(1));
                Assert.That(secondServer.NativeAnalogPaths, Has.Count.EqualTo(1));
                Assert.That(firstServer.PercentRangeReads, Has.Count.EqualTo(firstReads));
                Assert.That(secondServer.PercentRangeReads, Has.Count.EqualTo(secondReads));
                Assert.That(first.Subscriptions, Is.Empty);
                Assert.That(second.Subscriptions, Is.Empty);
            }
            finally
            {
                firstServer.TrackNativeAnalogPath = false;
                secondServer.TrackNativeAnalogPath = false;
                await WritePercentFixtureAsync(firstNode, oldFirstValue.WrappedValue, oldFirstValue.StatusCode, first)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(
                    secondNode, oldSecondValue.WrappedValue, oldSecondValue.StatusCode, second).ConfigureAwait(false);
            }

            async Task<MonitoredItem> ObserveOnPeerAsync(
                WotCompiledForm form, ISession session, MonitoringRequestServer server, ushort ns, float expected,
                ChannelReader<WotNotification> reader, ChannelWriter<WotNotification> writer,
                Action? whileReporting = null)
            {
                int baseline = server.Items.Count;
                int readsBaseline = server.PercentRangeReads.Count;
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, timeout.Token)
                    .ConfigureAwait(false);
                await using IWotSubscription observation = await channel.ObserveAsync(
                    notification => writer.TryWrite(notification), timeout.Token).ConfigureAwait(false);
                WotNotification sample = await reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                var receipt = server.NativeAnalogPaths.Single();
                var node = new NodeId(PercentAnalogNodeIdentifier, ns);
                Assert.That(receipt.Authenticated, Is.True);
                Assert.That(receipt.Path.StartingNode, Is.EqualTo(new NodeId("DataAccess_AnalogType", ns)));
                Assert.That(receipt.Path.RelativePath.Elements[0].TargetName,
                    Is.EqualTo(new QualifiedName(PercentAnalogNodeIdentifier, ns)));
                Assert.That(receipt.Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(receipt.Result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                Assert.That(ExpandedNodeId.ToNodeId(receipt.Result.Targets[0].TargetId, session.NamespaceUris),
                    Is.EqualTo(node));
                Assert.That(server.PercentRangeReads, Has.Count.EqualTo(readsBaseline + 1));
                Assert.That(server.PercentRangeReads.ToArray()[readsBaseline].Range,
                    Is.EqualTo(new NodeId(PercentRangeNodeIdentifier, ns)));
                var packet = server.Items.ToArray()[baseline];
                Assert.That(packet.Request.ItemToMonitor.NodeId, Is.EqualTo(node));
                AssertPercentFilter(packet.Request);
                Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(sample.Value.WrappedValue, Is.EqualTo(Variant.From(expected)));
                Assert.That(sample.Context?.NamespaceUris.GetString(ns), Is.EqualTo(ReferenceServerNamespace));
                whileReporting?.Invoke();
                return session.Subscriptions.Single(s => s.DisplayName == "wot-path").MonitoredItems.Single();
            }
        }

        private static async Task<ushort> ReadNativeReferenceIndexAsync(ISession session, bool referenceFirst)
        {
            DataValue value = await session.ReadValueAsync(Ua.VariableIds.Server_NamespaceArray).ConfigureAwait(false);
            Assert.That(value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> native), Is.True);
            Assert.That(native.ToArray(), Is.EqualTo(session.NamespaceUris.ToArray()));
            int referenceIndex = session.NamespaceUris.GetIndex(ReferenceServerNamespace);
            int testDataIndex = session.NamespaceUris.GetIndex(TestData.Namespaces.TestData);
            Assert.That(referenceIndex, Is.GreaterThanOrEqualTo(2));
            Assert.That(testDataIndex, Is.GreaterThanOrEqualTo(2));
            Assert.That(referenceIndex < testDataIndex, Is.EqualTo(referenceFirst));
            return checked((ushort)referenceIndex);
        }

        private static (WotCompiledForm First, WotCompiledForm Second) CreateIndependentPercentForms(
            WotProtocolBinderRegistry registry, string firstUrl, string secondUrl)
        {
            string document = $$"""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "route": "{{ReferenceServerNamespace}}" }],
                  "title": "Independent authenticated Percent peers",
                  "uav:browsePathAnchor": "nsu={{ReferenceServerNamespace}};s=DataAccess_AnalogType",
                  "securityDefinitions": {
                    "channel": { "scheme": "uav:channelsec", "uav:securityMode": "SignAndEncrypt",
                      "uav:securityPolicy": "Basic256Sha256" }
                  },
                  "security": ["channel"],
                  "properties": {
                    "path": { "type": "number", "minimum": 0, "maximum": 100, "uav:percentDeadband": 5,
                      "forms": [
                        { "href": "{{firstUrl}}", "op": "observeproperty",
                          "uav:browsePath": "route:{{PercentAnalogNodeIdentifier}}" },
                        { "href": "{{secondUrl}}", "op": "observeproperty",
                          "uav:browsePath": "route:{{PercentAnalogNodeIdentifier}}" }
                      ]
                    }
                  }
                }
                """;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "percent-two-peers", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            Assert.That(plan.CompiledForms, Has.Length.EqualTo(2));
            return (plan.CompiledForms[0], plan.CompiledForms[1]);
        }

        private static bool IsPercentPeer(EndpointDescription endpoint)
        {
            return endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256;
        }

        private static bool SameEndpoint(EndpointDescription approved, EndpointDescription selected)
        {
            return IsPercentPeer(selected) &&
                !approved.ServerCertificate.IsEmpty &&
                new Uri(approved.EndpointUrl!) == new Uri(selected.EndpointUrl!) &&
                approved.Server.ApplicationUri == selected.Server.ApplicationUri &&
                approved.ServerCertificate == selected.ServerCertificate;
        }

        private static void AssertEndpoint(EndpointDescription approved, EndpointDescription selected)
        {
            Assert.That(SameEndpoint(approved, selected), Is.True);
        }
    }
}
