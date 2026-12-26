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
using Quickstarts.ReferenceServer;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Verifies that periodic path maintenance retranslates against the live model on the original Session
        /// and requires the new target's own native range before it reports.
        /// </summary>
        /// <param name="denied">Whether the authenticated user may not read the new target's EURange.</param>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-WOTB-PROTOCOL-013")]
        public async Task PercentObserveRetranslatesAfterLiveBrowseNameChangeAsync(bool denied)
        {
            var fixture = new ServerFixture<MonitoringRequestServer>(
                telemetry => new MonitoringRequestServer(telemetry))
            {
                UriScheme = "opc.tcp",
                AllNodeManagers = true,
                AutoAccept = true
            };
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                MonitoringRequestServer server = await fixture.StartAsync(pki).ConfigureAwait(false);
                ArrayOf<EndpointDescription> endpoints = server.GetEndpoints();
                EndpointDescription approved = endpoints.Find(IsPercentPeer);
                Assert.That(approved.ServerCertificate.IsEmpty, Is.False);
                var url = new UriBuilder("opc.tcp", "localhost", fixture.Port).Uri;
                using ISession session = await m_clientFixture.ConnectAsync(
                    url, SecurityPolicies.Basic256Sha256, endpoints).ConfigureAwait(false);
                try
                {
                    AssertEndpoint(approved, session.ConfiguredEndpoint.Description);
                    await ExerciseLiveBrowseNameChangeAsync(session, server, denied).ConfigureAwait(false);
                }
                finally
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private async Task ExerciseLiveBrowseNameChangeAsync(
            ISession session, MonitoringRequestServer server, bool denied)
        {
            const string nextIdentifier = "DataAccess_AnalogType_Double";
            const string nextRangeIdentifier = "DataAccess_AnalogType_DataAccess_AnalogType_Double_EURange";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken ct = timeout.Token;
            NodeId sessionId = session.SessionId;
            ITransportChannel transport = session.TransportChannel;
            ushort ns = await ReadNativeReferenceIndexAsync(session, referenceFirst: true).ConfigureAwait(false);
            var firstNode = new NodeId(PercentAnalogNodeIdentifier, ns);
            var firstRange = new NodeId(PercentRangeNodeIdentifier, ns);
            var nextNode = new NodeId(nextIdentifier, ns);
            var nextRange = new NodeId(nextRangeIdentifier, ns);
            var firstValue = Variant.From(31f);
            var nextValue = Variant.From(62d);
            await WritePercentFixtureAsync(firstNode, firstValue, session: session, ct: ct).ConfigureAwait(false);
            await WritePercentFixtureAsync(nextNode, nextValue, session: session, ct: ct).ConfigureAwait(false);
            using var clock = new PathClock();
            WotProtocolBinderRegistry registry = CreatePercentRetargetRegistry(session, clock);
            WotCompiledForm form = CreateLiveRetargetForm(
                registry, session.ConfiguredEndpoint.Description.EndpointUrl!);
            var delivered = Channel.CreateUnbounded<WotNotification>();

            server.TrackNativeAnalogPath = true;
            try
            {
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, ct)
                    .ConfigureAwait(false);
                await using IWotSubscription observation = await channel.ObserveAsync(
                    notification => delivered.Writer.TryWrite(notification), ct).ConfigureAwait(false);
                AssertSample(await delivered.Reader.ReadAsync(ct).ConfigureAwait(false), firstValue);
                Assert.That(server.NativeAnalogPaths, Has.Count.EqualTo(1));
                var firstReceipt = server.NativeAnalogPaths.Single();
                AssertNativeTarget(firstReceipt.Result, firstNode);
                Assert.That(server.PercentRangeReads.Select(receipt => receipt.Range),
                    Is.EqualTo(new[] { firstRange }));
                string firstChannel = server.PercentRangeReads.Single().ChannelId;
                Assert.That(firstChannel, Is.Not.Empty);
                MonitoredItem previous = session.Subscriptions.Single(s => s.DisplayName == "wot-path")
                    .MonitoredItems.Single();
                Assert.That(server.Items, Has.Count.EqualTo(1));

                if (denied)
                {
                    server.DeniedRangeNode = nextRange;
                }
                SwapReferenceServerBrowseNames(server, firstNode, nextNode);
                Assert.That(server.NativeAnalogPaths, Has.Count.EqualTo(1));
                clock.Tick();
                WotNotification after = await delivered.Reader.ReadAsync(ct).ConfigureAwait(false);

                Assert.That(session.SessionId, Is.EqualTo(sessionId));
                Assert.That(session.TransportChannel, Is.SameAs(transport));
                Assert.That(server.NativeAnalogPaths, Has.Count.EqualTo(2));
                var nextReceipt = server.NativeAnalogPaths.Last();
                Assert.That(nextReceipt.Authenticated, Is.True);
                Assert.That(nextReceipt.Path.StartingNode, Is.EqualTo(firstReceipt.Path.StartingNode));
                Assert.That(nextReceipt.Path.RelativePath.Elements.Count, Is.EqualTo(1));
                RelativePathElement before = firstReceipt.Path.RelativePath.Elements[0];
                RelativePathElement now = nextReceipt.Path.RelativePath.Elements[0];
                Assert.That((now.TargetName, now.ReferenceTypeId, now.IsInverse, now.IncludeSubtypes),
                    Is.EqualTo((before.TargetName, before.ReferenceTypeId, before.IsInverse, before.IncludeSubtypes)));
                AssertNativeTarget(nextReceipt.Result, nextNode);
                Assert.That(server.PercentRangeReads.Select(receipt => receipt.Range),
                    Is.EqualTo(new[] { firstRange, nextRange }));
                Assert.That(server.PercentRangeReads.Last().ChannelId, Is.EqualTo(firstChannel));
                previous.SaveValueInCache(new MonitoredItemNotification
                {
                    ClientHandle = previous.ClientHandle,
                    Value = new DataValue(Variant.From(99f))
                });

                if (denied)
                {
                    Assert.That(after.Value.StatusCode.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied.Code));
                    Assert.That(after.Value.WrappedValue.IsNull, Is.True);
                    Assert.That(server.DeniedRangeReads, Is.GreaterThan(0));
                    Assert.That(server.Items, Has.Count.EqualTo(1));
                }
                else
                {
                    AssertSample(after, nextValue);
                    var items = server.Items.ToArray();
                    Assert.That(items, Has.Length.EqualTo(2));
                    Assert.That(items[1].Request.ItemToMonitor.NodeId, Is.EqualTo(nextNode));
                    Assert.That(items[1].Request.MonitoringMode, Is.EqualTo(MonitoringMode.Disabled));
                    Assert.That(items[1].Result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                    Assert.That(items[1].Result.MonitoredItemId, Is.Not.EqualTo(items[0].Result.MonitoredItemId));
                    AssertPercentFilter(items[1].Request);
                }
                Assert.That(delivered.Reader.TryRead(out _), Is.False);
            }
            finally
            {
                server.TrackNativeAnalogPath = false;
                server.DeniedRangeNode = NodeId.Null;
            }
            Assert.That(session.Subscriptions, Is.Empty);

            void AssertNativeTarget(BrowsePathResult result, NodeId expected)
            {
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(result.Targets.Count, Is.EqualTo(1));
                BrowsePathTarget target = result.Targets[0];
                Assert.That(target.RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                Assert.That(ExpandedNodeId.ToNodeId(target.TargetId, session.NamespaceUris), Is.EqualTo(expected));
            }

            static void AssertSample(WotNotification sample, Variant expected)
            {
                Assert.That(sample.Value.StatusCode.Code, Is.EqualTo(StatusCodes.Good.Code));
                Assert.That(sample.Value.WrappedValue, Is.EqualTo(expected));
            }
        }

        private static WotCompiledForm CreateLiveRetargetForm(WotProtocolBinderRegistry registry, string endpoint)
        {
            string document = $$"""
                {
                  "@context": ["https://www.w3.org/2022/wot/td/v1.1", { "route": "{{ReferenceServerNamespace}}" }],
                  "title": "Live model Percent retarget",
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
                "percent-live-retarget", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(document)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            return plan.CompiledForms.Single();
        }

        private static void SwapReferenceServerBrowseNames(
            MonitoringRequestServer server, NodeId firstNode, NodeId nextNode)
        {
            ReferenceNodeManager owner = server.CurrentInstance.NodeManager.AsyncNodeManagers
                .OfType<ReferenceNodeManager>().Single();
            NodeState first = owner.Find(firstNode)
                ?? throw new InvalidOperationException("The first analogue fixture node is missing.");
            NodeState next = owner.Find(nextNode)
                ?? throw new InvalidOperationException("The replacement analogue fixture node is missing.");
            (first.BrowseName, next.BrowseName) = (next.BrowseName, first.BrowseName);
            first.ClearChangeMasks(owner.SystemContext, includeChildren: false);
            next.ClearChangeMasks(owner.SystemContext, includeChildren: false);
        }
    }
}
