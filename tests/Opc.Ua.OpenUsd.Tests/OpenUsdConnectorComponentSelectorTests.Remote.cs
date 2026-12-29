// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.Tests;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorComponentSelectorTests
    {
        /// <summary>
        /// The live subscription must follow a replacement signed channel, but not a different authority.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        [NonParallelizable]
        public async Task RemoteReconnectRechecksTheOriginalServerBeforeApplyingValuesAsync(bool wrongServer)
        {
            NodeId owner = default;
            await using var host = new StagedOpenUsdHost([new HostedStage("meter.usda", [], false)])
            {
                ConfigureRepresentation = (context, rep, stage) =>
                {
                    owner = rep.Parent!.NodeId;
                    rep.AddLiveBinding(context, stage.BrowseName.NamespaceIndex, stage.NodeId, "Meter", Guid.NewGuid(),
                        Opc.Ua.VariableIds.Server_ServerStatus_SecondsTillShutdown, "/Fixture", "reading", "double",
                        OpenUsdRenderTargetKindEnum.Custom, 1.0);
                }
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await host.StartAsync(deadline.Token);
            ISession session = host.Session;
            await using var fixture = new Fixture(OpenUsdCardinality.One,
                remoteFactory: (_, _) => Task.FromResult(session));
            string serverUri = session.ConfiguredEndpoint.Description.Server!.ApplicationUri!;
            fixture.AddRemoteAndLocal(serverUri, NodeId.ToExpandedNodeId(owner, session.NamespaceUris));
            await fixture.StartAsync();
            Assert.That(fixture.Sink.IsPrimActive("/World/Components"), Is.True);
            Subscription subscription = session.Subscriptions.Single(s => s.Created);
            await subscription.SetPublishingModeAsync(false, deadline.Token);
            MonitoredItem item = subscription.MonitoredItems.Single();
            item.CacheQueueSize = 5;
            byte[] previous = session.TransportChannel.ChannelThumbprint;
            await session.ReconnectAsync(deadline.Token);
            Assert.That(session.TransportChannel.ChannelThumbprint, Is.Not.EqualTo(previous));
            if (wrongServer)
            {
                session.ConfiguredEndpoint.Description.Server!.ApplicationUri = "urn:other:server";
            }

            int priorWrites = fixture.Sink.TotalWrites;
            item.SaveValueInCache(new MonitoredItemNotification { Value = new DataValue(Variant.From(42.0)) });

            Assert.That(fixture.Sink.IsPrimActive("/World/Local"), Is.True);
            Assert.That(fixture.Sink.IsPrimActive("/World/Components"), Is.EqualTo(!wrongServer));
            if (wrongServer)
            {
                item.SaveValueInCache(new MonitoredItemNotification { Value = new DataValue(Variant.From(43.0)) });
                Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(priorWrites));
                Assert.That(fixture.Warnings.Single().EventId.Name,
                    Is.EqualTo(nameof(OpenUsdConnectorLog.RemoteComponentInactive)));
                session.ConfiguredEndpoint.Description.Server!.ApplicationUri = serverUri;
                item.SaveValueInCache(new MonitoredItemNotification { Value = new DataValue(Variant.From(44.0)) });
                Assert.That(fixture.Sink.IsPrimActive("/World/Components"), Is.True);
            }
            Assert.That(fixture.Sink.TotalWrites, Is.EqualTo(priorWrites + 1));
            Assert.That(fixture.Sink.TryGetWritten("/World/Components", "reading", out Variant value), Is.True);
            Assert.That(value, Is.EqualTo(Variant.From(wrongServer ? 44.0 : 42.0)));
        }

        /// <summary>
        /// Bad bytes on a signed remote route reject only that placement and release its session.
        /// </summary>
        [Test]
        [Category("Integration")]
        [NonParallelizable]
        public async Task RemoteDigestFailureLeavesTheNextComponentUsableAsync()
        {
            var asset = new ServedAsset("meter.usda", OpenUsdAssetKindEnum.RootLayer,
                ByteString.From("#usda 1.0\ndef Xform \"Fixture\" {}\n"u8));
            NodeId owner = default;
            await using var host = new StagedOpenUsdHost([new HostedStage(asset.Identifier, [asset])])
            {
                ConfigureRepresentation = (_, rep, _) => owner = rep.Parent!.NodeId
            };
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            await host.PublishAsync(0);
            OpenUsdConnectorAssetsTests.CorruptDelivery(await host.FindAssetAsync(0, asset));
            await using var fixture = new Fixture(OpenUsdCardinality.One,
                remoteFactory: (_, _) => Task.FromResult(session));
            fixture.AddRemoteAndLocal(session.ConfiguredEndpoint.Description.Server!.ApplicationUri!,
                NodeId.ToExpandedNodeId(owner, session.NamespaceUris));

            await fixture.StartAsync();

            Assert.That(fixture.Warnings.Single().Exception, Is.TypeOf<InvalidOperationException>()
                .With.Message.Contains("failed digest verification"));
            Assert.That(session.Disposed, Is.True);
            Assert.That(fixture.Sink.WasPrimComposed("/World/Components"), Is.False);
            Assert.That(fixture.Sink.IsPrimActive("/World/Local"), Is.True);
        }

        /// <summary>
        /// Factory failures are local to the descriptor, but cancellation belongs to the caller.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RemoteFactoryFailureIsIsolatedUnlessCancelledAsync(bool cancel)
        {
            Exception error = cancel ? new OperationCanceledException() : new TimeoutException();
            await using var fixture = new Fixture(OpenUsdCardinality.One, remoteFactory: (_, _) => throw error);
            fixture.AddRemoteAndLocal("urn:meter", new ExpandedNodeId("Meter", "urn:meter:model"));

            if (cancel)
            {
                Assert.That(await Assert.ThrowsAsync<OperationCanceledException>(fixture.StartAsync), Is.SameAs(error));
                Assert.That(fixture.Sink.ComposedPrimCount, Is.Zero);
                Assert.That(fixture.Warnings, Is.Empty);
                return;
            }
            await fixture.StartAsync();
            Assert.That(fixture.Warnings.Single().Exception, Is.SameAs(error));
            Assert.That(fixture.Sink.WasPrimComposed("/World/Components"), Is.False);
            Assert.That(fixture.Sink.IsPrimActive("/World/Local"), Is.True);
        }

        /// <summary>
        /// Even a failed cleanup of an unadmitted candidate must not abort subsequent placements.
        /// </summary>
        [Test]
        public async Task RejectedRemoteCandidateIsDisposedOnceEvenWhenDisposalFailsAsync()
        {
            var candidate = new Mock<ISession>();
            candidate.Setup(s => s.DisposeAsync()).Throws(new InvalidOperationException());
            await using var fixture = new Fixture(OpenUsdCardinality.One,
                remoteFactory: (_, _) => Task.FromResult(candidate.Object));
            fixture.AddRemoteAndLocal("urn:meter", new ExpandedNodeId("Meter", "urn:meter:model"));

            await fixture.StartAsync();

            candidate.Verify(s => s.DisposeAsync(), Times.Once);
            Assert.That(fixture.Warnings.Select(w => w.EventId.Name),
                Does.Contain(nameof(OpenUsdConnectorLog.RemoteSessionCloseFailed)));
            Assert.That(fixture.Sink.IsPrimActive("/World/Local"), Is.True);
        }

        private sealed partial class Fixture
        {
            public RecordedLogRecord[] Warnings => m_logs.Records.Where(r => r.LogLevel == LogLevel.Warning).ToArray();

            public void AddRemoteAndLocal(string serverUri, ExpandedNodeId owner)
            {
                ushort ns = Space.OpenUsdNamespaceIndex;
                Space.AddVariable(m_representation, "PrimPath", Variant.From("/World"),
                    ReferenceTypeIds.HasProperty, ns);
                AddProperty("ComponentServerUri", Variant.From(serverUri));
                AddProperty("ComponentEndpointUrl", Variant.From("opc.tcp://meter.example:4840"));
                AddProperty("ComponentExpandedNodeId", Variant.From(owner));
                NodeId local = Space.AddObject(m_representation, "Local",
                    new NodeId(OpenUsdModel.ComponentBindingTypeId, ns), ReferenceTypeIds.HasComponent);
                Space.AddVariable(local, "Cardinality", Variant.From((int)OpenUsdCardinality.One),
                    ReferenceTypeIds.HasProperty, ns);
                Space.AddVariable(local, "TargetPrimPath", Variant.From("/World/Local"),
                    ReferenceTypeIds.HasProperty, ns);
                Space.AddVariable(local, "CompositionArc", Variant.From((int)OpenUsdCompositionArc.Child),
                    ReferenceTypeIds.HasProperty, ns);
                Space.AddVariable(local, "ComponentRepresentation", Variant.From(ChildRepresentation),
                    ReferenceTypeIds.HasProperty, ns);
            }
        }
    }
}
