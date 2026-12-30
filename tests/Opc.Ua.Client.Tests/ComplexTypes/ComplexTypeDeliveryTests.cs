// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests.ComplexTypes
{
    /// <summary>
    /// Exercises the service boundary with real wire bodies, independent of network scheduling.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    public sealed class ComplexTypeDeliveryTests
    {
        /// <summary>
        /// Neither cloning nor the first inspection may grant a new deadline for discovery.
        /// </summary>
        [Test]
        public async Task SlowInitialVisitTimesOutBeforeDiscoveryAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var clock = new FakeTimeProvider();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, clock);
            var response = new Mock<IServiceResponse>();
            var copy = new Mock<IServiceResponse>();
            var raw = new ExtensionObject(new ExpandedNodeId(999999u), ByteString.From(1, 2));
            copy.As<IVisitableEncodeable>().Setup(c => c.VisitFields(It.IsAny<IEncodeableVisitor>()))
                .Callback<IEncodeableVisitor>(visitor =>
                {
                    clock.Advance(s_materialized.ResolutionTimeout - TimeSpan.FromSeconds(1));
                    visitor.VisitExtensionObject("Payload", raw);
                });
            response.Setup(r => r.Clone()).Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                return copy.Object;
            });

            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await owner.DeliverAsync(response.Object, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
            Assert.That(error.Response, Is.SameAs(response.Object));
            Assert.That(error.Paths[0], Does.EndWith(".Payload"));
            session.Channel.Verify(c => c.SendRequestAsync(
                It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// A cached outer value and its nested body still share the initial inspection's deadline.
        /// </summary>
        [Test]
        public async Task CachedRequestFrontiersShareInitialVisitDeadlineAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var clock = new FakeTimeProvider();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, clock);
            ExtensionObject body = Capture(owner, new HistoryData
            {
                DataValues = [new DataValue(new ExtensionObject(new BuildInfo()))]
            });
            var request = new Mock<IVisitableEncodeable>();
            var copy = new Mock<IVisitableEncodeable>();
            request.Setup(r => r.Clone()).Returns(copy.Object);
            copy.Setup(c => c.VisitFields(It.IsAny<IEncodeableVisitor>()))
                .Callback<IEncodeableVisitor>(visitor =>
                {
                    clock.Advance(TimeSpan.FromSeconds(2));
                    body = visitor.VisitExtensionObject("Payload", body);
                });

            await Assert.ThatAsync(() => owner.PrepareAsync(request.Object, CancellationToken.None).AsTask(),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadTimeout))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A protocol container in a Variant is itself application data. Resolving the outer
        /// body must also convert its nested values and leave the original reusable.
        /// </summary>
        [Test]
        public async Task ExplicitResolutionTraversesNestedBodiesWithoutRetargetingAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new HistoryData
            {
                DataValues = [new DataValue(new ExtensionObject(new BuildInfo { ProductName = "original" }))]
            });
            for (int i = 0; i < 2; i++)
            {
                ValueTask<ExtensionObject> operation = raw.ResolveAsync();
                Assert.That(operation.IsCompletedSuccessfully, Is.True);
                ExtensionObject typed = await operation.ConfigureAwait(false);
                Assert.That(typed.TryGetValue(out HistoryData? history), Is.True);
                Assert.That(history!.DataValues[0].WrappedValue.TryGetStructure<BuildInfo>(
                    out BuildInfo? build), Is.True);
                Assert.That(build!.ProductName, Is.EqualTo("original"));
                build.ProductName = "edited";
                Assert.That(raw.TryGetValue(out IEncodeable? _, session.MessageContext), Is.False);
            }
        }

        /// <summary>
        /// A captured status needs resolution. A different captured event field is still not a status.
        /// </summary>
        [Test]
        public async Task ExplicitEventStatusRequiresResolutionAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new StatusResult { StatusCode = StatusCodes.BadNotFound });
            var fields = new EventFieldList
            {
                EventFields = [Variant.From(raw), Variant.From(Capture(owner, new BuildInfo()))]
            };
            var message = new NotificationMessage();
            Assert.That(() => MonitoredItem.GetServiceResult(fields, message, 0),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            Assert.That(MonitoredItem.GetServiceResult(fields, message, 1), Is.Null);

            fields.EventFields = [Variant.From(await raw.ResolveAsync().ConfigureAwait(false))];
            Assert.That(MonitoredItem.GetServiceResult(fields, message, 0)!.StatusCode,
                Is.EqualTo(StatusCodes.BadNotFound));
        }

        /// <summary>
        /// A malformed output leaves the completed method status, other outputs and original bytes available.
        /// </summary>
        [Test]
        public async Task MaterializedCallKeepsCompletedResultsWhenARegisteredBodyIsMalformedAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            var response = new CallResponse
            {
                Results = [new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments = [Variant.From(42u), Variant.From(new ExtensionObject(
                        new Argument().BinaryEncodingId, ByteString.From(1)))]
                }]
            };
            using var encoder = new BinaryEncoder(owner.Source);
            response.Encode(encoder);
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, owner.Origin.Create(owner.Source));
            var received = new CallResponse();
            received.Decode(decoder);
            ComplexTypeDeliveryException? failed = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await owner.DeliverAsync(received, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failed!.Response, Is.SameAs(received));
            Assert.That(received.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(received.Results[0].OutputArguments[0], Is.EqualTo(Variant.From(42u)));
            Assert.That(received.Results[0].OutputArguments[1].GetExtensionObject().TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// Matching Materialized bodies use disjoint owned slices. Explicit values and bodies that do not
        /// fit the block remain independent. None depend on the lifetime of the transport buffer.
        /// </summary>
        [TestCase(ComplexTypeMode.OnDemand)]
        [TestCase(ComplexTypeMode.Explicit)]
        public async Task BinaryReadBatchOwnsTheBodiesAfterTransportReuseAsync(ComplexTypeMode mode)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var options = s_materialized with { Mode = mode };
            await using var owner = new ComplexTypeCoordinator(session, options, TimeProvider.System);
            string[] names = ["first", "other", new string('z', 512)];
            var response = new ReadResponse
            {
                Results = Array.ConvertAll(names, name =>
                    new DataValue(new ExtensionObject(new BuildInfo { ProductName = name }))
                        .WithStatus(StatusCodes.GoodClamped))
            };
            using var encoder = new BinaryEncoder(owner.Source);
            response.Encode(encoder);
            byte[] wire = encoder.CloseAndReturnBuffer()!;
            var received = new ReadResponse();
            using (var decoder = new BinaryDecoder(wire, owner.Origin.Create(owner.Source)))
            {
                received.Decode(decoder);
            }
            Array.Clear(wire, 0, wire.Length);

            ArraySegment<byte> first = Segment(0);
            ArraySegment<byte> other = Segment(1);
            Assert.That(ReferenceEquals(first.Array, other.Array),
                Is.EqualTo(mode == ComplexTypeMode.OnDemand));
            if (mode == ComplexTypeMode.OnDemand)
            {
                Assert.That(other.Offset, Is.GreaterThanOrEqualTo(first.Offset + first.Count));
            }
            Assert.That(Segment(2).Array, Is.Not.SameAs(first.Array));
            ReadResponse result = await owner.DeliverAsync(received, CancellationToken.None).ConfigureAwait(false);
            for (int i = 0; i < names.Length; i++)
            {
                Assert.That(result.Results[i].StatusCode, Is.EqualTo(StatusCodes.GoodClamped));
                ExtensionObject body = result.Results[i].WrappedValue.GetExtensionObject();
                if (mode == ComplexTypeMode.Explicit)
                {
                    body = await body.ResolveAsync().ConfigureAwait(false);
                }
                Assert.That(body.TryGetValue(out BuildInfo? decoded), Is.True);
                Assert.That(decoded!.ProductName, Is.EqualTo(names[i]));
                Assert.That(received.Results[i].WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            }

            ArraySegment<byte> Segment(int index)
            {
                ExtensionObject body = received.Results[index].WrappedValue.GetExtensionObject();
                Assert.That(body.TryGetAsBinary(out ByteString bytes), Is.True);
                Assert.That(MemoryMarshal.TryGetArray(bytes.Memory, out ArraySegment<byte> segment), Is.True);
                Assert.That(segment.Array, Is.Not.SameAs(wire));
                return segment;
            }
        }

        /// <summary>
        /// Cached outer codecs that expose nested values continue on the same aggregate body budget.
        /// </summary>
        [TestCase(5)]
        [TestCase(6)]
        public async Task CachedBatchTraversesNestedBodiesWithTheOriginalBudgetAsync(int maximum)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var options = s_materialized with { MaxBodiesPerDelivery = maximum };
            await using var owner = new ComplexTypeCoordinator(session, options, TimeProvider.System);
            var outer = new HistoryData
            {
                DataValues = [new DataValue(new ExtensionObject(new BuildInfo { ProductName = "nested" }))]
            };
            var received = new ReadResponse
            {
                Results = [new DataValue(Capture(owner, outer)), new DataValue(Capture(owner, outer)),
                    new DataValue(Capture(owner, outer))]
            };
            if (maximum == 5)
            {
                ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                    async () => await owner.DeliverAsync(received, CancellationToken.None).ConfigureAwait(false))
                    .ConfigureAwait(false);
                Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(failure.Response, Is.SameAs(received));
            }
            else
            {
                ReadResponse result = await owner.DeliverAsync(received, CancellationToken.None).ConfigureAwait(false);
                Assert.That(result.Results[2].WrappedValue.TryGetStructure<HistoryData>(out HistoryData? history),
                    Is.True);
                Assert.That(history!.DataValues[0].WrappedValue.TryGetStructure<BuildInfo>(out BuildInfo? value),
                    Is.True);
                Assert.That(value!.ProductName, Is.EqualTo("nested"));
            }
            Assert.That(received.Results[0].WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// Cancellation before lookup and a later codec failure both identify the unconverted result.
        /// </summary>
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(false, true)]
        public async Task CachedBinaryReadFailureRetainsEveryOriginalAndTheFailingIndexAsync(
            bool cancelled, bool append)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            if (append)
            {
                owner.Source.NamespaceUris.GetIndexOrAppend("urn:late:read");
            }
            var good = new BuildInfo { ProductName = "first" };
            var response = new ReadResponse
            {
                Results =
                [
                    new DataValue(new ExtensionObject(good)),
                    new DataValue(new ExtensionObject(good.BinaryEncodingId, ByteString.From(1)))
                ]
            };
            using var encoder = new BinaryEncoder(owner.Source);
            response.Encode(encoder);
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, owner.Origin.Create(owner.Source));
            var received = new ReadResponse();
            received.Decode(decoder);

            var token = new CancellationToken(cancelled);
            ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await owner.DeliverAsync(received, token).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failure!.Response, Is.SameAs(received));
            Assert.That(failure.Paths[0], Does.Contain(cancelled ? "Results[0]" : "Results[1]"));
            if (cancelled)
            {
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
            }
            Assert.That(received.Results[0].WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            Assert.That(received.Results[1].WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            session.Channel.Verify(c => c.SendRequestAsync(
                It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// The last cached codec can exhaust the deadline even though there is no next lookup.
        /// </summary>
        [Test]
        public async Task CachedReadTimeoutRetainsTheFinalResultPathAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var clock = new FakeTimeProvider();
            var codec = new Mock<IEncodeableType>();
            codec.SetupGet(type => type.Type).Returns(typeof(BuildInfo));
            codec.SetupGet(type => type.XmlName).Returns(new System.Xml.XmlQualifiedName("SlowBuildInfo"));
            codec.Setup(type => type.CreateInstance()).Returns(() =>
            {
                clock.Advance(s_materialized.ResolutionTimeout);
                return new BuildInfo();
            });
            var value = new BuildInfo();
            session.MessageContext.Factory.Builder.AddEncodeableType(value.BinaryEncodingId, codec.Object).Commit();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, clock);
            var received = new ReadResponse { Results = [new DataValue(Capture(owner, value))] };

            ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await owner.DeliverAsync(received, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
            Assert.That(failure.Paths.Count, Is.EqualTo(1));
            Assert.That(failure.Paths[0], Is.EqualTo("ReadResponse.Results[0].Body"));
            Assert.That(failure.Response, Is.SameAs(received));
        }

        /// <summary>
        /// The generated event readers distinguish retained fields from absent optional fields.
        /// </summary>
        [Test]
        public async Task ExplicitEventRecordFieldsRequireResolutionAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new BuildInfo { ProductName = "event" });
            Variant[] fields = [Variant.From(raw), Variant.From(new[] { raw })];
            Assert.That(() => EventRecordFieldReaders.GetEncodeable<BuildInfo>(fields, 0),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            Assert.That(() => EventRecordFieldReaders.GetEncodeableArray<BuildInfo>(fields, 1),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));

            ExtensionObject typed = await raw.ResolveAsync().ConfigureAwait(false);
            fields = [Variant.From(typed), Variant.From(new[] { typed })];
            Assert.That(EventRecordFieldReaders.GetEncodeable<BuildInfo>(fields, 0)!.ProductName, Is.EqualTo("event"));
            Assert.That(EventRecordFieldReaders.GetEncodeableArray<BuildInfo>(fields, 1)![0].ProductName,
                Is.EqualTo("event"));
        }

        /// <summary>
        /// Typed projection rejects an unresolved matrix element while a raw matrix read preserves shape and bytes.
        /// </summary>
        [Test]
        public async Task TypedHelperRejectsCapturedBodyInsideMatrixAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new BuildInfo { ProductName = "matrix" });
            MatrixOf<ExtensionObject> matrix = new ExtensionObject[,] { { default, raw } };
            Variant value = Variant.From(matrix);
            Assert.That(() => ExtensionObjectResolution.RequireTypedValue(value),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            Assert.That(value.GetExtensionObjectMatrix().Span[1].TryGetAsBinary(out _), Is.True);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReadResponse { Results = [new DataValue(value)] });
            MatrixOf<ExtensionObject> received = await session.ReadValueAsync<MatrixOf<ExtensionObject>>(
                new NodeId(1234)).ConfigureAwait(false);
            Assert.That(received.Dimensions, Is.EqualTo(matrix.Dimensions));
            Assert.That(received.Span[1].TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// Inspecting a request for relay leaves the caller's nested structure instances in place.
        /// </summary>
        [Test]
        public async Task InspectionKeepsCallerOwnedStructureReferencesAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ArrayOf<ExtensionObject> fields = [new ExtensionObject(new BuildInfo { ProductName = "original" })];
            var node = new VariableNode { Value = Variant.From(fields) };
            ArrayOf<ExtensionObject> original = node.Value.GetExtensionObjectArray();
            Assert.That(original[0].TryGetValue(out BuildInfo? before), Is.True);
            var walker = new ComplexValueWalker(owner, relay: true);
            walker.Walk(node);
            Assert.That(node.Value.GetExtensionObjectArray()[0].TryGetValue(out BuildInfo? after), Is.True);
            Assert.That(after, Is.SameAs(before));
        }

        /// <summary>
        /// Transparent redundancy reads the peer URI and service level without replacing the captured server record.
        /// </summary>
        [Test]
        public async Task ExplicitControlReadPreservesTransparentRedundancyMembersAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new RedundantServerDataType
            {
                ServerId = "urn:peer",
                ServiceLevel = 220,
                ServerState = ServerState.Running
            });
            var value = new DataValue(Variant.From(new[] { raw }.ToArrayOf()));
            ArrayOf<RedundantServer> servers = DefaultServerRedundancyHandler.ReadRedundantServers(
                RedundancySupport.Transparent, value, ServiceResult.Good, default, ServiceResult.Good, 2);
            Assert.That(servers.Count, Is.EqualTo(1));
            Assert.That(servers[0].ServerUri, Is.EqualTo("urn:peer"));
            Assert.That(servers[0].ServiceLevel, Is.EqualTo(220));
            Assert.That(raw.TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// Compact JSON omits both zero-valued fields of a Range, leaving only its DataType id.
        /// </summary>
        [Test]
        public async Task ExplicitCompactJsonResolvesDefaultRangeAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            using var encoder = new JsonEncoder(owner.Source, JsonEncoderOptions.Compact);
            encoder.WriteVariant("Value", Variant.From(new ExtensionObject(new Range(0, 0))));
            string wire = encoder.CloseAndReturnText()!;
            Assert.That(wire, Does.Contain("UaTypeId").And.Not.Contain("High").And.Not.Contain("Low"));

            using var decoder = new JsonDecoder(wire, owner.Origin.Create(owner.Source));
            ExtensionObject raw = decoder.ReadVariant("Value").GetExtensionObject();
            ExtensionObject resolved = await raw.ResolveAsync().ConfigureAwait(false);
            Assert.That(resolved.TryGetValue(out Range? range), Is.True);
            Assert.That(range!.Low, Is.Zero);
            Assert.That(range.High, Is.Zero);
            Assert.That(raw.TryGetAsJson(out _), Is.True);
        }

        /// <summary>
        /// Continuation point release and cancellation return their original responses without type discovery.
        /// </summary>
        [Test]
        public async Task BoundReleaseAndCancelBypassConversionAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            var adapter = new ComplexTypeServiceAdapter(session, TimeProvider.System);
            var response = new BrowseNextResponse
            {
                ResponseHeader = new ResponseHeader
                {
                    AdditionalHeader = new ExtensionObject(new ExpandedNodeId(999999u), ByteString.From(1, 2))
                }
            };
            var release = new BrowseNextRequest { ReleaseContinuationPoints = true };
            var cancel = new CancelRequest { RequestHandle = 17 };
            var cancelled = new CancelResponse { CancelCount = 1 };
            session.Channel.Setup(c => c.SendRequestAsync(release, CancellationToken.None))
                .Returns(new ValueTask<IServiceResponse>(response));
            session.Channel.Setup(c => c.SendRequestAsync(cancel, CancellationToken.None))
                .Returns(new ValueTask<IServiceResponse>(cancelled));
            Assert.That(await adapter.SendBoundAsync(session.TransportChannel, release, CancellationToken.None)
                .ConfigureAwait(false), Is.SameAs(response));
            Assert.That(await adapter.SendBoundAsync(session.TransportChannel, cancel, CancellationToken.None)
                .ConfigureAwait(false), Is.SameAs(cancelled));
        }

        /// <summary>
        /// Capture policies are shared until a namespace is appended, and remapping an index retires the owner.
        /// </summary>
        [Test]
        public async Task AppendedUrisShareOneCapturePolicyUntilTheNextAppendAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            IServiceMessageContext context = owner.Origin.Create(owner.Source);
            context.NamespaceUris.GetIndexOrAppend("urn:late:first");
            Assert.That(owner.Origin.TrySelect(context, DataTypeIds.Range, null, true, out var first), Is.True);
            Assert.That(owner.Origin.TrySelect(context, DataTypeIds.Range, null, true, out var second), Is.True);
            Assert.That(ReferenceEquals(first, second), Is.True);
            context.NamespaceUris.GetIndexOrAppend("urn:late:second");
            Assert.That(owner.Origin.TrySelect(context, DataTypeIds.Range, null, true, out var third), Is.True);
            Assert.That(ReferenceEquals(first, third), Is.False);
            string[] mappings = context.NamespaceUris.ToArray();
            mappings[context.NamespaceUris.GetIndex("urn:late:first")] = "urn:reassigned";
            context.NamespaceUris.Update(mappings);
            Assert.That(owner.IsCurrent, Is.False);
        }

        /// <summary>
        /// A stale response decoder or a remapped namespace can be recovered without waiting for another activation.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task LiveNotificationDeliveryRecognizesAnExpiredDecoderAsync(bool remap, bool replaced)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            ExtensionObject raw = Capture(source, new BuildInfo { ProductName = "previous" });
            var message = new NotificationMessage
            {
                SequenceNumber = 2,
                NotificationData = [new ExtensionObject(new DataChangeNotification
                {
                    MonitoredItems = [new MonitoredItemNotification { Value = new DataValue(raw) }]
                })]
            };
            if (remap)
            {
                int index = target.Source.NamespaceUris.GetIndexOrAppend("urn:previous");
                string[] mappings = target.Source.NamespaceUris.ToArray();
                mappings[index] = "urn:replacement";
                target.Source.NamespaceUris.Update(mappings);
                if (replaced)
                {
                    await target.DisposeAsync().ConfigureAwait(false);
                }
            }
            else
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await target.DeliverAsync(message, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.Result, Is.TypeOf<NotificationConversionError>());
            var failure = (NotificationConversionError)error.Result;
            Assert.That(failure.GenerationRetired, Is.True);
            Assert.That(failure.CanRepublishNow, Is.True);
        }

        /// <summary>
        /// Resolving a JSON body adds its previously unseen namespace to the session without replacing the raw body.
        /// </summary>
        [Test]
        public async Task LateJsonNamespaceIsVisibleToTheSessionAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            const string uri = "urn:late:argument";
            using var decoder = new JsonDecoder(
                """{"AdditionalHeader":{"UaTypeId":"i=296","DataType":"nsu=urn:late:argument;i=42"}}""",
                source.Origin.Create(source.Source), new JsonDecoderOptions { UpdateNamespaceTable = true });
            ExtensionObject raw = decoder.ReadExtensionObject("AdditionalHeader");
            Assert.That(source.Source.NamespaceUris.GetIndex(uri), Is.EqualTo(-1));
            ExtensionObject resolved = await raw.ResolveAsync().ConfigureAwait(false);
            Assert.That(resolved.TryGetValue(out Argument? argument), Is.True);
            Assert.That(source.Source.NamespaceUris.GetString(argument!.DataType.NamespaceIndex), Is.EqualTo(uri));
            Assert.That(argument.DataType, Is.EqualTo(new NodeId(42, argument.DataType.NamespaceIndex)));
            Assert.That(raw.TryGetAsJson(out _), Is.True);
        }

        /// <summary>
        /// A write fails before changing the input when the destination maps a nested index to a different URI.
        /// </summary>
        [Test]
        public async Task MaterializedWriteRejectsDifferentMeaningsForAnEmbeddedIndexAsync()
        {
            await using SessionMock first = SessionMock.Create();
            await using SessionMock second = SessionMock.Create();
            first.SetConnected();
            second.SetConnected();
            ushort index = first.MessageContext.NamespaceUris.GetIndexOrAppend("urn:source");
            Assert.That(second.MessageContext.NamespaceUris.GetIndexOrAppend("urn:destination"), Is.EqualTo(index));
            await using var source = new ComplexTypeCoordinator(first, s_explicit, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(second, s_materialized, TimeProvider.System);
            ExtensionObject raw = Capture(source, new Argument { DataType = new NodeId(42, index) });
            var request = new WriteRequest { NodesToWrite = [new WriteValue { Value = new DataValue(raw) }] };
            await Assert.ThatAsync(async () => await target.PrepareAsync(request, CancellationToken.None)
                .ConfigureAwait(false), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadEncodingError));
            Assert.That(request.NodesToWrite[0].Value.WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
        }

        /// <summary>
        /// A request without a Session lists the URIs of its indexes. A retained body is not sent with
        /// more of them than it was received with: an index in it that had no meaning would get one.
        /// </summary>
        [Test]
        public async Task ASessionlessRequestDoesNotDefineMoreIndexesThanARetainedBodyHasAsync(
            [Values(null, "namespace", "server")] string? added,
            [Values] bool useUrisVersion)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            IServiceMessageContext context = owner.Source;
            var undefined = new NodeId(42, (ushort)context.NamespaceUris.Count);
            ExtensionObject raw = Capture(owner, new Argument { DataType = undefined });
            var requests = new List<SessionlessInvokeRequest>();
            var channel = new Mock<ITransportChannel>();
            channel.SetupGet(c => c.MessageContext).Returns(context);
            channel.SetupGet(c => c.EndpointDescription).Returns(new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840",
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = SecurityPolicies.Basic256Sha256
            });
            channel
                .Setup(c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken _) =>
                    new ValueTask<IServiceResponse>(Answer(request)));
            using var client = new SessionlessClient(
                channel.Object, context.Telemetry, new SessionlessInvokeOptions { UseUrisVersion = useUrisVersion });
            if (added == "namespace")
            {
                client.NamespaceUris.GetIndexOrAppend("urn:late:namespace");
            }
            else if (added == "server")
            {
                client.ServerUris.GetIndexOrAppend("urn:late:server");
            }

            if (added != null)
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(WriteAsync)
                    .ConfigureAwait(false);
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
                Assert.That(requests, Is.Empty);
                raw = await raw.ResolveAsync().ConfigureAwait(false);
            }
            await WriteAsync().ConfigureAwait(false);

            Assert.That(requests, Has.Count.EqualTo(1));
            // the Server can get another namespace while it has the version, but not while it has the list
            Assert.That(requests[0].UrisVersion, Is.EqualTo(useUrisVersion && added != null ? 1u : 0u));

            Task<WriteResponse> WriteAsync()
            {
                return client.WriteAsync(
                    null,
                    [new WriteValue { AttributeId = Attributes.Value, Value = new DataValue(raw) }],
                    CancellationToken.None).AsTask();
            }

            IServiceResponse Answer(IServiceRequest request)
            {
                byte[] message = BinaryEncoder.EncodeMessage(request, context);
                var received = (SessionlessInvokeRequest)ServiceRequestDecoder.FromBinary(message, context);
                IServiceResponse response;
                if (received.Request is ReadRequest)
                {
                    response = new ReadResponse
                    {
                        Results =
                        [
                            new DataValue(new Variant(1u)),
                            new DataValue(new Variant(context.NamespaceUris.ToArrayOf())),
                            new DataValue(new Variant(context.ServerUris.ToArrayOf()))
                        ]
                    };
                }
                else
                {
                    requests.Add(received);
                    response = new WriteResponse { Results = [StatusCodes.Good] };
                }
                using var stream = new MemoryStream(BinaryEncoder.EncodeMessage(
                    new SessionlessInvokeResponse(response, received.UrisVersion != 1), context));
                return ServiceResponseDecoder.FromBinary(stream, context);
            }
        }

        /// <summary>
        /// Publish and Republish failures identify the undecodable notification and retain the received response.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PublicNotificationRejectsAnUndecodableDeferredBodyAsync(bool republish)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var target = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            var context = new ServiceMessageContext(target.Source, target.Source.Telemetry)
            {
                DeferNotificationBodies = true
            };
            using var encoder = new BinaryEncoder(context);
            encoder.WriteExtensionObject(null, new ExtensionObject(new DataChangeNotification
            {
                MonitoredItems = [new MonitoredItemNotification(), new MonitoredItemNotification()]
            }));
            context.MaxArrayLength = 1;
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, context);
            ExtensionObject deferred = decoder.ReadExtensionObject(null);
            var message = new NotificationMessage { SequenceNumber = 41, NotificationData = [deferred] };
            IServiceResponse response = republish
                ? new RepublishResponse { NotificationMessage = message }
                : new PublishResponse { NotificationMessage = message };
            ComplexTypeDeliveryException? failure = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await target.DeliverAsync(response, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(failure!.Response, Is.SameAs(response));
            Assert.That(failure.Paths[0], Does.Contain("NotificationData[0]"));
            Assert.That(message.NotificationData[0].Encoding, Is.EqualTo(ExtensionObjectEncoding.None));
        }

        /// <summary>
        /// Configuring explicit delivery on an unsupported transport fails before any request is sent.
        /// </summary>
        [Test]
        public async Task UnsupportedTransportFailsBeforeSendingAsync()
        {
            await using SessionMock session = SessionMock.Create();
            Assert.That(() => session.ConfigureComplexTypes(s_explicit), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
        }

        /// <summary>
        /// A retired coordinator rejects late delivery with BadInvalidState and preserves the received response.
        /// </summary>
        [TestCase(ComplexTypeMode.Explicit)]
        [TestCase(ComplexTypeMode.OnDemand)]
        public async Task RetiredGenerationCannotDeliverAnOutstandingResponseAsync(ComplexTypeMode delivery)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session,
                new ClientComplexTypeOptions { Mode = delivery }, TimeProvider.System);
            var response = new ReadResponse { Results = [new DataValue(Variant.From(42))] };
            await owner.DisposeAsync().ConfigureAwait(false);
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await owner.DeliverAsync(response, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.Response, Is.SameAs(response));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        /// <summary>
        /// Materialization resolves nested node values and definitions on a copy, leaving the source body raw.
        /// </summary>
        [TestCase(NodeClass.Variable)]
        [TestCase(NodeClass.VariableType)]
        [TestCase(NodeClass.DataType)]
        public async Task MaterializedReadTraversesHandwrittenNodesAsync(NodeClass nodeClass)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            ExtensionObject raw = Capture(source, new BuildInfo { ProductName = "nested" });
            Node node = nodeClass switch
            {
                NodeClass.Variable => new VariableNode { Value = Variant.From(raw) },
                NodeClass.VariableType => new VariableTypeNode { Value = Variant.From(raw) },
                _ => new DataTypeNode { DataTypeDefinition = raw }
            };
            var response = new ReadResponse { Results = [new DataValue(new ExtensionObject(node))] };
            ReadResponse result = await target.DeliverAsync(response, CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.Results[0].WrappedValue.TryGetStructure<Node>(out Node? converted), Is.True);
            ExtensionObject body = GetBody(converted!);
            Assert.That(body.TryGetValue(out BuildInfo? build), Is.True);
            Assert.That(build!.ProductName, Is.EqualTo("nested"));
            Assert.That(GetBody(node).TryGetAsBinary(out _), Is.True);

            static ExtensionObject GetBody(Node instance)
            {
                return instance is IVariableBase variable
                    ? variable.Value.GetExtensionObject()
                    : ((DataTypeNode)instance).DataTypeDefinition;
            }
        }

        /// <summary>
        /// A failed retirement must not skip the rest of the session's disposal.
        /// </summary>
        [Test]
        public async Task FailedTypeRetirementStillReleasesTheChannelAsync()
        {
            await using SessionMock session = SessionMock.Create();
            typeof(Session).GetField("m_retiredTypes", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session, Task.FromException(new InvalidOperationException("retirement failed")));
            await session.DisposeAsync().ConfigureAwait(false);
            session.Channel.Verify(channel => channel.Dispose(), Times.Once);
        }

        /// <summary>
        /// A caller can send its own encoded values even when the server publishes no type information.
        /// </summary>
        [Test]
        public async Task OnDemandForwardsUnboundWriteAndCallWithoutDiscoveryAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            var raw = new ExtensionObject(new ExpandedNodeId(909090u), ByteString.From(4, 5, 6));
            var write = new WriteRequest
            {
                NodesToWrite = [new WriteValue { Value = new DataValue(raw) }]
            };
            var call = new CallRequest
            {
                MethodsToCall = [new CallMethodRequest { InputArguments = [Variant.From(raw)] }]
            };
            WriteRequest prepared = await owner.PrepareAsync(write, CancellationToken.None).ConfigureAwait(false);
            CallRequest invocation = await owner.PrepareAsync(call, CancellationToken.None).ConfigureAwait(false);
            Assert.That(prepared.NodesToWrite[0].Value.WrappedValue.GetExtensionObject(), Is.EqualTo(raw));
            Assert.That(invocation.MethodsToCall[0].InputArguments[0].GetExtensionObject(), Is.EqualTo(raw));
            session.Channel.Verify(c => c.SendRequestAsync(
                It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// A raw value from another session is resolved at its source before sending a typed copy.
        /// A relabeled body must fail even when it occurs in a later batch.
        /// </summary>
        [Test]
        public async Task RequestPreparationIsAtomicAndDoesNotModifyInputAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            ExtensionObject raw = Capture(source, new BuildInfo { ProductName = "wire" });
            var request = new WriteRequest
            {
                NodesToWrite = [new WriteValue { Value = new DataValue(raw) }]
            };
            WriteRequest prepared = await target.PrepareAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.That(prepared.NodesToWrite[0].Value.WrappedValue.TryGetStructure<BuildInfo>(
                out BuildInfo? build), Is.True);
            Assert.That(build!.ProductName, Is.EqualTo("wire"));
            Assert.That(request.NodesToWrite[0].Value.WrappedValue.GetExtensionObject().TryGetAsBinary(
                out ByteString _), Is.True);
            request.NodesToWrite = [request.NodesToWrite[0],
                new WriteValue { Value = new DataValue(raw.WithTypeId(DataTypeIds.Argument)) }];
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await source.PrepareAsync(request, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));
        }

        /// <summary>
        /// The wire batches contain one operation each, but the final write contains a nested array.
        /// </summary>
        [TestCase(1)]
        [TestCase(2)]
        public async Task ExplicitBinaryRelayChecksNestedArrayBeforeBatchingAsync(int maxArrayLength)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            session.OperationLimits.MaxNodesPerWrite = 1;
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new BuildInfo { ProductName = "wire" });
            ((ServiceMessageContext)owner.Source).MaxArrayLength = maxArrayLength;
            ArrayOf<ExtensionObject> bodies = [raw, raw];
            var request = new WriteRequest
            {
                NodesToWrite =
                [
                    new WriteValue { Value = new DataValue(1) },
                    new WriteValue { Value = new DataValue(raw) },
                    new WriteValue { Value = new DataValue(Variant.From(bodies)) }
                ]
            };
            if (maxArrayLength == 1)
            {
                await Assert.ThatAsync(() => owner.PrepareAsync(request, CancellationToken.None, session).AsTask(),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            }
            else
            {
                WriteRequest prepared = await owner.PrepareAsync(request, CancellationToken.None, session)
                    .ConfigureAwait(false);
                Assert.That(prepared.NodesToWrite.Count, Is.EqualTo(3));
                Assert.That(prepared.NodesToWrite[2].Value.WrappedValue.GetExtensionObjectArray(), Is.EqualTo(bodies));
            }
            Assert.That(request.NodesToWrite.Count, Is.EqualTo(3));
        }

        /// <summary>
        /// Compare preflight with a real authenticated binary batch, including the request header.
        /// </summary>
        [Test]
        public async Task ExplicitBinaryRelayChecksCompleteBatchSizeAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            session.OperationLimits.MaxNodesPerWrite = 1;
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            ExtensionObject raw = Capture(owner, new BuildInfo { ProductName = "retained" });
            var request = new WriteRequest
            {
                NodesToWrite =
                [
                    new WriteValue { Value = new DataValue(1) },
                    new WriteValue { Value = new DataValue(raw) }
                ]
            };
            var context = (ServiceMessageContext)owner.Source;
            int lastSize = 0;
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<WriteRequest>(), It.IsAny<CancellationToken>()))
                .Returns<IServiceRequest, CancellationToken>((batch, _) =>
                {
                    lastSize = BinaryEncoder.EncodeMessage(batch, context).Length;
                    return new ValueTask<IServiceResponse>(new WriteResponse { Results = [StatusCodes.Good] });
                });
            await session.WriteAsync(null, request.NodesToWrite, CancellationToken.None).ConfigureAwait(false);
            Assert.That(raw.TryGetAsBinary(out ByteString body), Is.True);
            Assert.That(body.Length, Is.LessThan(lastSize - 1));
            context.MaxMessageSize = lastSize - 1;
            await Assert.ThatAsync(() => owner.PrepareAsync(request, CancellationToken.None, session).AsTask(),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            context.MaxMessageSize = lastSize;
            WriteRequest prepared = await owner.PrepareAsync(request, CancellationToken.None, session)
                .ConfigureAwait(false);
            Assert.That(prepared.NodesToWrite.Count, Is.EqualTo(2));
            Assert.That(prepared.RequestHeader.RequestHandle, Is.Zero);
            Assert.That(prepared.RequestHeader.AuthenticationToken.IsNull, Is.True);
        }

        /// <summary>
        /// A retained XML body in a later write must fit the destination's UTF-8 string quota before batching.
        /// </summary>
        [Test]
        public async Task ExplicitWriteChecksXmlByteLengthBeforeBatchingAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            session.OperationLimits.MaxNodesPerWrite = 1;
            await using var owner = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            var argument = new Argument { Name = "\u00e9\u00e9" };
            XmlElement xml = EncodeableObject.EncodeXml(argument, owner.Source);
            using var encoder = new BinaryEncoder(owner.Source);
            encoder.WriteVariant(null, Variant.From(new ExtensionObject(argument.XmlEncodingId, xml)));
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, owner.Origin.Create(owner.Source));
            ExtensionObject raw = decoder.ReadVariant(null).GetExtensionObject();
            var request = new WriteRequest
            {
                NodesToWrite =
                [
                    new WriteValue { Value = new DataValue(1) },
                    new WriteValue { Value = new DataValue(raw) }
                ]
            };
            var destination = (ServiceMessageContext)owner.Source;
            int byteLength = System.Text.Encoding.UTF8.GetByteCount(xml.OuterXml!);
            destination.MaxStringLength = byteLength - 1;
            await Assert.ThatAsync(() => owner.PrepareAsync(request, CancellationToken.None).AsTask(),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded))
                .ConfigureAwait(false);
            destination.MaxStringLength = byteLength;
            WriteRequest prepared = await owner.PrepareAsync(request, CancellationToken.None).ConfigureAwait(false);
            Assert.That(prepared.NodesToWrite[1].Value.WrappedValue.GetExtensionObject(), Is.EqualTo(raw));
        }

        /// <summary>
        /// A copied DataValue must not share mutable children reached through arrays or matrices of Variants.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task WritePreparationDetachesNestedVariantNodesAsync(bool matrix)
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(session, s_materialized, TimeProvider.System);
            ExtensionObject raw = Capture(source, new BuildInfo { ProductName = "nested" });
            var node = new VariableNode { Value = Variant.From(raw) };
            ArrayOf<Variant> items = [Variant.From(42), Variant.From(new ExtensionObject(node))];
            Variant payload = matrix ? Variant.From(items.ToMatrix([1, 2])) : Variant.From(items);
            var request = new WriteRequest
            {
                NodesToWrite = [new WriteValue { Value = new DataValue(payload) }]
            };

            WriteRequest prepared = await target.PrepareAsync(request, CancellationToken.None).ConfigureAwait(false);
            Variant result = prepared.NodesToWrite[0].Value.WrappedValue;
            ArrayOf<Variant> converted = matrix ? result.GetVariantMatrix().ToArrayOf() : result.GetVariantArray();
            Assert.That(converted[1].TryGetStructure<VariableNode>(out VariableNode? copy), Is.True);
            Assert.That(copy!.Value.TryGetStructure<BuildInfo>(out BuildInfo? build), Is.True);
            Assert.That(build!.ProductName, Is.EqualTo("nested"));
            Assert.That(node.Value.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            Assert.That(copy, Is.Not.SameAs(node));
        }

        /// <summary>
        /// The body limit applies to the entire response, not each conversion round.
        /// </summary>
        [Test]
        public async Task FailedNestedConversionPreservesEntireCallResponseAsync()
        {
            await using SessionMock session = SessionMock.Create();
            session.SetConnected();
            await using var source = new ComplexTypeCoordinator(session, s_explicit, TimeProvider.System);
            await using var target = new ComplexTypeCoordinator(session,
                s_materialized with { MaxBodiesPerDelivery = 1 }, TimeProvider.System);
            ExtensionObject raw = Capture(source, new HistoryData
            {
                DataValues = [new DataValue(new ExtensionObject(new BuildInfo { ProductName = "inside" }))]
            });
            var response = new CallResponse
            {
                Results = [new CallMethodResult { OutputArguments = [Variant.From(42), Variant.From(raw)] }]
            };
            ComplexTypeDeliveryException? error = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await target.DeliverAsync(response, CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.Response, Is.SameAs(response));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(error.Paths[0], Does.Contain("Results[0].OutputArguments[1]").And.Contain("DataValues[0]"));
            Assert.That(response.Results[0].OutputArguments[0], Is.EqualTo(Variant.From(42)));
            Assert.That(response.Results[0].OutputArguments[1].GetExtensionObject().TryGetAsBinary(
                out ByteString _), Is.True);
        }

        /// <summary>
        /// Round-trips a structure through a binary Variant to capture it with the coordinator's response policy.
        /// </summary>
        private static ExtensionObject Capture(ComplexTypeCoordinator owner, IEncodeable instance)
        {
            using var encoder = new BinaryEncoder(owner.Source);
            encoder.WriteVariant(null, Variant.From(new ExtensionObject(instance)));
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, owner.Origin.Create(owner.Source));
            return decoder.ReadVariant(null).GetExtensionObject();
        }

        /// <summary>
        /// Delivery settings that retain wire bodies for caller-controlled resolution.
        /// </summary>
        private static readonly ClientComplexTypeOptions s_explicit = new() { Mode = ComplexTypeMode.Explicit };
        /// <summary>
        /// Delivery settings that resolve bodies before returning a response.
        /// </summary>
        private static readonly ClientComplexTypeOptions s_materialized =
            new() { Mode = ComplexTypeMode.OnDemand };
    }
}
