// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using BenchmarkDotNet.Attributes;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// Allocations of the decoded object graph of a Publish response on the
    /// client: the channel decodes the response, the subscription reads every
    /// notification once and then releases what it owns. Measures the steady
    /// state, in which every pool the release feeds is already warm.
    /// </summary>
    [TestFixture]
    [Category("BinaryDecoder")]
    [NonParallelizable]
    [MemoryDiagnoser]
    public class PublishResponseDecodeBenchmarks
    {
        /// <summary>
        /// Data changes per Publish response.
        /// </summary>
        [Params(1, 10, 100)]
        public int Items { get; set; } = 10;

        /// <summary>
        /// Whether the notification bodies are decoded on first use, as the
        /// client session does by default.
        /// </summary>
        [Params(true, false)]
        public bool Deferred { get; set; } = true;

        /// <summary>
        /// Whether the consumer recycles the response, its header, its message and
        /// the rented arrays of the notification bodies, as the client subscription
        /// manager does with pooling. Without it only the notification payload is
        /// returned to its activator, as before.
        /// </summary>
        [Params(true, false)]
        public bool Recycle { get; set; } = true;

        /// <summary>
        /// Encodes the response.
        /// </summary>
        [GlobalSetup]
        public void GlobalSetup()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_context = ServiceMessageContext.Create(m_telemetry);
            m_context.DeferNotificationBodies = Deferred;
            m_context.RecycleNotificationBodies = Recycle;
            m_dataChanges = BinaryEncoder.EncodeMessage(CreateDataChangeResponse(Items), m_context);
            m_events = BinaryEncoder.EncodeMessage(CreateEventResponse(Items), m_context);
            for (int i = 0; i < 100; i++)
            {
                DecodeDataChanges();
                DecodeEvents();
            }
        }

        /// <summary>
        /// Decodes a Publish response with data changes, reads every value and
        /// releases the response the way the client does.
        /// </summary>
        [Benchmark]
        public double DecodeDataChanges()
        {
            IServiceResponse response = BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceResponse>(
                new ArraySegment<byte>(m_dataChanges), m_context);
            return ConsumeDataChanges((PublishResponse)response, Recycle);
        }

        /// <summary>
        /// Decodes a Publish response with events, reads every field and
        /// releases the response the way the client does.
        /// </summary>
        [Benchmark]
        public int DecodeEvents()
        {
            IServiceResponse response = BinaryDecoder.DecodeMessageWithThreadDecoder<IServiceResponse>(
                new ArraySegment<byte>(m_events), m_context);
            return ConsumeEvents((PublishResponse)response, Recycle);
        }

        /// <summary>
        /// Reports the bytes allocated per response, so the numbers are
        /// available without a BenchmarkDotNet run.
        /// </summary>
        [Test]
        [TestCase(1, true, true)]
        [TestCase(10, true, true)]
        [TestCase(100, true, true)]
        [TestCase(1, false, true)]
        [TestCase(10, false, true)]
        [TestCase(100, false, true)]
        [TestCase(1, true, false)]
        [TestCase(10, true, false)]
        [TestCase(100, true, false)]
        [TestCase(1, false, false)]
        [TestCase(10, false, false)]
        [TestCase(100, false, false)]
        public void ReportAllocatedBytesPerResponse(int items, bool deferred, bool recycle)
        {
            Items = items;
            Deferred = deferred;
            Recycle = recycle;
            GlobalSetup();
            const int iterations = 2000;
            double sum = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                sum += DecodeDataChanges();
            }
            long dataChanges = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                sum += DecodeEvents();
            }
            long events = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
            TestContext.Out.WriteLine(
                $"items={items} deferred={deferred} recycle={recycle}: data changes {dataChanges} B/response " +
                $"({dataChanges / (double)items:F1} B/item), events {events} B/response " +
                $"({events / (double)items:F1} B/item)");
            Assert.That(sum, Is.GreaterThan(0));
        }

        private static double ConsumeDataChanges(PublishResponse response, bool recycle)
        {
            double sum = response.SubscriptionId;
            NotificationMessage message = response.NotificationMessage;
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                ExtensionObject body = message.NotificationData[i];
                if (body.TryGetValue(out DataChangeNotification? notification))
                {
                    for (int j = 0; j < notification.MonitoredItems.Count; j++)
                    {
                        MonitoredItemNotification item = notification.MonitoredItems[j];
                        sum += item.ClientHandle;
                        if (item.Value.WrappedValue.TryGetValue(out double value))
                        {
                            sum += value;
                        }
                    }
                    (notification as IPooledEncodeable)?.Reuse();
                }
                body.ReleaseDeferredBody(recycle);
            }
            Release(response, recycle);
            return sum;
        }

        private static int ConsumeEvents(PublishResponse response, bool recycle)
        {
            int sum = (int)response.SubscriptionId;
            NotificationMessage message = response.NotificationMessage;
            for (int i = 0; i < message.NotificationData.Count; i++)
            {
                ExtensionObject body = message.NotificationData[i];
                if (body.TryGetValue(out EventNotificationList? notification))
                {
                    for (int j = 0; j < notification.Events.Count; j++)
                    {
                        EventFieldList item = notification.Events[j];
                        sum += (int)item.ClientHandle + item.EventFields.Count;
                    }
                    (notification as IPooledEncodeable)?.Reuse();
                }
                body.ReleaseDeferredBody(recycle);
            }
            Release(response, recycle);
            return sum;
        }

        /// <summary>
        /// What the client releases once the response was dispatched: with pooling the
        /// publish worker returns the response and its header, and the subscription
        /// the message once its handlers returned.
        /// </summary>
        private static void Release(PublishResponse response, bool recycle)
        {
            if (!recycle)
            {
                return;
            }
            ResponseHeader header = response.ResponseHeader;
            NotificationMessage message = response.NotificationMessage;
            response.Reuse();
            header.Reuse();
            message.Reuse();
        }

        private static PublishResponse CreateDataChangeResponse(int items)
        {
            var monitoredItems = new MonitoredItemNotification[items];
            var timestamp = DateTimeUtc.From(new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
            for (int i = 0; i < items; i++)
            {
                monitoredItems[i] = new MonitoredItemNotification
                {
                    ClientHandle = (uint)(i + 1),
                    Value = new DataValue(new Variant(i + 0.5), StatusCodes.Good, timestamp, timestamp)
                };
            }
            return CreateResponse(new ExtensionObject(new DataChangeNotification
            {
                MonitoredItems = monitoredItems
            }));
        }

        private static PublishResponse CreateEventResponse(int items)
        {
            var events = new EventFieldList[items];
            var timestamp = DateTimeUtc.From(new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
            for (int i = 0; i < items; i++)
            {
                events[i] = new EventFieldList
                {
                    ClientHandle = (uint)(i + 1),
                    EventFields =
                    [
                        new Variant(new NodeId((uint)i + 1000)),
                        new Variant(timestamp),
                        new Variant((ushort)500),
                        new Variant("Event message"),
                        new Variant(new NodeId(2041u))
                    ]
                };
            }
            return CreateResponse(new ExtensionObject(new EventNotificationList
            {
                Events = events
            }));
        }

        private static PublishResponse CreateResponse(ExtensionObject body)
        {
            var timestamp = DateTimeUtc.From(new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc));
            return new PublishResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    Timestamp = timestamp,
                    RequestHandle = 42,
                    ServiceResult = StatusCodes.Good
                },
                SubscriptionId = 7,
                AvailableSequenceNumbers = [11u, 12u],
                MoreNotifications = false,
                NotificationMessage = new NotificationMessage
                {
                    SequenceNumber = 12,
                    PublishTime = timestamp,
                    NotificationData = [body]
                },
                Results = [StatusCodes.Good],
                DiagnosticInfos = []
            };
        }

        private ITelemetryContext m_telemetry = null!;
        private ServiceMessageContext m_context = null!;
        private byte[] m_dataChanges = null!;
        private byte[] m_events = null!;
    }
}
