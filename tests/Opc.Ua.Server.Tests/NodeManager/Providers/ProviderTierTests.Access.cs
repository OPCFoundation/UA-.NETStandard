// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the host of a raw provider checks for the user of a request and for the subscriber of
    /// a monitored item, and what the server knows about the historian of a definition.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A write of the StatusCode or the SourceTimestamp needs the AccessLevel for it.
        /// </summary>
        [Test]
        public async Task WritesOfStatusAndTimestampsNeedTheirAccessLevelAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var value = Variant.From(3.0);
            var status = new DataValue(value, StatusCodes.UncertainInitialValue);
            var timestamp = new DataValue(value, StatusCodes.Good, DateTime.UtcNow);
            var serverTimestamp = new DataValue(value, StatusCodes.Good, DateTimeUtc.MinValue, DateTime.UtcNow);
            raw.ForgetReceived();
            try
            {
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(
                    await WriteDataValueAsync(speed, timestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));

                raw.Overlays["Plant.Line.Station.Speed"] = metadata => metadata.AccessLevel |=
                    AccessLevels.StatusWrite | AccessLevels.TimestampWrite;
                Assert.That(
                    await WriteDataValueAsync(speed, serverTimestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(raw.Received, Is.Empty);
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    await WriteDataValueAsync(speed, timestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                // the access of the user, not the one of the node, decides.
                raw.UserOverlays["Plant.Line.Station.Speed"] = metadata =>
                    metadata.AccessLevel = AccessLevels.CurrentReadOrWrite;
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// The metadata a provider returns for the context of a request holds what its user may do.
        /// </summary>
        [Test]
        public async Task HostEnforcesTheAccessOfTheUserAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            try
            {
                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                    metadata.WriteMask = AttributeWriteMask.DisplayName;
                raw.UserOverlays["Plant.Line.Station.Speed"] = metadata =>
                {
                    metadata.AccessLevel = AccessLevels.None;
                    metadata.WriteMask = AttributeWriteMask.None;
                };
                raw.UserOverlays["Tools.Echo"] = metadata => metadata.Executable = false;
                raw.ForgetReceived();

                Assert.That(
                    await ReadStatusAsync(speed).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(1.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(
                    await WriteAsync(speed, Attributes.DisplayName, Variant.From(LocalizedText.From("x")))
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                CallMethodResult call = await CallAsync(raw.Id("Tools"), raw.Id("Tools.Echo")).ConfigureAwait(false);
                Assert.That(call.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.ClearOverlays();
            }
        }

        /// <summary>
        /// A method of another node manager can decide per user whether it is executable.
        /// </summary>
        [Test]
        public async Task HostAsksAForeignMethodWhetherItIsExecutableAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId add = CallbackId("Add");
            var method = (MethodState)(await m_server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(add).ConfigureAwait(false))!;
            raw.Refer("Tools", ReferenceTypeIds.HasComponent, add);
            raw.ForgetReceived();
            try
            {
                method.OnReadUserExecutable = (ISystemContext context, NodeState node, ref bool value) =>
                {
                    value = false;
                    return ServiceResult.Good;
                };
                CallMethodResult denied = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                method.OnReadExecutable = (ISystemContext context, NodeState node, ref bool value) =>
                {
                    value = false;
                    return ServiceResult.Good;
                };
                CallMethodResult disabled = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(disabled.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);

                method.OnReadExecutable = null;
                method.OnReadUserExecutable = null;
                await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(raw.Received, Has.Count.EqualTo(1));
            }
            finally
            {
                method.OnReadExecutable = null;
                method.OnReadUserExecutable = null;
                await raw.RemoveReferenceAsync(tools, ReferenceTypeIds.HasComponent, false, add, default)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Another node manager can replace the method of an object, so its rules apply.
        /// </summary>
        [Test]
        public async Task CallOfADeclarationUsesTheReplacementOfTheMethodAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId declaration = CallbackId("Add");
            var name = new QualifiedName("Add", declaration.NamespaceIndex);
            raw.Overlays["Tools.Echo"] = metadata => metadata.BrowseName = name;
            raw.ForgetReceived();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new ReplacingFactory(raw.Id("Tools.Echo"), nodeId => new MethodState(null)
                    {
                        NodeId = nodeId,
                        BrowseName = name,
                        DisplayName = LocalizedText.From("Add"),
                        Executable = false,
                        UserExecutable = false
                    }))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                CallMethodResult replaced = await CallAsync(raw.Id("Tools"), declaration).ConfigureAwait(false);
                Assert.That(replaced.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.ClearOverlays();
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The outputs of a provider count towards the size limit of the response.
        /// </summary>
        [Test]
        public async Task OutputsOfAProviderCountTowardsTheResponseLimitAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            var request = new CallMethodRequest
            {
                ObjectId = raw.Id("Tools"),
                MethodId = raw.Id("Tools.Echo"),
                InputArguments = [Variant.From(new string('x', 4000))]
            };
            Assert.That(await CallTwiceAsync(100_000).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(await CallTwiceAsync(6_000).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadResponseTooLarge));

            async Task<StatusCode> CallTwiceAsync(int maxResponseBytes)
            {
                using OperationContext context = CreateContext(RequestType.Call);
                context.Execution.StartResponseBudget(maxResponseBytes);
                try
                {
                    (ArrayOf<CallMethodResult> results, _) = await m_server.CurrentInstance.NodeManager
                        .CallAsync(context, [request, request]).ConfigureAwait(false);
                    Assert.That(results[1].OutputArguments.Count, Is.EqualTo(1));
                    return results[1].StatusCode;
                }
                catch (ServiceResultException exception)
                {
                    return exception.StatusCode;
                }
            }
        }

        /// <summary>
        /// A reference target whose backend fails does not hide the others.
        /// </summary>
        [Test]
        public async Task TranslateSkipsTargetsThatFailAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.Overlays["Plant.Line.Secret"] = _ => throw new ServiceResultException(StatusCodes.BadNoCommunication);
            raw.Refer("Tools", ReferenceTypeIds.Organizes, raw.Id("Plant.Line.Secret"));
            raw.Refer("Tools", ReferenceTypeIds.Organizes, raw.Id("Plant.Line.Station"));
            try
            {
                BrowsePathResult result = await TranslateAsync(
                    raw.Id("Tools"), Element(ReferenceTypeIds.Organizes, "Station", raw.NamespaceIndex))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.Targets.Count, Is.EqualTo(1));
            }
            finally
            {
                raw.ClearOverlays();
                foreach (string target in new[] { "Plant.Line.Secret", "Plant.Line.Station" })
                {
                    await raw.RemoveReferenceAsync(
                        raw.Id("Tools"), ReferenceTypeIds.Organizes, false, raw.Id(target), default)
                        .ConfigureAwait(false);
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DeletedReferencesOfAProviderCanLoseBothDirectionsAsync(bool deleteBidirectional)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var forward = new ProviderReference(ReferenceTypeIds.HasEffect, false, speed);
            var inverse = new ProviderReference(ReferenceTypeIds.HasEffect, true, tools);
            var references = new ExternalReferences();
            references.Add(tools, ReferenceTypeIds.HasEffect, false, speed);
            references.Add(speed, ReferenceTypeIds.HasEffect, true, tools);
            await raw.AddReferencesAsync(references, default).ConfigureAwait(false);
            Assert.That(await ReferencesAsync(tools).ConfigureAwait(false), Does.Contain(forward));
            Assert.That(await ReferencesAsync(speed).ConfigureAwait(false), Does.Contain(inverse));

            ServiceResult deleted = await RawHost().DeleteReferenceAsync(
                new NodeHandle { NodeId = tools }, ReferenceTypeIds.HasEffect, false, speed, deleteBidirectional)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(deleted), Is.True);
            Assert.That(await ReferencesAsync(tools).ConfigureAwait(false), Does.Not.Contain(forward));
            bool removed = await raw.RemoveReferenceAsync(speed, ReferenceTypeIds.HasEffect, true, tools, default)
                .ConfigureAwait(false);
            Assert.That(removed, Is.EqualTo(!deleteBidirectional));

            async Task<List<ProviderReference>> ReferencesAsync(NodeId nodeId)
            {
                return [.. await raw.GetReferencesAsync(null, new NodeHandle { NodeId = nodeId }, default)
                    .ConfigureAwait(false)];
            }
        }

        /// <summary>
        /// A provider reports the values of its items at any time, so the access is checked for
        /// every value.
        /// </summary>
        [Test]
        public async Task ReportedValuesFollowTheCurrentAccessOfTheSubscriberAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            StatusCode created = await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            Assert.That(created, Is.EqualTo(StatusCodes.Good));
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(1.0));

            provider.Push(2.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(2.0));

            await DeniedAsync(
                metadata => metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions,
                StatusCodes.BadUserAccessDenied).ConfigureAwait(false);
            await DeniedAsync(
                metadata => metadata.AccessLevel = AccessLevels.CurrentWrite,
                StatusCodes.BadNotReadable).ConfigureAwait(false);
            await DeniedAsync(
                _ => throw new InvalidOperationException("The backend is gone."),
                StatusCodes.BadUnexpectedError).ConfigureAwait(false);

            provider.Push(4.0);
            Assert.That(Value((await client.PublishAsync(1).ConfigureAwait(false))[0]), Is.EqualTo(4.0));

            async Task DeniedAsync(Action<NodeMetadata> overlay, StatusCode expected)
            {
                provider.Overlay = overlay;
                try
                {
                    provider.Push(3.0);
                }
                finally
                {
                    provider.Overlay = null;
                }
                DataValue denied = (await client.PublishAsync(1).ConfigureAwait(false))[0];
                Assert.That(denied.StatusCode, Is.EqualTo(expected));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
        }

        /// <summary>
        /// An item on a node that is not readable is created and reports why (OPC 10000-4 5.13.2.1).
        /// </summary>
        [Test]
        public async Task ItemOnANodeThatIsNotReadableReportsTheStatusOnlyAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            provider.Overlay = metadata => metadata.AccessLevel = AccessLevels.CurrentWrite;
            try
            {
                StatusCode created = await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
                Assert.That(created, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                provider.Overlay = null;
            }
            List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
            Assert.That(values, Has.Count.EqualTo(1));
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(values[0].WrappedValue.IsNull, Is.True);
        }

        /// <summary>
        /// Values that wait for a check keep their order, also when the identity of the session
        /// has to be checked again before they are delivered.
        /// </summary>
        [Test]
        public async Task ValuesThatWaitForTheCheckKeepTheirOrderAsync()
        {
            PushingNodeProvider provider = m_server.PushingProvider;
            provider.FirstValue = 1.0;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            await client.MonitorAsync(provider.Sensor).ConfigureAwait(false);
            await client.PublishAsync(1).ConfigureAwait(false);

            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.MetadataGate = gate.Task;
            try
            {
                for (int ii = 2; ii <= 5; ii++)
                {
                    provider.Push(ii);
                }
                Session.Resolve(client.Session)!.MarkIdentityStale();
            }
            finally
            {
                provider.MetadataGate = null;
                gate.SetResult(true);
            }
            List<DataValue> values = await client.PublishAsync(4).ConfigureAwait(false);
            Assert.That(values.Select(Value), Is.EqualTo(s_waitingValues));
        }

        /// <summary>
        /// Everything that asks the server for its historians knows the one of a definition too:
        /// the capabilities, the conformance units and the continuation points.
        /// </summary>
        [Test]
        public async Task HistorianOfADefinitionIsAHistorianOfTheServerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IServerInternal server = m_server.CurrentInstance;
            Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Contain(m_server.Historian));

            IHistorianProvider historian = CreateEventHistorian();
            const string namespaceUri = "urn:opcfoundation.org:tests:providers:historian";
            HistoryServerCapabilitiesState capabilities = await server.Capabilities
                .GetDefaultHistoryCapabilitiesAsync(timeout.Token).ConfigureAwait(false);
            uint before = capabilities.MaxReturnEventValues!.Value;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .ConfigureFluent(nodes => nodes.AddFolder("Archive"))
                            .UseHistorian(historian),
                        namespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                Assert.That(before, Is.Not.EqualTo(kMaxReturnEventValues));
                Assert.That(capabilities.MaxReturnEventValues.Value, Is.EqualTo(kMaxReturnEventValues));
                Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Contain(historian));

                var contributor = new HistorianConformanceContributor(server);
                await contributor.RefreshAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(contributor.ServerProfiles.Count, Is.Not.Zero);

                AsyncCustomNodeManager manager = server.NodeManager.AsyncNodeManagers
                    .OfType<AsyncCustomNodeManager>()
                    .Single(candidate => ReferenceEquals(candidate.DefinedHistorian, historian));
                ArrayOf<ReferenceDescription> roots = await BrowseAsync(ObjectIds.ObjectsFolder, BrowseDirection.Forward)
                    .ConfigureAwait(false);
                var nodeId = ExpandedNodeId.ToNodeId(
                    roots.ToList().Single(root => root.BrowseName.Name == "Archive").NodeId, server.NamespaceUris);
                Assert.That(manager.NamespaceUris, Does.Contain(namespaceUri));
                await AssertCursorRoundTripsAsync(server, nodeId, historian).ConfigureAwait(false);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
            Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Not.Contain(historian));
            Assert.That(capabilities.MaxReturnEventValues.Value, Is.EqualTo(before));
        }

        /// <summary>
        /// A continuation point of the historian is stored and restored.
        /// </summary>
        private static async Task AssertCursorRoundTripsAsync(
            IServerInternal server,
            NodeId nodeId,
            IHistorianProvider historian)
        {
            DateTimeUtc start = DateTime.UtcNow.AddHours(-1);
            using var cursor = new HistorianContinuationState
            {
                Id = Guid.NewGuid(),
                Provider = historian,
                Kind = HistorianReadKind.Raw,
                NodeId = nodeId,
                ResumeToken = new HistorianResumeToken(ByteString.From([1, 2, 3])),
                TimestampsToReturn = TimestampsToReturn.Both,
                RawRequest = new HistorianRawReadRequest
                {
                    NodeId = nodeId,
                    StartTime = start,
                    EndTime = DateTime.UtcNow
                }
            };
            var codec = new HistorianContinuationPointCodec(server);
            HistoryContinuationPointEnvelope? envelope = await codec
                .EncodeAsync(new NodeId(Guid.NewGuid()), cursor, CancellationToken.None).ConfigureAwait(false);
            Assert.That(envelope, Is.Not.Null);
            using IHistoryContinuationPoint? decoded = await codec
                .DecodeAsync(envelope!, CancellationToken.None).ConfigureAwait(false);
            Assert.That(decoded, Is.TypeOf<HistorianContinuationState>());
            Assert.That(((HistorianContinuationState)decoded!).Provider, Is.SameAs(historian));
        }

        private static double Value(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out double number), Is.True, value.StatusCode.ToString());
            return number;
        }

        private IAsyncNodeManager RawHost()
        {
            return m_server.CurrentInstance.NodeManager.AsyncNodeManagers
                .First(manager => manager.NamespaceUris.Contains(ProviderTierTestServer.RawNamespaceUri));
        }

        private OperationContext CreateContext(RequestType requestType)
        {
            ISession session = m_server.CurrentInstance.SessionManager
                .GetSession(m_requestHeader.AuthenticationToken)!;
            return new OperationContext(
                m_requestHeader, m_secureChannelContext, requestType, RequestLifetime.None, session);
        }

        private async Task<StatusCode> WriteDataValueAsync(NodeId nodeId, DataValue value)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<StatusCode> ReadStatusAsync(NodeId nodeId)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            ReadResponse response = await m_server.ReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                0,
                TimestampsToReturn.Both,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0].StatusCode;
        }

        /// <summary>
        /// A session with a subscription that publishes fast.
        /// </summary>
        private sealed class PublishingClient : IAsyncDisposable
        {
            private PublishingClient(
                ProviderTierTestServer server, RequestHeader header, SecureChannelContext channel, uint subscriptionId)
            {
                m_server = server;
                m_header = header;
                m_channel = channel;
                m_subscriptionId = subscriptionId;
            }

            public ISession Session => m_server.CurrentInstance.SessionManager
                .GetSession(m_header.AuthenticationToken)!;

            public static async Task<PublishingClient> StartAsync(ProviderTierTests test)
            {
                (RequestHeader header, SecureChannelContext channel) = await test.m_server
                    .CreateAndActivateSessionAsync(nameof(PublishingClient) + Guid.NewGuid().ToString("N"))
                    .ConfigureAwait(false);
                header.Timestamp = DateTimeUtc.Now;
                CreateSubscriptionResponse response = await test.m_server.CreateSubscriptionAsync(
                    channel, header, 50, 1000, 10, 0, true, 0, RequestLifetime.None).ConfigureAwait(false);
                return new PublishingClient(test.m_server, header, channel, response.SubscriptionId);
            }

            public async Task<StatusCode> MonitorAsync(NodeId nodeId)
            {
                MonitoredItemCreateRequest request = Monitor(nodeId);
                request.RequestedParameters.QueueSize = 10;
                request.RequestedParameters.DiscardOldest = true;
                m_header.Timestamp = DateTimeUtc.Now;
                CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                    m_channel, m_header, m_subscriptionId, TimestampsToReturn.Both, [request], RequestLifetime.None)
                    .ConfigureAwait(false);
                return items.Results[0].StatusCode;
            }

            /// <summary>Publishes until the client received at least <paramref name="count"/> values.</summary>
            public async Task<List<DataValue>> PublishAsync(int count)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var values = new List<DataValue>();
                while (values.Count < count)
                {
                    m_header.Timestamp = DateTimeUtc.Now;
                    PublishResponse response = await m_server.PublishAsync(
                        m_channel, m_header, m_acknowledgements, new RequestLifetime(timeout.Token)).ConfigureAwait(false);
                    m_acknowledgements =
                    [
                        new SubscriptionAcknowledgement
                        {
                            SubscriptionId = m_subscriptionId,
                            SequenceNumber = response.NotificationMessage.SequenceNumber
                        }
                    ];
                    foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
                    {
                        if (data.TryGetValue(out DataChangeNotification? change))
                        {
                            foreach (MonitoredItemNotification item in change.MonitoredItems)
                            {
                                values.Add(item.Value);
                            }
                        }
                    }
                }
                return values;
            }

            public async ValueTask DisposeAsync()
            {
                m_header.Timestamp = DateTimeUtc.Now;
                await m_server.CloseSessionAsync(m_channel, m_header, true, RequestLifetime.None).ConfigureAwait(false);
            }

            private readonly ProviderTierTestServer m_server;
            private readonly RequestHeader m_header;
            private readonly SecureChannelContext m_channel;
            private readonly uint m_subscriptionId;
            private ArrayOf<SubscriptionAcknowledgement> m_acknowledgements = [];
        }

        /// <summary>
        /// A historian with a portable cursor that also returns a few events.
        /// </summary>
        private static IHistorianProvider CreateEventHistorian()
        {
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianEventProvider>();
            historian.As<IHistorianProviderIdentity>().SetupGet(h => h.ProviderId).Returns("provider-tier-historian");
            historian.Setup(h => h.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(new HistorianNodeCapabilities
                {
                    ReadEventHistory = true,
                    MaxReturnEventValues = kMaxReturnEventValues,
                    PortableResumeTokens = true
                }));
            return historian.Object;
        }

        private const uint kMaxReturnEventValues = 3;
        private static readonly double[] s_waitingValues = [2.0, 3.0, 4.0, 5.0];
    }
}
