// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Server test suite 3335 (Compliance Testing / Service Sets) test cases that the
    /// CTT has no script for, run against the reference server with direct service calls.
    /// Each test names the website test cases it covers in a <c>Compliance</c> property.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public partial class CoreServicesComplianceTests
    {
        internal const string Ns = Quickstarts.ReferenceServer.Namespaces.ReferenceServer;
        internal const int MinBrowseContinuationPoints = 50;
        internal const int MaxSubscriptions = 50;
        internal const string AdminUser = "sysadmin";
        internal const string AdminPassword = "demo";
        internal const string User1 = "user1";
        internal const string User1Password = "password";
        internal const string ClientApplicationUri = "urn:localhost:opcfoundation.org:CoreServicesCompliance";

        private ServerFixture<ReferenceServer> m_fixture = null!;
        private ReferenceServer m_server = null!;
        private ushort m_ns;
        private ComplianceSession m_session = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_fixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AllNodeManagers = true,
                OperationLimits = true,
                DurableSubscriptionsEnabled = false,
                AutoAccept = true
            };
            await m_fixture.LoadConfigurationAsync().ConfigureAwait(false);

            // View Minimum Continuation Point 50 needs fifty browse continuation points.
            m_fixture.Config.ServerConfiguration!.MaxBrowseContinuationPoints = MinBrowseContinuationPoints;

            // small enough for a test to reach the limit the server announces per session.
            m_fixture.Config.ServerConfiguration.MaxSubscriptionCount = MaxSubscriptions;
            m_fixture.Config.ServerConfiguration!.UserTokenPolicies =
            [
                new UserTokenPolicy(UserTokenType.Anonymous),
                new UserTokenPolicy(UserTokenType.UserName)
            ];
            m_server = await m_fixture.StartAsync().ConfigureAwait(false);
            m_ns = (ushort)m_server.CurrentInstance.NamespaceUris.GetIndex(Ns);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            await m_fixture.StopAsync().ConfigureAwait(false);
        }

        [SetUp]
        public async Task SetUpAsync()
        {
            m_session = await OpenAsync(TestContext.CurrentContext.Test.Name).ConfigureAwait(false);
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_session.CloseAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// A NodeId of the reference server namespace.
        /// </summary>
        internal NodeId N(string identifier)
        {
            return new NodeId(identifier, m_ns);
        }

        /// <summary>
        /// Create and activate a session.
        /// </summary>
        internal async Task<ComplianceSession> OpenAsync(
            string name,
            UserIdentityToken? identity = null,
            ArrayOf<string> localeIds = default,
            MessageSecurityMode securityMode = MessageSecurityMode.None)
        {
            (RequestHeader header, SecureChannelContext channel) = await m_server.CreateAndActivateSessionAsync(
                name,
                // a user name token on a secure channel must be encrypted with the server nonce,
                // which the fixture helper does not do: such sessions are created on an
                // unsecured channel and get the secure channel presented below.
                useSecurity: securityMode != MessageSecurityMode.None && identity == null,
                identityToken: identity,
                clientApplicationUri: ClientApplicationUri,
                localeIds: localeIds).ConfigureAwait(false);
            if (securityMode == MessageSecurityMode.SignAndEncrypt)
            {
                // the session helper signs only; the channel context is what the access
                // restriction check reads, so present the same channel as encrypted.
                EndpointDescription endpoint = CoreUtils.Clone(channel.EndpointDescription)!;
                endpoint.SecurityMode = MessageSecurityMode.SignAndEncrypt;
                channel = new SecureChannelContext(
                    channel.SecureChannelId,
                    endpoint,
                    channel.MessageEncoding,
                    channel.ClientChannelCertificate.ToArrayOrNull(),
                    channel.ServerChannelCertificate.ToArrayOrNull(),
                    channel.ChannelThumbprint.ToArrayOrNull());
            }
            return new ComplianceSession(m_server, channel, header);
        }

        /// <summary>
        /// A user name identity token for the first user name policy of the server.
        /// </summary>
        internal UserNameIdentityToken UserToken(string user, string password)
        {
            EndpointDescription endpoint = m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri is Profiles.UaTcpTransport or Profiles.HttpsBinaryTransport)
                ?? throw new AssertionException("The fixture requires a TCP or HTTPS endpoint.");
            UserTokenPolicy policy = endpoint.UserIdentityTokens.Find(p => p.TokenType == UserTokenType.UserName)
                ?? throw new AssertionException("The endpoint must advertise a UserName token policy.");
            return new UserNameIdentityToken
            {
                UserName = user,
                Password = System.Text.Encoding.UTF8.GetBytes(password).ToByteString(),
                PolicyId = policy.PolicyId
            };
        }

        /// <summary>
        /// Raise a SystemEvent from the Server object with a message that identifies it.
        /// </summary>
        internal void RaiseSystemEvent(string message)
        {
            ISystemContext context = m_server.CurrentInstance.DefaultSystemContext;
            var e = new SystemEventState(null);
            e.Initialize(context, null, EventSeverity.Medium, new LocalizedText(message));
            e.SetChildValue(context, BrowseNames.SourceNode, ObjectIds.Server, false);
            e.SetChildValue(context, BrowseNames.SourceName, "Server", false);
            m_server.CurrentInstance.ReportEvent(e);
        }

        /// <summary>
        /// An event filter for the given fields that selects only events whose Message is
        /// <paramref name="message"/> (the reference server raises simulated events too).
        /// </summary>
        internal static EventFilter EventFilterFor(string message, NodeId? ofType = null)
        {
            var filter = new EventFilter
            {
                SelectClauses =
                [
                    Field(ObjectTypeIds.BaseEventType, BrowseNames.EventId),
                    Field(ObjectTypeIds.BaseEventType, BrowseNames.EventType),
                    Field(ObjectTypeIds.BaseEventType, BrowseNames.Message)
                ]
            };
            var where = new ContentFilter();
            ContentFilterElement equals = where.Push(
                FilterOperator.Equals,
                Op(Field(ObjectTypeIds.BaseEventType, BrowseNames.Message)),
                new Variant(new LocalizedText(message)));
            if (ofType != null)
            {
                ContentFilterElement type = where.Push(FilterOperator.OfType, new Variant(ofType.Value));
                where.Push(FilterOperator.And, El(equals), El(type));
            }
            filter.WhereClause = where;
            return filter;
        }

        /// <summary>
        /// A select clause or operand for an event field.
        /// </summary>
        internal static SimpleAttributeOperand Field(NodeId typeId, string browseName)
        {
            return new SimpleAttributeOperand(typeId, new QualifiedName(browseName));
        }

        internal static ContentFilter OfType(NodeId typeId)
        {
            var where = new ContentFilter();
            where.Push(FilterOperator.OfType, new Variant(typeId));
            return where;
        }

        internal static Variant Op(FilterOperand operand)
        {
            return Variant.FromStructure(operand);
        }

        internal static Variant El(ContentFilterElement element)
        {
            return Variant.FromStructure(element);
        }

        /// <summary>
        /// A monitored item request for the Value of a node.
        /// </summary>
        internal static MonitoredItemCreateRequest ValueItem(
            NodeId nodeId,
            uint clientHandle,
            double samplingInterval = 0,
            uint queueSize = 1,
            bool discardOldest = true,
            MonitoringMode mode = MonitoringMode.Reporting,
            ExtensionObject filter = default,
            uint attributeId = Attributes.Value,
            string? indexRange = null,
            QualifiedName dataEncoding = default)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = attributeId,
                    IndexRange = indexRange,
                    DataEncoding = dataEncoding
                },
                MonitoringMode = mode,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = clientHandle,
                    SamplingInterval = samplingInterval,
                    QueueSize = queueSize,
                    DiscardOldest = discardOldest,
                    Filter = filter
                }
            };
        }

        /// <summary>
        /// A monitored item request for the events of the Server object.
        /// </summary>
        internal static MonitoredItemCreateRequest EventItem(
            uint clientHandle,
            EventFilter? filter,
            uint queueSize = 0,
            MonitoringMode mode = MonitoringMode.Reporting,
            bool discardOldest = true)
        {
            return new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier
                },
                MonitoringMode = mode,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = clientHandle,
                    SamplingInterval = 0,
                    QueueSize = queueSize,
                    DiscardOldest = discardOldest,
                    Filter = filter == null ? default : new ExtensionObject(filter)
                }
            };
        }
    }

    /// <summary>
    /// A session on the reference server and thin wrappers of its services.
    /// </summary>
    internal sealed class ComplianceSession
    {
        public ComplianceSession(ReferenceServer server, SecureChannelContext channel, RequestHeader header)
        {
            Server = server;
            Channel = channel;
            Header = header;
        }

        public ReferenceServer Server { get; }
        public SecureChannelContext Channel { get; set; }
        public RequestHeader Header { get; }
        public bool Closed { get; private set; }

        public RequestHeader H(uint requestHandle = 0)
        {
            var header = (RequestHeader)Header.Clone();
            header.Timestamp = DateTimeUtc.Now;
            header.TimeoutHint = 30000;
            header.RequestHandle = requestHandle;
            return header;
        }

        public async Task CloseAsync(bool deleteSubscriptions = true)
        {
            if (Closed)
            {
                return;
            }
            Closed = true;
            try
            {
                await Server.CloseSessionAsync(Channel, H(), deleteSubscriptions, RequestLifetime.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // already closed or timed out by the test.
            }
        }

        public void MarkClosed()
        {
            Closed = true;
        }

        public async Task<ArrayOf<DataValue>> ReadAsync(params ReadValueId[] nodes)
        {
            ReadResponse response = await Server.ReadAsync(
                Channel, H(), 0, TimestampsToReturn.Both, nodes.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
            return response.Results;
        }

        public async Task<DataValue> ReadValueAsync(NodeId nodeId, uint attributeId = Attributes.Value)
        {
            ArrayOf<DataValue> results = await ReadAsync(new ReadValueId { NodeId = nodeId, AttributeId = attributeId })
                .ConfigureAwait(false);
            return results[0];
        }

        public async Task<ArrayOf<StatusCode>> WriteAsync(params WriteValue[] values)
        {
            WriteResponse response = await Server.WriteAsync(
                Channel, H(), values.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
            return response.Results;
        }

        public async Task<StatusCode> WriteValueAsync(NodeId nodeId, DataValue value, string? indexRange = null)
        {
            ArrayOf<StatusCode> results = await WriteAsync(new WriteValue
            {
                NodeId = nodeId,
                AttributeId = Attributes.Value,
                IndexRange = indexRange,
                Value = value
            }).ConfigureAwait(false);
            return results[0];
        }

        public async Task<BrowseResponse> BrowseAsync(
            uint maxReferences,
            ViewDescription? view,
            params BrowseDescription[] nodes)
        {
            return await Server.BrowseAsync(Channel, H(), view, maxReferences, nodes.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public static BrowseDescription Forward(NodeId nodeId)
        {
            return new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = BrowseDirection.Both,
                ReferenceTypeId = ReferenceTypeIds.References,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
        }

        public async Task<BrowseNextResponse> BrowseNextAsync(bool release, params ByteString[] continuationPoints)
        {
            return await Server.BrowseNextAsync(Channel, H(), release, continuationPoints.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public async Task<CallResponse> CallAsync(params CallMethodRequest[] requests)
        {
            return await Server.CallAsync(Channel, H(), requests.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
        }

        public async Task<uint> CreateSubscriptionAsync(
            double publishingInterval = 100,
            uint lifetimeCount = 300,
            uint maxKeepAliveCount = 10,
            uint maxNotificationsPerPublish = 0,
            bool publishingEnabled = true)
        {
            CreateSubscriptionResponse response = await Server.CreateSubscriptionAsync(
                Channel, H(), publishingInterval, lifetimeCount, maxKeepAliveCount,
                maxNotificationsPerPublish, publishingEnabled, 0, RequestLifetime.None).ConfigureAwait(false);
            ServerFixtureUtils.ValidateResponse(response.ResponseHeader);
            return response.SubscriptionId;
        }

        public async Task<CreateSubscriptionResponse> CreateSubscriptionResponseAsync(
            double publishingInterval = 100,
            uint lifetimeCount = 300,
            uint maxKeepAliveCount = 10,
            uint maxNotificationsPerPublish = 0,
            bool publishingEnabled = true)
        {
            return await Server.CreateSubscriptionAsync(
                Channel, H(), publishingInterval, lifetimeCount, maxKeepAliveCount,
                maxNotificationsPerPublish, publishingEnabled, 0, RequestLifetime.None).ConfigureAwait(false);
        }

        public async Task<ModifySubscriptionResponse> ModifySubscriptionAsync(
            uint subscriptionId,
            double publishingInterval = 100,
            uint lifetimeCount = 300,
            uint maxKeepAliveCount = 10,
            uint maxNotificationsPerPublish = 0)
        {
            return await Server.ModifySubscriptionAsync(
                Channel, H(), subscriptionId, publishingInterval, lifetimeCount, maxKeepAliveCount,
                maxNotificationsPerPublish, 0, RequestLifetime.None).ConfigureAwait(false);
        }

        public async Task<SetPublishingModeResponse> SetPublishingModeAsync(bool enabled, params uint[] subscriptionIds)
        {
            return await Server.SetPublishingModeAsync(Channel, H(), enabled, subscriptionIds.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public async Task<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(params uint[] subscriptionIds)
        {
            return await Server.DeleteSubscriptionsAsync(Channel, H(), subscriptionIds.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public async Task<CreateMonitoredItemsResponse> CreateItemsAsync(
            uint subscriptionId,
            params MonitoredItemCreateRequest[] items)
        {
            return await Server.CreateMonitoredItemsAsync(
                Channel, H(), subscriptionId, TimestampsToReturn.Both, items.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public async Task<ModifyMonitoredItemsResponse> ModifyItemsAsync(
            uint subscriptionId,
            params MonitoredItemModifyRequest[] items)
        {
            return await Server.ModifyMonitoredItemsAsync(
                Channel, H(), subscriptionId, TimestampsToReturn.Both, items.ToArrayOf(), RequestLifetime.None)
                .ConfigureAwait(false);
        }

        public async Task<SetMonitoringModeResponse> SetMonitoringModeAsync(
            uint subscriptionId,
            MonitoringMode mode,
            params uint[] itemIds)
        {
            return await Server.SetMonitoringModeAsync(
                Channel, H(), subscriptionId, mode, itemIds.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
        }

        public async Task<DeleteMonitoredItemsResponse> DeleteItemsAsync(uint subscriptionId, params uint[] itemIds)
        {
            return await Server.DeleteMonitoredItemsAsync(
                Channel, H(), subscriptionId, itemIds.ToArrayOf(), RequestLifetime.None).ConfigureAwait(false);
        }

        public async Task<PublishResponse> PublishAsync(
            ArrayOf<SubscriptionAcknowledgement> acknowledgements = default,
            uint requestHandle = 0)
        {
            return await Server.PublishAsync(
                Channel, H(requestHandle), acknowledgements.IsNull ? [] : acknowledgements, RequestLifetime.None)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Publish without acknowledging until a response carries notifications; fails when
        /// none arrives within <paramref name="timeoutMs"/>.
        /// </summary>
        public async Task<PublishResponse> PublishUnacknowledgedNotificationAsync(int timeoutMs = 10000)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                PublishResponse response = await PublishAsync().ConfigureAwait(false);
                if (response.NotificationMessage.NotificationData.Count > 0)
                {
                    return response;
                }
            }
            Assert.Fail($"No notification within {timeoutMs} ms.");
            return null!;
        }

        /// <summary>
        /// Publish and acknowledge until <paramref name="done"/> returns true for the
        /// notifications collected so far, or the timeout expires.
        /// </summary>
        public async Task<PublishResult> PublishUntilAsync(
            Func<PublishResult, bool> done,
            int timeoutMs = 10000,
            uint? subscriptionId = null)
        {
            var result = new PublishResult();
            var watch = Stopwatch.StartNew();

            // acknowledgements of the last call travel with the next observed Publish request,
            // so that no response is ever requested only to be discarded.
            ArrayOf<SubscriptionAcknowledgement> acks = m_pendingAcknowledgements;
            m_pendingAcknowledgements = [];
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                PublishResponse response = await PublishAsync(acks).ConfigureAwait(false);
                result.Add(response);
                acks = [];
                if (response.NotificationMessage.NotificationData.Count > 0)
                {
                    acks =
                    [
                        new SubscriptionAcknowledgement
                        {
                            SubscriptionId = response.SubscriptionId,
                            SequenceNumber = response.NotificationMessage.SequenceNumber
                        }
                    ];
                }
                if (done(result))
                {
                    break;
                }
            }
            m_pendingAcknowledgements = acks;
            return result;
        }

        private ArrayOf<SubscriptionAcknowledgement> m_pendingAcknowledgements = [];
    }

    /// <summary>
    /// The notifications of a series of Publish responses.
    /// </summary>
    internal sealed class PublishResult
    {
        public List<PublishResponse> Responses { get; } = [];
        public List<(uint SubscriptionId, MonitoredItemNotification Item)> DataChanges { get; } = [];
        public List<(uint SubscriptionId, EventFieldList Event)> Events { get; } = [];
        public int KeepAlives { get; private set; }

        public void Add(PublishResponse response)
        {
            Responses.Add(response);
            NotificationMessage message = response.NotificationMessage;
            if (message.NotificationData.Count == 0)
            {
                KeepAlives++;
                return;
            }
            foreach (ExtensionObject data in message.NotificationData)
            {
                if (data.TryGetValue(out DataChangeNotification? dataChange))
                {
                    foreach (MonitoredItemNotification item in dataChange!.MonitoredItems)
                    {
                        DataChanges.Add((response.SubscriptionId, item));
                    }
                }
                else if (data.TryGetValue(out EventNotificationList? events))
                {
                    foreach (EventFieldList e in events!.Events)
                    {
                        Events.Add((response.SubscriptionId, e));
                    }
                }
            }
        }

        public IEnumerable<MonitoredItemNotification> ForHandle(uint clientHandle)
        {
            return DataChanges.Where(d => d.Item.ClientHandle == clientHandle).Select(d => d.Item);
        }

        public IEnumerable<EventFieldList> EventsForHandle(uint clientHandle)
        {
            return Events.Where(e => e.Event.ClientHandle == clientHandle).Select(e => e.Event);
        }
    }

    internal static class ComplianceExtensions
    {
        public static ArrayOf<T> ToArrayOf<T>(this T[] values)
        {
            return new ArrayOf<T>(values.AsMemory());
        }

        public static Task DelayAsync(int milliseconds)
        {
            return Task.Delay(milliseconds, CancellationToken.None);
        }
    }
}
