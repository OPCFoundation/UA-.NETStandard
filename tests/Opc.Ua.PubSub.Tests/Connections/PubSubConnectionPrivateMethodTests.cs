// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.Connections;
using Opc.Ua.PubSub.DataSets;
using Opc.Ua.PubSub.Diagnostics;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Json;
using Opc.Ua.PubSub.Encoding.Uadp;
using Opc.Ua.PubSub.Groups;
using Opc.Ua.PubSub.MetaData;
using Opc.Ua.PubSub.Redundancy;
using Opc.Ua.PubSub.Scheduling;
using Opc.Ua.PubSub.Security;
using Opc.Ua.PubSub.Security.Policies;
using Opc.Ua.PubSub.Tests.Encoding.Uadp;
using Opc.Ua.PubSub.Tests.Security;
using Opc.Ua.PubSub.Transports;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Connections
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed class PubSubConnectionPrivateMethodTests
    {
        [Test]
        [TestSpec("7.3.4.8", Summary = "Static metadata routing rejects null registry")]
        public void TryRouteInboundMetaData_WithNullRegistry_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => PubSubConnection.TryRouteInboundMetaData(
                null!,
                new JsonMetaDataMessage(),
                NullLogger.Instance));
        }

        [Test]
        [TestSpec("7.3.4.8", Summary = "Static metadata routing rejects null message")]
        public void TryRouteInboundMetaData_WithNullMessage_Throws()
        {
            var registry = new DataSetMetaDataRegistry();
            Assert.Throws<ArgumentNullException>(() => PubSubConnection.TryRouteInboundMetaData(
                registry,
                null!,
                NullLogger.Instance));
        }

        [Test]
        [TestSpec("7.3.4.8", Summary = "Null inbound metadata is treated as handled")]
        public void TryRouteInboundMetaData_WithNullMetadata_ReturnsTrue()
        {
            var registry = new DataSetMetaDataRegistry();
            var message = new JsonMetaDataMessage
            {
                PublisherId = PublisherId.FromUInt16(1),
                DataSetWriterId = 2,
                MetaDataPayload = null,
                MetaData = null
            };

            bool routed = PubSubConnection.TryRouteInboundMetaData(
                registry,
                message,
                NullLogger.Instance);

            Assert.That(routed, Is.True);
            Assert.That(((DataSetMetaDataKey[]?)registry.Keys) ?? [], Is.Empty);
        }

        [Test]
        [TestSpec("7.3.4.8", Summary = "Inbound metadata registration failures are swallowed")]
        public void TryRouteInboundMetaData_WhenRegistryThrows_ReturnsTrue()
        {
            var registry = new ThrowingRegistry();
            var message = new JsonMetaDataMessage
            {
                PublisherId = PublisherId.FromUInt16(1),
                DataSetWriterId = 2,
                MetaDataPayload = new DataSetMetaDataType
                {
                    Name = "Throwing",
                    ConfigurationVersion = new ConfigurationVersionDataType
                    {
                        MajorVersion = 1,
                        MinorVersion = 0
                    }
                }
            };

            bool routed = PubSubConnection.TryRouteInboundMetaData(
                registry,
                message,
                NullLogger.Instance);

            Assert.That(routed, Is.True);
        }

        [Test]
        public async Task ResolveEncoder_FallsBackToSameFamilyAsync()
        {
            var fallback = new StubEncoder(Profiles.PubSubUdpUadpTransport, new byte[] { 1, 2, 3 });
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = fallback
                },
                new Dictionary<string, INetworkMessageDecoder>());

            INetworkMessageEncoder? resolved = InvokePrivate<INetworkMessageEncoder?>(
                connection,
                "ResolveEncoder");

            Assert.That(resolved, Is.SameAs(fallback));
        }

        [Test]
        public async Task ResolveDecoder_FallsBackToSameFamilyAsync()
        {
            var fallback = new StubDecoder(Profiles.PubSubUdpUadpTransport, (_, _, _) => null);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = fallback
                });

            INetworkMessageDecoder? resolved = InvokePrivate<INetworkMessageDecoder?>(
                connection,
                "ResolveDecoder");

            Assert.That(resolved, Is.SameAs(fallback));
        }

        [Test]
        [TestSpec("7.3.2", Summary = "Send path skips publish when no encoder is registered")]
        public async Task SendNetworkMessageAsync_WithoutEncoder_DoesNotSendAsync()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>());
            var transport = new SpyTransport();
            SetPrivateField(connection, "m_transport", transport);

            await InvokePrivateAsync(
                connection,
                "SendNetworkMessageAsync",
                new DummyNetworkMessage { PublisherId = PublisherId.FromUInt16(1) },
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(transport.SentPayloads, Is.Empty);
        }

        [Test]
        [TestSpec("7.3.2", Summary = "Send path forwards encoded payload to transport")]
        public async Task SendNetworkMessageAsync_WithEncoder_SendsPayloadAsync()
        {
            byte[] payload = [9, 8, 7, 6];
            var encoder = new StubEncoder(Profiles.PubSubUdpUadpTransport, payload);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>());
            var transport = new SpyTransport();
            SetPrivateField(connection, "m_transport", transport);

            await InvokePrivateAsync(
                connection,
                "SendNetworkMessageAsync",
                new DummyNetworkMessage
                {
                    PublisherId = PublisherId.FromUInt16(1),
                    WriterGroupId = 4
                },
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(encoder.EncodeCallCount, Is.EqualTo(1));
            Assert.That(transport.SentPayloads, Has.Count.EqualTo(1));
            Assert.That(transport.SentPayloads[0].ToArray(), Is.EqualTo(payload));
        }

        [Test]
        [TestSpec("7.3.4.7.4", Summary = "MQTT DataSetMetaData discovery responses use metadata topic")]
        public async Task SendDiscoveryResponseAsyncDataSetMetaDataOnTopicTransportUsesMetadataTopicAsync()
        {
            byte[] payload = [1, 2, 3];
            var encoder = new StubEncoder(Profiles.PubSubMqttUadpTransport, payload);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubMqttUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>());
            var transport = new SpyTopicTransport();
            SetPrivateField(connection, "m_transport", transport);

            var response = new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId.FromUInt16(1),
                WriterGroupId = 2,
                DataSetWriterId = 3,
                DiscoveryType = UadpDiscoveryType.DataSetMetaData,
                DataSetMetaData = new DataSetMetaDataType()
            };

            await InvokePrivateAsync(
                connection,
                "SendDiscoveryResponseAsync",
                response,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(transport.SentTopics, Has.Count.EqualTo(1));
            Assert.That(transport.SentTopics[0], Is.EqualTo("metadata/2/3"));
        }

        [Test]
        [TestSpec("7.3.4.8", Summary = "MQTT discovery responses without a topic are skipped")]
        public async Task SendDiscoveryResponseAsyncWriterConfigurationOnTopicTransportDoesNotSendAsync()
        {
            byte[] payload = [1, 2, 3];
            var encoder = new StubEncoder(Profiles.PubSubMqttUadpTransport, payload);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubMqttUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>());
            var transport = new SpyTopicTransport();
            SetPrivateField(connection, "m_transport", transport);

            var response = new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId.FromUInt16(1),
                WriterGroupId = 2,
                DiscoveryType = UadpDiscoveryType.DataSetWriterConfiguration
            };

            await InvokePrivateAsync(
                connection,
                "SendDiscoveryResponseAsync",
                response,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(transport.SentPayloads, Is.Empty);
        }

        [Test]
        [TestSpec("7.2.5.5.6", Summary = "JSON ua-connection has a unique MessageId and no Address or properties")]
        public async Task ConvertDiscoveryMessageForTransportJsonConnectionFollowsTable192Async()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttJsonTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>());
            var property = new KeyValuePair { Key = new QualifiedName("p"), Value = new Variant(1) };
            var response = new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId.FromString("P"),
                DiscoveryType = UadpDiscoveryType.PubSubConnection,
                SequenceNumber = 5,
                Connection = new PubSubConnectionDataType
                {
                    Name = "c",
                    Address = new ExtensionObject(new NetworkAddressUrlDataType { Url = "mqtt://broker" }),
                    ConnectionProperties = [property],
                    WriterGroups =
                    [
                        new WriterGroupDataType
                        {
                            Name = "wg",
                            GroupProperties = [property],
                            DataSetWriters =
                            [
                                new DataSetWriterDataType
                                {
                                    Name = "w",
                                    DataSetWriterProperties = [property]
                                }
                            ]
                        }
                    ],
                    ReaderGroups = [new ReaderGroupDataType { Name = "rg" }]
                }
            };

            JsonDiscoveryMessage message = InvokePrivate<JsonDiscoveryMessage>(
                connection,
                "ConvertDiscoveryMessageForTransport",
                response);
            ReadOnlyMemory<byte> bytes = await new Opc.Ua.PubSub.Encoding.Json.JsonEncoder()
                .EncodeAsync(message, OpcUaPubSubJsonTests.JsonTestUtilities.NewContext())
                .ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(bytes);

            PubSubConnectionDataType sent = message.Connection!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    Guid.TryParse(document.RootElement.GetProperty("MessageId").GetString(), out _),
                    Is.True);
                Assert.That(sent.Address.IsNull, Is.True);
                Assert.That(sent.ConnectionProperties, Is.Empty);
                Assert.That(sent.ReaderGroups, Is.Empty);
                Assert.That(sent.WriterGroups[0].GroupProperties, Is.Empty);
                Assert.That(sent.WriterGroups[0].DataSetWriters[0].DataSetWriterProperties, Is.Empty);
                Assert.That(sent.WriterGroups[0].DataSetWriters[0].Name, Is.EqualTo("w"));
                Assert.That(response.Connection.ConnectionProperties, Has.Count.EqualTo(1));
            });
        }

        [Test]
        [TestSpec("7.2.5.5.4", Summary = "JSON ua-status last will has a globally unique MessageId")]
        public async Task ConvertDiscoveryMessageForTransportJsonStatusDoesNotUseSequenceNumberAsync()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttJsonTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>());
            var response = new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId.FromString("P"),
                DiscoveryType = UadpDiscoveryType.ApplicationInformation,
                ApplicationStatus = new UadpApplicationStatus { Status = PubSubState.Error },
                SequenceNumber = 5
            };

            JsonDiscoveryMessage message = InvokePrivate<JsonDiscoveryMessage>(
                connection,
                "ConvertDiscoveryMessageForTransport",
                response);
            ReadOnlyMemory<byte> bytes = await new Opc.Ua.PubSub.Encoding.Json.JsonEncoder()
                .EncodeAsync(message, OpcUaPubSubJsonTests.JsonTestUtilities.NewContext())
                .ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(bytes);

            string? messageId = document.RootElement.GetProperty("MessageId").GetString();
            Assert.That(Guid.TryParse(messageId, out _), Is.True, messageId);
        }

        [Test]
        [TestSpec("7.2.5.5.2", Summary = "JSON ua-metadata discovery responses carry the writer names")]
        public async Task ConvertDiscoveryMessageForTransportJsonMetaDataCarriesWriterNamesAsync()
        {
            var pds = new PublishedDataSet(
                new PublishedDataSetDataType { Name = "pds" },
                new Moq.Mock<IPublishedDataSetSource>().Object);
            var writer = new DataSetWriter(
                new DataSetWriterDataType { Name = "writer-3", DataSetWriterId = 3, DataSetName = "pds" },
                pds,
                NUnitTelemetryContext.Create());
            var group = new WriterGroup(
                new WriterGroupDataType { Name = "group-2", WriterGroupId = 2, PublishingInterval = 100 },
                [writer],
                new PubSub.Scheduling.PubSubSchedule(
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.Zero,
                    TimeSpan.Zero,
                    TimeSpan.Zero),
                new Moq.Mock<PubSub.Scheduling.IPubSubScheduler>().Object,
                NUnitTelemetryContext.Create(),
                TimeProvider.System);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubMqttJsonTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>(),
                writerGroups: [group]);
            var response = new UadpDiscoveryResponseMessage
            {
                PublisherId = PublisherId.FromString("P"),
                WriterGroupId = 2,
                DataSetWriterId = 3,
                DiscoveryType = UadpDiscoveryType.DataSetMetaData,
                DataSetMetaData = new DataSetMetaDataType { Name = "pds" },
                SequenceNumber = 5
            };

            JsonMetaDataMessage message = InvokePrivate<JsonMetaDataMessage>(
                connection,
                "ConvertDiscoveryMessageForTransport",
                response);
            ReadOnlyMemory<byte> bytes = await new Opc.Ua.PubSub.Encoding.Json.JsonEncoder()
                .EncodeAsync(message, OpcUaPubSubJsonTests.JsonTestUtilities.NewContext())
                .ConfigureAwait(false);
            using var document = System.Text.Json.JsonDocument.Parse(bytes);
            System.Text.Json.JsonElement root = document.RootElement;

            Assert.Multiple(() =>
            {
                Assert.That(root.GetProperty("MessageType").GetString(), Is.EqualTo("ua-metadata"));
                Assert.That(Guid.TryParse(root.GetProperty("MessageId").GetString(), out _), Is.True);
                Assert.That(root.GetProperty("WriterGroupName").GetString(), Is.EqualTo("group-2"));
                Assert.That(root.GetProperty("DataSetWriterName").GetString(), Is.EqualTo("writer-3"));
                Assert.That(root.GetProperty("DataSetWriterId").GetInt32(), Is.EqualTo(3));
            });
        }

        [Test]
        [TestSpec("7.2.4.4.4", Summary = "Large UADP frames are chunked before transport send")]
        public async Task SendNetworkMessageAsync_WithLargeUadpPayload_UsesChunkingAsync()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = new UadpEncoder()
                },
                new Dictionary<string, INetworkMessageDecoder>(),
                maxNetworkMessageSize: 32);
            var transport = new SpyTransport();
            SetPrivateField(connection, "m_transport", transport);

            var message = new UadpNetworkMessage
            {
                ContentMask = UadpNetworkMessageContentMask.PublisherId |
                    UadpNetworkMessageContentMask.WriterGroupId |
                    UadpNetworkMessageContentMask.PayloadHeader,
                PublisherId = PublisherId.FromUInt16(11),
                WriterGroupId = 7,
                DataSetMessages =
                [
                    new PubSub.Encoding.Uadp.UadpDataSetMessage
                    {
                        DataSetWriterId = 5,
                        FieldEncoding = PubSubFieldEncoding.Variant,
                        Fields = [new DataSetField { Value = new Variant(new byte[48]) }]
                    }
                ]
            };

            await InvokePrivateAsync(
                connection,
                "SendNetworkMessageAsync",
                message,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(transport.SentPayloads, Has.Count.GreaterThan(1));
            foreach (ReadOnlyMemory<byte> sent in transport.SentPayloads)
            {
                // Every frame is a Part 14 chunk NetworkMessage of the writer.
                Assert.That(sent.Length, Is.LessThanOrEqualTo(32));
                Assert.That(UadpDecoder.TryReadPrefix(sent, out UadpPrefixInfo prefix), Is.True);
                Assert.That(prefix.ChunkMessage, Is.True);
                Assert.That(prefix.ChunkDataSetWriterId, Is.EqualTo((ushort?)5));
                Assert.That(prefix.WriterGroupId, Is.EqualTo((ushort)7));
            }
        }

        /// <summary>
        /// Secured writer output starts above the previous replica's range and keeps the normal UADP layout.
        /// </summary>
        [TestCase(0)]
        [TestCase(100)]
        public async Task SecuredWriterUsesReservedNoncesAcrossTakeoverAsync(int maximumFrameSize)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var publisher = PublisherId.FromUInt16(11);
            var groupConfig = new WriterGroupDataType { Name = "secured-writer", WriterGroupId = 7 };
            const string component = "pubsub:writergroup:private-tests:secured-writer";
            using var ring = new PubSubSecurityKeyRing("test-group");
            ring.SetCurrent(TestSecurityKeyFactory.Create(1));
            var keys = new StaticSecurityKeyProvider("test-group", ring);
            using var receiverNonces = new RandomNonceProvider(publisher);
            var window = new SecurityTokenWindow();
            window.RegisterToken(1);
            var receiver = new UadpSecurityWrapper(
                PubSubAes128CtrPolicy.Instance, keys, receiverNonces, window, telemetry);
            var shared = new Mock<IPubSubNonceRangeStore>(MockBehavior.Strict);
            var firstRange =
                new TaskCompletionSource<PubSubNonceRange?>(TaskCreationOptions.RunContinuationsAsynchronously);
            shared.Setup(x => x.ReserveAsync(publisher, 7, 1, component, 1, 1024, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<PubSubNonceRange?>(firstRange.Task));
            shared.Setup(x => x.ReserveAsync(publisher, 7, 1, component, 2, 1024, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PubSubNonceRange(1025, 2048));
            var message = new UadpNetworkMessage
            {
                ContentMask = UadpNetworkMessageContentMask.PublisherId |
                    UadpNetworkMessageContentMask.WriterGroupId |
                    UadpNetworkMessageContentMask.PayloadHeader,
                PublisherId = publisher,
                WriterGroupId = 7,
                DataSetMessages =
                [
                    new PubSub.Encoding.Uadp.UadpDataSetMessage
                    {
                        DataSetWriterId = 5,
                        FieldEncoding = PubSubFieldEncoding.Variant,
                        Fields = [new DataSetField { Value = new Variant(new byte[128]) }]
                    }
                ]
            };
            ulong previous = 0;
            for (long fence = 1; fence <= 2; fence++)
            {
                var coordinator = new Mock<IPubSubActivationCoordinator>();
                coordinator.Setup(x => x.GetRoleAsync(component, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(PubSubComponentRole.Active);
                var fences = new Mock<IPubSubActivationFenceProvider>();
                long activeFence = fence;
                fences.Setup(x => x.TryGetActiveFence(component, out activeFence)).Returns(true);
                var group = new WriterGroup(groupConfig, [],
                    new PubSubSchedule(TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
                    Mock.Of<IPubSubScheduler>(), telemetry, TimeProvider.System);
                using var publisherNonces = new RandomNonceProvider(publisher);
                var wrapper = new UadpSecurityWrapper(
                    PubSubAes128CtrPolicy.Instance, keys, publisherNonces, new SecurityTokenWindow(), telemetry);
                var transport = new SpyTransport();
                await using PubSubConnection connection = CreateConnection(
                    Profiles.PubSubUdpUadpTransport,
                    new Dictionary<string, INetworkMessageEncoder>
                    {
                        [Profiles.PubSubUdpUadpTransport] = new UadpEncoder()
                    },
                    new Dictionary<string, INetworkMessageDecoder>(),
                    maxNetworkMessageSize: maximumFrameSize,
                    securityWrapper: wrapper,
                    writerGroups: [group],
                    coordinator: coordinator.Object,
                    nonceStore: shared.Object,
                    fences: fences.Object);
                SetPrivateField(connection, "m_transport", transport);

                ValueTask send = group.PublishSink!(message, CancellationToken.None);
                if (fence == 1)
                {
                    Assert.That(transport.SentPayloads, Is.Empty);
                    firstRange.SetResult(new PubSubNonceRange(1, 1024));
                }
                await send.ConfigureAwait(false);

                Assert.That(transport.SentPayloads, Has.Count.GreaterThan(maximumFrameSize == 0 ? 0 : 1));
                foreach (ReadOnlyMemory<byte> frame in transport.SentPayloads)
                {
                    Assert.That(UadpDecoder.TryReadPrefix(frame, out UadpPrefixInfo prefix), Is.True);
                    UadpSecurityWrapper.UnwrapResult result = await receiver.TryUnwrapAsync(
                        frame[..prefix.PrefixLength], frame[prefix.PrefixLength..],
                        prefix.PublisherId, prefix.WriterGroupId, MessageSecurityMode.SignAndEncrypt)
                        .ConfigureAwait(false);
                    Assert.That(result.IsSuccess, Is.True, result.Reason);
                    (_, ulong sequence) = AesCtrNonceLayout.Parse(result.Header!.Value.MessageNonce.Span);
                    Assert.That(sequence, Is.GreaterThanOrEqualTo((ulong)((fence - 1) * 1024 + 1)));
                    Assert.That(sequence, Is.GreaterThan(previous));
                    previous = sequence;
                }
            }
            shared.VerifyAll();
        }

        [Test]
        [TestSpec("7.2.4.4.4", Summary = "Chunk splitting failures are surfaced and recorded")]
        public async Task SendChunkedAsync_WithInvalidFrameSize_ThrowsAndRecordsDiagnosticAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>(),
                maxNetworkMessageSize: UadpChunker.ChunkHeaderSize,
                diagnostics: diagnostics);
            var transport = new SpyTransport();

            var message = new UadpNetworkMessage
            {
                ContentMask = UadpNetworkMessageContentMask.PublisherId,
                PublisherId = PublisherId.FromUInt16(1),
                DataSetMessages =
                [
                    new PubSub.Encoding.Uadp.UadpDataSetMessage
                    {
                        DataSetWriterId = 2,
                        FieldEncoding = PubSubFieldEncoding.Variant,
                        Fields = [new DataSetField { Value = new Variant(1) }]
                    }
                ]
            };
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(null!),
                new DataSetMetaDataRegistry(),
                diagnostics,
                TimeProvider.System);

            ArgumentOutOfRangeException? exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await InvokePrivateAsync(
                    connection,
                    "SendChunkedAsync",
                    transport,
                    message,
                    new UadpEncoder(),
                    context,
                    null,
                    null,
                    UadpChunker.ChunkHeaderSize,
                    null,
                    CancellationToken.None).ConfigureAwait(false));

            Assert.That(exception, Is.Not.Null);
            Assert.That(
                diagnostics.Read(PubSubDiagnosticsCounterKind.ChunksDiscarded),
                Is.EqualTo(1));
        }

        [Test]
        [TestSpec("7.3.2", Summary = "Receive loop returns when no decoder is registered")]
        public async Task ReceiveLoopAsync_WithoutDecoder_ReturnsAsync()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>());
            SetPrivateField(
                connection,
                "m_transport",
                new SpyTransport(
                    [
                        new PubSubTransportFrame(
                            new byte[] { 1, 2, 3 },
                            null,
                            DateTimeUtc.From(DateTime.UtcNow))
                    ]));

            await InvokePrivateAsync(
                connection,
                "ReceiveLoopAsync",
                CancellationToken.None).ConfigureAwait(false);
        }

        [Test]
        [TestSpec("7.3.4.8", Summary = "Receive loop routes inbound metadata from decoder output")]
        public async Task ReceiveLoopAsync_WithMetadataMessage_UpdatesRegistryAsync()
        {
            var registry = new DataSetMetaDataRegistry();
            var meta = new DataSetMetaDataType
            {
                Name = "Inbound",
                ConfigurationVersion = new ConfigurationVersionDataType
                {
                    MajorVersion = 4,
                    MinorVersion = 0
                }
            };
            var decoder = new StubDecoder(
                Profiles.PubSubUdpUadpTransport,
                (_, _, _) => new JsonMetaDataMessage
                {
                    PublisherId = PublisherId.FromUInt16(33),
                    DataSetWriterId = 12,
                    MetaDataPayload = meta
                });
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = decoder
                },
                registry: registry,
                readerGroups: new[] { NewWildcardReaderGroup() });
            SetPrivateField(
                connection,
                "m_transport",
                new SpyTransport(
                    [
                        new PubSubTransportFrame(
                            new byte[] { 1, 2, 3 },
                            null,
                            DateTimeUtc.From(DateTime.UtcNow))
                    ]));

            await InvokePrivateAsync(
                connection,
                "ReceiveLoopAsync",
                CancellationToken.None).ConfigureAwait(false);

            var key = new DataSetMetaDataKey(
                PublisherId.FromUInt16(33),
                0,
                12,
                Uuid.Empty,
                4);
            MetaDataMatchResult result = connection.InboundMetaDataRegistry.TryGet(
                in key, out DataSetMetaDataType? stored);
            Assert.That(result, Is.EqualTo(MetaDataMatchResult.Match));
            Assert.That(stored, Is.SameAs(meta));
            Assert.That(registry.TryGet(in key, out _), Is.EqualTo(MetaDataMatchResult.NotFound));
        }

        [Test]
        [TestSpec("7.3.2", Summary = "Receive loop swallows decoder failures and continues")]
        public async Task ReceiveLoopAsync_WhenDecoderThrows_ContinuesToLaterFramesAsync()
        {
            var registry = new DataSetMetaDataRegistry();
            int decodeCount = 0;
            var decoder = new StubDecoder(
                Profiles.PubSubUdpUadpTransport,
                (_, _, _) =>
                {
                    decodeCount++;
                    if (decodeCount == 1)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    return new JsonMetaDataMessage
                    {
                        PublisherId = PublisherId.FromUInt16(4),
                        DataSetWriterId = 9,
                        MetaDataPayload = new DataSetMetaDataType
                        {
                            Name = "Recovered",
                            ConfigurationVersion = new ConfigurationVersionDataType
                            {
                                MajorVersion = 2,
                                MinorVersion = 0
                            }
                        }
                    };
                });
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = decoder
                },
                registry: registry,
                readerGroups: new[] { NewWildcardReaderGroup() });
            SetPrivateField(
                connection,
                "m_transport",
                new SpyTransport(
                    [
                        new PubSubTransportFrame(new byte[] { 1 }, null, DateTimeUtc.From(DateTime.UtcNow)),
                        new PubSubTransportFrame(new byte[] { 2 }, null, DateTimeUtc.From(DateTime.UtcNow))
                    ]));

            await InvokePrivateAsync(
                connection,
                "ReceiveLoopAsync",
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(decodeCount, Is.EqualTo(2));
            var key = new DataSetMetaDataKey(PublisherId.FromUInt16(4), 0, 9, Uuid.Empty, 2);
            Assert.That(connection.InboundMetaDataRegistry.TryGet(in key, out _),
                Is.EqualTo(MetaDataMatchResult.Match));
            Assert.That(registry.TryGet(in key, out _), Is.EqualTo(MetaDataMatchResult.NotFound));
        }

        [Test]
        [TestSpec("7.2.4.4.4", Summary = "Malformed chunk headers are discarded")]
        public async Task TryReassembleChunk_WithMalformedHeader_ReturnsNullAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics);

            // Chunk NetworkMessage header followed by a truncated chunk payload.
            byte[] frame = [0x91, 0x80, 0x01, 0x01, 0xAA, 0xBB, 0xCC];
            Assert.That(UadpDecoder.TryReadPrefix(frame, out UadpPrefixInfo prefix), Is.True);
            ReadOnlyMemory<byte>? result = InvokePrivate<ReadOnlyMemory<byte>?>(
                connection,
                "TryReassembleChunk",
                new ReadOnlyMemory<byte>(frame),
                prefix);

            Assert.That(result, Is.Null);
            Assert.That(
                diagnostics.Read(PubSubDiagnosticsCounterKind.ChunksDiscarded),
                Is.EqualTo(1));
        }

        [Test]
        [TestSpec("7.2.4.4.4", Summary = "Valid chunk sequences are reassembled")]
        public async Task TryReassembleChunk_WithValidChunks_ReassemblesPayloadAsync()
        {
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>());
            byte[] fieldBytes = new byte[24];
            for (int ii = 0; ii < fieldBytes.Length; ii++)
            {
                fieldBytes[ii] = (byte)(ii + 1);
            }
            var message = new UadpNetworkMessage
            {
                ContentMask = UadpNetworkMessageContentMask.PublisherId |
                    UadpNetworkMessageContentMask.WriterGroupId |
                    UadpNetworkMessageContentMask.PayloadHeader,
                PublisherId = PublisherId.FromUInt16(7),
                WriterGroupId = 8,
                DataSetMessages =
                [
                    new PubSub.Encoding.Uadp.UadpDataSetMessage
                    {
                        DataSetWriterId = 9,
                        FieldEncoding = PubSubFieldEncoding.Variant,
                        Fields = [new DataSetField { Value = new Variant(fieldBytes) }]
                    }
                ]
            };
            PubSubNetworkMessageContext context = new(
                ServiceMessageContext.CreateEmpty(null!),
                new DataSetMetaDataRegistry(),
                new PubSubDiagnostics(PubSubDiagnosticsLevel.Low),
                TimeProvider.System);
            IReadOnlyList<UadpChunkFrame> chunks = await UadpTestUtilities.EncodeChunksAsync(
                message, context, maxNetworkMessageSize: 32, securityOverhead: 0,
                securityEnabled: false, fallbackSequenceNumber: 5).ConfigureAwait(false);
            Assert.That(chunks, Has.Count.GreaterThan(1));

            ReadOnlyMemory<byte>? result = null;
            for (int i = 0; i < chunks.Count; i++)
            {
                Assert.That(UadpDecoder.TryReadPrefix(chunks[i].Frame, out UadpPrefixInfo prefix), Is.True);
                result = InvokePrivate<ReadOnlyMemory<byte>?>(
                    connection,
                    "TryReassembleChunk",
                    chunks[i].Frame,
                    prefix);
                Assert.That(result.HasValue, Is.EqualTo(i == chunks.Count - 1));
            }

            // The rebuilt cleartext NetworkMessage decodes to the original.
            PubSubNetworkMessage? decoded = UadpDecoder.Decode(result!.Value, context);
            Assert.That(decoded, Is.Not.Null);
            Assert.That(decoded!.DataSetMessages, Has.Count.EqualTo(1));
            Assert.That(decoded.DataSetMessages[0].DataSetWriterId, Is.EqualTo((ushort)9));
            Assert.That(decoded.DataSetMessages[0].Fields[0].Value.TryGetValue(out ByteString value), Is.True);
            Assert.That(value.Span.ToArray(), Is.EqualTo(fieldBytes));
        }

        [Test]
        [TestSpec("7.2.4.4.3", Summary = "Inbound unwrap failures are recorded and dropped")]
        public async Task TryUnwrapInboundAsync_WhenSecurityWrapperRejects_ReturnsNullAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            UadpSecurityWrapper wrapHelper = CreateSecurityWrapper(acceptInbound: true);
            UadpSecurityWrapper failingWrapper = CreateSecurityWrapper(acceptInbound: false);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics,
                securityWrapper: failingWrapper);

            byte[] prefix = [0x40, 0x41];
            byte[] inner = [0x50, 0x51, 0x52];
            ReadOnlyMemory<byte> wrapped = await wrapHelper.WrapAsync(prefix, inner).ConfigureAwait(false);

            ReadOnlyMemory<byte>? result = await InvokePrivateAsync<ReadOnlyMemory<byte>?>(
                connection,
                "TryUnwrapInboundAsync",
                wrapped,
                prefix.Length,
                PublisherId.FromUInt16(1),
                (ushort)1,
                MessageSecurityMode.None,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(result, Is.Null);
            Assert.That(
                diagnostics.Read(PubSubDiagnosticsCounterKind.SignatureErrors),
                Is.EqualTo(1));
        }

        [Test]
        [TestSpec("7.2.4.4.3", Summary = "Security wrapper failures on encode are surfaced and recorded")]
        public async Task EncodeAndWrapUadpAsync_WhenWrapperThrows_RecordsDiagnosticAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            UadpSecurityWrapper throwingWrapper = CreateSecurityWrapper(throwOnCurrentKey: true);
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>(),
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics,
                securityWrapper: throwingWrapper);
            var context = new PubSubNetworkMessageContext(
                ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create()),
                new DataSetMetaDataRegistry(),
                diagnostics,
                TimeProvider.System);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await InvokePrivateAsync(
                    connection,
                    "EncodeAndWrapUadpAsync",
                    new UadpNetworkMessage(),
                    context,
                    null,
                    null,
                    CancellationToken.None).ConfigureAwait(false));

            Assert.That(
                diagnostics.Read(PubSubDiagnosticsCounterKind.EncryptionErrors),
                Is.EqualTo(1));
        }

        [Test]
        [TestSpec("SA-ACT-03", Summary = "Out-of-policy Action response address is rejected on topic transports")]
        public async Task TryRespondToActionRequest_WithOutOfPolicyResponseAddress_DropsResponseAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            var encoder = new StubEncoder(Profiles.PubSubUdpUadpTransport, "\t"u8.ToArray());
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics);
            var transport = new SpyTopicTransport();
            SetPrivateField(connection, "m_transport", transport);

            bool handlerInvoked = false;
            connection.RegisterActionHandler(
                new PubSubActionTarget { DataSetWriterId = 5, ActionTargetId = 3 },
                new DelegatePubSubActionHandler((_, _) =>
                {
                    handlerInvoked = true;
                    return new ValueTask<PubSubActionHandlerResult>(
                        new PubSubActionHandlerResult { StatusCode = StatusCodes.Good });
                }),
                allowUnsecured: true);

            var request = new UadpActionRequestMessage
            {
                DataSetWriterId = 5,
                ActionTargetId = 3,
                RequestId = 1,
                ResponseAddress = "attacker/evil/topic"
            };

            await InvokePrivateAsync(
                connection,
                "TryRespondToActionRequestAsync",
                request,
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(handlerInvoked, Is.False);
                Assert.That(transport.SentPayloads, Is.Empty);
                Assert.That(
                    diagnostics.Read(PubSubDiagnosticsCounterKind.SecurityTokenErrors),
                    Is.EqualTo(1));
            });
        }

        [Test]
        [TestSpec("SA-ACT-03", Summary = "In-policy Action response address is honored on topic transports")]
        public async Task TryRespondToActionRequest_WithInPolicyResponseAddress_SendsResponseAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            var encoder = new StubEncoder(Profiles.PubSubUdpUadpTransport, "\t"u8.ToArray());
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics);
            var transport = new SpyTopicTransport();
            SetPrivateField(connection, "m_transport", transport);

            connection.RegisterActionHandler(
                new PubSubActionTarget { DataSetWriterId = 5, ActionTargetId = 3 },
                new DelegatePubSubActionHandler((_, _) =>
                    new ValueTask<PubSubActionHandlerResult>(
                        new PubSubActionHandlerResult { StatusCode = StatusCodes.Good })),
                allowUnsecured: true,
                responseAddressPolicy: PubSubResponseAddressPolicy.Matching("responses/*"));

            var request = new UadpActionRequestMessage
            {
                DataSetWriterId = 5,
                ActionTargetId = 3,
                RequestId = 1,
                ResponseAddress = "responses/writer5"
            };

            await InvokePrivateAsync(
                connection,
                "TryRespondToActionRequestAsync",
                request,
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(transport.SentTopics, Has.Count.EqualTo(1));
                Assert.That(transport.SentTopics[0], Is.EqualTo("responses/writer5"));
                Assert.That(
                    diagnostics.Read(PubSubDiagnosticsCounterKind.SecurityTokenErrors),
                    Is.Zero);
            });
        }

        [Test]
        [TestSpec("SA-ACT-03", Summary = "Datagram Action round-trips ignore the response address policy")]
        public async Task TryRespondToActionRequest_OnDatagramTransport_SendsRegardlessOfAddressAsync()
        {
            var diagnostics = new PubSubDiagnostics(PubSubDiagnosticsLevel.High);
            var encoder = new StubEncoder(Profiles.PubSubUdpUadpTransport, "\t"u8.ToArray());
            await using PubSubConnection connection = CreateConnection(
                Profiles.PubSubUdpUadpTransport,
                new Dictionary<string, INetworkMessageEncoder>
                {
                    [Profiles.PubSubUdpUadpTransport] = encoder
                },
                new Dictionary<string, INetworkMessageDecoder>(),
                diagnostics: diagnostics);
            var transport = new SpyTransport();
            SetPrivateField(connection, "m_transport", transport);

            connection.RegisterActionHandler(
                new PubSubActionTarget { DataSetWriterId = 5, ActionTargetId = 3 },
                new DelegatePubSubActionHandler((_, _) =>
                    new ValueTask<PubSubActionHandlerResult>(
                        new PubSubActionHandlerResult { StatusCode = StatusCodes.Good })),
                allowUnsecured: true);

            var request = new UadpActionRequestMessage
            {
                DataSetWriterId = 5,
                ActionTargetId = 3,
                RequestId = 1,
                ResponseAddress = "any/address/ignored-by-udp"
            };

            await InvokePrivateAsync(
                connection,
                "TryRespondToActionRequestAsync",
                request,
                CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(transport.SentPayloads, Has.Count.EqualTo(1));
                Assert.That(
                    diagnostics.Read(PubSubDiagnosticsCounterKind.SecurityTokenErrors),
                    Is.Zero);
            });
        }

        private static PubSubConnection CreateConnection(
            string transportProfileUri,
            IReadOnlyDictionary<string, INetworkMessageEncoder> encoders,
            IReadOnlyDictionary<string, INetworkMessageDecoder> decoders,
            int maxNetworkMessageSize = 0,
            PubSubDiagnostics? diagnostics = null,
            IDataSetMetaDataRegistry? registry = null,
            UadpSecurityWrapper? securityWrapper = null,
            ArrayOf<ReaderGroup> readerGroups = default,
            WriterGroup[]? writerGroups = null,
            IPubSubActivationCoordinator? coordinator = null,
            IPubSubNonceRangeStore? nonceStore = null,
            IPubSubActivationFenceProvider? fences = null)
        {
            return new PubSubConnection(
                new PubSubConnectionDataType
                {
                    Name = "private-tests",
                    TransportProfileUri = transportProfileUri
                },
                new StubTransportFactory(),
                encoders,
                decoders,
                writerGroups ?? Array.Empty<WriterGroup>(),
                readerGroups,
                registry ?? new DataSetMetaDataRegistry(),
                diagnostics ?? new PubSubDiagnostics(PubSubDiagnosticsLevel.High),
                NUnitTelemetryContext.Create(),
                TimeProvider.System,
                securityWrapper,
                UadpSecurityWrapOptions.SignAndEncrypt,
                maxNetworkMessageSize,
                MessageSecurityMode.None,
                scheduler: null,
                coordinator,
                writerCheckpointStore: null,
                unauthenticatedMetaDataLimits: null,
                nonceStore,
                fences);
        }

        private static ReaderGroup NewWildcardReaderGroup()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var reader = new DataSetReader(
                new DataSetReaderDataType { Name = "any-publisher" },
                new Moq.Mock<ISubscribedDataSetSink>().Object,
                telemetry,
                TimeProvider.System);
            return new ReaderGroup(
                new ReaderGroupDataType { Name = "rg" },
                new[] { reader },
                telemetry);
        }

        private static UadpSecurityWrapper CreateSecurityWrapper(
            bool acceptInbound = true,
            bool throwOnCurrentKey = false)
        {
            return new UadpSecurityWrapper(
                new FakeSecurityPolicy(),
                new FakeKeyProvider(acceptInbound, throwOnCurrentKey),
                new FakeNonceProvider(),
                new FakeTokenWindow(acceptInbound),
                NUnitTelemetryContext.Create());
        }

        private static T InvokePrivate<T>(object instance, string methodName, params object?[] arguments)
        {
            MethodInfo method = GetMethod(instance.GetType(), methodName, arguments.Length);
            object? result = method.Invoke(instance, arguments);
            return (T)result!;
        }

        private static async Task InvokePrivateAsync(object instance, string methodName, params object?[] arguments)
        {
            MethodInfo method = GetMethod(instance.GetType(), methodName, arguments.Length);
            object? result = method.Invoke(instance, arguments);
            await AwaitResultAsync(result).ConfigureAwait(false);
        }

        private static async Task<T> InvokePrivateAsync<T>(object instance, string methodName, params object?[] arguments)
        {
            MethodInfo method = GetMethod(instance.GetType(), methodName, arguments.Length);
            object? result = method.Invoke(instance, arguments);
            object? awaited = await AwaitResultAsync(result).ConfigureAwait(false);
            return awaited is null ? default! : (T)awaited;
        }

        private static async Task<object?> AwaitResultAsync(object? result)
        {
            if (result is null)
            {
                return null;
            }

            if (result is Task task)
            {
                await task.ConfigureAwait(false);
                PropertyInfo? property = task.GetType().GetProperty("Result");
                return property?.GetValue(task);
            }

            Type resultType = result.GetType();
            if (resultType == typeof(ValueTask))
            {
                await ((ValueTask)result).ConfigureAwait(false);
                return null;
            }

            if (resultType.IsGenericType &&
                resultType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                dynamic dynamicValueTask = result;
                return await dynamicValueTask.AsTask().ConfigureAwait(false);
            }

            return result;
        }

