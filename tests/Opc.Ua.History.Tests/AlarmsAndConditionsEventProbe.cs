// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.History.Tests
{
    /// <summary>
    /// One Subscription with several event MonitoredItems on the Server object,
    /// each with its own EventFilter. Unlike <see cref="AlarmEventCollector"/>
    /// it keeps the create results (StatusCode, FilterResult) and the events per
    /// MonitoredItem, for the event filter and select clause test cases.
    /// Publish is driven by the test (<see cref="WaitForAsync"/>).
    /// </summary>
    internal sealed class AlarmsAndConditionsEventProbe : IAsyncDisposable
    {
        private readonly ISession m_session;
        private readonly Dictionary<uint, List<ArrayOf<Variant>>> m_events = [];
        private readonly List<SubscriptionAcknowledgement> m_acks = [];

        private AlarmsAndConditionsEventProbe(ISession session, uint subscriptionId)
        {
            m_session = session;
            SubscriptionId = subscriptionId;
        }

        public uint SubscriptionId { get; }

        /// <summary>
        /// The MonitoredItem create result per filter, in the order of the filters.
        /// </summary>
        public IReadOnlyList<MonitoredItemCreateResult> Results { get; private set; } = [];

        public static async Task<AlarmsAndConditionsEventProbe> CreateAsync(
            ISession session,
            params EventFilter[] filters)
        {
            CreateSubscriptionResponse sub = await session.CreateSubscriptionAsync(
                null, 100, 1200, 30, 0, true, 0, CancellationToken.None).ConfigureAwait(false);
            var probe = new AlarmsAndConditionsEventProbe(session, sub.SubscriptionId);
            try
            {
                var items = new MonitoredItemCreateRequest[filters.Length];
                for (int i = 0; i < filters.Length; i++)
                {
                    items[i] = new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = ObjectIds.Server,
                            AttributeId = Attributes.EventNotifier
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = (uint)i,
                            SamplingInterval = 0,
                            Filter = new ExtensionObject(filters[i]),
                            QueueSize = 1000,
                            DiscardOldest = true
                        }
                    };
                    probe.m_events[(uint)i] = [];
                }
                CreateMonitoredItemsResponse response = await session.CreateMonitoredItemsAsync(
                    null,
                    sub.SubscriptionId,
                    TimestampsToReturn.Both,
                    items.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                probe.Results = [.. response.Results.ToArray()!];
                return probe;
            }
            catch
            {
                await probe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// The events received so far by the MonitoredItem of filter <paramref name="index"/>.
        /// </summary>
        public IReadOnlyList<ArrayOf<Variant>> Events(int index)
        {
            return m_events[(uint)index];
        }

        /// <summary>
        /// Calls ConditionRefresh for the Subscription.
        /// </summary>
        public async Task<StatusCode> ConditionRefreshAsync()
        {
            CallResponse response = await m_session.CallAsync(
                null,
                new[]
                {
                    new CallMethodRequest
                    {
                        ObjectId = ObjectTypeIds.ConditionType,
                        MethodId = MethodIds.ConditionType_ConditionRefresh,
                        InputArguments = new[] { new Variant(SubscriptionId) }.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0].StatusCode;
        }

        /// <summary>
        /// Publishes until <paramref name="done"/> returns true or the timeout expires.
        /// Returns whether <paramref name="done"/> was satisfied.
        /// </summary>
        public async Task<bool> WaitForAsync(Func<AlarmsAndConditionsEventProbe, bool> done, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (!done(this))
            {
                if (DateTime.UtcNow > deadline)
                {
                    return false;
                }
                await PublishOnceAsync().ConfigureAwait(false);
            }
            return true;
        }

        /// <summary>
        /// Publishes for <paramref name="duration"/>.
        /// </summary>
        public Task CollectAsync(TimeSpan duration)
        {
            return WaitForAsync(_ => false, duration);
        }

        private async Task PublishOnceAsync()
        {
            PublishResponse response;
            try
            {
                SubscriptionAcknowledgement[] acks = [.. m_acks];
                m_acks.Clear();
                response = await m_session.PublishAsync(null, acks.ToArrayOf(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (
                ex.StatusCode == StatusCodes.BadTimeout ||
                ex.StatusCode == StatusCodes.BadRequestTimeout)
            {
                // Only polling timeouts are retried: any other Publish failure means
                // the probe subscription is broken and must fail the test.
                await Task.Delay(50).ConfigureAwait(false);
                return;
            }
            if (response.SubscriptionId != SubscriptionId)
            {
                return;
            }
            NotificationMessage message = response.NotificationMessage;
            if (message.NotificationData.Count > 0)
            {
                m_acks.Add(new SubscriptionAcknowledgement
                {
                    SubscriptionId = SubscriptionId,
                    SequenceNumber = message.SequenceNumber
                });
            }
            foreach (ExtensionObject data in message.NotificationData)
            {
                if (data.TryGetValue(out EventNotificationList? list))
                {
                    foreach (EventFieldList ef in list.Events)
                    {
                        if (m_events.TryGetValue(ef.ClientHandle, out List<ArrayOf<Variant>>? events))
                        {
                            events.Add(ef.EventFields);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// A select clause for <paramref name="browsePath"/> of <paramref name="typeId"/>.
        /// </summary>
        public static SimpleAttributeOperand Select(NodeId typeId, params string[] browsePath)
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = typeId,
                BrowsePath = browsePath.Select(n => new QualifiedName(n)).ToArray().ToArrayOf(),
                AttributeId = Attributes.Value
            };
        }

        /// <summary>
        /// The ConditionId select clause (NodeId attribute of the ConditionType, Part 9 §5.5.2).
        /// </summary>
        public static SimpleAttributeOperand SelectConditionId()
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.ConditionType,
                BrowsePath = default,
                AttributeId = Attributes.NodeId
            };
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await m_session.DeleteSubscriptionsAsync(
                    null, new[] { SubscriptionId }.ToArrayOf(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best effort
            }
        }
    }
}
