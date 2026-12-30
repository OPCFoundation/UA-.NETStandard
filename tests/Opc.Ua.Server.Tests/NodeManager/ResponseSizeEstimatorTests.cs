// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using NUnit.Framework;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that the response size estimates are lower bounds of each encoding,
    /// so that a response byte budget equal to the message size limit refuses only
    /// responses the encoder refuses as well.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    public sealed class ResponseSizeEstimatorTests
    {
        /// <summary>
        /// Sizing must reject long strings before buffering them, without modifying shared encoder limits.
        /// </summary>
        [TestCase(0, 128)]
        [TestCase(8192, 128)]
        [TestCase(64, 64)]
        public void ResponseBudgetCapsStringQuotaWithoutChangingServer(int configured, int expected)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.MaxStringLength = configured;
            IServiceMessageContext bounded = ResponseSizeEstimator.BoundStrings(context, 128);
            Assert.That(bounded.MaxStringLength, Is.EqualTo(expected));
            Assert.That(context.MaxStringLength, Is.EqualTo(configured));
            Assert.That(bounded.NamespaceUris, Is.SameAs(context.NamespaceUris));
            Assert.That(bounded.ServerUris, Is.SameAs(context.ServerUris));
            var value = new DataValue(Variant.From(new string('a', expected + 1)));
            Assert.That(ResponseSizeEstimator.InlineCost(value, context, 128), Is.GreaterThan(128));
            var nested = new CallMethodResult { OutputArguments = [value.WrappedValue] };
            Assert.That(ResponseSizeEstimator.Measure(nested, context, 128), Is.GreaterThan(128));
        }

        // the arrays are test data, created once per test case.
#pragma warning disable CA1861
        private static IEnumerable<TestCaseData> Values()
        {
            yield return new TestCaseData(Variant.Null).SetName("Null");
            yield return new TestCaseData(new Variant(true)).SetName("Boolean");
            yield return new TestCaseData(new Variant((sbyte)-1)).SetName("SByte");
            yield return new TestCaseData(new Variant((byte)1)).SetName("Byte");
            yield return new TestCaseData(new Variant((short)-1)).SetName("Int16");
            yield return new TestCaseData(new Variant((ushort)1)).SetName("UInt16");
            yield return new TestCaseData(new Variant(-1)).SetName("Int32");
            yield return new TestCaseData(new Variant(1u)).SetName("UInt32");
            yield return new TestCaseData(new Variant(-1L)).SetName("Int64");
            yield return new TestCaseData(new Variant(1ul)).SetName("UInt64");
            yield return new TestCaseData(new Variant(1.5f)).SetName("Float");
            yield return new TestCaseData(new Variant(1.5)).SetName("Double");
            yield return new TestCaseData(new Variant(DateTimeUtc.Now)).SetName("DateTime");
            yield return new TestCaseData(new Variant(Uuid.NewUuid())).SetName("Guid");
            yield return new TestCaseData(new Variant((StatusCode)StatusCodes.BadNodeIdUnknown)).SetName("StatusCode");
            yield return new TestCaseData(new Variant("Ünïcode text")).SetName("String");
            yield return new TestCaseData(new Variant(new ByteString(new byte[300]))).SetName("ByteString");
            yield return new TestCaseData(new Variant(new NodeId("node", 2))).SetName("NodeId");
            yield return new TestCaseData(new Variant(new QualifiedName("name", 1))).SetName("QualifiedName");
            yield return new TestCaseData(new Variant((ArrayOf<bool>)new[] { true, false })).SetName("BooleanArray");
            yield return new TestCaseData(new Variant((ArrayOf<sbyte>)new sbyte[] { 1, 2 })).SetName("SByteArray");
            yield return new TestCaseData(new Variant((ArrayOf<byte>)new byte[] { 1, 2, 3 })).SetName("ByteArray");
            yield return new TestCaseData(new Variant((ArrayOf<short>)new short[] { 1, 2 })).SetName("Int16Array");
            yield return new TestCaseData(new Variant((ArrayOf<ushort>)new ushort[] { 1, 2 })).SetName("UInt16Array");
            yield return new TestCaseData(new Variant((ArrayOf<int>)new[] { 1, 2 })).SetName("Int32Array");
            yield return new TestCaseData(new Variant((ArrayOf<uint>)new uint[1000])).SetName("UInt32Array");
            yield return new TestCaseData(new Variant((ArrayOf<long>)new long[] { 1, 2 })).SetName("Int64Array");
            yield return new TestCaseData(new Variant((ArrayOf<ulong>)new ulong[] { 1, 2 })).SetName("UInt64Array");
            yield return new TestCaseData(new Variant((ArrayOf<float>)new[] { 1f, 2f })).SetName("FloatArray");
            yield return new TestCaseData(new Variant((ArrayOf<double>)new[] { 1d, 2d })).SetName("DoubleArray");
            yield return new TestCaseData(new Variant((ArrayOf<DateTimeUtc>)new[] { DateTimeUtc.Now })).SetName("DateTimeArray");
            yield return new TestCaseData(new Variant((ArrayOf<Uuid>)new[] { Uuid.NewUuid() })).SetName("GuidArray");
            yield return new TestCaseData(new Variant((ArrayOf<StatusCode>)new StatusCode[] { StatusCodes.Good })).SetName("StatusCodeArray");
            yield return new TestCaseData(new Variant((ArrayOf<string>)new[] { "a", null!, "ccc" })).SetName("StringArray");
            yield return new TestCaseData(new Variant((ArrayOf<ByteString>)new[] { new ByteString(new byte[10]), default })).SetName("ByteStringArray");
            yield return new TestCaseData(new Variant((ArrayOf<Variant>)new[] { new Variant(1), new Variant("x") })).SetName("VariantArray");
            yield return new TestCaseData(new Variant((ArrayOf<NodeId>)new[] { new NodeId(1u), new NodeId("n", 3) })).SetName("NodeIdArray");
            yield return new TestCaseData(new Variant((ArrayOf<QualifiedName>)new[] { new QualifiedName("q") })).SetName("QualifiedNameArray");
        }
