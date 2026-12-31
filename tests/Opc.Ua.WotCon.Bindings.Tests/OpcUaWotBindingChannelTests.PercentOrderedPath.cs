// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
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
        /// Follows one ordered procedure: a trusted peer, its unchanged-metadata reconnect, its namespace-reordering
        /// restart, a distinct trusted peer, and a live model change on that peer's still-open Session.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-WOTB-PROTOCOL-013")]
        public async Task PercentObserveFollowsOrderedNativePathChangesAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string firstPki = Path.Combine(pki, "first");
            string secondPki = Path.Combine(pki, "second");
            bool restarted = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken ct = timeout.Token;
            var firstFixture = new ServerFixture<MonitoringRequestServer>(context =>
                new MonitoringRequestServer(context)
                {
                    RegisterTestDataNamespaceFirst = restarted,
                    TrackNativeAnalogPath = true
                })
            {
                AllNodeManagers = true,
                StartupCancellationToken = ct
            };
            var secondFixture = new ServerFixture<MonitoringRequestServer>(context =>
                new MonitoringRequestServer(context) { TrackNativeAnalogPath = true })
            {
                AllNodeManagers = true,
                ReuseCachedCertificates = false,
                StartupCancellationToken = ct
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
                await firstFixture.LoadConfigurationAsync(firstPki).ConfigureAwait(false);
                await secondFixture.LoadConfigurationAsync(secondPki).ConfigureAwait(false);
                secondFixture.Config.ApplicationUri = OrderedSecondPeerApplicationUri;
                string firstUri = firstFixture.Config.ApplicationUri
                    ?? throw new InvalidOperationException("The first peer has no ApplicationUri.");
                Assert.That(firstUri, Is.Not.EqualTo(OrderedSecondPeerApplicationUri));
                using Certificate clientCertificate = await client.Config.SecurityConfiguration
                    .FindApplicationCertificateAsync(SecurityPolicies.Basic256Sha256, false, telemetry)
                    .ConfigureAwait(false) ??
                    throw new InvalidOperationException("The client has no certificate.");
                var clientRaw = ByteString.From(clientCertificate.RawData);
                await TrustOrderedPeerAsync(firstFixture.Config, clientRaw, telemetry).ConfigureAwait(false);
                await TrustOrderedPeerAsync(secondFixture.Config, clientRaw, telemetry).ConfigureAwait(false);

                MonitoringRequestServer first = await firstFixture.StartAsync(firstPki).ConfigureAwait(false);
                RegisterOrderedCounterpart(first, OrderedSecondPeerApplicationUri);
                int firstPort = firstFixture.Port;
                MonitoringRequestServer second = await secondFixture.StartAsync(secondPki).ConfigureAwait(false);
                RegisterOrderedCounterpart(second, firstUri);
                EndpointDescription firstPeer = first.GetEndpoints().Find(IsPercentPeer);
                EndpointDescription secondPeer = second.GetEndpoints().Find(IsPercentPeer);
                Assert.That(firstPeer.Server.ApplicationUri, Is.EqualTo(firstUri));
                Assert.That(secondPeer.Server.ApplicationUri, Is.EqualTo(OrderedSecondPeerApplicationUri));
                Assert.That(new Uri(secondPeer.EndpointUrl!), Is.Not.EqualTo(new Uri(firstPeer.EndpointUrl!)));
                Assert.That(firstPeer.ServerCertificate.IsEmpty, Is.False);
                Assert.That(secondPeer.ServerCertificate.IsEmpty, Is.False);
                Assert.That(secondPeer.ServerCertificate, Is.Not.EqualTo(firstPeer.ServerCertificate));
                await TrustOrderedPeerAsync(client.Config, firstPeer.ServerCertificate, telemetry)
                    .ConfigureAwait(false);
                await TrustOrderedPeerAsync(client.Config, secondPeer.ServerCertificate, telemetry)
                    .ConfigureAwait(false);

                await using ManagedSession firstSession = await ConnectOrderedPeerAsync(firstPeer)
                    .ConfigureAwait(false);
                ManagedSession? secondSession = null;
                try
                {
                    AssertEndpoint(firstPeer, firstSession.ConfiguredEndpoint.Description);
                    await ExerciseOrderedNativePathAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (secondSession is not null)
                    {
                        await secondSession.CloseAsync().ConfigureAwait(false);
                        await secondSession.DisposeAsync().ConfigureAwait(false);
                    }
                    await firstSession.CloseAsync().ConfigureAwait(false);
                }

                async Task ExerciseOrderedNativePathAsync()
                {
                    using var clock = new PathClock();
                    var registry = new WotProtocolBinderRegistry(
                        [new OpcUaBindingPlanner()],
                        [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                        {
                            EndpointDiscovery = (url, _) => new ValueTask<ArrayOf<EndpointDescription>>(
                                [IsSecondPort(url) ? secondPeer : firstPeer]),
                            SelectedEndpointSessionFactory = (selected, request, _) =>
                            {
                                bool useSecond = IsSecondPort(request.EndpointUrl);
                                EndpointDescription approved = useSecond ? secondPeer : firstPeer;
                                ManagedSession? session = useSecond ? secondSession : firstSession;
                                if (session is null ||
                                    !SameEndpoint(approved, selected) ||
                                    !SameEndpoint(approved, session.ConfiguredEndpoint.Description))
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
                    (WotCompiledForm firstForm, WotCompiledForm secondForm) = CreateIndependentPercentForms(
                        registry, firstPeer.EndpointUrl!, secondPeer.EndpointUrl!);

                    NodeId firstSessionId = firstSession.SessionId;
                    ushort firstIndex = await ReadNativeReferenceIndexAsync(firstSession, referenceFirst: true)
                        .ConfigureAwait(false);
                    string[] firstNamespaces = firstSession.NamespaceUris.ToArray();
                    AssertOrderedApplicationNamespaces(
                        first, firstNamespaces, firstUri, OrderedSecondPeerApplicationUri);
                    var firstNode = new NodeId(PercentAnalogNodeIdentifier, firstIndex);
                    await WritePercentFixtureAsync(firstNode, Variant.From(31f), session: firstSession, ct: ct)
                        .ConfigureAwait(false);
                    await using IWotBindingChannel firstChannel = await registry.OpenChannelAsync(firstForm, ct)
                        .ConfigureAwait(false);
                    var beforeRestart = Channel.CreateUnbounded<WotNotification>();
                    uint retiredId = await ObserveOnceAsync(
                        firstChannel, beforeRestart, first, firstSession, firstIndex, 31f, ReconnectUnchangedAsync)
                        .ConfigureAwait(false);

                    await firstFixture.StopAsync().ConfigureAwait(false);
                    restarted = true;
                    MonitoringRequestServer restartedServer = await firstFixture.StartAsync(firstPki, firstPort)
                        .ConfigureAwait(false);
                    RegisterOrderedCounterpart(restartedServer, OrderedSecondPeerApplicationUri);
                    Assert.That(firstFixture.Port, Is.EqualTo(firstPort));
                    AssertEndpoint(firstPeer, restartedServer.GetEndpoints().Find(IsPercentPeer));
                    await firstSession.ReconnectAsync(null, null, ct).ConfigureAwait(false);
                    Assert.That(firstSession.SessionId, Is.Not.EqualTo(firstSessionId));
                    AssertEndpoint(firstPeer, firstSession.ConfiguredEndpoint.Description);
                    ushort restartedIndex = await ReadNativeReferenceIndexAsync(firstSession, referenceFirst: false)
                        .ConfigureAwait(false);
                    string[] restartedNamespaces = firstSession.NamespaceUris.ToArray();
                    AssertOrderedApplicationNamespaces(
                        restartedServer, restartedNamespaces, firstUri, OrderedSecondPeerApplicationUri);
                    AssertReorderedNativeNamespaces(restartedNamespaces, firstNamespaces);
                    Assert.That(restartedIndex, Is.Not.EqualTo(firstIndex));
                    Assert.That(restartedServer.RequestsStarted, Is.Zero);
                    Assert.That(restartedServer.SubscriptionRequestsStarted, Is.Zero);
                    Assert.That(restartedServer.NativeAnalogPaths, Is.Empty);
                    var restartedNode = new NodeId(PercentAnalogNodeIdentifier, restartedIndex);
                    await WritePercentFixtureAsync(restartedNode, Variant.From(62f), session: firstSession, ct: ct)
                        .ConfigureAwait(false);
                    var afterRestart = Channel.CreateUnbounded<WotNotification>();
                    uint restartedId = await ObserveOnceAsync(
                        firstChannel, afterRestart, restartedServer, firstSession, restartedIndex, 62f)
                        .ConfigureAwait(false);
                    Assert.That(restartedServer.Items.Single().Request.ItemToMonitor.NodeId,
                        Is.Not.EqualTo(firstNode));
                    Assert.That(restartedId, Is.Not.Zero);
                    Assert.That(retiredId, Is.Not.Zero);
                    Assert.That(beforeRestart.Reader.TryRead(out _), Is.False);

                    secondSession = await ConnectOrderedPeerAsync(secondPeer).ConfigureAwait(false);
                    AssertEndpoint(secondPeer, secondSession.ConfiguredEndpoint.Description);
                    ushort secondIndex = await ReadNativeReferenceIndexAsync(secondSession, referenceFirst: true)
                        .ConfigureAwait(false);
                    string[] secondNamespaces = secondSession.NamespaceUris.ToArray();
                    AssertOrderedApplicationNamespaces(
                        second, secondNamespaces, OrderedSecondPeerApplicationUri, firstUri);
                    AssertReorderedNativeNamespaces(secondNamespaces, restartedNamespaces);
                    Assert.That(secondIndex, Is.Not.EqualTo(restartedIndex));
                    var secondNode = new NodeId(PercentAnalogNodeIdentifier, secondIndex);
                    await WritePercentFixtureAsync(secondNode, Variant.From(73f), session: secondSession, ct: ct)
                        .ConfigureAwait(false);
                    await using IWotBindingChannel secondChannel = await registry.OpenChannelAsync(secondForm, ct)
                        .ConfigureAwait(false);
                    var onSecond = Channel.CreateUnbounded<WotNotification>();
                    await ObserveOnceAsync(
                        secondChannel, onSecond, second, secondSession, secondIndex, 73f, ChangeSecondModelAsync)
                        .ConfigureAwait(false);
                    Assert.That(afterRestart.Reader.TryRead(out _), Is.False);
                    Assert.That(restartedServer.Items, Has.Count.EqualTo(1));
                    Assert.That(restartedServer.NativeAnalogPaths, Has.Count.EqualTo(1));

                    async Task ReconnectUnchangedAsync()
                    {
                        int paths = first.NativeAnalogPaths.Count;
                        int items = first.Items.Count;
                        var original = first.NativeAnalogPaths.Last();
                        MonitoredItem old = firstSession.Subscriptions.Single(s => s.DisplayName == "wot-path")
                            .MonitoredItems.Single();
                        uint oldId = old.Status.Id;
                        ITransportChannel oldTransport = firstSession.TransportChannel;
                        ITransportChannel replacement = await client.CreateChannelAsync(
                            firstSession.ConfiguredEndpoint, updateBeforeConnect: false).ConfigureAwait(false);
                        try
                        {
                            await firstSession.ReconnectAsync(null, replacement, ct).ConfigureAwait(false);
                            Assert.That(firstSession.TransportChannel,
                                Is.SameAs(replacement).And.Not.SameAs(oldTransport));
                        }
                        finally
                        {
                            if (!ReferenceEquals(firstSession.TransportChannel, replacement))
                            {
                                replacement.Dispose();
                            }
                        }
                        Assert.That(firstSession.SessionId, Is.EqualTo(firstSessionId));
                        Assert.That(firstSession.NamespaceUris.ToArray(), Is.EqualTo(firstNamespaces));
                        AssertEndpoint(firstPeer, firstSession.ConfiguredEndpoint.Description);
                        WotNotification sample = await beforeRestart.Reader.ReadAsync(ct).ConfigureAwait(false);
                        Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                        Assert.That(sample.Value.WrappedValue, Is.EqualTo(Variant.From(31f)));
                        Assert.That(first.NativeAnalogPaths, Has.Count.EqualTo(paths + 1));
                        var fresh = first.NativeAnalogPaths.Last();
                        Assert.That(fresh.Authenticated, Is.True);
                        Assert.That(fresh.Path.StartingNode, Is.EqualTo(original.Path.StartingNode));
                        Assert.That(fresh.Path.RelativePath.Elements[0].TargetName,
                            Is.EqualTo(new QualifiedName(PercentAnalogNodeIdentifier, firstIndex)));
                        Assert.That(
                            ExpandedNodeId.ToNodeId(fresh.Result.Targets[0].TargetId, firstSession.NamespaceUris),
                            Is.EqualTo(firstNode));
                        Assert.That(first.Items, Has.Count.EqualTo(items + 1));
                        var item = first.Items.Last();
                        Assert.That(item.Request.ItemToMonitor.NodeId, Is.EqualTo(firstNode));
                        Assert.That(item.Result.MonitoredItemId, Is.Not.Zero.And.Not.EqualTo(oldId));
                        Assert.That(await ReadNativeReferenceIndexAsync(firstSession, referenceFirst: true)
                            .ConfigureAwait(false), Is.EqualTo(firstIndex));
                    }

                    async Task ChangeSecondModelAsync()
                    {
                        const string nextIdentifier = "DataAccess_AnalogType_Double";
                        const string nextRangeIdentifier =
                            "DataAccess_AnalogType_DataAccess_AnalogType_Double_EURange";
                        var nextNode = new NodeId(nextIdentifier, secondIndex);
                        ManagedSession peerSession = secondSession
                            ?? throw new InvalidOperationException("The second peer has no Session.");
                        NodeId sessionId = peerSession.SessionId;
                        ITransportChannel transport = peerSession.TransportChannel;
                        await WritePercentFixtureAsync(nextNode, Variant.From(84d), session: peerSession, ct: ct)
                            .ConfigureAwait(false);
                        int paths = second.NativeAnalogPaths.Count;
                        int items = second.Items.Count;
                        var original = second.NativeAnalogPaths.Last();
                        SwapReferenceServerBrowseNames(second, secondNode, nextNode);
                        Assert.That(second.NativeAnalogPaths, Has.Count.EqualTo(paths));
                        clock.Tick();
                        WotNotification sample = await onSecond.Reader.ReadAsync(ct).ConfigureAwait(false);
                        Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                        Assert.That(sample.Value.WrappedValue, Is.EqualTo(Variant.From(84d)));
                        Assert.That(peerSession.SessionId, Is.EqualTo(sessionId));
                        Assert.That(peerSession.TransportChannel, Is.SameAs(transport));
                        Assert.That(second.NativeAnalogPaths, Has.Count.EqualTo(paths + 1));
                        var fresh = second.NativeAnalogPaths.Last();
                        Assert.That(fresh.Authenticated, Is.True);
                        Assert.That(fresh.Path.StartingNode, Is.EqualTo(original.Path.StartingNode));
                        Assert.That(fresh.Path.RelativePath.Elements[0].TargetName,
                            Is.EqualTo(original.Path.RelativePath.Elements[0].TargetName));
                        Assert.That(
                            ExpandedNodeId.ToNodeId(fresh.Result.Targets[0].TargetId, peerSession.NamespaceUris),
                            Is.EqualTo(nextNode).And.Not.EqualTo(secondNode));
                        Assert.That(second.PercentRangeReads.Last().Range,
                            Is.EqualTo(new NodeId(nextRangeIdentifier, secondIndex)));
                        Assert.That(second.Items, Has.Count.EqualTo(items + 1));
                        Assert.That(second.Items.Last().Request.ItemToMonitor.NodeId, Is.EqualTo(nextNode));
                        Assert.That(second.Items.Last().Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                    }
                }

                async Task<uint> ObserveOnceAsync(
                    IWotBindingChannel channel, Channel<WotNotification> delivered, MonitoringRequestServer server,
                    ManagedSession session, ushort ns, float expected, Func<Task>? whileObserving = null)
                {
                    var node = new NodeId(PercentAnalogNodeIdentifier, ns);
                    int items = server.Items.Count;
                    int paths = server.NativeAnalogPaths.Count;
                    uint subscriptionId;
                    await using (IWotSubscription observation = await channel.ObserveAsync(
                        notification => delivered.Writer.TryWrite(notification), ct).ConfigureAwait(false))
                    {
                        WotNotification sample = await delivered.Reader.ReadAsync(ct).ConfigureAwait(false);
                        Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                        Assert.That(sample.Value.WrappedValue, Is.EqualTo(Variant.From(expected)));
                        Assert.That(sample.Context?.NamespaceUris.GetString(ns), Is.EqualTo(ReferenceServerNamespace));
                        Assert.That(server.NativeAnalogPaths, Has.Count.EqualTo(paths + 1));
                        var receipt = server.NativeAnalogPaths.Last();
                        Assert.That(receipt.Authenticated, Is.True);
                        Assert.That(receipt.Path.StartingNode, Is.EqualTo(new NodeId("DataAccess_AnalogType", ns)));
                        Assert.That(receipt.Path.RelativePath.Elements[0].TargetName,
                            Is.EqualTo(new QualifiedName(PercentAnalogNodeIdentifier, ns)));
                        Assert.That(receipt.Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                        Assert.That(ExpandedNodeId.ToNodeId(receipt.Result.Targets[0].TargetId, session.NamespaceUris),
                            Is.EqualTo(node));
                        Assert.That(server.PercentRangeReads.Last().Range,
                            Is.EqualTo(new NodeId(PercentRangeNodeIdentifier, ns)));
                        Assert.That(server.Items, Has.Count.EqualTo(items + 1));
                        var item = server.Items.Last();
                        Assert.That(item.Request.ItemToMonitor.NodeId, Is.EqualTo(node));
                        Assert.That(item.Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                        AssertPercentFilter(item.Request);
                        if (whileObserving is not null)
                        {
                            await whileObserving().ConfigureAwait(false);
                        }
                        subscriptionId = session.Subscriptions.Single(s => s.DisplayName == "wot-path").Id;
                    }
                    Assert.That(session.Subscriptions, Is.Empty);
                    Assert.That(server.CurrentInstance.SubscriptionManager.GetSubscriptions()
                        .Any(candidate => candidate.Id == subscriptionId), Is.False);
                    Assert.That(delivered.Reader.TryRead(out _), Is.False);
                    return server.Items.Last().Result.MonitoredItemId;
                }

                Task<ManagedSession> ConnectOrderedPeerAsync(EndpointDescription approved)
                {
                    var endpoint = new ConfiguredEndpoint(null, approved, EndpointConfiguration.Create(client.Config))
                    {
                        UpdateBeforeConnect = false
                    };
                    return new ManagedSessionBuilder(client.Config, telemetry)
                        .UseEndpoint(endpoint)
                        .WithCheckDomain()
                        .UseSubscriptionEngine(ClassicSubscriptionEngineFactory.Instance)
                        .ConnectAsync(ct);
                }

                bool IsSecondPort(string url)
                {
                    return new Uri(url).Port == new Uri(secondPeer.EndpointUrl!).Port;
                }
            }
            finally
            {
                await secondFixture.StopAsync().ConfigureAwait(false);
                await firstFixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, recursive: true);
                }
            }
        }

        private static void RegisterOrderedCounterpart(MonitoringRequestServer server, string counterpartUri)
        {
            NamespaceTable table = server.CurrentInstance.NamespaceUris;
            Assert.That(table.GetIndex(counterpartUri), Is.EqualTo(-1));
            Assert.That(table.GetIndexOrAppend(counterpartUri), Is.GreaterThanOrEqualTo(2));
        }

        private static void AssertOrderedApplicationNamespaces(
            MonitoringRequestServer server, string[] native, string ownerUri, string counterpartUri)
        {
            Assert.That(native[1], Is.EqualTo(ownerUri));
            Assert.That(Array.IndexOf(native, counterpartUri), Is.GreaterThanOrEqualTo(2));
            Assert.That(native.Count(uri => string.Equals(uri, counterpartUri, StringComparison.Ordinal)),
                Is.EqualTo(1));
            Assert.That(server.CurrentInstance.NodeManager.AsyncNodeManagers.Any(manager =>
                manager.NamespaceUris.Contains(counterpartUri, StringComparer.Ordinal)), Is.False,
                "The counterpart URI is a table entry, not a NodeManager namespace.");
        }

        private static void AssertReorderedNativeNamespaces(string[] actual, string[] previous)
        {
            Assert.That(actual, Is.Not.EqualTo(previous));
            Assert.That(actual.OrderBy(uri => uri, StringComparer.Ordinal),
                Is.EqualTo(previous.OrderBy(uri => uri, StringComparer.Ordinal)));
        }

        private static async Task TrustOrderedPeerAsync(
            ApplicationConfiguration configuration, ByteString rawData, ITelemetryContext telemetry)
        {
            using var certificate = Certificate.FromRawData(rawData);
            using ICertificateStore store = configuration.SecurityConfiguration.TrustedPeerCertificates
                .OpenStore(telemetry) ??
                throw new InvalidOperationException("The fixture has no trust store.");
            await store.AddAsync(certificate).ConfigureAwait(false);
        }

        private const string OrderedSecondPeerApplicationUri = "urn:localhost:UA:WotCtt013SecondPeer";
    }
}
