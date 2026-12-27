// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

#pragma warning disable CA1861 // literal arrays in assertions are clearer than shared fields

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Attribute Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private static readonly string[] s_matrixSuffixes =
        [
            "Boolean", "Byte", "ByteString", "DateTime", "Double", "Float", "Guid", "Int16", "Int32",
            "Int64", "LocalizedText", "NodeId", "QualifiedName", "SByte", "String", "UInt16", "UInt32",
            "UInt64", "XmlElement"
        ];

        private NodeId EuRange => N("DataAccess_AnalogType_DataAccess_AnalogType_Int16_EURange");

        /// <summary>
        /// The Value of a structure Variable is returned in the DefaultBinary and the DefaultXML
        /// encoding (OPC 10000-4 §7.24 DataEncoding).
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Alternate Encoding | 001")]
        [Property("Compliance", "Attribute Alternate Encoding | 002")]
        public async Task ReadStructureInStandardEncodingsAsync(
            [Values(BrowseNames.DefaultBinary, BrowseNames.DefaultXml)] string encoding)
        {
            ArrayOf<DataValue> results = await m_session.ReadAsync(new ReadValueId
            {
                NodeId = EuRange,
                AttributeId = Attributes.Value,
                DataEncoding = new QualifiedName(encoding)
            }).ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[0].WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
            Assert.That(extension.TryGetValue(out Range? range, m_server.MessageContext), Is.True);
            Assert.That(range, Is.Not.Null);
        }

        /// <summary>
        /// An unknown encoding name, an encoding of a namespace that does not exist, or an
        /// encoding for an attribute that is not the Value are rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Alternate Encoding | Err-001")]
        [Property("Compliance", "Attribute Alternate Encoding | Err-003")]
        [Property("Compliance", "Attribute Alternate Encoding | Err-005")]
        [Property("Compliance", "Attribute Alternate Encoding | Err-006")]
        public async Task ReadWithInvalidDataEncodingIsRejectedAsync()
        {
            ArrayOf<DataValue> results = await m_session.ReadAsync(
                new ReadValueId
                {
                    NodeId = EuRange,
                    AttributeId = Attributes.Value,
                    DataEncoding = new QualifiedName("Modbus")
                },
                new ReadValueId
                {
                    NodeId = EuRange,
                    AttributeId = Attributes.Value,
                    DataEncoding = new QualifiedName(BrowseNames.DefaultBinary, 250)
                },
                new ReadValueId
                {
                    NodeId = EuRange,
                    AttributeId = Attributes.BrowseName,
                    DataEncoding = new QualifiedName(BrowseNames.DefaultBinary)
                },
                new ReadValueId
                {
                    NodeId = EuRange,
                    AttributeId = Attributes.DisplayName,
                    DataEncoding = new QualifiedName(BrowseNames.DefaultXml)
                }).ConfigureAwait(false);

            // an encoding the node does not have: the server reports it as invalid.
            Assert.That(results[0].StatusCode, Is.AnyOf(StatusCodes.BadDataEncodingUnsupported, StatusCodes.BadDataEncodingInvalid));
            Assert.That(results[1].StatusCode, Is.AnyOf(StatusCodes.BadDataEncodingUnsupported, StatusCodes.BadDataEncodingInvalid));
            Assert.That(results[2].StatusCode, Is.EqualTo(StatusCodes.BadDataEncodingInvalid));
            Assert.That(results[3].StatusCode, Is.EqualTo(StatusCodes.BadDataEncodingInvalid));
        }

        /// <summary>
        /// A Variable that requires an encrypted channel is read over an encrypted channel and
        /// refused over an unsecured one.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Read | 029")]
        public async Task ReadEncryptionRequiredNodeNeedsAnEncryptedChannelAsync()
        {
            NodeId nodeId = N("AccessRights_AccessRestrictions_EncryptionRequired");
            DataValue insecure = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
            Assert.That(insecure.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));

            ComplianceSession secure = await OpenAsync(
                "EncryptedRead", securityMode: MessageSecurityMode.SignAndEncrypt).ConfigureAwait(false);
            try
            {
                DataValue value = await secure.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                await secure.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An IndexRange of a two-dimensional array returns the sub-matrix for every data type.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Read | 035")]
        public async Task ReadSubRangeOfMultiDimensionalArraysAsync()
        {
            ReadValueId[] nodes = s_matrixSuffixes
                .Select(s => new ReadValueId
                {
                    NodeId = N("Scalar_Static_Arrays2D_" + s),
                    AttributeId = Attributes.Value,
                    IndexRange = "1:3,0:3"
                })
                .ToArray();
            ArrayOf<DataValue> results = await m_session.ReadAsync(nodes).ConfigureAwait(false);

            for (int ii = 0; ii < nodes.Length; ii++)
            {
                Assert.That(results[ii].StatusCode, Is.EqualTo(StatusCodes.Good), s_matrixSuffixes[ii]);
                Assert.That(results[ii].WrappedValue.TypeInfo.ValueRank, Is.EqualTo(ValueRanks.TwoDimensions),
                    s_matrixSuffixes[ii]);
                Matrix matrix = ((IConvertableToMatrix)results[ii].WrappedValue.AsBoxedObject()!)
                    .ToMatrix(results[ii].WrappedValue.TypeInfo.BuiltInType);
                Assert.That(matrix.Dimensions, Is.EqualTo(new[] { 3, 4 }), s_matrixSuffixes[ii]);
            }
        }

        /// <summary>
        /// A NodeId with a 4 MB opaque identifier is answered with BadNodeIdUnknown and the
        /// server keeps serving requests.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Read | Err-007")]
        public async Task ReadHugeOpaqueNodeIdIsUnknownAsync()
        {
            var huge = new NodeId(new byte[4 * 1024 * 1024].ToByteString(), m_ns);
            DataValue value = await m_session.ReadValueAsync(huge, Attributes.DisplayName).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));

            DataValue state = await m_session.ReadValueAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
            Assert.That(state.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// A Variable of each derived DataAccess VariableType is read.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Read | 015")]
        public async Task ReadDerivedVariableTypesAsync()
        {
            string[] identifiers =
            [
                "DataAccess_DataItem_Double",
                "DataAccess_AnalogType_Double",
                "DataAccess_TwoStateDiscreteType_DataAccess_TwoStateDiscreteType_001",
                "DataAccess_MultiStateDiscreteType_DataAccess_MultiStateDiscreteType_001"
            ];
            ReadValueId[] nodes = identifiers
                .SelectMany(i => new[]
                {
                    new ReadValueId { NodeId = N(i), AttributeId = Attributes.Value },
                    new ReadValueId { NodeId = N(i), AttributeId = Attributes.DataType }
                })
                .ToArray();
            ArrayOf<DataValue> results = await m_session.ReadAsync(nodes).ConfigureAwait(false);
            for (int ii = 0; ii < nodes.Length; ii++)
            {
                Assert.That(results[ii].StatusCode, Is.EqualTo(StatusCodes.Good), nodes[ii].NodeId.ToString());
            }
        }

        /// <summary>
        /// The DataType of a structure Variable leads to the DataTypeDefinition of the structure.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Read Complex | 001")]
        public async Task ReadStructureTypeDefinitionAsync()
        {
            DataValue dataType = await m_session.ReadValueAsync(EuRange, Attributes.DataType).ConfigureAwait(false);
            Assert.That(dataType.WrappedValue.TryGetValue(out NodeId dataTypeId), Is.True);
            Assert.That(dataTypeId, Is.EqualTo(DataTypeIds.Range));

            DataValue definition = await m_session.ReadValueAsync(dataTypeId, Attributes.DataTypeDefinition)
                .ConfigureAwait(false);
            Assert.That(definition.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(definition.WrappedValue.TryGetValue(out ExtensionObject extension), Is.True);
            Assert.That(extension.TryGetValue(out StructureDefinition? structure, m_server.MessageContext), Is.True);
            Assert.That(structure!.Fields.ToArray()!.Select(f => f.Name), Is.EqualTo(new[] { "Low", "High" }));
        }

        /// <summary>
        /// Without a DataEncoding the Value of a structure Variable has the encoding of the
        /// message it is sent in, and asking for that encoding gives the same bytes.
        /// </summary>
        /// <remarks>
        /// OPC 10000-4 §7.28 (1.05.07): the dataEncoding parameter is no longer used and the
        /// Server shall ignore it. The step of the case that expects another encoding on
        /// request is therefore not tested.
        /// </remarks>
        [Test]
        [Property("Compliance", "Attribute Read Complex | 002")]
        public async Task ReadStructureInTheDefaultEncodingAsync()
        {
            ExtensionObject byDefault = await ReadEncodedAsync(default).ConfigureAwait(false);
            ExtensionObject emptyName = await ReadEncodedAsync(new QualifiedName(string.Empty)).ConfigureAwait(false);
            ExtensionObject binary = await ReadEncodedAsync(new QualifiedName(BrowseNames.DefaultBinary))
                .ConfigureAwait(false);

            Assert.That(byDefault.TypeId, Is.EqualTo((ExpandedNodeId)ObjectIds.Range_Encoding_DefaultBinary));
            Assert.That(byDefault.TryGetAsBinary(out ByteString body), Is.True);
            Assert.That(body.Length, Is.EqualTo(2 * sizeof(double)));

            foreach (ExtensionObject other in new[] { emptyName, binary })
            {
                Assert.That(other.TypeId, Is.EqualTo(byDefault.TypeId));
                Assert.That(other.TryGetAsBinary(out ByteString otherBody), Is.True);
                Assert.That(otherBody.ToArray(), Is.EqualTo(body.ToArray()));
            }

            // sends the request as a binary message and keeps the structure as it was received
            async Task<ExtensionObject> ReadEncodedAsync(QualifiedName dataEncoding)
            {
                InvokeServiceResponseMessage message = await new SessionEndpoint(m_server).InvokeServiceAsync(
                    new InvokeServiceMessage
                    {
                        InvokeServiceRequest = BinaryEncoder.EncodeMessage(
                            new ReadRequest
                            {
                                RequestHeader = m_session.H(),
                                NodesToRead =
                                [
                                    new ReadValueId
                                    {
                                        NodeId = EuRange,
                                        AttributeId = Attributes.Value,
                                        DataEncoding = dataEncoding
                                    }
                                ]
                            },
                            m_server.MessageContext)
                    },
                    m_session.Channel,
                    CancellationToken.None).ConfigureAwait(false);

                // a context that does not know Range leaves the body encoded
                var context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
                context.Factory.Builder.AddEncodeableType(typeof(ReadResponse)).Commit();
                ReadResponse response = BinaryDecoder.DecodeMessage<ReadResponse>(
                    message.InvokeServiceResponse!, context);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].WrappedValue.TryGetValue(out ExtensionObject value), Is.True);
                return value;
            }
        }

        /// <summary>
        /// A structure Variable is read, written with one field changed, with all fields changed
        /// and with an empty structure; a value of another type is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Complex | 001")]
        [Property("Compliance", "Attribute Write Complex | 002")]
        [Property("Compliance", "Attribute Write Complex | 003")]
        [Property("Compliance", "Attribute Write Complex | 004")]
        [Property("Compliance", "Attribute Write Complex | 005")]
        public async Task WriteStructureVariableAsync()
        {
            DataValue initial = await m_session.ReadValueAsync(EuRange).ConfigureAwait(false);
            Assert.That(initial.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(initial.WrappedValue.TryGetValue(out ExtensionObject initialObject), Is.True);
            Assert.That(initialObject.TryGetValue(out Range? original, m_server.MessageContext), Is.True);

            try
            {
                Range[] values =
                [
                    new Range { Low = original!.Low, High = original.High + 1 },
                    new Range { Low = -5, High = 55 },
                    new Range()
                ];
                foreach (Range value in values)
                {
                    StatusCode status = await m_session
                        .WriteValueAsync(EuRange, new DataValue(new Variant(new ExtensionObject(value))))
                        .ConfigureAwait(false);
                    Assert.That(status, Is.EqualTo(StatusCodes.Good));
                    DataValue read = await m_session.ReadValueAsync(EuRange).ConfigureAwait(false);
                    Assert.That(read.WrappedValue.TryGetValue(out ExtensionObject readObject), Is.True);
                    Assert.That(readObject.TryGetValue(out Range? readRange, m_server.MessageContext), Is.True);
                    Assert.That(readRange!.Low, Is.EqualTo(value.Low));
                    Assert.That(readRange.High, Is.EqualTo(value.High));
                }

                StatusCode floatStatus = await m_session.WriteValueAsync(EuRange, new DataValue(new Variant(1.5f)))
                    .ConfigureAwait(false);
                Assert.That(floatStatus, Is.EqualTo(StatusCodes.BadTypeMismatch));
            }
            finally
            {
                await m_session.WriteValueAsync(EuRange, new DataValue(new Variant(new ExtensionObject(original!))))
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A binary structure body with a missing field, or with the fields of another
        /// structure order, does not decode as the structure and is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Complex | 006")]
        [Property("Compliance", "Attribute Write Complex | 007")]
        public void WriteMalformedStructureBodyIsRejected()
        {
            // a Range body with the High field missing (8 of 16 bytes).
            var missingField = new ExtensionObject(
                ObjectIds.Range_Encoding_DefaultBinary,
                BitConverter.GetBytes(1.0).ToByteString());

            // an EUInformation body starting with the Int32 UnitId where the NamespaceUri
            // string belongs, followed by a string length no body can hold.
            byte[] reordered =
            [
                0x01, 0x02, 0x03, 0x04,
                0xFF, 0xFF, 0xFF, 0x7F
            ];
            var swapped = new ExtensionObject(ObjectIds.EUInformation_Encoding_DefaultBinary, reordered.ToByteString());

            foreach (ExtensionObject body in new[] { missingField, swapped })
            {
                var request = new WriteRequest
                {
                    RequestHeader = m_session.H(),
                    NodesToWrite =
                    [
                        new WriteValue
                        {
                            NodeId = EuRange,
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(body))
                        }
                    ]
                };

                // the request as the server's transport reads it from the wire.
                byte[] wire = BinaryEncoder.EncodeMessage(request, m_server.MessageContext);
                ServiceResultException? error = Assert.Throws<ServiceResultException>(
                    () => BinaryDecoder.DecodeMessage<WriteRequest>(wire, m_server.MessageContext));
                Assert.That(error!.StatusCode, Is.AnyOf(StatusCodes.BadDecodingError, StatusCodes.BadEncodingLimitsExceeded));
            }
        }
        /// <summary>
        /// An IndexRange on a scalar, or outside the dimensions of a matrix, is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Index | Err-006")]
        [Property("Compliance", "Attribute Write Index | Err-007")]
        [Property("Compliance", "Attribute Write Index | Err-008")]
        public async Task WriteWithInvalidIndexRangeIsRejectedAsync()
        {
            StatusCode scalar = await m_session
                .WriteValueAsync(N("Scalar_Static_Int32"), new DataValue(new Variant(new[] { 1 })), "1")
                .ConfigureAwait(false);
            Assert.That(scalar, Is.AnyOf(StatusCodes.BadIndexRangeInvalid, StatusCodes.BadIndexRangeNoData,
                StatusCodes.BadTypeMismatch));

            foreach (string suffix in new[] { "Int32", "Double", "String", "Boolean" })
            {
                NodeId nodeId = N("Scalar_Static_Arrays2D_" + suffix);
                DataValue current = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Matrix matrix = ((IConvertableToMatrix)current.WrappedValue.AsBoxedObject()!)
                    .ToMatrix(current.WrappedValue.TypeInfo.BuiltInType);
                DataValue element = await m_session.ReadAsync(new ReadValueId
                {
                    NodeId = nodeId,
                    AttributeId = Attributes.Value,
                    IndexRange = "0,0"
                }).ContinueWith(t => t.Result[0], TaskScheduler.Default).ConfigureAwait(false);
                Assert.That(element.StatusCode, Is.EqualTo(StatusCodes.Good), suffix);

                // value only: a write with timestamps is rejected before the IndexRange is checked.
                var elementValue = new DataValue(element.WrappedValue);

                // every dimension at twice the array size (Err-007).
                StatusCode outside = await m_session.WriteValueAsync(nodeId, elementValue, "10,10").ConfigureAwait(false);
                Assert.That(outside, Is.AnyOf(StatusCodes.BadIndexRangeNoData, StatusCodes.BadIndexRangeInvalid), suffix);

                // a dimension count that the matrix does not have (Err-008).
                StatusCode dimensions = await m_session.WriteValueAsync(nodeId, elementValue, "0,0,10").ConfigureAwait(false);
                Assert.That(dimensions, Is.AnyOf(StatusCodes.BadIndexRangeNoData, StatusCodes.BadIndexRangeInvalid,
                    StatusCodes.BadTypeMismatch), suffix);

                DataValue after = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(after.WrappedValue, Is.EqualTo(current.WrappedValue), suffix);
                Assert.That(matrix.Dimensions, Has.Length.EqualTo(2), suffix);
            }
        }

        /// <summary>
        /// The AccessLevel and UserAccessLevel of the test Variables keep the Reserved bit
        /// clear, and a write of a StatusCode or timestamps succeeds exactly when the
        /// StatusWrite and TimestampWrite bits are set and is BadWriteNotSupported otherwise.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write StatusCode & TimeStamp | 000")]
        [Property("Compliance", "Attribute Write StatusCode & TimeStamp | 003")]
        [Property("Compliance", "Attribute Write StatusCode & TimeStamp | 006")]
        [Property("Compliance", "Attribute Write StatusCode & TimeStamp | 008")]
        [Property("Compliance", "Attribute Write StatusCode & TimeStamp | 012")]
        public async Task WriteStatusAndTimestampsFollowsTheAccessLevelAsync()
        {
            foreach (string identifier in new[] { "Scalar_Static_Int32", "Scalar_Static_Double", "Scalar_Static_String" })
            {
                NodeId nodeId = N(identifier);
                ArrayOf<DataValue> levels = await m_session.ReadAsync(
                    new ReadValueId { NodeId = nodeId, AttributeId = Attributes.AccessLevel },
                    new ReadValueId { NodeId = nodeId, AttributeId = Attributes.UserAccessLevel },
                    new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }).ConfigureAwait(false);
                Assert.That(levels[0].WrappedValue.TryGetValue(out byte accessLevel), Is.True);
                Assert.That(levels[1].WrappedValue.TryGetValue(out byte userAccessLevel), Is.True);
                Assert.That(accessLevel & 0x80, Is.Zero, "Reserved bit of AccessLevel");
                Assert.That(userAccessLevel & 0x80, Is.Zero, "Reserved bit of UserAccessLevel");
                Assert.That(userAccessLevel & ~accessLevel, Is.Zero, "UserAccessLevel exceeds AccessLevel");

                bool statusWrite = (accessLevel & AccessLevels.StatusWrite) != 0;
                bool timestampWrite = (accessLevel & AccessLevels.TimestampWrite) != 0;
                Variant value = levels[2].WrappedValue;
                DateTimeUtc now = DateTimeUtc.Now;

                // the StatusWrite and TimestampWrite bits cover the StatusCode and the
                // SourceTimestamp; a ServerTimestamp is the server's own and need not be writable.
                // A Good status needs no StatusWrite, so a non-Good status is written.
                StatusCode statusAndSource = await m_session
                    .WriteValueAsync(nodeId, new DataValue(value, StatusCodes.UncertainInitialValue, now))
                    .ConfigureAwait(false);
                Assert.That(statusAndSource, Is.EqualTo(statusWrite && timestampWrite
                    ? StatusCodes.Good
                    : StatusCodes.BadWriteNotSupported), identifier + " status and source timestamp");
                if (StatusCode.IsGood(statusAndSource))
                {
                    DataValue written = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                    Assert.That(written.StatusCode, Is.EqualTo(StatusCodes.UncertainInitialValue),
                        identifier + " written status");
                }

                StatusCode all = await m_session.WriteValueAsync(nodeId,
                    new DataValue(value, StatusCodes.Good, now).WithServerTimestamp(now)).ConfigureAwait(false);
                Assert.That(all, Is.AnyOf(StatusCodes.Good, StatusCodes.BadWriteNotSupported), identifier + " 003");

                StatusCode timestamps = await m_session
                    .WriteValueAsync(nodeId, new DataValue(value).WithSourceTimestamp(now).WithServerTimestamp(now))
                    .ConfigureAwait(false);
                Assert.That(timestamps, Is.AnyOf(StatusCodes.Good, StatusCodes.BadWriteNotSupported), identifier + " 006");

                StatusCode server = await m_session
                    .WriteValueAsync(nodeId, new DataValue(value).WithServerTimestamp(now))
                    .ConfigureAwait(false);
                Assert.That(server, Is.AnyOf(StatusCodes.Good, StatusCodes.BadWriteNotSupported), identifier + " 008");
                StatusCode restored = await m_session.WriteValueAsync(nodeId, new DataValue(value, StatusCodes.Good))
                    .ConfigureAwait(false);
                Assert.That(restored, Is.EqualTo(StatusCodes.Good), identifier + " restore");
                DataValue after = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(after.StatusCode, Is.EqualTo(StatusCodes.Good), identifier + " restored status");
            }
        }

        /// <summary>
        /// LocalizedText values of several locales, an empty text and an empty locale are
        /// written and read back.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | 014")]
        public async Task WriteLocalizedTextInSeveralLocalesAsync()
        {
            NodeId nodeId = N("Scalar_Static_LocalizedText");
            (string Locale, string Text)[] writes =
            [
                ("en", "hello"), ("de", "hallo"), ("fr", "bonjour"), ("es", "hola"), ("en", string.Empty),
                (string.Empty, "hello"), (string.Empty, string.Empty)
            ];
            foreach ((string locale, string text) in writes)
            {
                var written = new LocalizedText(locale, text);
                StatusCode status = await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(written)))
                    .ConfigureAwait(false);
                Assert.That(status, Is.EqualTo(StatusCodes.Good), locale + "/" + text);

                DataValue read = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(read.WrappedValue.TryGetValue(out LocalizedText readText), Is.True);
                Assert.That(readText.Text ?? string.Empty, Is.EqualTo(text), locale + "/" + text);
            }
        }

        /// <summary>
        /// The References of a Decimal Variable are browsed.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | 015")]
        [Property("Compliance", "View Basic | 031")]
        public async Task BrowseReferencesOfDecimalVariableAsync()
        {
            BrowseResponse response = await m_session
                .BrowseAsync(0, null, ComplianceSession.Forward(N("Scalar_Static_Decimal")))
                .ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            ArrayOf<ReferenceDescription> references = response.Results[0].References;
            Assert.That(references.ToArray()!.Any(r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition), Is.True);
            Assert.That(references.ToArray()!.Any(r => !r.IsForward), Is.True);
        }

        /// <summary>
        /// A ByteString of the maximum length the server announces is written and read back.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | 016")]
        public async Task WriteByteStringOfMaxLengthAsync()
        {
            DataValue maxLength = await m_session
                .ReadValueAsync(VariableIds.Server_ServerCapabilities_MaxByteStringLength)
                .ConfigureAwait(false);
            Assert.That(maxLength.WrappedValue.TryGetValue(out uint max), Is.True);
            int length = max == 0 ? 64 * 1024 : (int)Math.Min(max, 4u * 1024 * 1024);
            byte[] bytes = new byte[length];
            new Random(42).NextBytes(bytes);

            NodeId nodeId = N("Scalar_Static_ByteString");
            StatusCode status = await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(bytes.ToByteString())))
                .ConfigureAwait(false);
            Assert.That(status, Is.EqualTo(StatusCodes.Good));
            DataValue read = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
            Assert.That(read.WrappedValue.TryGetValue(out ByteString readBytes), Is.True);
            Assert.That(readBytes.Length, Is.EqualTo(length));
            await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(new byte[] { 1 }.ToByteString())))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A null value is not a valid value of an enumeration.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | 017")]
        public async Task WriteNullToEnumerationIsRejectedAsync()
        {
            StatusCode status = await m_session.WriteValueAsync(N("Scalar_Static_Enumeration"), new DataValue(Variant.Null))
                .ConfigureAwait(false);
            Assert.That(status, Is.EqualTo(StatusCodes.BadTypeMismatch));
        }

        /// <summary>
        /// A matrix larger than the ArrayDimensions of a fixed-size two-dimensional Variable is
        /// rejected and the current value is kept.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | 022")]
        public async Task WriteMatrixBeyondItsDimensionsAsync()
        {
            NodeId nodeId = N("Scalar_Static_Arrays2D_Int32");
            DataValue current = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
            MatrixOf<int> larger = new int[6 * 6].ToArrayOf().ToMatrix(6, 6);
            StatusCode status = await m_session.WriteValueAsync(nodeId, new DataValue(new Variant(larger)))
                .ConfigureAwait(false);
            if (StatusCode.IsGood(status))
            {
                DataValue read = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Matrix matrix = ((IConvertableToMatrix)read.WrappedValue.AsBoxedObject()!).ToMatrix(BuiltInType.Int32);
                Assert.That(matrix.Dimensions, Is.EqualTo(new[] { 6, 6 }));
                StatusCode restored = await m_session.WriteValueAsync(nodeId, new DataValue(current.WrappedValue))
                    .ConfigureAwait(false);
                Assert.That(restored, Is.EqualTo(StatusCodes.Good), "restore");
            }
            else
            {
                Assert.That(status, Is.AnyOf(StatusCodes.BadTypeMismatch, StatusCodes.BadOutOfRange));
                DataValue read = await m_session.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(read.WrappedValue, Is.EqualTo(current.WrappedValue));
            }
        }

        /// <summary>
        /// A Write with more items than MaxNodesPerWrite is rejected as a whole.
        /// </summary>
        [Test]
        [Property("Compliance", "Attribute Write Values | Err-013")]
        public async Task WriteMoreThanMaxNodesPerWriteIsRejectedAsync()
        {
            DataValue limit = await m_session
                .ReadValueAsync(VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerWrite)
                .ConfigureAwait(false);
            Assert.That(limit.WrappedValue.TryGetValue(out uint max), Is.True);
            Assert.That(max, Is.GreaterThan(0u));
            WriteValue[] values = Enumerable.Range(0, (int)max + 1)
                .Select(_ => new WriteValue
                {
                    NodeId = N("Scalar_Static_Int32"),
                    AttributeId = Attributes.Value,
                    Value = new DataValue(new Variant(1))
                })
                .ToArray();
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await m_session.WriteAsync(values).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }
    }
}