#pragma warning restore CA1861

        /// <summary>
        /// Values that the JSON encoding writes in fewer bytes than the binary encoding, or
        /// leaves out.
        /// </summary>
        private static IEnumerable<TestCaseData> SmallJsonValues()
        {
            yield return new TestCaseData(new Variant(0d)).SetName("ZeroDouble");
            yield return new TestCaseData(new Variant(0ul)).SetName("ZeroUInt64");
            yield return new TestCaseData(new Variant(double.NaN)).SetName("NaN");
            yield return new TestCaseData(new Variant(string.Empty)).SetName("EmptyString");
            yield return new TestCaseData(new Variant((string)null!)).SetName("NullString");
            yield return new TestCaseData(new Variant(DateTimeUtc.MinValue)).SetName("MinDateTime");
            yield return new TestCaseData(new Variant(DateTimeUtc.MaxValue)).SetName("MaxDateTime");
            yield return new TestCaseData(new Variant(Uuid.Empty)).SetName("EmptyGuid");
            yield return new TestCaseData(new Variant(ByteString.Empty)).SetName("EmptyByteString");
            yield return new TestCaseData(new Variant(default(ByteString))).SetName("NullByteString");
            yield return new TestCaseData(new Variant(new ByteString(new byte[1]))).SetName("OneByte");
            yield return new TestCaseData(new Variant(NodeId.Null)).SetName("NullNodeId");
            yield return new TestCaseData(new Variant(new NodeId(1u))).SetName("SmallNodeId");
            yield return new TestCaseData(new Variant(new NodeId("n", 0))).SetName("SmallStringNodeId");
            yield return new TestCaseData(new Variant(new NodeId(new ByteString(new byte[1]), 0))).SetName("SmallOpaqueNodeId");
            yield return new TestCaseData(new Variant(new NodeId(new string('n', 1000), 2))).SetName("LongNodeId");
            yield return new TestCaseData(new Variant(ExpandedNodeId.Null)).SetName("NullExpandedNodeId");
            yield return new TestCaseData(new Variant(new ExpandedNodeId("n", 0))).SetName("SmallExpandedNodeId");
            yield return new TestCaseData(new Variant(LocalizedText.Null)).SetName("NullLocalizedText");
            yield return new TestCaseData(new Variant((StatusCode)StatusCodes.Good)).SetName("Good");
            yield return new TestCaseData(new Variant((ArrayOf<double>)new double[1000])).SetName("ZeroDoubles");
            yield return new TestCaseData(new Variant((ArrayOf<ulong>)new ulong[1000])).SetName("ZeroUInt64s");
            yield return new TestCaseData(new Variant((ArrayOf<bool>)new bool[1000])).SetName("Booleans");
            yield return new TestCaseData(new Variant((ArrayOf<Uuid>)new Uuid[10])).SetName("EmptyGuids");
            yield return new TestCaseData(new Variant((ArrayOf<DateTimeUtc>)new DateTimeUtc[10])).SetName("MinDateTimes");
            yield return new TestCaseData(new Variant((ArrayOf<string>)new[] { string.Empty, null! })).SetName("EmptyStrings");
            yield return new TestCaseData(new Variant((ArrayOf<ByteString>)new[] { ByteString.Empty, default })).SetName("EmptyByteStrings");
            yield return new TestCaseData(new Variant((ArrayOf<NodeId>)new NodeId[10])).SetName("NullNodeIds");
            yield return new TestCaseData(new Variant((ArrayOf<Variant>)new Variant[10])).SetName("NullVariants");
            yield return new TestCaseData(new Variant((ArrayOf<int>)Array.Empty<int>())).SetName("EmptyArray");
        }

        /// <summary>
        /// The estimates used for the other encodings are at most the JSON encodings, of a
        /// variant and of a data value, and at most the XML encoding.
        /// </summary>
        [TestCaseSource(nameof(Values))]
        [TestCaseSource(nameof(SmallJsonValues))]
        public void JsonEstimatesAreAtMostTheEncodings(Variant value)
        {
            var bare = new DataValue(value);
            var full = new DataValue(
                value,
                StatusCodes.BadNodeIdUnknown,
                sourceTimestamp: DateTimeUtc.Now,
                serverTimestamp: DateTimeUtc.Now);
            ArrayOf<Variant> outputs = new[] { value, value };
            var call = new CallMethodResult { OutputArguments = outputs };

            Assert.Multiple(() =>
            {
                foreach (JsonEncoderOptions options in s_jsonEncodings)
                {
                    long variantSize = GetJsonSize(options, encoder => encoder.WriteVariantArray("v", outputs));
                    // two elements, their brackets and separator, and the member name.
                    Assert.That((2 * JsonResponseSizeEstimator.Estimate(value)) + 7, Is.LessThanOrEqualTo(variantSize), options.Name);
                    foreach (DataValue dataValue in new[] { bare, full })
                    {
                        long size = GetJsonSize(options, encoder => encoder.WriteDataValue("v", dataValue)) - 4;
                        Assert.That(JsonResponseSizeEstimator.Estimate(dataValue), Is.LessThanOrEqualTo(size), options.Name);
                        Assert.That(
                            ResponseSizeEstimator.EstimateValue(dataValue, RequestEncoding.Json),
                            Is.GreaterThan(0).And.LessThanOrEqualTo(size),
                            options.Name);
                    }
                    Assert.That(
                        ResponseSizeEstimator.Estimate(outputs, RequestEncoding.Json),
                        Is.LessThanOrEqualTo(GetJsonSize(options, encoder => encoder.WriteEncodeable("v", call)) - 4),
                        options.Name);
                }
                // without the document and the elements of the result itself.
                Assert.That(
                    ResponseSizeEstimator.Estimate(outputs, RequestEncoding.Xml),
                    Is.LessThanOrEqualTo(GetXmlSize(call) - GetXmlSize(new CallMethodResult())),
                    "XML");
            });
        }

        /// <summary>
        /// The estimate of a browse result is at most its JSON encoding, whatever fields of
        /// the references the result mask selected.
        /// </summary>
        [Test]
        public void JsonBrowseResultEstimateIsAtMostTheEncoding()
        {
            var full = new ReferenceDescription
            {
                ReferenceTypeId = ReferenceTypeIds.HasSubtype,
                IsForward = true,
                NodeId = new NodeId(1u),
                BrowseName = new QualifiedName("Ünicode \"child\""),
                DisplayName = new LocalizedText("en", "Child node"),
                NodeClass = NodeClass.Object,
                TypeDefinition = ObjectTypeIds.BaseObjectType
            };
            var smallest = new ReferenceDescription { NodeId = new NodeId(1u), IsForward = false };

            foreach (JsonEncoderOptions options in s_jsonEncodings)
            {
                foreach (ArrayOf<ReferenceDescription> references in new ArrayOf<ReferenceDescription>[]
                {
                    default, new[] { full }, new[] { smallest }, new[] { full, smallest, new ReferenceDescription() }
                })
                {
                    var result = new BrowseResult { References = references };
                    Assert.That(
                        ResponseSizeEstimator.Estimate(references, RequestEncoding.Json),
                        Is.LessThanOrEqualTo(GetJsonSize(options, encoder => encoder.WriteEncodeable("v", result)) - 4),
                        options.Name);
                }
            }
            Assert.That(
                JsonResponseSizeEstimator.Estimate(smallest),
                Is.EqualTo(ResponseSizeEstimator.GetMinReferenceDescriptionSize(RequestEncoding.Json)));
            // the names count, so the bound is close to the size of a usual reference.
            Assert.That(
                JsonResponseSizeEstimator.Estimate(full),
                Is.GreaterThan(GetJsonSize(JsonEncoderOptions.Compact, encoder => encoder.WriteEncodeable("v", full)) * 0.75));
        }

        /// <summary>
        /// The identifier of a string NodeId counts, so that a long one is refused before it
        /// is encoded.
        /// </summary>
        [Test]
        public void JsonEstimateCountsTheIdentifierOfANodeId()
        {
            var nodeId = new NodeId(new string('n', 1000), 0);
            Assert.That(JsonResponseSizeEstimator.Estimate(new Variant(nodeId)), Is.GreaterThan(1000));
            Assert.That(JsonResponseSizeEstimator.Estimate(new Variant(new ExpandedNodeId(nodeId))), Is.GreaterThan(1000));
            ArrayOf<NodeId> nodeIds = new[] { nodeId, nodeId };
            Assert.That(JsonResponseSizeEstimator.Estimate(new Variant(nodeIds)), Is.GreaterThan(2000));
        }

        /// <summary>
        /// The counting writer refuses a buffer for a string that cannot fit the limit, and
        /// provides one for a string that may fit.
        /// </summary>
        [Test]
        public void CountingWriterRefusesABufferPastTheLimit()
        {
            var writer = new ResponseByteCountingWriter { Limit = 10_000 };
            Assert.That(writer.GetMemory(30_000).Length, Is.GreaterThanOrEqualTo(30_000));
            writer.Advance(9_000);
            Assert.That(writer.GetMemory(4096).Length, Is.GreaterThanOrEqualTo(4096));
            ServiceResultException buffer = Assert.Throws<ServiceResultException>(() => writer.GetMemory(30_000))!;
            Assert.That(buffer.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            ServiceResultException advance = Assert.Throws<ServiceResultException>(() => writer.Advance(1_001))!;
            Assert.That(advance.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// The page limit of a JSON HistoryRead does not leave out small values that are read
        /// without timestamps.
        /// </summary>
        [Test]
        public void JsonHistoryValueMinimumIsAValueWithoutTimestamps()
        {
            Assert.That(
                JsonResponseSizeEstimator.Estimate(new DataValue(new Variant(0))) + 1,
                Is.EqualTo(JsonResponseSizeEstimator.MinHistoryDataValueSize));
        }

        /// <summary>
        /// The framing a JSON HistoryRead reserves holds the response without its values, in
        /// both JSON encodings.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void JsonHistoryReadBudgetReservesTheFraming(bool isModified)
        {
            const int resultCount = 20;
            var results = new HistoryReadResult[resultCount];
            var diagnostics = new DiagnosticInfo[resultCount];
            for (int ii = 0; ii < resultCount; ii++)
            {
                results[ii] = new HistoryReadResult
                {
                    StatusCode = StatusCodes.UncertainDataSubNormal,
                    ContinuationPoint = ByteString.From(new byte[16]),
                    HistoryData = isModified
                        ? new ExtensionObject(new HistoryModifiedData { DataValues = [], ModificationInfos = [] })
                        : new ExtensionObject(new HistoryData { DataValues = [] })
                };
            }
            var response = new HistoryReadResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    Timestamp = DateTime.UtcNow,
                    RequestHandle = uint.MaxValue,
                    ServiceResult = StatusCodes.Good
                },
                Results = results,
                DiagnosticInfos = diagnostics
            };
            const int limit = 1024 * 1024;
            int budget = ResponseSizeEstimator.GetHistoryReadResponseBudget(
                limit,
                resultCount,
                returnsOperationDiagnostics: true,
                returnsModifiedValues: isModified,
                RequestEncoding.Json);

            foreach (JsonEncoderOptions options in s_jsonEncodings)
            {
                Assert.That(
                    limit - budget,
                    Is.GreaterThanOrEqualTo(GetJsonSize(options, encoder => encoder.EncodeMessage(response, response.TypeId))),
                    options.Name);
            }
            Assert.That(
                ResponseSizeEstimator.GetHistoryReadResponseBudget(100, 1, encoding: RequestEncoding.Json),
                Is.EqualTo(-1));
            Assert.That(
                ResponseSizeEstimator.GetHistoryReadResponseBudget(0, 1, encoding: RequestEncoding.Json),
                Is.Zero);
        }

        [TestCaseSource(nameof(Values))]
        public void VariantEstimateIsAtMostTheBinaryEncoding(Variant value)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var encoder = new BinaryEncoder(context);
            encoder.WriteVariant(null, value);
            int encoded = encoder.Close();

            long estimate = ResponseSizeEstimator.Estimate(value);

            Assert.That(estimate, Is.GreaterThan(0));
            Assert.That(estimate, Is.LessThanOrEqualTo(encoded));
        }

        [Test]
        public void CallResultEstimateIsAtMostTheBinaryEncoding()
        {
            ArrayOf<Variant> outputs = new[] { new Variant((ArrayOf<uint>)new uint[64]), new Variant("text") };
            var result = new CallMethodResult { StatusCode = StatusCodes.Good, OutputArguments = outputs };

            Assert.That(ResponseSizeEstimator.Estimate(outputs), Is.LessThanOrEqualTo(Encode(result)));
        }

        [Test]
        public void BrowseResultEstimateIsAtMostTheBinaryEncoding()
        {
            ArrayOf<ReferenceDescription> references = new[]
            {
                new ReferenceDescription
                {
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    IsForward = true,
                    NodeId = new NodeId("Child", 2),
                    BrowseName = new QualifiedName("Child", 2),
                    DisplayName = new LocalizedText("en", "Child node"),
                    NodeClass = NodeClass.Object,
                    TypeDefinition = ObjectTypeIds.BaseObjectType
                },
                new ReferenceDescription()
            };
            var result = new BrowseResult { StatusCode = StatusCodes.Good, References = references };

            Assert.That(ResponseSizeEstimator.Estimate(references), Is.LessThanOrEqualTo(Encode(result)));
            Assert.That(ResponseSizeEstimator.Estimate((ReferenceDescription?)null),
                Is.EqualTo(ResponseSizeEstimator.MinReferenceDescriptionSize));
        }

        [Test]
        public void FileOpenQuotaCountsPerSessionAndInTotal()
        {
            var quota = new FileOpenQuota { MaxOpenFilesPerSession = 2, MaxOpenFiles = 3 };
            var first = new NodeId(1u);
            var second = new NodeId(2u);

            Assert.That(quota.TryAcquire(first, out _), Is.True);
            Assert.That(quota.TryAcquire(first, out _), Is.True);
            Assert.That(quota.TryAcquire(first, out ServiceResult perSession), Is.False);
            Assert.That(quota.TryAcquire(second, out _), Is.True);
            Assert.That(quota.TryAcquire(second, out ServiceResult total), Is.False);
            Assert.That(quota.OpenCount, Is.EqualTo(3));
            Assert.That(perSession.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            Assert.That(total.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));

            quota.Release(first);
            quota.Release(new NodeId(3u));
            Assert.That(quota.OpenCount, Is.EqualTo(2));
            Assert.That(quota.TryAcquire(second, out _), Is.True);

            quota.MaxOpenFiles = 0;
            quota.MaxOpenFilesPerSession = 0;
            Assert.That(quota.TryAcquire(second, out _), Is.True);
            Assert.That(() => quota.MaxOpenFiles = -1, Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => quota.MaxOpenFilesPerSession = -1, Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        private static long GetJsonSize(JsonEncoderOptions options, Action<JsonEncoder> write)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var encoder = new JsonEncoder(context, options);
            write(encoder);
            // without the braces of the root object.
            return System.Text.Encoding.UTF8.GetByteCount(encoder.CloseAndReturnText()!) - 2;
        }

        private static int GetXmlSize(CallMethodResult result)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var encoder = new XmlEncoder(context);
            encoder.PushNamespace(Opc.Ua.Types.Namespaces.OpcUaXsd);
            encoder.WriteEncodeable("v", result);
            encoder.PopNamespace();
            return encoder.CloseAndReturnText()!.Length;
        }

        private static readonly JsonEncoderOptions[] s_jsonEncodings =
            [JsonEncoderOptions.Compact, JsonEncoderOptions.Verbose];

        private static int Encode(IEncodeable value)
        {
            ServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using var encoder = new BinaryEncoder(context);
            encoder.WriteEncodeable(null, value, value.TypeId);
            return encoder.Close();
        }
    }
}
