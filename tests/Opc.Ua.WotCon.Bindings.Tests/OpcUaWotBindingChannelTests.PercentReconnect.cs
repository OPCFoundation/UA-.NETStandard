// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Exercises real authenticated reconnection and rejects a next Session below the authored security policy.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-013")]
        public Task PercentObserveRetranslatesOnRealReconnectAndRejectsMismatchedEndpointAsync()
        {
            return WithAuthenticatedPercentPeerAsync(ExercisePercentReconnectAsync);
        }

        private async Task ExercisePercentReconnectAsync(ISession secure)
        {
            var server = (MonitoringRequestServer)m_serverFixture.Server;
            ushort referenceNs = checked((ushort)secure.NamespaceUris.GetIndex(ReferenceServerNamespace));
            const string testDataUri = TestData.Namespaces.TestData;
            ushort testDataNs = checked((ushort)secure.NamespaceUris.GetIndex(testDataUri));
            Assert.That(testDataNs, Is.Not.EqualTo(referenceNs));
            var firstNode = new NodeId(PercentAnalogNodeIdentifier, referenceNs);
            var firstRange = new NodeId(PercentRangeNodeIdentifier, referenceNs);
            var nextNode = new NodeId(TestData.Variables.Data_Static_AnalogScalar_FloatValue, testDataNs);
            var nextRange = new NodeId(TestData.Variables.Data_Static_AnalogScalar_FloatValue_EURange, testDataNs);
            DataValue firstValue = await secure.ReadValueAsync(firstNode).ConfigureAwait(false);
            DataValue nextValue = await secure.ReadValueAsync(nextNode).ConfigureAwait(false);
            int generation = 0;
            int baselineTranslations = server.PercentRetargetChannels.Count;
            int baselineReads = server.PercentRangeReads.Count;
            int baselineItems = server.Items.Count;
            int baselineRequests = server.RequestsStarted;
            string[] originalNamespaces = secure.NamespaceUris.ToArray();
            NodeId originalSession = secure.SessionId;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var clock = new PathClock();
            Channel<WotNotification> delivered = Channel.CreateUnbounded<WotNotification>();
            server.ResolvePercentRetarget = () => Volatile.Read(ref generation) < 2
                ? new ExpandedNodeId(firstNode, ReferenceServerNamespace)
                : new ExpandedNodeId(nextNode, testDataUri);
            WotCompiledForm form;
            try
            {
                await WritePercentFixtureAsync(firstNode, Variant.From(11f), session: secure, ct: timeout.Token)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(nextNode, Variant.From(50f), session: secure, ct: timeout.Token)
                    .ConfigureAwait(false);
                WotProtocolBinderRegistry registry = CreatePercentRetargetRegistry(secure, clock);
                form = CreatePercentRetargetForm(registry, qualifyPath: true);
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, timeout.Token)
                    .ConfigureAwait(false);
                await using IWotSubscription observation = await channel.ObserveAsync(
                    notification => delivered.Writer.TryWrite(notification), timeout.Token).ConfigureAwait(false);
                await AssertNextAsync(11).ConfigureAwait(false);
                Subscription subscription = secure.Subscriptions.Single(s => s.DisplayName == "wot-path");
                AssertNativeGeneration(0, firstNode, firstRange);

                await ReconnectAsync(1, firstNode, firstRange, 11).ConfigureAwait(false);
                await ReconnectAsync(2, nextNode, nextRange, 50).ConfigureAwait(false);
                Assert.That(server.RequestsStarted, Is.EqualTo(baselineRequests + 3));
                string[] channels = server.PercentRetargetChannels.Skip(baselineTranslations)
                    .Select(receipt => receipt.ChannelId).ToArray();
                Assert.That(channels, Has.Length.EqualTo(3).And.All.Not.Empty);
                Assert.That(channels, Is.Unique);

                async Task ReconnectAsync(int nextGeneration, NodeId node, NodeId range, float expected)
                {
                    MonitoredItem old = subscription.MonitoredItems.Single();
                    uint oldId = old.Status.Id;
                    ITransportChannel oldChannel = secure.TransportChannel;
                    var created = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    server.BeforeMonitoredItemsResponse = (id, result) =>
                    {
                        if (id == subscription.Id && result.Results.Count == 1)
                        {
                            created.TrySetResult(result.Results[0].MonitoredItemId);
                            return new ValueTask(release.Task.WaitAsync(timeout.Token));
                        }
                        return default;
                    };
                    try
                    {
                        Volatile.Write(ref generation, nextGeneration);
                        ITransportChannel replacement = await m_clientFixture.CreateChannelAsync(
                            secure.ConfiguredEndpoint, updateBeforeConnect: false).ConfigureAwait(false);
                        try
                        {
                            await secure.ReconnectAsync(null, replacement, timeout.Token).ConfigureAwait(false);
                            Assert.That(secure.TransportChannel, Is.SameAs(replacement).And.Not.SameAs(oldChannel));
                        }
                        finally
                        {
                            if (!ReferenceEquals(secure.TransportChannel, replacement))
                            {
                                replacement.Dispose();
                            }
                        }
                        Assert.That(secure.SessionId, Is.EqualTo(originalSession));
                        Assert.That(secure.NamespaceUris.ToArray(), Is.EqualTo(originalNamespaces));
                        uint replacementId = await created.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                        Assert.That(replacementId, Is.Not.Zero.And.Not.EqualTo(oldId));
                        AssertNativeGeneration(nextGeneration, node, range);
                        old.SaveValueInCache(new MonitoredItemNotification
                        {
                            ClientHandle = old.ClientHandle,
                            Value = new DataValue(Variant.From(99f))
                        });
                        Assert.That(delivered.Reader.TryRead(out _), Is.False);
                        release.TrySetResult(true);
                        await AssertNextAsync(expected).ConfigureAwait(false);
                        MonitoredItem current = subscription.MonitoredItems.Single();
                        Assert.That(current.Status.Id, Is.EqualTo(replacementId));
                        Assert.That(current.Status.MonitoringMode, Is.EqualTo(MonitoringMode.Reporting));
                    }
                    finally
                    {
                        release.TrySetResult(true);
                        server.BeforeMonitoredItemsResponse = null;
                    }
                }
            }
            finally
            {
                server.ResolvePercentRetarget = null;
                await WritePercentFixtureAsync(firstNode, firstValue.WrappedValue, firstValue.StatusCode, secure)
                    .ConfigureAwait(false);
                await WritePercentFixtureAsync(nextNode, nextValue.WrappedValue, nextValue.StatusCode, secure)
                    .ConfigureAwait(false);
            }
            Assert.That(secure.Subscriptions, Is.Empty);
            int requests = server.RequestsStarted;
            int translations = server.PercentRetargetChannels.Count;
            var url = new UriBuilder("opc.tcp", "localhost", m_serverFixture.Port).Uri;
            using ISession mismatched = await m_clientFixture.ConnectAsync(
                url, SecurityPolicies.None, server.GetEndpoints()).ConfigureAwait(false);
            try
            {
                Assert.That(mismatched.ConfiguredEndpoint.Description.SecurityMode,
                    Is.EqualTo(MessageSecurityMode.None));
                var registry = new WotProtocolBinderRegistry(
                    [new OpcUaBindingPlanner()],
                    [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                    {
                        ConstrainedSessionFactory = (_, _) => new ValueTask<ISession>(mismatched),
                        DisposeSession = false,
                        EnablePercentDeadband = true
                    })],
                    endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
                ServiceResultException? refusal = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                {
                    await using IWotBindingChannel unexpected = await registry.OpenChannelAsync(form, timeout.Token)
                        .ConfigureAwait(false);
                });
                Assert.That(refusal!.StatusCode.Code, Is.EqualTo(StatusCodes.BadSecurityModeRejected.Code));
                Assert.That(server.RequestsStarted, Is.EqualTo(requests));
                Assert.That(server.PercentRetargetChannels, Has.Count.EqualTo(translations));
                Assert.That(mismatched.Subscriptions, Is.Empty);
            }
            finally
            {
                await mismatched.CloseAsync().ConfigureAwait(false);
            }

            async Task AssertNextAsync(float expected)
            {
                WotNotification notification = await delivered.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(notification.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(notification.Value.WrappedValue, Is.EqualTo(Variant.From(expected)));
            }

            void AssertNativeGeneration(int round, NodeId expectedNode, NodeId expectedRange)
            {
                Assert.That(server.PercentRetargetChannels, Has.Count.EqualTo(baselineTranslations + round + 1));
                var translation = server.PercentRetargetChannels.ToArray()[baselineTranslations + round];
                Assert.That(translation.Policy, Is.EqualTo(SecurityPolicies.Basic256Sha256));
                Assert.That(translation.ClientCertificatePresent, Is.True);
                Assert.That(translation.PathNamespace, Is.EqualTo(referenceNs));
                Assert.That(server.PercentRangeReads, Has.Count.EqualTo(baselineReads + round + 1));
                Assert.That(server.PercentRangeReads.ToArray()[baselineReads + round],
                    Is.EqualTo((expectedRange, translation.ChannelId)));
                var creation = server.Items.ToArray()[baselineItems + round];
                Assert.That(creation.Request.ItemToMonitor.NodeId, Is.EqualTo(expectedNode));
                Assert.That(creation.Request.MonitoringMode, Is.EqualTo(MonitoringMode.Disabled));
                Assert.That(creation.Request.RequestedParameters.SamplingInterval, Is.EqualTo(0.5));
                Assert.That(creation.Request.RequestedParameters.QueueSize, Is.EqualTo(7u));
                Assert.That(creation.Request.RequestedParameters.DiscardOldest, Is.False);
                AssertPercentFilter(creation.Request);
            }
        }
    }
}
