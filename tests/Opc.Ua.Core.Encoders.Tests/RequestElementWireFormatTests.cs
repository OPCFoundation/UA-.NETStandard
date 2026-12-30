// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Xml;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Encoders.Tests
{
    /// <summary>
    /// <see cref="ReadValueId"/> and <see cref="WriteValue"/> are generated as value
    /// types. The encodings of the requests that carry them must stay byte for byte
    /// what the classes produced; the expected values were captured with the class
    /// versions.
    /// </summary>
    [TestFixture]
    [Category("Encoder")]
    [SetCulture("en-us")]
    [Parallelizable]
    public class RequestElementWireFormatTests
    {
        [Test]
        public void ReadBinaryEncodingIsUnchanged()
        {
            byte[] encoded = BinaryEncoder.EncodeMessage(CreateReadRequest(), CreateContext());
            Assert.That(CoreUtils.ToHexString(encoded), Is.EqualTo(kExpectedReadBinary));
        }

        [Test]
        public void ReadVerboseJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateReadRequest(), JsonEncoderOptions.Verbose), Is.EqualTo(kExpectedReadVerboseJson));
        }

        [Test]
        public void ReadCompactJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateReadRequest(), JsonEncoderOptions.Compact), Is.EqualTo(kExpectedReadCompactJson));
        }

        [Test]
        public void ReadXmlEncodingIsUnchanged()
        {
            Assert.That(EncodeXml(CreateReadRequest()), Is.EqualTo(kExpectedReadXml.Replace("\r\n", "\n", StringComparison.Ordinal)));
        }

        [Test]
        public void WriteBinaryEncodingIsUnchanged()
        {
            byte[] encoded = BinaryEncoder.EncodeMessage(CreateWriteRequest(), CreateContext());
            Assert.That(CoreUtils.ToHexString(encoded), Is.EqualTo(kExpectedWriteBinary));
        }

        [Test]
        public void WriteVerboseJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateWriteRequest(), JsonEncoderOptions.Verbose), Is.EqualTo(kExpectedWriteVerboseJson));
        }

        [Test]
        public void WriteCompactJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateWriteRequest(), JsonEncoderOptions.Compact), Is.EqualTo(kExpectedWriteCompactJson));
        }

        [Test]
        public void WriteXmlEncodingIsUnchanged()
        {
            Assert.That(EncodeXml(CreateWriteRequest()), Is.EqualTo(kExpectedWriteXml.Replace("\r\n", "\n", StringComparison.Ordinal)));
        }

        [Test]
        public void CreateMonitoredItemsBinaryEncodingIsUnchanged()
        {
            byte[] encoded = BinaryEncoder.EncodeMessage(CreateCreateMonitoredItemsRequest(), CreateContext());
            Assert.That(CoreUtils.ToHexString(encoded), Is.EqualTo(kExpectedCreateMonitoredItemsBinary));
        }

        [Test]
        public void CreateMonitoredItemsVerboseJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateCreateMonitoredItemsRequest(), JsonEncoderOptions.Verbose), Is.EqualTo(kExpectedCreateMonitoredItemsVerboseJson));
        }

        [Test]
        public void CreateMonitoredItemsCompactJsonEncodingIsUnchanged()
        {
            Assert.That(EncodeJson(CreateCreateMonitoredItemsRequest(), JsonEncoderOptions.Compact), Is.EqualTo(kExpectedCreateMonitoredItemsCompactJson));
        }

        [Test]
        public void CreateMonitoredItemsXmlEncodingIsUnchanged()
        {
            Assert.That(
                EncodeXml(CreateCreateMonitoredItemsRequest()),
                Is.EqualTo(kExpectedCreateMonitoredItemsXml.Replace("\r\n", "\n", StringComparison.Ordinal)));
        }

        [Test]
        public void BinaryRoundTripKeepsEveryElement()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest read = CreateReadRequest();
            WriteRequest write = CreateWriteRequest();
            CreateMonitoredItemsRequest create = CreateCreateMonitoredItemsRequest();

            ReadRequest decodedRead = BinaryDecoder.DecodeMessage<ReadRequest>(
                BinaryEncoder.EncodeMessage(read, context), context);
            WriteRequest decodedWrite = BinaryDecoder.DecodeMessage<WriteRequest>(
                BinaryEncoder.EncodeMessage(write, context), context);
            CreateMonitoredItemsRequest decodedCreate = BinaryDecoder.DecodeMessage<CreateMonitoredItemsRequest>(
                BinaryEncoder.EncodeMessage(create, context), context);

            Assert.Multiple(() =>
            {
                Assert.That(decodedRead.NodesToRead, Is.EqualTo(read.NodesToRead));
                Assert.That(decodedWrite.NodesToWrite, Is.EqualTo(write.NodesToWrite));
                Assert.That(decodedCreate.ItemsToCreate[0].ItemToMonitor, Is.EqualTo(create.ItemsToCreate[0].ItemToMonitor));
                Assert.That(decodedCreate.ItemsToCreate[1].ItemToMonitor, Is.EqualTo(create.ItemsToCreate[1].ItemToMonitor));
            });
        }

        [Test]
        public void JsonRoundTripKeepsEveryElement([Values] bool compact)
        {
            ServiceMessageContext context = CreateContext();
            JsonEncoderOptions options = compact ? JsonEncoderOptions.Compact : JsonEncoderOptions.Verbose;
            ReadRequest read = CreateReadRequest();
            WriteRequest write = CreateWriteRequest();

            // the decoder must fill each value type element in place, not a copy of it.
            using var readDecoder = new JsonDecoder(EncodeJson(read, options), context);
            ReadRequest decodedRead = readDecoder.ReadEncodeable<ReadRequest>("Message");
            using var writeDecoder = new JsonDecoder(EncodeJson(write, options), context);
            WriteRequest decodedWrite = writeDecoder.ReadEncodeable<WriteRequest>("Message");

            Assert.Multiple(() =>
            {
                Assert.That(decodedRead.NodesToRead, Is.EqualTo(read.NodesToRead));
                Assert.That(decodedWrite.NodesToWrite, Is.EqualTo(write.NodesToWrite));
            });
        }

        [Test]
        public void XmlRoundTripKeepsEveryElement()
        {
            ServiceMessageContext context = CreateContext();
            ReadRequest read = CreateReadRequest();
            WriteRequest write = CreateWriteRequest();

            ReadRequest decodedRead = DecodeXml<ReadRequest>(EncodeXml(read), context);
            WriteRequest decodedWrite = DecodeXml<WriteRequest>(EncodeXml(write), context);

            Assert.Multiple(() =>
            {
                Assert.That(decodedRead.NodesToRead, Is.EqualTo(read.NodesToRead));
                Assert.That(decodedWrite.NodesToWrite, Is.EqualTo(write.NodesToWrite));
            });
        }

        /// <summary>
        /// A missing element decodes to the all-default value, which validates like an
        /// element without a node id.
        /// </summary>
        [Test]
        public void DefaultElementIsEncodedAndRejectedByValidation()
        {
            ServiceMessageContext context = CreateContext();
            var request = new ReadRequest { NodesToRead = new ReadValueId[] { default } };
            var write = new WriteRequest { NodesToWrite = new WriteValue[] { default } };

            ReadRequest decoded = BinaryDecoder.DecodeMessage<ReadRequest>(
                BinaryEncoder.EncodeMessage(request, context), context);
            WriteRequest decodedWrite = BinaryDecoder.DecodeMessage<WriteRequest>(
                BinaryEncoder.EncodeMessage(write, context), context);

            Assert.Multiple(() =>
            {
                Assert.That(decoded.NodesToRead.Count, Is.EqualTo(1));
                Assert.That(
                    ReadValueId.Validate(decoded.NodesToRead[0])!.StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadNodeIdInvalid));
                Assert.That(decodedWrite.NodesToWrite.Count, Is.EqualTo(1));
                Assert.That(
                    WriteValue.Validate(decodedWrite.NodesToWrite[0])!.StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadNodeIdInvalid));
            });
        }

        [Test]
        public void ValidateParsesTheIndexRange()
        {
            var read = new ReadValueId { NodeId = new NodeId(1), AttributeId = Attributes.Value, IndexRange = "1:3" };
            var write = new WriteValue { NodeId = new NodeId(1), AttributeId = Attributes.Value, IndexRange = "2" };
            var invalid = new ReadValueId { NodeId = new NodeId(1), AttributeId = Attributes.Value, IndexRange = "3:1" };

            Assert.Multiple(() =>
            {
                Assert.That(ReadValueId.Validate(read, out NumericRange readRange), Is.Null);
                Assert.That(readRange, Is.EqualTo(NumericRange.Parse("1:3")));
                Assert.That(WriteValue.Validate(write, out NumericRange writeRange), Is.Null);
                Assert.That(writeRange, Is.EqualTo(NumericRange.Parse("2")));
                Assert.That(
                    ReadValueId.Validate(invalid, out NumericRange invalidRange)!.StatusCode,
                    Is.EqualTo((StatusCode)StatusCodes.BadIndexRangeInvalid));
                Assert.That(invalidRange, Is.Default);
            });
        }

        private static string EncodeJson<T>(T message, JsonEncoderOptions options)
            where T : IEncodeable, new()
        {
            using var encoder = new JsonEncoder(CreateContext(), options);
            encoder.WriteEncodeable("Message", message);
            return encoder.CloseAndReturnText();
        }

        private static string EncodeXml<T>(T message)
            where T : IEncodeable, new()
        {
            using var encoder = new XmlEncoder(CreateContext());
            encoder.PushNamespace(Namespaces.OpcUaXsd);
            encoder.WriteEncodeable("Message", message);
            encoder.PopNamespace();
            return encoder.CloseAndReturnText()!.Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        private static T DecodeXml<T>(string xml, IServiceMessageContext context)
            where T : IEncodeable, new()
        {
            // the encoder writes the message as the root element: wrap it so that
            // the decoder reads it as a field of the document element.
            using var stringReader = new StringReader(
                "<Root xmlns=\"" + Namespaces.OpcUaXsd + "\">" + xml + "</Root>");
            using var reader = XmlReader.Create(stringReader, CoreUtils.DefaultXmlReaderSettings());
            using var decoder = new XmlDecoder(null, reader, context);
            decoder.PushNamespace(Namespaces.OpcUaXsd);
            T result = decoder.ReadEncodeable<T>("Message");
            decoder.PopNamespace();
            return result;
        }

        private static ServiceMessageContext CreateContext()
        {
            return ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        private static ReadRequest CreateReadRequest()
        {
            return new ReadRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = 7 },
                MaxAge = 250,
                TimestampsToReturn = TimestampsToReturn.Both,
                NodesToRead = new ReadValueId[]
                {
                    new()
                    {
                        NodeId = new NodeId(2258),
                        AttributeId = Attributes.Value
                    },
                    new()
                    {
                        NodeId = new NodeId("Demo.Array", 2),
                        AttributeId = Attributes.Value,
                        IndexRange = "1:3",
                        DataEncoding = new QualifiedName("Default Binary")
                    },
                    // all fields at their initial value: written as an object, never as null.
                    new(),
                    new()
                    {
                        NodeId = new NodeId(Guid.Parse("8d3b1f7e-2f44-4b8e-9a4c-0b6f2a1c9e55"), 3),
                        AttributeId = Attributes.DisplayName
                    }
                }
            };
        }

        private static WriteRequest CreateWriteRequest()
        {
            var timestamp = new DateTimeUtc(new DateTime(2026, 10, 21, 8, 30, 15, DateTimeKind.Utc));
            return new WriteRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = 8 },
                NodesToWrite = new WriteValue[]
                {
                    new()
                    {
                        NodeId = new NodeId("Demo.Double", 2),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(42.5), StatusCodes.Good, timestamp, timestamp)
                    },
                    new()
                    {
                        NodeId = new NodeId(1001, 2),
                        AttributeId = Attributes.Value,
                        IndexRange = "2",
                        Value = new DataValue(new Variant(kSingleInt32))
                    },
                    // all fields at their initial value: written as an object, never as null.
                    new(),
                    new()
                    {
                        NodeId = new NodeId(1002, 2),
                        AttributeId = Attributes.Description,
                        Value = new DataValue(new Variant(new LocalizedText("en", "text")))
                    }
                }
            };
        }

        private static CreateMonitoredItemsRequest CreateCreateMonitoredItemsRequest()
        {
            return new CreateMonitoredItemsRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = 9 },
                SubscriptionId = 3,
                TimestampsToReturn = TimestampsToReturn.Source,
                ItemsToCreate = new MonitoredItemCreateRequest[]
                {
                    new()
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = new NodeId("Demo.Array", 2),
                            AttributeId = Attributes.Value,
                            IndexRange = "0:1"
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = 11,
                            SamplingInterval = 100,
                            QueueSize = 1,
                            DiscardOldest = true
                        }
                    },
                    // the item to monitor at its initial value.
                    new()
                }
            };
        }

        private static readonly int[] kSingleInt32 = [5];

        private const string kExpectedReadBinary =
            "01007702000000000000000000000700000000000000FFFFFFFF000000000000000000000000406F4002000000040000000100D2080D000000FFFFFFFF0000FFFFFFFF0302000A00000044656D6F2E41727261790D00000003000000313A3300000E00000044656661756C742042696E617279000000000000FFFFFFFF0000FFFFFFFF0403007E1F3B8D442F8E4B9A4C0B6F2A1C9E5504000000FFFFFFFF0000FFFFFFFF";

        private const string kExpectedReadVerboseJson =
            """
            {"Message":{"RequestHeader":{"AuthenticationToken":null,"Timestamp":null,"RequestHandle":7,"ReturnDiagnostics":0,"AuditEntryId":null,"TimeoutHint":0,"AdditionalHeader":null},"MaxAge":250,"TimestampsToReturn":"Both_2","NodesToRead":[{"NodeId":"i=2258","AttributeId":13,"IndexRange":null,"DataEncoding":null},{"NodeId":"ns=2;s=Demo.Array","AttributeId":13,"IndexRange":"1:3","DataEncoding":"Default Binary"},{"NodeId":null,"AttributeId":0,"IndexRange":null,"DataEncoding":null},{"NodeId":"ns=3;g=8d3b1f7e-2f44-4b8e-9a4c-0b6f2a1c9e55","AttributeId":4,"IndexRange":null,"DataEncoding":null}]}}
            """;

        private const string kExpectedReadCompactJson =
            """
            {"Message":{"RequestHeader":{"RequestHandle":7},"MaxAge":250,"TimestampsToReturn":2,"NodesToRead":[{"NodeId":"i=2258","AttributeId":13},{"NodeId":"ns=2;s=Demo.Array","AttributeId":13,"IndexRange":"1:3","DataEncoding":"Default Binary"},{},{"NodeId":"ns=3;g=8d3b1f7e-2f44-4b8e-9a4c-0b6f2a1c9e55","AttributeId":4}]}}
            """;

        private const string kExpectedReadXml =
            """
            <Message xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <RequestHeader>
                <Timestamp>0001-01-01T00:00:00Z</Timestamp>
                <RequestHandle>7</RequestHandle>
                <ReturnDiagnostics>0</ReturnDiagnostics>
                <TimeoutHint>0</TimeoutHint>
              </RequestHeader>
              <MaxAge>250</MaxAge>
              <TimestampsToReturn>Both_2</TimestampsToReturn>
              <NodesToRead>
                <ReadValueId>
                  <NodeId>
                    <Identifier>i=2258</Identifier>
                  </NodeId>
                  <AttributeId>13</AttributeId>
                </ReadValueId>
                <ReadValueId>
                  <NodeId>
                    <Identifier>ns=2;s=Demo.Array</Identifier>
                  </NodeId>
                  <AttributeId>13</AttributeId>
                  <IndexRange>1:3</IndexRange>
                  <DataEncoding>
                    <NamespaceIndex>0</NamespaceIndex>
                    <Name>Default Binary</Name>
                  </DataEncoding>
                </ReadValueId>
                <ReadValueId>
                  <AttributeId>0</AttributeId>
                </ReadValueId>
                <ReadValueId>
                  <NodeId>
                    <Identifier>ns=3;g=8d3b1f7e-2f44-4b8e-9a4c-0b6f2a1c9e55</Identifier>
                  </NodeId>
                  <AttributeId>4</AttributeId>
                </ReadValueId>
              </NodesToRead>
            </Message>
            """;

        private const string kExpectedWriteBinary =
            "0100A102000000000000000000000800000000000000FFFFFFFF00000000000000040000000302000B00000044656D6F2E446F75626C650D000000FFFFFFFF0D0B0000000000404540800580653661DD01800580653661DD010102E9030D000000010000003201860100000005000000000000000000FFFFFFFF000102EA0305000000FFFFFFFF01150302000000656E0400000074657874";

        private const string kExpectedWriteVerboseJson =
            """
            {"Message":{"RequestHeader":{"AuthenticationToken":null,"Timestamp":null,"RequestHandle":8,"ReturnDiagnostics":0,"AuditEntryId":null,"TimeoutHint":0,"AdditionalHeader":null},"NodesToWrite":[{"NodeId":"ns=2;s=Demo.Double","AttributeId":13,"IndexRange":null,"Value":{"UaType":11,"Value":42.5,"SourceTimestamp":"2026-10-21T08:30:15Z","ServerTimestamp":"2026-10-21T08:30:15Z"}},{"NodeId":"ns=2;i=1001","AttributeId":13,"IndexRange":"2","Value":{"UaType":6,"Value":[5]}},{"NodeId":null,"AttributeId":0,"IndexRange":null,"Value":{}},{"NodeId":"ns=2;i=1002","AttributeId":5,"IndexRange":null,"Value":{"UaType":21,"Value":{"Text":"text","Locale":"en"}}}]}}
            """;

        private const string kExpectedWriteCompactJson =
            """
            {"Message":{"RequestHeader":{"RequestHandle":8},"NodesToWrite":[{"NodeId":"ns=2;s=Demo.Double","AttributeId":13,"Value":{"UaType":11,"Value":42.5,"SourceTimestamp":"2026-10-21T08:30:15Z","ServerTimestamp":"2026-10-21T08:30:15Z"}},{"NodeId":"ns=2;i=1001","AttributeId":13,"IndexRange":"2","Value":{"UaType":6,"Value":[5]}},{"Value":{}},{"NodeId":"ns=2;i=1002","AttributeId":5,"Value":{"UaType":21,"Value":{"Text":"text","Locale":"en"}}}]}}
            """;

        private const string kExpectedWriteXml =
            """
            <Message xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <RequestHeader>
                <Timestamp>0001-01-01T00:00:00Z</Timestamp>
                <RequestHandle>8</RequestHandle>
                <ReturnDiagnostics>0</ReturnDiagnostics>
                <TimeoutHint>0</TimeoutHint>
              </RequestHeader>
              <NodesToWrite>
                <WriteValue>
                  <NodeId>
                    <Identifier>ns=2;s=Demo.Double</Identifier>
                  </NodeId>
                  <AttributeId>13</AttributeId>
                  <Value>
                    <Value>
                      <Value>
                        <Double>42.5</Double>
                      </Value>
                    </Value>
                    <StatusCode>
                      <Code>0</Code>
                    </StatusCode>
                    <SourceTimestamp>2026-10-21T08:30:15Z</SourceTimestamp>
                    <SourcePicoseconds>0</SourcePicoseconds>
                    <ServerTimestamp>2026-10-21T08:30:15Z</ServerTimestamp>
                    <ServerPicoseconds>0</ServerPicoseconds>
                  </Value>
                </WriteValue>
                <WriteValue>
                  <NodeId>
                    <Identifier>ns=2;i=1001</Identifier>
                  </NodeId>
                  <AttributeId>13</AttributeId>
                  <IndexRange>2</IndexRange>
                  <Value>
                    <Value>
                      <Value>
                        <ListOfInt32>
                          <Int32>5</Int32>
                        </ListOfInt32>
                      </Value>
                    </Value>
                    <StatusCode>
                      <Code>0</Code>
                    </StatusCode>
                    <SourceTimestamp>0001-01-01T00:00:00Z</SourceTimestamp>
                    <SourcePicoseconds>0</SourcePicoseconds>
                    <ServerTimestamp>0001-01-01T00:00:00Z</ServerTimestamp>
                    <ServerPicoseconds>0</ServerPicoseconds>
                  </Value>
                </WriteValue>
                <WriteValue>
                  <AttributeId>0</AttributeId>
                  <Value>
                    <Value>
                      <Value xsi:nil="true" />
                    </Value>
                    <StatusCode>
                      <Code>0</Code>
                    </StatusCode>
                    <SourceTimestamp>0001-01-01T00:00:00Z</SourceTimestamp>
                    <SourcePicoseconds>0</SourcePicoseconds>
                    <ServerTimestamp>0001-01-01T00:00:00Z</ServerTimestamp>
                    <ServerPicoseconds>0</ServerPicoseconds>
                  </Value>
                </WriteValue>
                <WriteValue>
                  <NodeId>
                    <Identifier>ns=2;i=1002</Identifier>
                  </NodeId>
                  <AttributeId>5</AttributeId>
                  <Value>
                    <Value>
                      <Value>
                        <LocalizedText>
                          <Locale>en</Locale>
                          <Text>text</Text>
                        </LocalizedText>
                      </Value>
                    </Value>
                    <StatusCode>
                      <Code>0</Code>
                    </StatusCode>
                    <SourceTimestamp>0001-01-01T00:00:00Z</SourceTimestamp>
                    <SourcePicoseconds>0</SourcePicoseconds>
                    <ServerTimestamp>0001-01-01T00:00:00Z</ServerTimestamp>
                    <ServerPicoseconds>0</ServerPicoseconds>
                  </Value>
                </WriteValue>
              </NodesToWrite>
            </Message>
            """;

        private const string kExpectedCreateMonitoredItemsBinary =
            "0100EF02000000000000000000000900000000000000FFFFFFFF000000000000000300000000000000020000000302000A00000044656D6F2E41727261790D00000003000000303A310000FFFFFFFF020000000B00000000000000000059400000000100000001000000000000FFFFFFFF0000FFFFFFFF000000000000000000000000000000000000000000000000";

        private const string kExpectedCreateMonitoredItemsVerboseJson =
            """
            {"Message":{"RequestHeader":{"AuthenticationToken":null,"Timestamp":null,"RequestHandle":9,"ReturnDiagnostics":0,"AuditEntryId":null,"TimeoutHint":0,"AdditionalHeader":null},"SubscriptionId":3,"TimestampsToReturn":"Source_0","ItemsToCreate":[{"ItemToMonitor":{"NodeId":"ns=2;s=Demo.Array","AttributeId":13,"IndexRange":"0:1","DataEncoding":null},"MonitoringMode":"Reporting_2","RequestedParameters":{"ClientHandle":11,"SamplingInterval":100,"Filter":null,"QueueSize":1,"DiscardOldest":true}},{"ItemToMonitor":{"NodeId":null,"AttributeId":0,"IndexRange":null,"DataEncoding":null},"MonitoringMode":"Disabled_0","RequestedParameters":{"ClientHandle":0,"SamplingInterval":0,"Filter":null,"QueueSize":0,"DiscardOldest":false}}]}}
            """;

        private const string kExpectedCreateMonitoredItemsCompactJson =
            """
            {"Message":{"RequestHeader":{"RequestHandle":9},"SubscriptionId":3,"TimestampsToReturn":0,"ItemsToCreate":[{"ItemToMonitor":{"NodeId":"ns=2;s=Demo.Array","AttributeId":13,"IndexRange":"0:1"},"MonitoringMode":2,"RequestedParameters":{"ClientHandle":11,"SamplingInterval":100,"QueueSize":1,"DiscardOldest":true}},{"ItemToMonitor":{},"MonitoringMode":0,"RequestedParameters":{}}]}}
            """;

        private const string kExpectedCreateMonitoredItemsXml =
            """
            <Message xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">
              <RequestHeader>
                <Timestamp>0001-01-01T00:00:00Z</Timestamp>
                <RequestHandle>9</RequestHandle>
                <ReturnDiagnostics>0</ReturnDiagnostics>
                <TimeoutHint>0</TimeoutHint>
              </RequestHeader>
              <SubscriptionId>3</SubscriptionId>
              <ItemsToCreate>
                <MonitoredItemCreateRequest>
                  <ItemToMonitor>
                    <NodeId>
                      <Identifier>ns=2;s=Demo.Array</Identifier>
                    </NodeId>
                    <AttributeId>13</AttributeId>
                    <IndexRange>0:1</IndexRange>
                  </ItemToMonitor>
                  <MonitoringMode>Reporting_2</MonitoringMode>
                  <RequestedParameters>
                    <ClientHandle>11</ClientHandle>
                    <SamplingInterval>100</SamplingInterval>
                    <QueueSize>1</QueueSize>
                    <DiscardOldest>true</DiscardOldest>
                  </RequestedParameters>
                </MonitoredItemCreateRequest>
                <MonitoredItemCreateRequest>
                  <ItemToMonitor>
                    <AttributeId>0</AttributeId>
                  </ItemToMonitor>
                  <RequestedParameters>
                    <ClientHandle>0</ClientHandle>
                    <SamplingInterval>0</SamplingInterval>
                    <QueueSize>0</QueueSize>
                    <DiscardOldest>false</DiscardOldest>
                  </RequestedParameters>
                </MonitoredItemCreateRequest>
              </ItemsToCreate>
            </Message>
            """;
    }
}
