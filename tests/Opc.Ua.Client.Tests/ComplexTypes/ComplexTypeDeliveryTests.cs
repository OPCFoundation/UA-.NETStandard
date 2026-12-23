// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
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
        /// A protocol container in a Variant is itself application data. Resolving the outer
        /// body must also convert its nested values and leave the original reusable.
        /// </summary>
        [Test]
        public async Task ExplicitResolutionTraversesNestedBodiesWithoutRetargetingAsync()
        {
            using SessionMock session = SessionMock.Create();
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

        [Test]
        public void UnsupportedTransportFailsBeforeSending()
        {
            using SessionMock session = SessionMock.Create();
            Assert.That(() => session.ConfigureComplexTypes(s_explicit), Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
        }

        /// <summary>
        /// A raw value from another session is resolved at its source before sending a typed copy.
        /// A relabeled body must fail even when it occurs in a later batch.
        /// </summary>
        [Test]
        public async Task RequestPreparationIsAtomicAndDoesNotModifyInputAsync()
        {
            using SessionMock session = SessionMock.Create();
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
        /// The body limit applies to the entire response, not each conversion round.
        /// </summary>
        [Test]
        public async Task FailedNestedConversionPreservesEntireCallResponseAsync()
        {
            using SessionMock session = SessionMock.Create();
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

        private static ExtensionObject Capture(ComplexTypeCoordinator owner, IEncodeable instance)
        {
            using var encoder = new BinaryEncoder(owner.Source);
            encoder.WriteVariant(null, Variant.From(new ExtensionObject(instance)));
            using var decoder = new BinaryDecoder(encoder.CloseAndReturnBuffer()!, owner.ResponseContext(owner.Source));
            return decoder.ReadVariant(null).GetExtensionObject();
        }

        private static readonly LazyComplexTypeOptions s_explicit = new() { Delivery = ComplexTypeDelivery.Explicit };
        private static readonly LazyComplexTypeOptions s_materialized =
            new() { Delivery = ComplexTypeDelivery.Materialized };
    }
}
