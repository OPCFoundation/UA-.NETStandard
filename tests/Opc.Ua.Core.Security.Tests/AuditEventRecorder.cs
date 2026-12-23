// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// One received audit event: the common AuditEventType fields plus the
    /// type specific fields the recorder was asked to select.
    /// </summary>
    internal sealed class AuditEventRecord
    {
        public NodeId EventType { get; init; }

        public string? SourceName { get; init; }

        public bool? Status { get; init; }

        public string? ClientAuditEntryId { get; init; }

        public string? ClientUserId { get; init; }

        public NodeId SessionId { get; init; }

        public string? SecureChannelId { get; init; }

        public Variant StatusCodeId { get; init; }

        public IReadOnlyDictionary<string, Variant> Fields { get; init; } =
            new Dictionary<string, Variant>();

        public Variant Field(string name)
        {
            return Fields.TryGetValue(name, out Variant v) ? v : Variant.Null;
        }

        public override string ToString()
        {
            return $"{EventType} {SourceName} Status={Status} Entry={ClientAuditEntryId} " +
                $"User={ClientUserId} Session={SessionId}";
        }
    }

    /// <summary>
    /// Records audit events from the Server object. The subscription is created
    /// on a SecurityAdmin session over an encrypted channel (the ns0 NodeSet
    /// grants ReceiveEvents on AuditEventType only to SecurityAdmin, Part 3
    /// §8.55) with a where clause OfType(AuditEventType), so the alarm events
    /// of the CTT mode alarm simulation do not compete for the queue.
    /// </summary>
    internal sealed class AuditEventRecorder : IAsyncDisposable
    {
        private static readonly (NodeId Type, string Name)[] s_commonFields =
        [
            (ObjectTypeIds.BaseEventType, BrowseNames.EventType),
            (ObjectTypeIds.BaseEventType, BrowseNames.SourceName),
            (ObjectTypeIds.AuditEventType, BrowseNames.Status),
            (ObjectTypeIds.AuditEventType, BrowseNames.ClientAuditEntryId),
            (ObjectTypeIds.AuditEventType, BrowseNames.ClientUserId),
            (ObjectTypeIds.AuditSessionEventType, BrowseNames.SessionId),
            (ObjectTypeIds.AuditChannelEventType, BrowseNames.SecureChannelId),
            (ObjectTypeIds.AuditSecurityEventType, BrowseNames.StatusCodeId)
        ];

        private readonly ISession m_session;
        private readonly bool m_ownsSession;
        private readonly uint m_subscriptionId;
        private readonly (NodeId Type, string Name)[] m_extraFields;
        private readonly List<AuditEventRecord> m_received = [];
        private readonly List<SubscriptionAcknowledgement> m_acks = [];

        private AuditEventRecorder(
            ISession session,
            bool ownsSession,
            uint subscriptionId,
            (NodeId Type, string Name)[] extraFields)
        {
            m_session = session;
            m_ownsSession = ownsSession;
            m_subscriptionId = subscriptionId;
            m_extraFields = extraFields;
        }

        /// <summary>
        /// All events received so far.
        /// </summary>
        public IReadOnlyList<AuditEventRecord> Received => m_received;

        /// <summary>
        /// Creates the subscription on <paramref name="session"/> and waits until
        /// the monitored item is reporting.
        /// </summary>
        public static Task<AuditEventRecorder> StartAsync(
            ISession session,
            bool ownsSession,
            params (NodeId Type, string Name)[] extraFields)
        {
            var where = new ContentFilter();
            where.Push(FilterOperator.OfType, new Variant(ObjectTypeIds.AuditEventType));
            return StartAsync(session, ownsSession, where, extraFields);
        }

        /// <summary>
        /// Creates the subscription on <paramref name="session"/> with an event item that
        /// uses the where clause <paramref name="where"/>.
        /// </summary>
        public static async Task<AuditEventRecorder> StartAsync(
            ISession session,
            bool ownsSession,
            ContentFilter where,
            params (NodeId Type, string Name)[] extraFields)
        {
            if (session == null)
            {
                Assert.Ignore("No SecurityAdmin session available for audit events.");
            }

            CreateSubscriptionResponse sub = await session!.CreateSubscriptionAsync(
                null, 100, 600, 30, 0, true, 0, CancellationToken.None).ConfigureAwait(false);

            var filter = new EventFilter();
            foreach ((NodeId type, string name) in s_commonFields.Concat(extraFields))
            {
                filter.SelectClauses = filter.SelectClauses.AddItem(new SimpleAttributeOperand
                {
                    TypeDefinitionId = type,
                    BrowsePath = [new QualifiedName(name)],
                    AttributeId = Attributes.Value
                });
            }
            filter.WhereClause = where;

            var item = new MonitoredItemCreateRequest
            {
                ItemToMonitor = new ReadValueId
                {
                    NodeId = ObjectIds.Server,
                    AttributeId = Attributes.EventNotifier
                },
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = 1,
                    SamplingInterval = 0,
                    Filter = new ExtensionObject(filter),
                    QueueSize = 1000,
                    DiscardOldest = true
                }
            };
            CreateMonitoredItemsResponse mi = await session.CreateMonitoredItemsAsync(
                null,
                sub.SubscriptionId,
                TimestampsToReturn.Neither,
                new[] { item }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(mi.Results.Count, Is.EqualTo(1));
            Assert.That(
                StatusCode.IsGood(mi.Results[0].StatusCode),
                Is.True,
                $"Audit event item: {mi.Results[0].StatusCode}");

            return new AuditEventRecorder(session, ownsSession, sub.SubscriptionId, extraFields);
        }

        /// <summary>
        /// Publishes until <paramref name="count"/> events matching
        /// <paramref name="match"/> have arrived or <paramref name="timeout"/>
        /// (default 10 s) expires, and returns the matching events.
        /// </summary>
        public async Task<List<AuditEventRecord>> WaitForAsync(
            Func<AuditEventRecord, bool> match,
            int count = 1,
            TimeSpan? timeout = null)
        {
            DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            List<AuditEventRecord> matches = m_received.Where(match).ToList();
            while (matches.Count < count && DateTime.UtcNow < deadline)
            {
                await PublishOnceAsync().ConfigureAwait(false);
                matches = m_received.Where(match).ToList();
            }
            return matches;
        }

        /// <summary>
        /// Publishes for <paramref name="duration"/> and returns every event that
        /// matches <paramref name="match"/>. Used to assert that no event arrives.
        /// </summary>
        public async Task<List<AuditEventRecord>> CollectAsync(
            Func<AuditEventRecord, bool> match,
            TimeSpan duration)
        {
            DateTime deadline = DateTime.UtcNow + duration;
            while (DateTime.UtcNow < deadline)
            {
                await PublishOnceAsync().ConfigureAwait(false);
            }
            return m_received.Where(match).ToList();
        }

        private async Task PublishOnceAsync()
        {
            PublishResponse response;
            try
            {
                SubscriptionAcknowledgement[] acks = [.. m_acks];
                m_acks.Clear();
                response = await m_session.PublishAsync(
                    null, acks.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (
                ex.StatusCode == StatusCodes.BadTimeout ||
                ex.StatusCode == StatusCodes.BadRequestTimeout)
            {
                // Only polling timeouts are retried: any other Publish failure means
                // the monitoring subscription is broken and must fail the test.
                await Task.Delay(50).ConfigureAwait(false);
                return;
            }

            if (response.SubscriptionId != m_subscriptionId)
            {
                return;
            }

            NotificationMessage message = response.NotificationMessage;
            if (message.NotificationData.Count > 0)
            {
                m_acks.Add(new SubscriptionAcknowledgement
                {
                    SubscriptionId = response.SubscriptionId,
                    SequenceNumber = message.SequenceNumber
                });
            }

            foreach (ExtensionObject data in message.NotificationData)
            {
                if (!data.TryGetValue(out EventNotificationList? events))
                {
                    continue;
                }
                foreach (EventFieldList ef in events.Events)
                {
                    m_received.Add(ToRecord(ef.EventFields));
                }
            }
        }

        private AuditEventRecord ToRecord(ArrayOf<Variant> f)
        {
            var extra = new Dictionary<string, Variant>(StringComparer.Ordinal);
            for (int i = 0; i < m_extraFields.Length; i++)
            {
                int index = s_commonFields.Length + i;
                extra[m_extraFields[i].Name] = index < f.Count ? f[index] : Variant.Null;
            }

            return new AuditEventRecord
            {
                EventType = GetNodeId(f, 0),
                SourceName = GetString(f, 1),
                Status = f.Count > 2 && f[2].TryGetValue(out bool status) ? status : null,
                ClientAuditEntryId = GetString(f, 3),
                ClientUserId = GetString(f, 4),
                SessionId = GetNodeId(f, 5),
                SecureChannelId = GetString(f, 6),
                StatusCodeId = f.Count > 7 ? f[7] : Variant.Null,
                Fields = extra
            };
        }

        private static NodeId GetNodeId(ArrayOf<Variant> f, int i)
        {
            return i < f.Count && f[i].TryGetValue(out NodeId value) ? value : NodeId.Null;
        }

        private static string? GetString(ArrayOf<Variant> f, int i)
        {
            return i < f.Count && f[i].TryGetValue(out string? value) ? value : null;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await m_session.DeleteSubscriptionsAsync(
                    null,
                    new[] { m_subscriptionId }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
            if (m_ownsSession)
            {
                try
                {
                    await m_session.CloseAsync(2000, true, CancellationToken.None).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // best effort
                }
                m_session.Dispose();
            }
        }
    }
}
