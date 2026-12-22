// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.DataSets;
using Opc.Ua.PubSub.Diagnostics;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Uadp;
using Opc.Ua.PubSub.Groups;
using Opc.Ua.PubSub.Security;
using Opc.Ua.PubSub.Transports;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// Options of the publisher configuration that the CTT generates in
    /// <c>ConfigurePubSubTest()</c> / <c>GenerateConnections()</c> of
    /// <c>library/PubSub/PubSubUtilities.js</c> for the UADP Publisher
    /// conformance units.
    /// </summary>
    internal sealed record CttUadpPublisherOptions
    {
        /// <summary>WriterGroup SecurityMode (CTT setting MaximumSupportedSecurityMode).</summary>
        public MessageSecurityMode SecurityMode { get; init; } = MessageSecurityMode.None;

        /// <summary>
        /// PublisherId type: UInt16 or UInt64 (CTT setting Preferred PublisherId
        /// Type), or Byte, which needs no ExtendedFlags1 (PublisherId 7).
        /// </summary>
        public BuiltInType PublisherIdType { get; init; } = BuiltInType.UInt64;

        /// <summary>WriterGroup MaxNetworkMessageSize (4096, or Chunking_MaxNetworkMessageSize).</summary>
        public uint MaxNetworkMessageSize { get; init; } = 4096;

        /// <summary>WriterGroup DataSetOrdering.</summary>
        public DataSetOrderingType DataSetOrdering { get; init; } = DataSetOrderingType.AscendingWriterId;

        /// <summary>MaxDataSetMessagesPerNetworkMessage of the Defined Ordering CU (0 = unlimited).</summary>
        public int MaxDataSetMessagesPerNetworkMessage { get; init; }

        /// <summary>Limits the test DataSets to the first N (0 = all eleven).</summary>
        public int DataSetCount { get; init; }

        /// <summary>Limits the test DataSets to these names (null = all).</summary>
        public IReadOnlyList<string>? DataSetNames { get; init; }

        /// <summary>Reverses the DataSetWriter order in the configuration.</summary>
        public bool ReverseWriterOrder { get; init; }

        /// <summary>
        /// Leaves the NetworkMessageNumber and DataSetOffset of every writer
        /// unassigned (0) and adds the PayloadHeader, so the publisher
        /// distributes the DataSetMessages by size.
        /// </summary>
        public bool UnassignedNetworkMessageNumbers { get; init; }

        /// <summary>
        /// Added to the NetworkMessageNumbers configured for
        /// <see cref="DataSetOrderingType.AscendingWriterIdSingle"/>.
        /// </summary>
        public int NetworkMessageNumberOffset { get; init; }

        /// <summary>Leaves the NetworkMessageNumber out of the GroupHeader.</summary>
        public bool OmitNetworkMessageNumber { get; init; }

        /// <summary>MaxStringLength of the String fields (0 = the CTT default of 20); RawData pads to it.</summary>
        public uint MaxStringLength { get; init; }

        /// <summary>Sends the DataSetMessages without a DataSetMessageSequenceNumber.</summary>
        public bool OmitDataSetMessageSequenceNumber { get; init; }

        /// <summary>Gives every DataSet its own DataSetClassId and sends it in the NetworkMessage header.</summary>
        public bool DistinctDataSetClassIds { get; init; }

        /// <summary>Encoder the application registers instead of the standard one (null = standard).</summary>
        public INetworkMessageEncoder? Encoder { get; init; }

        /// <summary>Uses a transport that builds broker topics (like MQTT) and records them.</summary>
        public bool TopicTransport { get; init; }
    }

    /// <summary>
    /// Runs a <see cref="PubSubApplication"/> as the UADP Publisher under test
    /// with the configuration the CTT uploads to a server for the CUs
    /// "PubSub Publisher UADP Periodic Fixed Settings", "UADP chunking" and
    /// "UADP Defined Ordering", and records every frame it hands to the UDP
    /// transport. The publish cycles are driven explicitly so a test can
    /// collect any number of NetworkMessages without wall-clock waits.
    /// </summary>
    internal sealed class CttUadpPublisherHarness : IAsyncDisposable
    {
        public const string SecurityGroupId = "CttGeneratedSecurityGroup_1";
        public const uint SecurityTokenId = 1;
        public const ushort WriterGroupId = 1;
        public const ulong PublisherIdValue = 32020;
        public const int DefaultStringSize = 20;
        public const uint GroupVersion = 739_929_600;

        private readonly IPubSubApplication m_application;
        private readonly WriterGroup m_writerGroup;
        private readonly RecordingTransportFactory m_factory;
        private readonly PubSubSecurityKeyRing? m_keyRing;

        private CttUadpPublisherHarness(
            IPubSubApplication application,
            WriterGroup writerGroup,
            RecordingTransportFactory factory,
            PubSubSecurityKeyRing? keyRing,
            PubSubConfigurationDataType configuration,
            IReadOnlyList<CttTestDataSet> dataSets,
            byte[] signingKey,
            byte[] encryptingKey,
            byte[] keyNonce)
        {
            m_application = application;
            m_writerGroup = writerGroup;
            m_factory = factory;
            m_keyRing = keyRing;
            Configuration = configuration;
            DataSets = dataSets;
            SigningKey = signingKey;
            EncryptingKey = encryptingKey;
            KeyNonce = keyNonce;
        }

        /// <summary>The PubSubConfiguration uploaded to the publisher.</summary>
        public PubSubConfigurationDataType Configuration { get; }

        /// <summary>The writer group configuration.</summary>
        public WriterGroupDataType WriterGroupConfiguration => Configuration.Connections[0].WriterGroups[0];

        /// <summary>The test DataSets in DataSetWriterId order (writer i+1 publishes DataSets[i]).</summary>
        public IReadOnlyList<CttTestDataSet> DataSets { get; }

        /// <summary>Signing key of SecurityTokenId 1 (what GetSecurityKeys returns first).</summary>
        public byte[] SigningKey { get; }

        /// <summary>Encrypting key of SecurityTokenId 1.</summary>
        public byte[] EncryptingKey { get; }

        /// <summary>KeyNonce of SecurityTokenId 1.</summary>
        public byte[] KeyNonce { get; }

        public static async Task<CttUadpPublisherHarness> StartAsync(CttUadpPublisherOptions options)
        {
            List<CttTestDataSet> dataSets = CttTestDataSet.CreateAll();
            if (options.DataSetCount > 0)
            {
                dataSets = dataSets.Take(options.DataSetCount).ToList();
            }
            if (options.DataSetNames is not null)
            {
                dataSets = dataSets.Where(d => options.DataSetNames.Contains(d.Name)).ToList();
            }

            var writers = new List<DataSetWriterDataType>();
            bool secured = options.SecurityMode > MessageSecurityMode.None;
            if (options.MaxStringLength > 0)
            {
                foreach (CttTestDataSet dataSet in dataSets)
                {
                    foreach (FieldMetaData field in dataSet.MetaData.Fields)
                    {
                        if (field.BuiltInType == (byte)BuiltInType.String)
                        {
                            field.MaxStringLength = options.MaxStringLength;
                        }
                    }
                }
            }
            int publisherIdSize = options.PublisherIdType == BuiltInType.UInt16 ? 2 : 8;
            // The CTT computes the offsets for a UInt64 PublisherId: 2 flag
            // bytes + 8 PublisherId + 11 GroupHeader = 21, plus a 14 byte
            // SecurityHeader = 35.
            int headerSize = 2 + publisherIdSize + 11 + (secured ? 14 : 0);
            int dataSetOffset = headerSize;
            for (int index = 0; index < dataSets.Count; index++)
            {
                ushort networkMessageNumber = 0;
                if (options.DataSetOrdering == DataSetOrderingType.AscendingWriterId)
                {
                    networkMessageNumber = 1;
                    if (options.UnassignedNetworkMessageNumbers)
                    {
                        networkMessageNumber = 0;
                    }
                    else if (options.MaxDataSetMessagesPerNetworkMessage > 0)
                    {
                        if (index % options.MaxDataSetMessagesPerNetworkMessage == 0)
                        {
                            dataSetOffset = headerSize;
                        }
                        networkMessageNumber = (ushort)((index / options.MaxDataSetMessagesPerNetworkMessage) + 1);
                    }
                }
                else if (options.DataSetOrdering == DataSetOrderingType.AscendingWriterIdSingle)
                {
                    dataSetOffset = headerSize;
                    networkMessageNumber = options.UnassignedNetworkMessageNumbers
                        ? (ushort)0
                        : unchecked((ushort)(options.NetworkMessageNumberOffset + index + 1));
                }
                if (options.UnassignedNetworkMessageNumbers)
                {
                    dataSetOffset = 0;
                }
                if (options.DistinctDataSetClassIds)
                {
                    dataSets[index].MetaData.DataSetClassId = new Uuid(Guid.NewGuid());
                }

                writers.Add(new DataSetWriterDataType
                {
                    Name = dataSets[index].Name,
                    DataSetWriterId = (ushort)(index + 1),
                    DataSetName = "CTT_PubDS_" + dataSets[index].Name,
                    Enabled = true,
                    KeyFrameCount = 1,
                    DataSetFieldContentMask = (uint)DataSetFieldContentMask.RawData,
                    MessageSettings = new ExtensionObject(new UadpDataSetWriterMessageDataType
                    {
                        ConfiguredSize = 0,
                        DataSetMessageContentMask = (uint)(
                            UadpDataSetMessageContentMask.Status |
                            (options.OmitDataSetMessageSequenceNumber
                                ? UadpDataSetMessageContentMask.None
                                : UadpDataSetMessageContentMask.SequenceNumber)),
                        DataSetOffset = (ushort)dataSetOffset,
                        NetworkMessageNumber = networkMessageNumber
                    })
                });
                if (!options.UnassignedNetworkMessageNumbers)
                {
                    dataSetOffset += 5 + dataSets[index].RawSize;
                }
            }
            if (options.ReverseWriterOrder)
            {
                writers.Reverse();
            }

            var writerGroup = new WriterGroupDataType
            {
                Name = "CttGeneratedWriterGroup_1",
                Enabled = true,
                WriterGroupId = WriterGroupId,
                PublishingInterval = 100,
                KeepAliveTime = 1000,
                MaxNetworkMessageSize = options.MaxNetworkMessageSize,
                HeaderLayoutUri = "http://opcfoundation.org/UA/PubSub-Layouts/UADP-Periodic-Fixed",
                SecurityMode = secured ? options.SecurityMode : MessageSecurityMode.None,
                SecurityGroupId = secured ? SecurityGroupId : string.Empty,
                MessageSettings = new ExtensionObject(new UadpWriterGroupMessageDataType
                {
                    DataSetOrdering = options.DataSetOrdering,
                    GroupVersion = GroupVersion,
                    NetworkMessageContentMask = (uint)(
                        UadpNetworkMessageContentMask.PublisherId |
                        UadpNetworkMessageContentMask.GroupHeader |
                        UadpNetworkMessageContentMask.WriterGroupId |
                        UadpNetworkMessageContentMask.GroupVersion |
                        (options.OmitNetworkMessageNumber
                            ? UadpNetworkMessageContentMask.None
                            : UadpNetworkMessageContentMask.NetworkMessageNumber) |
                        UadpNetworkMessageContentMask.SequenceNumber |
                        (options.UnassignedNetworkMessageNumbers
                            ? UadpNetworkMessageContentMask.PayloadHeader
                            : UadpNetworkMessageContentMask.None) |
                        (options.DistinctDataSetClassIds
                            ? UadpNetworkMessageContentMask.DataSetClassId
                            : UadpNetworkMessageContentMask.None)),
                    PublishingOffset = new ArrayOf<double>(new[] { -1.0 }),
                    SamplingOffset = -1
                }),
                TransportSettings = new ExtensionObject(new DatagramWriterGroupTransport2DataType
                {
                    Address = new ExtensionObject(new NetworkAddressUrlDataType
                    {
                        NetworkInterface = string.Empty,
                        Url = string.Empty
                    })
                }),
                DataSetWriters = new ArrayOf<DataSetWriterDataType>(writers.ToArray())
            };
            if (secured)
            {
                writerGroup.SecurityKeyServices = new ArrayOf<EndpointDescription>(new[]
                {
                    new EndpointDescription { EndpointUrl = "opc.tcp://localhost:4840/SecurityKeyService" }
                });
            }

            var connection = new PubSubConnectionDataType
            {
                Name = "CTTGeneratedConnection",
                Enabled = true,
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                PublisherId = options.PublisherIdType switch
                {
                    BuiltInType.Byte => new Variant((byte)7),
                    BuiltInType.UInt16 => new Variant((ushort)PublisherIdValue),
                    _ => new Variant(PublisherIdValue)
                },
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    NetworkInterface = string.Empty,
                    Url = "opc.udp://239.0.0.42:4842"
                }),
                TransportSettings = new ExtensionObject(new DatagramConnectionTransportDataType()),
                WriterGroups = new ArrayOf<WriterGroupDataType>(new[] { writerGroup })
            };

            var publishedDataSets = dataSets
                .Select(ds => new PublishedDataSetDataType
                {
                    Name = "CTT_PubDS_" + ds.Name,
                    DataSetMetaData = ds.MetaData
                })
                .ToArray();

            var configuration = new PubSubConfigurationDataType
            {
                Enabled = true,
                Connections = new ArrayOf<PubSubConnectionDataType>(new[] { connection }),
                PublishedDataSets = new ArrayOf<PublishedDataSetDataType>(publishedDataSets)
            };

            byte[] signingKey = Enumerable.Range(0, 32).Select(i => (byte)(0x10 + i)).ToArray();
            byte[] encryptingKey = Enumerable.Range(0, 32).Select(i => (byte)(0x80 + i)).ToArray();
            byte[] keyNonce = [0xA1, 0xB2, 0xC3, 0xD4];

            var factory = new RecordingTransportFactory(options.TopicTransport);
            var builder = new PubSubApplicationBuilder(NUnitTelemetryContext.Create())
                .WithApplicationId("ctt-uadp-publisher")
                // A fake clock keeps the scheduler quiet; the harness drives
                // every publish cycle itself.
                .WithTimeProvider(new FakeTimeProvider(DateTimeOffset.UtcNow))
                .UseConfiguration(configuration)
                .AddTransportFactory(factory);
            builder = options.Encoder is null
                ? builder.UseAllStandardEncoders()
                : builder.AddEncoder(options.Encoder).AddDecoder(new UadpDecoder());
            foreach (CttTestDataSet dataSet in dataSets)
            {
                builder.AddDataSetSource("CTT_PubDS_" + dataSet.Name, dataSet);
            }
            PubSubSecurityKeyRing? ring = null;
            if (secured)
            {
                ring = new PubSubSecurityKeyRing(SecurityGroupId);
                ring.SetCurrent(new PubSubSecurityKey(
                    SecurityTokenId,
                    ByteString.Create(signingKey),
                    ByteString.Create(encryptingKey),
                    ByteString.Create(keyNonce),
                    DateTimeUtc.From(DateTime.UtcNow),
                    TimeSpan.FromHours(1)));
                builder.AddSecurityKeyProvider(new StaticSecurityKeyProvider(SecurityGroupId, ring));
            }

            IPubSubApplication application = builder.Build();
            try
            {
                await application.StartAsync(CancellationToken.None).ConfigureAwait(false);
                var group = (WriterGroup)application.Connections[0].WriterGroups[0];
                var harness = new CttUadpPublisherHarness(
                    application, group, factory, ring, configuration, dataSets,
                    signingKey, encryptingKey, keyNonce);
                // Drop the DataSetMetaData announcements sent on start-up.
                factory.Transport?.Clear();
                return harness;
            }
            catch
            {
                await application.DisposeAsync().ConfigureAwait(false);
                ring?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Runs <paramref name="cycles"/> publishing cycles and returns the
        /// DataSet NetworkMessage frames they produced, in send order.
        /// </summary>
        public async Task<IReadOnlyList<byte[]>> CollectAsync(int cycles, int keepLast = int.MaxValue)
        {
            RecordingTransport transport = m_factory.Transport ??
                throw new InvalidOperationException("The publisher created no transport.");
            transport.Clear();
            transport.KeepLast = keepLast;
            for (int i = 0; i < cycles; i++)
            {
                await m_writerGroup.PublishOnceAsync(CancellationToken.None).ConfigureAwait(false);
            }
            return transport.Snapshot()
                .Where(UadpFrameDissector.IsDataSetNetworkMessage)
                .ToList();
        }

        /// <summary>Reads a diagnostics counter of the publisher.</summary>
        public long ReadCounter(PubSubDiagnosticsCounterKind kind)
        {
            return m_application.Diagnostics.Read(kind);
        }

        /// <summary>
        /// The topics of the frames <see cref="CollectAsync"/> recorded, in
        /// send order (all frames, not only the DataSet NetworkMessages).
        /// </summary>
        public IReadOnlyList<string?> Topics => m_factory.Transport?.SnapshotTopics() ?? [];

        /// <summary>The UADP message settings of a DataSetWriter configuration.</summary>
        public static UadpDataSetWriterMessageDataType UadpSettings(DataSetWriterDataType writer)
        {
            return writer.MessageSettings.TryGetValue(out UadpDataSetWriterMessageDataType? settings) && settings is not null
                ? settings
                : throw new InvalidOperationException("The DataSetWriter has no UADP message settings.");
        }

        public async ValueTask DisposeAsync()
        {
            await m_application.DisposeAsync().ConfigureAwait(false);
            m_keyRing?.Dispose();
        }

        private sealed class RecordingTransportFactory(bool topicTransport) : IPubSubTransportFactory
        {
            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public RecordingTransport? Transport { get; private set; }

            public IPubSubTransport Create(
                PubSubConnectionDataType connection,
                ITelemetryContext telemetry,
                TimeProvider timeProvider)
            {
                Transport = topicTransport ? new TopicRecordingTransport() : new RecordingTransport();
                return Transport;
            }
        }

        /// <summary>A recording transport that builds broker topics like the MQTT transport.</summary>
        private sealed class TopicRecordingTransport : RecordingTransport, IPubSubTopicProvider
        {
            public string BuildMetaDataTopic(PublisherId publisherId, ushort writerGroupId, ushort dataSetWriterId)
            {
                return $"ctt/{publisherId}/{writerGroupId}/{dataSetWriterId}/metadata";
            }

            public string BuildDataTopic(
                PublisherId publisherId,
                WriterGroupDataType writerGroup,
                ushort? dataSetWriterId)
            {
                return $"ctt/{publisherId}/{writerGroup.WriterGroupId}/data";
            }

            public string BuildDiscoveryTopic(PublisherId publisherId, string messageTypeSegment)
            {
                return $"ctt/{publisherId}/{messageTypeSegment}";
            }
        }

        private class RecordingTransport : IPubSubTransport
        {
            private readonly Lock m_lock = new();
            private readonly Queue<byte[]> m_frames = new();
            private readonly Queue<string?> m_topics = new();

            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public PubSubTransportDirection Direction => PubSubTransportDirection.Send;

            public bool IsConnected { get; private set; }

            public int KeepLast { get; set; } = int.MaxValue;

            public event EventHandler<PubSubTransportStateChangedEventArgs>? StateChanged
            {
                add { }
                remove { }
            }

            public void Clear()
            {
                lock (m_lock)
                {
                    m_frames.Clear();
                    m_topics.Clear();
                }
            }

            public byte[][] Snapshot()
            {
                lock (m_lock)
                {
                    return [.. m_frames];
                }
            }

            public string?[] SnapshotTopics()
            {
                lock (m_lock)
                {
                    return [.. m_topics];
                }
            }

            public ValueTask OpenAsync(CancellationToken cancellationToken = default)
            {
                IsConnected = true;
                return default;
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default)
            {
                IsConnected = false;
                return default;
            }

            public ValueTask SendAsync(
                ReadOnlyMemory<byte> payload,
                string? topic = null,
                CancellationToken cancellationToken = default)
            {
                lock (m_lock)
                {
                    m_frames.Enqueue(payload.ToArray());
                    m_topics.Enqueue(topic);
                    while (m_frames.Count > KeepLast)
                    {
                        m_frames.Dequeue();
                        m_topics.Dequeue();
                    }
                }
                return default;
            }

            public IAsyncEnumerable<PubSubTransportFrame> ReceiveAsync(
                CancellationToken cancellationToken = default)
            {
                return TestAsyncEnumerable.Empty<PubSubTransportFrame>();
            }

            public ValueTask DisposeAsync()
            {
                IsConnected = false;
                return default;
            }
        }
    }

    /// <summary>
    /// One test DataSet of <c>GenerateTestDataSetsFromSettings()</c>: a
    /// PublishedDataItems source whose fields read the static scalar
    /// variables of the server. Here the values live in memory and
    /// <see cref="Increment"/> plays the role of
    /// <c>IncrementValuesOfPublishedDataItems()</c>.
    /// </summary>
    internal sealed class CttTestDataSet : IPublishedDataSetSource
    {
        private readonly Lock m_lock = new();
        private readonly Variant[] m_values;

        private CttTestDataSet(string name, (string Name, BuiltInType Type)[] fields)
        {
            Name = name;
            Fields = fields;
            m_values = fields.Select(f => InitialValue(f.Type)).ToArray();
            MetaData = new DataSetMetaDataType
            {
                Name = "CTT_PubDS_" + name,
                Fields = new ArrayOf<FieldMetaData>(fields
                    .Select(f => new FieldMetaData
                    {
                        Name = f.Name,
                        BuiltInType = (byte)f.Type,
                        DataType = new NodeId((uint)f.Type),
                        ValueRank = ValueRanks.Scalar,
                        MaxStringLength = f.Type == BuiltInType.String
                            ? (uint)CttUadpPublisherHarness.DefaultStringSize
                            : 0,
                        DataSetFieldId = Uuid.NewUuid()
                    })
                    .ToArray()),
                ConfigurationVersion = new ConfigurationVersionDataType
                {
                    MajorVersion = 1,
                    MinorVersion = 1
                }
            };
            RawSize = fields.Sum(f => RawFieldSize(f.Type));
        }

        public string Name { get; }

        public (string Name, BuiltInType Type)[] Fields { get; }

        public DataSetMetaDataType MetaData { get; }

        /// <summary>Size of the RawData payload (calculateDataSetSizeByDataSetMetaData).</summary>
        public int RawSize { get; }

        public static List<CttTestDataSet> CreateAll()
        {
            static (string, BuiltInType)[] Pair(string name, BuiltInType type)
            {
                return [(name, type), (name + "_1", type)];
            }
            return
            [
                new CttTestDataSet("Floats", Pair("Float", BuiltInType.Float)),
                new CttTestDataSet("Doubles", Pair("Double", BuiltInType.Double)),
                new CttTestDataSet("Bytes", Pair("Byte", BuiltInType.Byte)),
                new CttTestDataSet("Strings", Pair("String", BuiltInType.String)),
                new CttTestDataSet("Int16s", Pair("Int16", BuiltInType.Int16)),
                new CttTestDataSet("Int32s", Pair("Int32", BuiltInType.Int32)),
                new CttTestDataSet("Int64s", Pair("Int64", BuiltInType.Int64)),
                new CttTestDataSet("UInt16s", Pair("UInt16", BuiltInType.UInt16)),
                new CttTestDataSet("UInt32s", Pair("UInt32", BuiltInType.UInt32)),
                new CttTestDataSet("UInt64s", Pair("UInt64", BuiltInType.UInt64)),
                new CttTestDataSet("MixedDataTypes",
                [
                    ("Byte", BuiltInType.Byte),
                    ("Float", BuiltInType.Float),
                    ("Double", BuiltInType.Double),
                    ("String", BuiltInType.String),
                    ("Int16", BuiltInType.Int16),
                    ("Int32", BuiltInType.Int32),
                    ("Int64", BuiltInType.Int64),
                    ("UInt16", BuiltInType.UInt16),
                    ("UInt32", BuiltInType.UInt32),
                    ("UInt64", BuiltInType.UInt64)
                ])
            ];
        }

        public static int RawFieldSize(BuiltInType type)
        {
            return type switch
            {
                BuiltInType.Boolean or BuiltInType.SByte or BuiltInType.Byte => 1,
                BuiltInType.Int16 or BuiltInType.UInt16 => 2,
                BuiltInType.Int32 or BuiltInType.UInt32 or BuiltInType.Float => 4,
                BuiltInType.Int64 or BuiltInType.UInt64 or BuiltInType.Double => 8,
                BuiltInType.String => CttUadpPublisherHarness.DefaultStringSize + 4,
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }

        /// <summary>The current field values.</summary>
        public Variant[] CurrentValues()
        {
            lock (m_lock)
            {
                return (Variant[])m_values.Clone();
            }
        }

        /// <summary>Changes every field value, like IncrementValuesOfPublishedDataItems().</summary>
        public void Increment()
        {
            lock (m_lock)
            {
                for (int i = 0; i < m_values.Length; i++)
                {
                    m_values[i] = Next(Fields[i].Type, m_values[i]);
                }
            }
        }

        public DataSetMetaDataType BuildMetaData()
        {
            return MetaData;
        }

        public ValueTask<PublishedDataSetSnapshot> SampleAsync(
            DataSetMetaDataType metaData,
            CancellationToken cancellationToken = default)
        {
            Variant[] values = CurrentValues();
            var fields = new DataSetField[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                fields[i] = new DataSetField
                {
                    Name = Fields[i].Name,
                    FieldIndex = i,
                    Value = values[i],
                    StatusCode = StatusCodes.Good,
                    Encoding = PubSubFieldEncoding.RawData
                };
            }
            return new ValueTask<PublishedDataSetSnapshot>(new PublishedDataSetSnapshot(
                MetaData.ConfigurationVersion,
                new ArrayOf<DataSetField>(fields),
                DateTimeUtc.From(DateTime.UtcNow)));
        }

        private static Variant InitialValue(BuiltInType type)
        {
            return type switch
            {
                BuiltInType.Byte => new Variant((byte)7),
                BuiltInType.Int16 => new Variant((short)-1234),
                BuiltInType.UInt16 => new Variant((ushort)4321),
                BuiltInType.Int32 => new Variant(-123456),
                BuiltInType.UInt32 => new Variant(654321u),
                BuiltInType.Int64 => new Variant(-9_876_543_210L),
                BuiltInType.UInt64 => new Variant(9_876_543_210UL),
                BuiltInType.Float => new Variant(1.5f),
                BuiltInType.Double => new Variant(-2.25),
                BuiltInType.String => new Variant("CTT"),
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }

        private static Variant Next(BuiltInType type, Variant value)
        {
            return type switch
            {
                BuiltInType.Byte => new Variant(unchecked((byte)((byte)value + 1))),
                BuiltInType.Int16 => new Variant(unchecked((short)((short)value + 1))),
                BuiltInType.UInt16 => new Variant(unchecked((ushort)((ushort)value + 1))),
                BuiltInType.Int32 => new Variant((int)value + 1),
                BuiltInType.UInt32 => new Variant((uint)value + 1),
                BuiltInType.Int64 => new Variant((long)value + 1),
                BuiltInType.UInt64 => new Variant((ulong)value + 1),
                BuiltInType.Float => new Variant((float)value + 1),
                BuiltInType.Double => new Variant((double)value + 1),
                BuiltInType.String => new Variant((string)value! + "+"),
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
            };
        }
    }
}
