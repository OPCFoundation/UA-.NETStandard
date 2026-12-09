// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// The decoded graph of a Publish response is recycled by a client with pooled
    /// notifications: the response and its header go back to their activators, the
    /// header and message of a recycled response are decoded in place, and the
    /// monitored item arrays of deferred bodies go back to the array pool. A
    /// recycled instance must never show state of an earlier response, and values
    /// a consumer copied must never change.
    /// </summary>
    [TestFixture]
    [Category("BinaryDecoder")]
    [NonParallelizable]
    public class PublishResponseRecyclingTests
    {
        [SetUp]
        public void SetUp()
        {
            m_context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        [Test]
        public void RecycledResponseShowsNoStateOfTheResponseBefore()
        {
            PublishResponse full = CreateFullResponse();
            PublishResponse minimal = CreateMinimalResponse();
            byte[] fullBytes = BinaryEncoder.EncodeMessage(full, m_context);
            byte[] minimalBytes = BinaryEncoder.EncodeMessage(minimal, m_context);

            for (int i = 0; i < 10; i++)
            {
                (PublishResponse expected, byte[] bytes) = i % 2 == 0 ? (full, fullBytes) : (minimal, minimalBytes);
                PublishResponse decoded = Decode(bytes);
                Assert.That(decoded.IsEqual(expected), Is.True, $"iteration {i}");
                Recycle(decoded);
            }
        }

        [Test]
        public void ConstructedResponseIsTheDefaultAfterRecycling()
        {
            Recycle(Decode(BinaryEncoder.EncodeMessage(CreateFullResponse(), m_context)));

            var response = new PublishResponse();

            Assert.That(response.IsEqual(new PublishResponse { ResponseHeader = new ResponseHeader() }), Is.True);
            Assert.That(response.ResponseHeader.StringTable.Count, Is.Zero);
            Assert.That(response.NotificationMessage.NotificationData.Count, Is.Zero);
        }

        [Test]
        public void RecycledBodyArraysDoNotChangeValuesCopiedOut(
            [Values(true, false)] bool recycle)
        {
            m_context.DeferNotificationBodies = true;
            m_context.RecycleNotificationBodies = recycle;
            var copies = new List<MonitoredItemNotification>();
            var expected = new List<double[]>();
            for (int round = 0; round < 5; round++)
            {
                byte[] bytes = BinaryEncoder.EncodeMessage(CreateArrayValueResponse(round), m_context);
                PublishResponse decoded = Decode(bytes);
                ExtensionObject body = decoded.NotificationMessage.NotificationData[0];
                Assert.That(body.TryGetValue(out DataChangeNotification? notification), Is.True);
                for (int i = 0; i < notification!.MonitoredItems.Count; i++)
                {
                    // copied by value, as the pooled notification contract asks.
                    copies.Add(notification.MonitoredItems[i]);
                    expected.Add(ValuesOf(round, i));
                }
                if (recycle)
                {
                    ((IPooledEncodeable)notification).Reuse();
                }
                body.ReleaseDeferredBody(recycle);
                if (recycle)
                {
                    Recycle(decoded);
                }
            }

            for (int i = 0; i < copies.Count; i++)
            {
                // the value arrays are nested in Variants and are never recycled.
                Assert.That(copies[i].ClientHandle, Is.EqualTo((uint)(i % 3) + 1));
                Assert.That(copies[i].Value.WrappedValue.TryGetValue(out ArrayOf<double> values), Is.True);
                Assert.That(values.ToArray(), Is.EqualTo(expected[i]));
            }
        }

        [Test]
        public void MonitoredItemsKeptPastReleaseStayIntactWithoutRecycling()
        {
            m_context.DeferNotificationBodies = true;
            m_context.RecycleNotificationBodies = false;
            PublishResponse first = Decode(BinaryEncoder.EncodeMessage(CreateArrayValueResponse(0), m_context));
            ExtensionObject body = first.NotificationMessage.NotificationData[0];
            Assert.That(body.TryGetValue(out DataChangeNotification? notification), Is.True);
            ArrayOf<MonitoredItemNotification> kept = notification!.MonitoredItems;
            body.ReleaseDeferredBody(false);

            PublishResponse second = Decode(BinaryEncoder.EncodeMessage(CreateArrayValueResponse(1), m_context));
            Assert.That(second.NotificationMessage.NotificationData[0].TryGetValue(out DataChangeNotification? _), Is.True);

            Assert.That(kept.Count, Is.EqualTo(3));
            Assert.That(kept[0].Value.WrappedValue.TryGetValue(out ArrayOf<double> values), Is.True);
            Assert.That(values.ToArray(), Is.EqualTo(ValuesOf(0, 0)));
        }

        private PublishResponse Decode(byte[] bytes)
        {
            return (PublishResponse)BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceResponse>(
                new ArraySegment<byte>(bytes), m_context);
        }

        private static void Recycle(PublishResponse response)
        {
            ResponseHeader header = response.ResponseHeader;
            NotificationMessage message = response.NotificationMessage;
            response.Reuse();
            header.Reuse();
            message.Reuse();
        }

        private static double[] ValuesOf(int round, int item)
        {
            return [round, item, round * 10.0 + item];
        }

        private static PublishResponse CreateArrayValueResponse(int round)
        {
            var items = new MonitoredItemNotification[3];
            for (int i = 0; i < items.Length; i++)
            {
                items[i] = new MonitoredItemNotification
                {
                    ClientHandle = (uint)i + 1,
                    Value = new DataValue(new Variant(ValuesOf(round, i)))
                };
            }
            PublishResponse response = CreateMinimalResponse();
            response.NotificationMessage.NotificationData =
            [
                new ExtensionObject(new DataChangeNotification { MonitoredItems = items })
            ];
            return response;
        }

        private static PublishResponse CreateMinimalResponse()
        {
            return new PublishResponse
            {
                ResponseHeader = new ResponseHeader { RequestHandle = 1 },
                SubscriptionId = 2,
                NotificationMessage = new NotificationMessage { SequenceNumber = 3 }
            };
        }

        private static PublishResponse CreateFullResponse()
        {
            var timestamp = DateTimeUtc.From(new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
            return new PublishResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    Timestamp = timestamp,
                    RequestHandle = 42,
                    ServiceResult = StatusCodes.BadTooManyOperations,
                    StringTable = ["one", "two"],
                    ServiceDiagnostics = new DiagnosticInfo { SymbolicId = 0, AdditionalInfo = "info" }
                },
                SubscriptionId = 7,
                AvailableSequenceNumbers = [11u, 12u],
                MoreNotifications = true,
                NotificationMessage = new NotificationMessage
                {
                    SequenceNumber = 12,
                    PublishTime = timestamp,
                    NotificationData =
                    [
                        new ExtensionObject(new StatusChangeNotification { Status = StatusCodes.BadTimeout })
                    ]
                },
                Results = [StatusCodes.Good, StatusCodes.BadSequenceNumberUnknown],
                DiagnosticInfos = [new DiagnosticInfo { AdditionalInfo = "result" }]
            };
        }

        private ServiceMessageContext m_context = null!;
    }
}
