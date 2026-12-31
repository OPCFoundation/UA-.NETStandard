// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Contains tests for OPC UA WoT property context.
    /// </summary>
    [TestFixture]
    public sealed class OpcUaWotPropertyContextTests
    {
        /// <summary>
        /// Verifies that read translates requested data encoding into source namespace.
        /// </summary>
        [Test]
        public async Task ReadTranslatesRequestedDataEncodingIntoSourceNamespace()
        {
            ServiceMessageContext source = CreateContext();
            ushort sourceEncoding = source.NamespaceUris.GetIndexOrAppend("urn:encoding");
            ServiceMessageContext caller = CreateContext();
            caller.NamespaceUris.Append("urn:aggregate-only");
            ushort callerEncoding = caller.NamespaceUris.GetIndexOrAppend("urn:encoding");
            Mock<ISession> session = CreateSession(source);
            ReadValueId? captured = null;
            session.Setup(s => s.ReadAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, double _, TimestampsToReturn _, ArrayOf<ReadValueId> requests,
                    CancellationToken _) =>
                {
                    captured = requests[0];
                    return new ValueTask<ReadResponse>(new ReadResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = [new DataValue(new Variant(42))]
                    });
                });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync(new WotReadRequest(
                caller, NumericRange.Parse("1"), new QualifiedName("Custom", callerEncoding))).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.OperationResult?.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(captured, Is.Not.Null);
            Assert.That(captured!.Value.NodeId, Is.EqualTo(new NodeId("Value", 1)));
            Assert.That(captured!.Value.IndexRange, Is.EqualTo("1"));
            Assert.That(captured!.Value.DataEncoding, Is.EqualTo(new QualifiedName("Custom", sourceEncoding)));
            Assert.That(source.NamespaceUris.Count, Is.EqualTo(3));
            Assert.That(caller.NamespaceUris.Count, Is.EqualTo(4));
        }

        /// <summary>
        /// Verifies that write rejects missing source namespace before sending a request.
        /// </summary>
        [Test]
        public async Task WriteRejectsMissingSourceNamespaceBeforeSendingARequest()
        {
            ServiceMessageContext source = CreateContext();
            ServiceMessageContext caller = CreateContext();
            ushort missing = caller.NamespaceUris.GetIndexOrAppend("urn:absent-remotely");
            Mock<ISession> session = CreateSession(source);
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotWriteResult result = await channel.WriteAsync(new WotWriteRequest(
                new DataValue(new Variant(new NodeId("Sensor", missing))), caller)).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            Assert.That(result.Error, Is.Not.Empty);
            Assert.That(source.NamespaceUris.Count, Is.EqualTo(2));
            session.Verify(s => s.WriteAsync(
                It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<WriteValue>>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Verifies that whole-value Read retains native quality, value, and timestamp presence.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [Category("CTT-WOTB-PROTOCOL-017")]
        public async Task WholeReadPreservesNativeValueStatusAndTimestampPresenceAsync(bool timestamped)
        {
            Mock<ISession> session = CreateSession(CreateContext());
            StatusCode status = timestamped
                ? new StatusCode(StatusCodes.GoodClamped.Code | 0x0480u)
                : StatusCodes.UncertainLastUsableValue;
            DateTimeUtc sourceTime = timestamped ? new DateTimeUtc(2026, 9, 1, 12, 0, 0) : DateTimeUtc.MinValue;
            DateTimeUtc serverTime = timestamped ? new DateTimeUtc(2026, 9, 1, 12, 0, 1) : DateTimeUtc.MinValue;
            ushort sourcePicoseconds = timestamped ? (ushort)1234 : (ushort)0;
            ushort serverPicoseconds = timestamped ? (ushort)5678 : (ushort)0;
            DataValue value = new DataValue(new Variant(731), status, sourceTime, serverTime)
                .WithSourcePicoseconds(sourcePicoseconds)
                .WithServerPicoseconds(serverPicoseconds);
            session.Setup(s => s.ReadAsync(
                    null, 0, TimestampsToReturn.Both,
                    It.Is<ArrayOf<ReadValueId>>(items => items.Count == 1 &&
                        items[0].NodeId == new NodeId("Value", 1) &&
                        items[0].AttributeId == Attributes.Value &&
                        string.IsNullOrEmpty(items[0].IndexRange) &&
                        items[0].DataEncoding.IsNull),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader(),
                    Results = [value]
                });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status.Code, Is.EqualTo(status.Code));
            Assert.That(result.OperationResult?.StatusCode.Code, Is.EqualTo(status.Code));
            Assert.That(result.RequestFailure, Is.Null);
            Assert.That(result.Value.StatusCode.Code, Is.EqualTo(status.Code));
            Assert.That(result.Value.WrappedValue.TryGetValue(out int actual), Is.True);
            Assert.That(actual, Is.EqualTo(731));
            Assert.That(result.Value.SourceTimestamp, Is.EqualTo(sourceTime));
            Assert.That(result.Value.SourcePicoseconds, Is.EqualTo(sourcePicoseconds));
            Assert.That(result.Value.ServerTimestamp, Is.EqualTo(serverTime));
            Assert.That(result.Value.ServerPicoseconds, Is.EqualTo(serverPicoseconds));
            session.Verify(s => s.ReadAsync(
                It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Verifies that a Bad ranged Read retains metadata but withholds the unusable value.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-017")]
        public async Task BadReadItemWithholdsPayloadAndPreservesMetadataAsync()
        {
            ServiceMessageContext context = CreateContext();
            Mock<ISession> session = CreateSession(context);
            var sourceTime = new DateTimeUtc(2026, 9, 1, 12, 0, 0);
            DataValue value = new DataValue(new Variant(731), StatusCodes.BadOutOfRange, sourceTime)
                .WithSourcePicoseconds(1234);
            session.Setup(s => s.ReadAsync(
                    null, 0, TimestampsToReturn.Both,
                    It.Is<ArrayOf<ReadValueId>>(items => items.Count == 1 &&
                        items[0].IndexRange == "1" &&
                        items[0].DataEncoding.IsNull),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse { Results = [value] });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync(new WotReadRequest(context, NumericRange.Parse("1")))
                .ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(result.OperationResult?.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(result.RequestFailure, Is.Null);
            Assert.That(result.Value.IsNull, Is.False);
            Assert.That(result.Value.WrappedValue.IsNull, Is.True);
            Assert.That(result.RawValue.WrappedValue.TryGetValue(out int raw), Is.True);
            Assert.That(raw, Is.EqualTo(731));
            Assert.That(result.Value.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(result.Value.SourceTimestamp, Is.EqualTo(sourceTime));
            Assert.That(result.Value.SourcePicoseconds, Is.EqualTo((ushort)1234));
            Assert.That(result.Value.ServerTimestamp, Is.EqualTo(DateTimeUtc.MinValue));
            Assert.That(result.Value.ServerPicoseconds, Is.Zero);
        }

        /// <summary>
        /// Verifies that a failed request has neither an item result nor a DataValue.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-WOTB-PROTOCOL-018")]
        public async Task FailedReadRequestDoesNotFabricateAnItemResultAsync(bool throws)
        {
            Mock<ISession> session = CreateSession(CreateContext());
            var header = new ResponseHeader
            {
                ServiceResult = StatusCodes.BadTooManyOperations,
                StringTable = ["RequestRejected"],
                ServiceDiagnostics = new DiagnosticInfo { SymbolicId = 0, AdditionalInfo = "1" }
            };
            session.Setup(s => s.ReadAsync(
                    null, 0, TimestampsToReturn.Both, It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns(() => throws
                    ? new ValueTask<ReadResponse>(Task.FromException<ReadResponse>(
                        new ServiceResultException(new ServiceResult(
                            header.ServiceResult, header.ServiceDiagnostics, header.StringTable))))
                    : new ValueTask<ReadResponse>(new ReadResponse { ResponseHeader = header, Results = [] }));
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.BadTooManyOperations));
            Assert.That(result.OperationResult, Is.Null);
            Assert.That(result.Value.IsNull, Is.True);
            Assert.That(result.RawValue.IsNull, Is.True);
            Assert.That(result.RequestFailure, Is.Not.Null);
            Assert.That(result.RequestFailure!.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            Assert.That(result.RequestFailure.SymbolicId, Is.EqualTo("RequestRejected"));
            Assert.That(result.RequestFailure.AdditionalInfo, Is.EqualTo("1"));
        }

        /// <summary>
        /// Verifies that each item diagnostic uses its originating Read response string table.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-019")]
        public async Task ReadResolvesEachDiagnosticAgainstItsOwnResponseAsync()
        {
            ServiceMessageContext context = CreateContext();
            Mock<ISession> session = CreateSession(context);
            var diagnostic = new DiagnosticInfo
            {
                NamespaceUri = 0,
                SymbolicId = 1,
                Locale = 2,
                LocalizedText = 3,
                AdditionalInfo = "1",
                InnerStatusCode = StatusCodes.BadOutOfRange,
                InnerDiagnosticInfo = new DiagnosticInfo { SymbolicId = 4 }
            };
            const DiagnosticsMasks mask = DiagnosticsMasks.OperationAll;
            session.SetupSequence(s => s.ReadAsync(
                    It.Is<RequestHeader>(header => header.ReturnDiagnostics == (uint)mask),
                    0, TimestampsToReturn.Both, It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader
                    {
                        StringTable = ["urn:original", "Limit", "de", "Zu hoch", "Range"]
                    },
                    Results = [DataValue.FromStatusCode(StatusCodes.BadOutOfRange)],
                    DiagnosticInfos = [diagnostic]
                })
                .ReturnsAsync(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader
                    {
                        StringTable = ["urn:later", "Access", "en", "Denied", "Role"]
                    },
                    Results = [DataValue.FromStatusCode(StatusCodes.BadUserAccessDenied)],
                    DiagnosticInfos = [diagnostic]
                });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);
            var request = new WotReadRequest(context, diagnosticsMask: mask);

            WotReadResult first = await channel.ReadAsync(request).ConfigureAwait(false);
            WotReadResult second = await channel.ReadAsync(request).ConfigureAwait(false);

            Assert.That(first.RequestFailure, Is.Null);
            Assert.That(first.OperationResult, Is.Not.Null);
            Assert.That(first.OperationResult!.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(first.OperationResult.NamespaceUri, Is.EqualTo("urn:original"));
            Assert.That(first.OperationResult.SymbolicId, Is.EqualTo("Limit"));
            Assert.That(first.OperationResult.LocalizedText, Is.EqualTo(new LocalizedText("de", "Zu hoch")));
            Assert.That(first.OperationResult.AdditionalInfo, Is.EqualTo("1"));
            Assert.That(first.OperationResult.InnerResult!.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(first.OperationResult.InnerResult.SymbolicId, Is.EqualTo("Range"));
            Assert.That(first.OperationResult.InnerResult.NamespaceUri, Is.Null);
            Assert.That(first.OperationResult.InnerResult.LocalizedText.IsNull, Is.True);
            Assert.That(second.RequestFailure, Is.Null);
            Assert.That(second.OperationResult, Is.Not.Null);
            Assert.That(second.OperationResult!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(second.OperationResult.NamespaceUri, Is.EqualTo("urn:later"));
            Assert.That(second.OperationResult.SymbolicId, Is.EqualTo("Access"));
            Assert.That(second.OperationResult.LocalizedText, Is.EqualTo(new LocalizedText("en", "Denied")));
            Assert.That(second.OperationResult.AdditionalInfo, Is.EqualTo("1"));
            Assert.That(second.OperationResult.InnerResult?.SymbolicId, Is.EqualTo("Role"));
        }

        /// <summary>
        /// Verifies that invalid indexes in nested Read diagnostics do not produce an item result.
        /// </summary>
        [TestCase(-2)]
        [TestCase(1)]
        public async Task ReadRejectsMalformedInnerDiagnosticIndexAsync(int index)
        {
            Mock<ISession> session = CreateSession(CreateContext());
            session.Setup(s => s.ReadAsync(
                    null, 0, TimestampsToReturn.Both, It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse
                {
                    ResponseHeader = new ResponseHeader { StringTable = ["Limit"] },
                    Results = [DataValue.FromStatusCode(StatusCodes.BadOutOfRange)],
                    DiagnosticInfos = [new DiagnosticInfo
                    {
                        SymbolicId = 0,
                        InnerDiagnosticInfo = new DiagnosticInfo { SymbolicId = index }
                    }]
                });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync().ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(result.OperationResult, Is.Null);
            Assert.That(result.RequestFailure, Is.Null);
            Assert.That(result.Value.IsNull, Is.True);
        }

        /// <summary>
        /// Verifies that read rejects unmapped encoding before sending a request.
        /// </summary>
        [Test]
        public async Task ReadRejectsUnmappedEncodingBeforeSendingARequest()
        {
            ServiceMessageContext source = CreateContext();
            ServiceMessageContext caller = CreateContext();
            ushort missing = caller.NamespaceUris.GetIndexOrAppend("urn:absent-remotely");
            Mock<ISession> session = CreateSession(source);
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotReadResult result = await channel.ReadAsync(new WotReadRequest(
                caller, dataEncoding: new QualifiedName("Custom", missing))).ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            Assert.That(result.Value.IsNull, Is.True);
            Assert.That(result.OperationResult, Is.Null);
            Assert.That(result.RequestFailure, Is.Null);
            Assert.That(result.Error, Is.Not.Empty);
            Assert.That(source.NamespaceUris.Count, Is.EqualTo(2));
            session.Verify(s => s.ReadAsync(
                It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Verifies that a property write sends the concrete typed Value to the addressed UA node.
        /// </summary>
        [Test]
        public async Task WriteSendsConcreteTypedValueAndPreservesServerStatus()
        {
            ServiceMessageContext source = CreateContext();
            Mock<ISession> session = CreateSession(source);
            WriteValue? captured = null;
            session.Setup(value => value.WriteAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<WriteValue>>(), It.IsAny<CancellationToken>()))
                .Returns((RequestHeader _, ArrayOf<WriteValue> requests, CancellationToken _) =>
                {
                    Assert.That(requests, Has.Count.EqualTo(1));
                    captured = requests[0];
                    return new ValueTask<WriteResponse>(new WriteResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = [StatusCodes.Good]
                    });
                });
            await using IWotPropertyBindingChannel channel = await OpenChannelAsync(session).ConfigureAwait(false);

            WotWriteResult result = await channel.WriteAsync(new DataValue(new Variant((ushort)513)))
                .ConfigureAwait(false);

            Assert.That(result.Status, Is.EqualTo(StatusCodes.Good));
            Assert.That(captured, Is.Not.Null);
            Assert.That(captured!.Value.NodeId, Is.EqualTo(new NodeId("Value", 1)));
            Assert.That(captured!.Value.AttributeId, Is.EqualTo(Attributes.Value));
            Assert.That(captured!.Value.Value.WrappedValue.TypeInfo.BuiltInType, Is.EqualTo(BuiltInType.UInt16));
            Assert.That(captured!.Value.Value.WrappedValue.TryGetValue(out ushort written), Is.True);
            Assert.That(written, Is.EqualTo((ushort)513));
            session.Verify(value => value.WriteAsync(
                It.IsAny<RequestHeader>(), It.IsAny<ArrayOf<WriteValue>>(), It.IsAny<CancellationToken>()),
                Times.Once);
        }

        private static ServiceMessageContext CreateContext()
        {
            var context = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            context.NamespaceUris.Append("urn:source");
            return context;
        }

        private static Mock<ISession> CreateSession(ServiceMessageContext context)
        {
            var session = new Mock<ISession>();
            session.SetupGet(s => s.NamespaceUris).Returns(context.NamespaceUris);
            session.SetupGet(s => s.ServerUris).Returns(context.ServerUris);
            session.SetupGet(s => s.Factory).Returns(context.Factory);
            return session;
        }

        private static async ValueTask<IWotPropertyBindingChannel> OpenChannelAsync(Mock<ISession> session)
        {
            var executor = new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
            {
                SessionFactory = (_, _) => new ValueTask<ISession>(session.Object),
                DisposeSession = false
            });
            var form = new WotCompiledForm(
                new WotBindingIdentity("opc.opcua", "10101", OpcUaBindingPlanner.BindingUri),
                WotAffordanceKind.Property,
                "value",
                "/properties/value/forms/0",
                WoTBindingCapabilityEnum.ReadProperty,
                "readproperty",
                new WotEndpointDescriptor("opc.tcp", "localhost", 4840, "opc.tcp://localhost:4840"),
                new WotAddressingDescriptor("nsu=urn:source;s=Value"),
                new WotOperationDescriptor(WoTBindingCapabilityEnum.ReadProperty, "readproperty", "Read"),
                new WotPayloadDescriptor("application/octet-stream", "binary"),
                [],
                isExecutable: true);
            IWotBindingChannel channel = await executor.ActivateAsync(form, new WotExecutorContext(
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true })).ConfigureAwait(false);
            Assert.That(channel, Is.InstanceOf<IWotPropertyBindingChannel>());
            return (IWotPropertyBindingChannel)channel;
        }
    }
}