#pragma warning disable RCS1213 // Reflection helper overload kept for private-method tests that do not disambiguate arity.
        private static MethodInfo GetMethod(Type type, string methodName)
        {
            return GetMethod(type, methodName, parameterCount: -1);
        }
#pragma warning restore RCS1213

        private static MethodInfo GetMethod(Type type, string methodName, int parameterCount)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            if (parameterCount < 0)
            {
                return type.GetMethod(methodName, flags)
                    ?? throw new MissingMethodException(type.FullName, methodName);
            }

            MethodInfo[] candidates = Array.FindAll(
                type.GetMethods(flags),
                m => m.Name == methodName && m.GetParameters().Length == parameterCount);
            return candidates.Length switch
            {
                1 => candidates[0],
                0 => throw new MissingMethodException(type.FullName, methodName),
                _ => throw new AmbiguousMatchException(
                    $"Multiple '{methodName}' overloads take {parameterCount} parameters.")
            };
        }

        private static void SetPrivateField(object instance, string fieldName, object? value)
        {
            instance.GetType()
                .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(instance, value);
        }

        private sealed class StubTransportFactory : IPubSubTransportFactory
        {
            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public IPubSubTransport Create(
                PubSubConnectionDataType connection,
                ITelemetryContext telemetry,
                TimeProvider timeProvider)
            {
                return new SpyTransport();
            }
        }

        private sealed class SpyTransport : IPubSubTransport
        {
            private readonly IReadOnlyList<PubSubTransportFrame> m_frames;

            public SpyTransport(IReadOnlyList<PubSubTransportFrame>? frames = null)
            {
                m_frames = frames ?? [];
            }

            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public PubSubTransportDirection Direction => PubSubTransportDirection.SendReceive;

            public bool IsConnected => true;

            public List<ReadOnlyMemory<byte>> SentPayloads { get; } = [];

            public event EventHandler<PubSubTransportStateChangedEventArgs>? StateChanged
            {
                add { }
                remove { }
            }

            public ValueTask OpenAsync(CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask SendAsync(
                ReadOnlyMemory<byte> payload,
                string? topic = null,
                CancellationToken cancellationToken = default)
            {
                SentPayloads.Add(payload.ToArray());
                return default;
            }

            public async IAsyncEnumerable<PubSubTransportFrame> ReceiveAsync(
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                foreach (PubSubTransportFrame frame in m_frames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return frame;
                    await Task.Yield();
                }
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }
        }

        private sealed class SpyTopicTransport : IPubSubTransport, IPubSubTopicProvider
        {
            public string TransportProfileUri => Profiles.PubSubMqttUadpTransport;

            public PubSubTransportDirection Direction => PubSubTransportDirection.SendReceive;

            public bool IsConnected => true;

            public List<ReadOnlyMemory<byte>> SentPayloads { get; } = [];

            public List<string> SentTopics { get; } = [];

            public event EventHandler<PubSubTransportStateChangedEventArgs>? StateChanged
            {
                add { }
                remove { }
            }

            public string BuildMetaDataTopic(
                PublisherId publisherId,
                ushort writerGroupId,
                ushort dataSetWriterId)
            {
                return $"metadata/{writerGroupId}/{dataSetWriterId}";
            }

            public string BuildDataTopic(
                PublisherId publisherId,
                WriterGroupDataType writerGroup,
                ushort? dataSetWriterId)
            {
                return "data";
            }

            public string BuildDiscoveryTopic(PublisherId publisherId, string messageTypeSegment)
            {
                return $"discovery/{messageTypeSegment}";
            }

            public ValueTask OpenAsync(CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask SendAsync(
                ReadOnlyMemory<byte> payload,
                string? topic = null,
                CancellationToken cancellationToken = default)
            {
                if (topic is null)
                {
                    throw new ArgumentException("Topic is required.", nameof(topic));
                }
                SentPayloads.Add(payload.ToArray());
                SentTopics.Add(topic);
                return default;
            }

            public async IAsyncEnumerable<PubSubTransportFrame> ReceiveAsync(
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask.ConfigureAwait(false);
                yield break;
            }

            public ValueTask DisposeAsync()
            {
                return default;
            }
        }

        private sealed class StubEncoder : INetworkMessageEncoder
        {
            private readonly ReadOnlyMemory<byte> m_payload;

            public StubEncoder(string transportProfileUri, ReadOnlyMemory<byte> payload)
            {
                TransportProfileUri = transportProfileUri;
                m_payload = payload;
            }

            public string TransportProfileUri { get; }

            public int EstimatedHeaderOverhead => 0;

            public int EncodeCallCount { get; private set; }

            public ValueTask<ReadOnlyMemory<byte>> EncodeAsync(
                PubSubNetworkMessage networkMessage,
                PubSubNetworkMessageContext context,
                CancellationToken cancellationToken = default)
            {
                EncodeCallCount++;
                return new ValueTask<ReadOnlyMemory<byte>>(m_payload);
            }
        }

        private sealed class StubDecoder : INetworkMessageDecoder
        {
            private readonly Func<ReadOnlyMemory<byte>, PubSubNetworkMessageContext, CancellationToken, PubSubNetworkMessage?> m_decode;

            public StubDecoder(
                string transportProfileUri,
                Func<ReadOnlyMemory<byte>, PubSubNetworkMessageContext, CancellationToken, PubSubNetworkMessage?> decode)
            {
                TransportProfileUri = transportProfileUri;
                m_decode = decode;
            }

            public string TransportProfileUri { get; }

            public ValueTask<PubSubNetworkMessage?> TryDecodeAsync(
                ReadOnlyMemory<byte> frame,
                PubSubNetworkMessageContext context,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<PubSubNetworkMessage?>(m_decode(frame, context, cancellationToken));
            }
        }

        private sealed class ThrowingRegistry : IDataSetMetaDataRegistry
        {
            public ArrayOf<DataSetMetaDataKey> Keys => [];

            public event EventHandler<DataSetMetaDataChangedEventArgs>? MetaDataChanged
            {
                add { }
                remove { }
            }

            public void Register(in DataSetMetaDataKey key, DataSetMetaDataType metaData)
            {
                throw new InvalidOperationException("expected");
            }

            public void Remove(in DataSetMetaDataKey key)
            {
            }

            public MetaDataMatchResult TryGet(in DataSetMetaDataKey key, out DataSetMetaDataType? metaData)
            {
                metaData = null;
                return MetaDataMatchResult.NotFound;
            }
        }

        private sealed record DummyNetworkMessage : PubSubNetworkMessage
        {
            public override string TransportProfileUri => Profiles.PubSubUdpUadpTransport;
        }

        private sealed class FakeSecurityPolicy : IPubSubSecurityPolicy
        {
            public string PolicyUri => "urn:test:policy";

            public int SigningKeyLength => 0;

            public int EncryptingKeyLength => 0;

            public int NonceLength => 0;

            public int SignatureLength => 0;

            public void Sign(
                ReadOnlySpan<byte> data,
                ReadOnlySpan<byte> signingKey,
                Span<byte> signature)
            {
            }

            public bool Verify(
                ReadOnlySpan<byte> data,
                ReadOnlySpan<byte> signature,
                ReadOnlySpan<byte> signingKey)
            {
                return true;
            }

            public void Encrypt(
                ReadOnlySpan<byte> plaintext,
                ReadOnlySpan<byte> encryptingKey,
                ReadOnlySpan<byte> nonce,
                Span<byte> ciphertext)
            {
                plaintext.CopyTo(ciphertext);
            }

            public void Decrypt(
                ReadOnlySpan<byte> ciphertext,
                ReadOnlySpan<byte> encryptingKey,
                ReadOnlySpan<byte> nonce,
                Span<byte> plaintext)
            {
                ciphertext.CopyTo(plaintext);
            }
        }

        private sealed class FakeKeyProvider : IPubSubSecurityKeyProvider
        {
            private readonly bool m_acceptInbound;
            private readonly bool m_throwOnCurrentKey;

            public FakeKeyProvider(bool acceptInbound, bool throwOnCurrentKey)
            {
                m_acceptInbound = acceptInbound;
                m_throwOnCurrentKey = throwOnCurrentKey;
            }

            public string SecurityGroupId => "group";

            public event EventHandler<PubSubKeyRotatedEventArgs>? KeyRotated
            {
                add { }
                remove { }
            }

            public ValueTask<PubSubSecurityKey> GetCurrentKeyAsync(
                CancellationToken cancellationToken = default)
            {
                if (m_throwOnCurrentKey)
                {
                    throw new InvalidOperationException("current key unavailable");
                }

                return new ValueTask<PubSubSecurityKey>(CreateKey());
            }

            public ValueTask<PubSubSecurityKey?> TryGetKeyAsync(
                uint tokenId,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<PubSubSecurityKey?>(
                    m_acceptInbound ? CreateKey() : null);
            }

            private static PubSubSecurityKey CreateKey()
            {
                return new PubSubSecurityKey(
                    1,
                    ByteString.Empty,
                    ByteString.Empty,
                    ByteString.Empty,
                    DateTimeUtc.From(DateTime.UtcNow),
                    TimeSpan.FromMinutes(1));
            }
        }

        private sealed class FakeNonceProvider : INonceProvider
        {
            public void GetNext(uint keyId, ReadOnlySpan<byte> keyNonce, Span<byte> buffer)
            {
                buffer.Clear();
            }
        }

        private sealed class FakeTokenWindow : ISecurityTokenWindow
        {
            private readonly bool m_accept;

            public FakeTokenWindow(bool accept)
            {
                m_accept = accept;
            }

            public bool TryAccept(uint tokenId, ulong sequenceNumber, ReadOnlySpan<byte> nonce)
            {
                return m_accept;
            }

            public void Reset()
            {
            }
        }
    }
}
