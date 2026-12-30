// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// A client of the test server that publishes.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private static double Value(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out double number), Is.True, value.StatusCode.ToString());
            return number;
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
                m_header.Timestamp = DateTimeUtc.Now;
                CreateMonitoredItemsResponse items = await m_server.CreateMonitoredItemsAsync(
                    m_channel, m_header, m_subscriptionId, TimestampsToReturn.Both, [Monitor(nodeId)], RequestLifetime.None)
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
    }
}
