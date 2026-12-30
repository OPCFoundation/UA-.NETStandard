// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    /// <summary>
    /// Wire identity, ownership and explicit conversion of application bodies.
    /// </summary>
    [TestFixture]
    [Category("Encoders")]
    [Parallelizable(ParallelScope.All)]
    public sealed class RetainedExtensionObjectTests
    {
        /// <summary>
        /// Capture keeps the same bytes regardless of codec registration, and each decode yields a fresh copy.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Json)]
        [TestCase(EncodingType.Xml)]
        [TestCase(EncodingType.Xml, true)]
        public void KnownAndUnknownBodiesStayRawUntilExplicitlyDecoded(EncodingType encoding, bool parser = false)
        {
            ServiceMessageContext eager = CreateContext();
            var policy = new Policy();
            var optedIn = new ServiceMessageContext(eager, eager.Telemetry) { ExtensionObjectCapturePolicy = policy };
            var copy = new ServiceMessageContext(optedIn, eager.Telemetry);
            optedIn.ExtensionObjectCapturePolicy = null;
            ServiceMessageContext unknown = ServiceMessageContext.CreateEmpty(eager.Telemetry);
            unknown.ExtensionObjectCapturePolicy = policy;
            Argument argument = CreateArgument();
            byte[] wire = Encode(encoding, eager, e => e.WriteExtensionObject("F", new ExtensionObject(argument)));
            ExtensionObject original = Read(encoding, eager, wire, parser);
            Assert.That(original.TryGetValue(out Argument? typed), Is.True);
            Assert.That(typed!.Name, Is.EqualTo(argument.Name));

            ExtensionObject known = Read(encoding, copy, wire, parser);
            ExtensionObject missing = Read(encoding, unknown, wire, parser);
            Assert.That(known.CapturePolicy, Is.SameAs(policy));
            Assert.That(missing.CapturePolicy, Is.SameAs(policy));
            Assert.That(known.RetainedEnvelopeEncoding, Is.EqualTo(encoding));
            Assert.That(known, Is.EqualTo(missing));
            Assert.That(missing.TryDecodeRetained(unknown, out _), Is.False);
            var clone = new ExtensionObject(known);
            Assert.That(clone.CapturePolicy, Is.SameAs(policy));
            Assert.That(clone.GetHashCode(), Is.EqualTo(known.GetHashCode()));
            Assert.That(clone.ToString(), Is.EqualTo(known.ToString()));
            Assert.That(ExtensionObject.ToEncodeable(clone), Is.Null);
            Assert.That(clone.TryGetValue(out IEncodeable? _), Is.False);
            Assert.That(clone.TryGetValue(out Argument? _, eager), Is.False);
            Assert.That(Variant.From(clone).TryGetStructure<Argument>(eager, out Argument? _), Is.False);
            Assert.That(clone.WithTypeId(clone.TypeId).CapturePolicy, Is.SameAs(policy));

            Assert.That(missing.TryDecodeRetained(eager, out IEncodeable? resolved), Is.True);
            Assert.That(argument.IsEqual(resolved), Is.True);
            ((Argument)resolved!).Name = "edited";
            Assert.That(known.TryDecodeRetained(eager, out IEncodeable? again), Is.True);
            Assert.That(argument.IsEqual(again), Is.True);
            Assert.That(missing.TryGetValue(out IEncodeable? _, eager), Is.False);

            byte[] forwarded = Encode(encoding, eager, e => e.WriteExtensionObject("F", clone));
            Assert.That(policy.Writes, Is.EqualTo(1));
            Assert.That(policy.WrittenId, Is.EqualTo(known.TypeId));
            Assert.That(policy.WrittenEncoding, Is.EqualTo(known.Encoding));
            Assert.That(Read(encoding, eager, forwarded, parser), Is.EqualTo(original));
            policy.RejectWrites = true;
            Assert.Throws<ServiceResultException>(
                () => Encode(encoding, eager, e => e.WriteExtensionObject("F", known)));
        }

        /// <summary>
        /// A sparse response must not reserve a whole response's worth of opaque body storage.
        /// </summary>
        [Test]
        public void SparseReadLimitsSpeculativeBodyStorage()
        {
            ServiceMessageContext context = CreateContext();
            var bytes = ByteString.From(new byte[128]);
            var results = new DataValue[128];
            results[0] = new DataValue(new ExtensionObject(new ExpandedNodeId(12345u), bytes));
            for (int i = 1; i < results.Length; i++)
            {
                results[i] = new DataValue(Variant.From(bytes));
            }
            byte[] wire = Encode(EncodingType.Binary, context,
                encoder => encoder.WriteDataValueArray("Results", results));
            var capture = new ServiceMessageContext(context, context.Telemetry)
            {
                ExtensionObjectCapturePolicy = new Policy(),
                BatchBinaryCaptures = true
            };
            using var decoder = new BinaryDecoder(wire, capture);
            ArrayOf<DataValue> received = decoder.ReadDataValueArray("Results");
            Assert.That(received[0].WrappedValue.GetExtensionObject().TryGetAsBinary(out ByteString body), Is.True);
            Assert.That(MemoryMarshal.TryGetArray(body.Memory, out ArraySegment<byte> storage), Is.True);
            Assert.That(storage.Array, Has.Length.LessThanOrEqualTo(512));
            Assert.That(body, Is.EqualTo(bytes));
            Assert.That(received[127].WrappedValue, Is.EqualTo(Variant.From(bytes)));
        }

        /// <summary>
        /// Large initial bodies and small unused block tails must not force every later value
        /// into a separate allocation.
        /// </summary>
        [TestCase(512, 512)]
        [TestCase(128, 127)]
        public void DenseReadContinuesSharingAfterTheFirstBlock(int firstLength, int nextLength)
        {
            ServiceMessageContext context = CreateContext();
            var results = new DataValue[32];
            for (int i = 0; i < results.Length; i++)
            {
                var payload = new byte[i == 0 ? firstLength : nextLength];
                payload[0] = (byte)i;
                results[i] = new DataValue(new ExtensionObject(
                    new ExpandedNodeId(12345u), ByteString.From(payload)));
            }
            byte[] wire = Encode(EncodingType.Binary, context,
                encoder => encoder.WriteDataValueArray("Results", results));
            var capture = new ServiceMessageContext(context, context.Telemetry)
            {
                ExtensionObjectCapturePolicy = new Policy(),
                BatchBinaryCaptures = true
            };
            using var decoder = new BinaryDecoder(wire, capture);
            ArrayOf<DataValue> received = decoder.ReadDataValueArray("Results");
            var buffers = new HashSet<byte[]>();
            for (int i = 0; i < results.Length; i++)
            {
                Assert.That(received[i].WrappedValue.GetExtensionObject().TryGetAsBinary(out ByteString body),
                    Is.True);
                Assert.That(body.Length, Is.EqualTo(i == 0 ? firstLength : nextLength));
                Assert.That(body.Span[0], Is.EqualTo((byte)i));
                Assert.That(MemoryMarshal.TryGetArray(body.Memory, out ArraySegment<byte> storage), Is.True);
                buffers.Add(storage.Array!);
            }
            Assert.That(buffers, Has.Count.LessThan(results.Length / 2));
        }

        /// <summary>
        /// A codec can replace its own mapping or change a limit. Neither may affect a sibling, and
        /// a stricter capture in the same delivery must not inherit the first body's limits.
        /// </summary>
        [Test]
        public void BatchReplayIsolatesCodecStateAndHonorsEachCaptureLimit()
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxStringLength = 128;
            Argument argument = CreateArgument();
            byte[] wire = Encode(EncodingType.Binary, context,
                encoder => encoder.WriteExtensionObject("F", new ExtensionObject(argument)));
            ExtensionObject first = Read(EncodingType.Binary, context, wire);
            ExtensionObject second = Read(EncodingType.Binary, context, wire);
            context.MaxStringLength = 1;
            ExtensionObject strict = Read(EncodingType.Binary, context, wire);
            context.MaxStringLength = 128;
            var codec = new Mock<IEncodeableType>();
            codec.SetupGet(type => type.Type).Returns(typeof(Argument));
            codec.SetupGet(type => type.XmlName).Returns(new XmlQualifiedName("BatchArgument"));
            codec.Setup(type => type.CreateInstance()).Returns(() =>
            {
                var value = new Mock<IEncodeable>();
                value.SetupGet(item => item.BinaryEncodingId).Returns(argument.BinaryEncodingId);
                value.Setup(item => item.Decode(It.IsAny<IDecoder>())).Callback<IDecoder>(decoder =>
                {
                    var local = (ServiceMessageContext)decoder.Context;
                    Assert.That(local.NamespaceUris, Is.SameAs(context.NamespaceUris));
                    new Argument().Decode(decoder);
                    local.NamespaceUris = new NamespaceTable();
                    local.MaxStringLength = 1;
                });
                return value.Object;
            });
            context.Factory.Builder.AddEncodeableType(argument.BinaryEncodingId, codec.Object).Commit();
            var budget = new CapturedBodyBudget(3, batchSize: 3);
            Assert.That(first.TryDecodeRetained(context, out IEncodeable? one, budget), Is.True);
            Assert.That(second.TryDecodeRetained(context, out IEncodeable? two, budget), Is.True);
            Assert.That(two, Is.Not.SameAs(one));
            Assert.That(() => strict.TryDecodeRetained(context, out _, budget),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Variant-only capture covers scalar, array and matrix elements while ordinary typed fields decode eagerly.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Json)]
        [TestCase(EncodingType.Xml)]
        [TestCase(EncodingType.Xml, true)]
        public void OnlyVariantElementsAreRetainedAcrossAllRanks(EncodingType encoding, bool parser = false)
        {
            ServiceMessageContext context = CreateContext();
            var value = new ExtensionObject(CreateArgument());
            ArrayOf<ExtensionObject> values = [value, value];
            var selected = new Policy();
            var policy = new Policy { VariantsOnly = true, Selected = selected };
            context.ExtensionObjectCapturePolicy = policy;
            byte[] wire = Encode(encoding, context, e =>
            {
                e.WriteExtensionObjectArray("Control", values);
                e.WriteVariant("Scalar", Variant.From(value));
                e.WriteVariant("Array", Variant.From(values));
                e.WriteVariant("Matrix", Variant.From(values.ToMatrix([1, 2])));
            });
            using IDecoder decoder = Open(encoding, context, wire, parser);
            ArrayOf<ExtensionObject> control = decoder.ReadExtensionObjectArray("Control");
            Assert.That(control[0].TryGetValue(out Argument? _), Is.True);
            Assert.That(control[0].CapturePolicy, Is.Null);
            Assert.That(policy.LastField, Is.EqualTo("Control"));
            ExtensionObject scalar = decoder.ReadVariant("Scalar").GetExtensionObject();
            Variant array = decoder.ReadVariant("Array");
            MatrixOf<ExtensionObject> matrix = decoder.ReadVariant("Matrix").GetExtensionObjectMatrix();
            Assert.That(scalar.CapturePolicy, Is.SameAs(selected));
            Assert.That(array.GetExtensionObjectArray()[1].CapturePolicy, Is.SameAs(selected));
            Assert.That(array.TryGetStructure(context, out ArrayOf<Argument> _), Is.False);
            Assert.That(matrix.Dimensions, Is.EqualTo([1, 2]));
            Assert.That(matrix.ToArrayOf()[1].CapturePolicy, Is.SameAs(selected));
        }

        /// <summary>
        /// Re-encoding a resolved instance uses its edits while forwarding the original retains the source value.
        /// </summary>
        [Test]
        public void ExplicitConversionUsesTheEditedInstance(
            [Values] EncodingType source,
            [Values] EncodingType destination)
        {
            ServiceMessageContext context = CreateContext();
            byte[] wire = Encode(
                source, context, e => e.WriteExtensionObject("F", new ExtensionObject(CreateArgument())));
            var policy = new Policy();
            var factory = new Mock<IEncodeableFactory>(MockBehavior.Strict);
            var opaque = new ServiceMessageContext(context.Telemetry, factory.Object)
            {
                ExtensionObjectCapturePolicy = policy
            };
            ExtensionObject retained = Read(source, opaque, wire);
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? instance), Is.True);
            ((Argument)instance!).Name = "converted";
            byte[] edited = Encode(
                destination, context, e => e.WriteExtensionObject("F", new ExtensionObject(instance)));
            Assert.That(Read(destination, context, edited).TryGetValue(out Argument? result), Is.True);
            Assert.That(result!.Name, Is.EqualTo("converted"));
            Assert.That(policy.Writes, Is.Zero);

            byte[] original = Encode(source, opaque, e => e.WriteExtensionObject("F", retained));
            Assert.That(Read(source, context, original).TryGetValue(out Argument? unchanged), Is.True);
            Assert.That(unchanged!.Name, Is.EqualTo("retained"));
        }

        /// <summary>
        /// A typed field with no registered codec fails decoding instead of silently yielding a default value.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Json)]
        [TestCase(EncodingType.Xml)]
        [TestCase(EncodingType.Xml, true)]
        public void UnknownTypedFieldsCannotBecomeDefault(EncodingType encoding, bool parser = false)
        {
            ServiceMessageContext context = CreateContext();
            byte[] wire = Encode(
                encoding, context, e => e.WriteExtensionObject("F", new ExtensionObject(CreateArgument())));
            ServiceMessageContext unknown = ServiceMessageContext.CreateEmpty(context.Telemetry);
            unknown.ExtensionObjectCapturePolicy = new Policy { VariantsOnly = true };
            using IDecoder decoder = Open(encoding, unknown, wire, parser);
            ServiceResultException? failure = Assert.Throws<ServiceResultException>(
                () => decoder.ReadEncodeableAsExtensionObject<Argument>("F"));
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// JSON preserves the data type ID and embedded binary or XML encoding and rejects opaque binary forwarding.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Xml)]
        [TestCase(EncodingType.Binary, 0, 8)]
        [TestCase(EncodingType.Xml, 8, 0)]
        [TestCase(EncodingType.Binary, 0, 0)]
        public void JsonWrappedOpaqueBodyKeepsDataTypeId(EncodingType format, int captureLimit = 8, int replayLimit = 8)
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            ExtensionObject raw = format == EncodingType.Binary
                ? new ExtensionObject(
                    argument.BinaryEncodingId, ByteString.From(Encode(format, context, argument.Encode)))
                : new ExtensionObject(argument.XmlEncodingId, EncodeableObject.EncodeXml(argument, context));
            byte[] wire = Encode(EncodingType.Json, context, e => e.WriteExtensionObject("F", raw));
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxEncodingNestingLevels = captureLimit;
            ExtensionObject body = Read(EncodingType.Json, context, wire);
            Assert.That(body.TypeId, Is.EqualTo(argument.TypeId));
            Assert.That(body.Encoding, Is.EqualTo(raw.Encoding));
            Assert.That(body.RetainedEnvelopeEncoding, Is.EqualTo(EncodingType.Json));
            context.MaxEncodingNestingLevels = replayLimit;
            Assert.That(body.TryDecodeRetained(context, out IEncodeable? resolved), Is.True);
            Assert.That(argument.IsEqual(resolved), Is.True);
            Assert.That(Encode(EncodingType.Json, context, e => e.WriteExtensionObject("F", body)), Is.EqualTo(wire));
            Assert.Throws<ServiceResultException>(
                () => Encode(EncodingType.Binary, context, e => e.WriteExtensionObject("F", body)));
        }

        /// <summary>
        /// The JSON envelope does not consume a level of the XML body it carries.
        /// </summary>
        [Test]
        public void JsonCaptureCountsXmlBodyDepthFromItsRoot()
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxEncodingNestingLevels = 3;
            const string json = """{"F":{"UaTypeId":"i=296","UaEncoding":2,"UaBody":"<a><b><c><d/></c></b></a>"}}""";
            using var decoder = new JsonDecoder(json, context);
            Assert.That(decoder.ReadExtensionObject("F").Encoding, Is.EqualTo(ExtensionObjectEncoding.Xml));

            context.MaxEncodingNestingLevels = 2;
            using var limited = new JsonDecoder(json, context);
            Assert.That(() => limited.ReadExtensionObject("F"),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Replay counts the enclosing structure and Variant, but not a separate UaBody wrapper.
        /// </summary>
        [Test]
        public void JsonReplayPreservesXmlFieldDepth([Values] bool separateBody)
        {
            var context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            context.Factory.AddEncodeableType(typeof(EncoderStackDepthTests.Holder));
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxEncodingNestingLevels = 4;
            const string field = "\"Value\":{\"UaType\":16,\"Value\":\"<a><b><c/></b></a>\"}";
            string json = "{\"F\":{\"UaTypeId\":\"i=88901\"," +
                (separateBody ? "\"UaBody\":{" + field + "}" : field) + "}}";
            using var decoder = new JsonDecoder(json, context, new JsonDecoderOptions { ParseStrict = false });
            ExtensionObject retained = decoder.ReadExtensionObject("F");
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? value), Is.True);
            var holder = (EncoderStackDepthTests.Holder)value!;
            Assert.That(holder.Value.TryGetValue(out XmlElement element), Is.True);
            Assert.That(element.OuterXml, Is.EqualTo("<a><b><c/></b></a>"));

            context.MaxEncodingNestingLevels = 3;
            Assert.That(() => retained.TryDecodeRetained(context, out _),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// An unset capture limit must not relax a tighter JSON replay limit.
        /// </summary>
        [Test]
        public void JsonCaptureWithDefaultDepthHonorsSmallerReplayLimit()
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxEncodingNestingLevels = 0;
            using var decoder = new JsonDecoder(
                """{"F":{"UaTypeId":"i=296","Description":{"Text":"nested"}}}""", context);
            ExtensionObject retained = decoder.ReadExtensionObject("F");
            context.MaxEncodingNestingLevels = 1;
            Assert.That(() => retained.TryDecodeRetained(context, out _),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Zero remains a strict nesting limit for a native binary or XML envelope.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Xml)]
        public void NativeCaptureKeepsZeroReplayLimit(EncodingType encoding)
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            byte[] wire = Encode(encoding, context, e => e.WriteVariant("F", Variant.FromStructure(CreateArgument())));
            using IDecoder decoder = Open(encoding, context, wire, false);
            ExtensionObject retained = decoder.ReadVariant("F").GetExtensionObject();
            Assert.That(retained.RetainedEnvelopeEncoding, Is.EqualTo(encoding));
            context.MaxEncodingNestingLevels = 0;
            Assert.That(() => retained.TryDecodeRetained(context, out _),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Deferred JSON decoding uses the captured case-matching rules even after the caller changes its options.
        /// </summary>
        [Test]
        public void JsonCaptureKeepsTheOriginalDecoderOptions()
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            var options = new JsonDecoderOptions { ParseStrict = false, CaseInsensitivePropertyMatching = true };
            ExtensionObject retained;
            using (var decoder = new JsonDecoder(
                """{"F":{"UaTypeId":"i=296","name":"captured"}}""", context, options))
            {
                retained = decoder.ReadExtensionObject("F");
            }
            options.CaseInsensitivePropertyMatching = false;
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? value), Is.True);
            Assert.That(((Argument)value!).Name, Is.EqualTo("captured"));
        }

        /// <summary>
        /// A binary or XML body decodes with its own codec and retains the enclosing format when forwarded.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Xml)]
        [TestCase(EncodingType.Xml, true)]
        public void EmbeddedBodyUsesItsOwnCodecAndKeepsTheWireEnvelope(EncodingType envelope, bool parser = false)
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            ExtensionObject raw = envelope == EncodingType.Xml
                ? new ExtensionObject(argument.BinaryEncodingId,
                    ByteString.From(Encode(EncodingType.Binary, context, argument.Encode)))
                : new ExtensionObject(argument.XmlEncodingId, EncodeableObject.EncodeXml(argument, context));
            byte[] wire = Encode(envelope, context, e => e.WriteExtensionObject("F", raw));
            context.ExtensionObjectCapturePolicy = new Policy();
            ExtensionObject captured = Read(envelope, context, wire, parser);
            Assert.That(captured.RetainedEnvelopeEncoding, Is.EqualTo(envelope));
            Assert.That(captured.Encoding, Is.EqualTo(raw.Encoding));
            Assert.That(captured.TypeId, Is.EqualTo(raw.TypeId));
            Assert.That(captured.TryDecodeRetained(context, out IEncodeable? decoded), Is.True);
            Assert.That(argument.IsEqual(decoded), Is.True);
            byte[] forwarded = Encode(envelope, context, e => e.WriteExtensionObject("F", captured));
            Assert.That(Read(envelope, context, forwarded, parser), Is.EqualTo(captured));
        }

        /// <summary>
        /// An XML body can resolve by data type ID without an XML encoding ID.
        /// </summary>
        [Test]
        public void NativeXmlAlsoAcceptsADataTypeIdentifier()
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            var raw = new ExtensionObject(argument.TypeId, EncodeableObject.EncodeXml(argument, context));
            byte[] wire = Encode(EncodingType.Xml, context, e => e.WriteExtensionObject("F", raw));
            context.ExtensionObjectCapturePolicy = new Policy();
            ExtensionObject retained = Read(EncodingType.Xml, context, wire);
            Assert.That(retained.TypeId, Is.EqualTo(argument.TypeId));
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? result), Is.True);
            Assert.That(argument.IsEqual(result), Is.True);
        }

        /// <summary>
        /// Capture distinguishes a null extension object from a bodyless value that carries a type ID.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Json)]
        [TestCase(EncodingType.Xml)]
        public void NullAndBodylessValuesPreserveTheirWireIdentity(EncodingType encoding)
        {
            ServiceMessageContext context = CreateContext();
            context.ExtensionObjectCapturePolicy = new Policy();
            var bodyless = new ExtensionObject(new ExpandedNodeId(909090u));
            byte[] wire = Encode(encoding, context, e =>
            {
                e.WriteExtensionObject("Empty", ExtensionObject.Null);
                e.WriteExtensionObject("Id", bodyless);
            });
            using IDecoder decoder = Open(encoding, context, wire, false);
            Assert.That(decoder.ReadExtensionObject("Empty").IsNull, Is.True);
            ExtensionObject actual = decoder.ReadExtensionObject("Id");
            if (encoding == EncodingType.Json)
            {
                Assert.That(actual.TypeId, Is.EqualTo(bodyless.TypeId));
                Assert.That(actual.TryGetAsJson(out _), Is.True);
                return;
            }
            Assert.That(actual, Is.EqualTo(bodyless));
            Assert.That(actual.CapturePolicy, Is.Null);
        }

        /// <summary>
        /// A cold cache must not discard a compact default instance before its type can be registered.
        /// </summary>
        [Test]
        public void CompactJsonRetainsDefaultInstanceBeforeDiscovery()
        {
            ServiceMessageContext known = CreateContext();
            ServiceMessageContext unknown = ServiceMessageContext.CreateEmpty(known.Telemetry);
            var policy = new Policy();
            known.ExtensionObjectCapturePolicy = policy;
            unknown.ExtensionObjectCapturePolicy = policy;
            var instance = new Argument();
            using var encoder = new JsonEncoder(known, JsonEncoderOptions.Compact);
            encoder.WriteExtensionObject("F", new ExtensionObject(instance));
            string wire = encoder.CloseAndReturnText()!;

            using var registered = new JsonDecoder(wire, known);
            ExtensionObject retained = registered.ReadExtensionObject("F");
            Assert.That(retained.CapturePolicy, Is.SameAs(policy));
            Assert.That(retained.TryDecodeRetained(known, out IEncodeable? decoded), Is.True);
            Assert.That(instance.IsEqual(decoded), Is.True);

            using var unregistered = new JsonDecoder(wire, unknown);
            ExtensionObject captured = unregistered.ReadExtensionObject("F");
            Assert.That(captured.TryGetAsJson(out _), Is.True);
            Assert.That(captured.TryDecodeRetained(known, out IEncodeable? value), Is.True);
            Assert.That(instance.IsEqual(value), Is.True);
        }

        /// <summary>
        /// Typed matrix replay preserves dimensions and null elements but rejects an incompatible element type.
        /// </summary>
        [TestCase(EncodingType.Binary)]
        [TestCase(EncodingType.Json)]
        public void RetainedTypedMatrixDecodesKnownElementsOrRejectsMismatch(EncodingType encoding)
        {
            ServiceMessageContext context = CreateContext();
            MatrixOf<ExtensionObject> items = new ExtensionObject[,]
            {
                { new ExtensionObject(CreateArgument()), new ExtensionObject(CreateArgument()), default }
            };
            byte[] wire = Encode(encoding, context, e =>
                e.WriteInlineMatrixValue("M", Variant.From(items)));
            var replay = new ServiceMessageContext(context, context.Telemetry)
            {
                IsRetainedDecode = true,
                ExtensionObjectCapturePolicy = new Policy()
            };
            using IDecoder decoder = Open(encoding, replay, wire, false);
            Variant raw = decoder.ReadVariantValue("M", TypeInfo.Create(BuiltInType.ExtensionObject, 2));
            Assert.That(raw.GetExtensionObjectMatrix().Span[0].CapturePolicy, Is.Not.Null);
            Assert.That(raw.GetStructureMatrix<Argument>().IsNull, Is.True);
            MatrixOf<Argument> typed = raw.GetStructureMatrix<Argument>(context: decoder.Context);
            Assert.That(typed.Dimensions, Is.EqualTo(items.Dimensions));
            Assert.That(typed.Span[1].Name, Is.EqualTo(CreateArgument().Name));
            Assert.That(typed.Span[2], Is.Null);
            Assert.That(() => raw.GetStructureMatrix<JsonAuditRegressionTests.Sample>(context: decoder.Context),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadDecodingError));
        }

        /// <summary>
        /// Decoding inline matrix elements consumes the enclosing capture budget rather than starting a new one.
        /// </summary>
        [Test]
        public void InlineTypedMatrixUsesTheEnclosingBodyBudget()
        {
            ServiceMessageContext context = CreateContext();
            MatrixOf<ExtensionObject> items = new ExtensionObject[,]
            {
                { new ExtensionObject(CreateArgument()), new ExtensionObject(CreateArgument()) }
            };
            byte[] wire = Encode(EncodingType.Binary, context, e =>
                e.WriteInlineMatrixValue("M", Variant.From(items)));
            var budget = new CapturedBodyBudget(2);
            budget.Charge();
            var replay = new ServiceMessageContext(context, context.Telemetry)
            {
                IsRetainedDecode = true,
                CaptureBudget = budget,
                ExtensionObjectCapturePolicy = new Policy()
            };
            using IDecoder decoder = Open(EncodingType.Binary, replay, wire, false);
            Variant raw = decoder.ReadVariantValue("M", TypeInfo.Create(BuiltInType.ExtensionObject, 2));
            Assert.That(() => raw.GetStructureMatrix<Argument>(context: replay),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
        }

        /// <summary>
        /// Inline decoding rejects a codec that captures a nested body without exposing it to traversal.
        /// </summary>
        [Test]
        public void InlineUnvisitableCodecCannotHideItsOwnNestedCapture()
        {
            ServiceMessageContext source = CreateContext();
            var context = new ServiceMessageContext(source, source.Telemetry)
            {
                IsRetainedDecode = true,
                ExtensionObjectCapturePolicy = new Policy()
            };
            using var decoder = new JsonDecoder(
                """{"Outer":{"Child":{"UaTypeId":"i=99001"}}}""", context);
            Assert.That(() => decoder.ReadEncodeable<JsonAuditRegressionTests.Wrapper>("Outer"),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
        }

        /// <summary>
        /// A parent without traversal support cannot conceal an unresolved child and remains available as raw JSON.
        /// </summary>
        [Test]
        public void UnvisitableParentCannotHideANestedCapture()
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(NUnitTelemetryContext.Create());
            context.Factory.AddEncodeableType(typeof(JsonAuditRegressionTests.Wrapper));
            context.ExtensionObjectCapturePolicy = new Policy();
            using var decoder = new JsonDecoder(
                """{"F":{"UaTypeId":"i=99021","Child":{"UaTypeId":"i=99001","Value":42}}}""", context);
            ExtensionObject parent = decoder.ReadExtensionObject("F");
            Assert.That(() => parent.TryDecodeRetained(context, out _),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadNotSupported));
            Assert.That(parent.TryGetAsJson(out _), Is.True);
        }

        /// <summary>
        /// Deferred decoding maps nested indexes using the original table and rejects forwarding without translation.
        /// </summary>
        [Test]
        public void NestedIndexesUseTheOriginalMappingAndPreventOpaqueRebasing()
        {
            ServiceMessageContext context = CreateContext();
            var streamNamespaces = new NamespaceTable();
            ushort wireIndex = streamNamespaces.GetIndexOrAppend("urn:source");
            context.NamespaceUris.GetIndexOrAppend("urn:other");
            ushort localIndex = context.NamespaceUris.GetIndexOrAppend("urn:source");
            Argument argument = CreateArgument();
            argument.DataType = new NodeId(42u, wireIndex);
            byte[] wire = Encode(
                EncodingType.Binary, context, e => e.WriteExtensionObject("F", new ExtensionObject(argument)));

            context.ExtensionObjectCapturePolicy = new Policy();
            using var decoder = new BinaryDecoder(wire, context);
            decoder.SetMappingTables(streamNamespaces, null);
            ExtensionObject retained = decoder.ReadExtensionObject("F");
            decoder.SetMappingTables(null, null);
            wire.AsSpan().Clear();
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? decoded), Is.True);
            Assert.That(((Argument)decoded!).DataType, Is.EqualTo(new NodeId(42u, localIndex)));
            Assert.Throws<ServiceResultException>(
                () => Encode(EncodingType.Binary, context, e => e.WriteExtensionObject("F", retained)));
        }

        /// <summary>
        /// Sessionless request mappings must translate embedded indexes even if the context also selects capture.
        /// </summary>
        [Test]
        public void SessionlessMappingsTakePrecedenceOverCapture([Values] bool json, [Values] bool xml)
        {
            ServiceMessageContext context = CreateContext();
            ushort wire = context.NamespaceUris.GetIndexOrAppend("urn:wire");
            ushort local = context.NamespaceUris.GetIndexOrAppend("urn:local");
            Argument argument = CreateArgument();
            argument.DataType = new NodeId(42u, wire);
            ExtensionObject body = xml
                ? new ExtensionObject(argument.XmlEncodingId, EncodeableObject.EncodeXml(argument, context))
                : new ExtensionObject(argument.BinaryEncodingId,
                    ByteString.From(Encode(EncodingType.Binary, context, argument.Encode)));
            EncodingType encoding = json ? EncodingType.Json : EncodingType.Binary;
            byte[] message = Encode(encoding, context, e => e.WriteExtensionObject("F", body));
            context.ExtensionObjectCapturePolicy = new Policy();
            using IDecoder decoder = Open(encoding, context, message, false);
            ushort[] mapping = new ushort[wire + 1];
            mapping[wire] = local;
            if (decoder is JsonDecoder jsonDecoder)
            {
                jsonDecoder.SetIndexMappings(mapping, [0]);
            }
            else
            {
                ((BinaryDecoder)decoder).SetIndexMappings(mapping, [0]);
            }
            ExtensionObject result = decoder.ReadExtensionObject("F");
            Assert.That(result.TryGetValue(out Argument? decoded), Is.True);
            Assert.That(decoded!.DataType, Is.EqualTo(new NodeId(42u, local)));
        }

        /// <summary>
        /// A captured slice owns its bytes and cannot be decoded or forwarded with a different type ID.
        /// </summary>
        [Test]
        public void BoundSliceOwnsBytesAndCannotBeRelabeled()
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            byte[] encoded = Encode(EncodingType.Binary, context, argument.Encode);
            byte[] rented = new byte[encoded.Length + 5];
            encoded.CopyTo(rented, 2);
            var raw = new ExtensionObject(
                argument.BinaryEncodingId, new ByteString(rented.AsMemory(2, encoded.Length)));
            var policy = new Policy();
            ExtensionObject retained = raw.WithCapturePolicy(policy);
            rented.AsSpan().Clear();
            Assert.That(retained.TryGetAsBinary(out ByteString binary), Is.True);
            Assert.That(binary.ToArray(), Is.EqualTo(encoded));
            Assert.That(retained.WithCapturePolicy(new Policy()).CapturePolicy, Is.SameAs(policy));
            ExtensionObject changed = retained.WithTypeId(argument.TypeId);
            Assert.That(changed.CapturePolicy, Is.SameAs(policy));
            Assert.That(changed.TryDecodeRetained(context, out _), Is.False);
            Assert.Throws<ServiceResultException>(
                () => Encode(EncodingType.Binary, context, e => e.WriteExtensionObject("F", changed)));
        }

        /// <summary>
        /// Deferred binary decoding enforces the original string limit and rejects bytes beyond the decoded body.
        /// </summary>
        [Test]
        public void LateBinaryDecodeHonoursOriginalLimitsAndBodyExtent()
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            byte[] wire = Encode(
                EncodingType.Binary, context, e => e.WriteExtensionObject("F", new ExtensionObject(argument)));
            context.ExtensionObjectCapturePolicy = new Policy();
            context.MaxStringLength = 2;
            ExtensionObject retained = Read(EncodingType.Binary, context, wire);
            context.MaxStringLength = 1024;
            ServiceResultException? failure = Assert.Throws<ServiceResultException>(
                () => retained.TryDecodeRetained(context, out _));
            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(retained.TryGetAsBinary(out ByteString binary), Is.True);
            byte[] padded = new byte[binary.Length + 1];
            binary.Span.CopyTo(padded);
            var trailing = new ExtensionObject(argument.BinaryEncodingId, ByteString.From(padded));
            Assert.That(trailing.WithCapturePolicy(new Policy()).TryDecodeRetained(context, out _), Is.False);
        }

        /// <summary>
        /// Concurrent decodes return independent objects while charging the shared response budget only once.
        /// </summary>
        [Test]
        public async Task BinaryReplayDoesNotChargeTheResponseForTheSameBodyTwiceAsync()
        {
            ServiceMessageContext context = CreateContext();
            Argument argument = CreateArgument();
            byte[] bytes = Encode(EncodingType.Binary, context, argument.Encode);
            var budget = new DecoderRecoveries();
            int limit = BinaryDecoder.GetEncodeableLimit(context, bytes.Length);
            Assert.That(budget.TryCountEncodeables(limit - 1, limit), Is.True);
            ExtensionObject body = ExtensionObject.FromCapture(new BinaryDecoder.ExtensionObjectCapture(
                argument.BinaryEncodingId, ByteString.From(bytes), new Policy(), recoveries: budget));
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<IEncodeable?> first = ResolveAsync();
            Task<IEncodeable?> second = ResolveAsync();
            start.SetResult(true);
            IEncodeable?[] decoded = await Task.WhenAll(first, second).ConfigureAwait(false);
            Assert.That(budget.TryCountEncodeables(1, limit), Is.False);
            Assert.That(decoded[1], Is.Not.SameAs(decoded[0]));
            Assert.That(argument.IsEqual(decoded[0]), Is.True);
            Assert.That(argument.IsEqual(decoded[1]), Is.True);
            Assert.That(body.TryDecodeRetained(context, out IEncodeable? replay), Is.True);
            Assert.That(argument.IsEqual(replay), Is.True);

            async Task<IEncodeable?> ResolveAsync()
            {
                await start.Task.ConfigureAwait(false);
                Assert.That(body.TryDecodeRetained(context, out IEncodeable? result), Is.True);
                return result;
            }
        }

        /// <summary>
        /// Rewinding a notification preserves its capture policy and releasing it leaves retained event fields usable.
        /// </summary>
        [Test]
        public void DeferredNotificationRetainsItsOriginAfterRewindAndRelease()
        {
            ServiceMessageContext context = CreateContext();
            var policy = new Policy { VariantsOnly = true };
            context.DeferNotificationBodies = true;
            context.RecycleNotificationBodies = true;
            context.ExtensionObjectCapturePolicy = policy;
            var events = new EventNotificationList
            {
                Events = [new EventFieldList { EventFields = [Variant.From(new ExtensionObject(CreateArgument()))] }]
            };
            byte[] wire = Encode(
                EncodingType.Binary, context, e => e.WriteExtensionObject("F", new ExtensionObject(events)));
            ExtensionObject outer = Read(EncodingType.Binary, context, wire);
            Assert.That(outer.IsDeferred, Is.True);
            context.ExtensionObjectCapturePolicy = null;
            Assert.That(outer.TryGetValue(out EventNotificationList? first), Is.True);
            ExtensionObject retained = first!.Events[0].EventFields[0].GetExtensionObject();
            Assert.That(retained.CapturePolicy, Is.SameAs(policy));
            outer.RewindDeferredBody();
            Assert.That(outer.TryGetValue(out EventNotificationList? second), Is.True);
            Assert.That(second!.Events[0].EventFields[0].GetExtensionObject().CapturePolicy, Is.SameAs(policy));
            outer.ReleaseDeferredBody(recycle: true);
            Assert.That(retained.TryDecodeRetained(context, out IEncodeable? decoded), Is.True);
            Assert.That(CreateArgument().IsEqual(decoded), Is.True);
        }

        /// <summary>
        /// Creates a fresh message context with the standard codecs for the current test.
        /// </summary>
        private static ServiceMessageContext CreateContext()
        {
            return ServiceMessageContext.Create(NUnitTelemetryContext.Create());
        }

        /// <summary>
        /// Creates the scalar Double argument used to compare captured, edited and forwarded values.
        /// </summary>
        private static Argument CreateArgument()
        {
            return new Argument { Name = "retained", DataType = DataTypeIds.Double, ValueRank = ValueRanks.Scalar };
        }

        /// <summary>
        /// Encodes the supplied fields as binary bytes or UTF-8 JSON or XML using the test context.
        /// </summary>
        private static byte[] Encode(EncodingType encoding, ServiceMessageContext context, Action<IEncoder> write)
        {
            if (encoding == EncodingType.Binary)
            {
                using var binary = new BinaryEncoder(context);
                write(binary);
                return binary.CloseAndReturnBuffer()!;
            }
            using IEncoder encoder = encoding == EncodingType.Xml
                ? new XmlEncoder(new XmlQualifiedName("Root", Namespaces.OpcUaXsd), null!, context)
                : new JsonEncoder(context);
            encoder.PushNamespace(Namespaces.OpcUaXsd);
            write(encoder);
            encoder.PopNamespace();
            return Encoding.UTF8.GetBytes(encoder.CloseAndReturnText()!);
        }

        /// <summary>
        /// Reads the test extension object from its named field and disposes the enclosing decoder.
        /// </summary>
        private static ExtensionObject Read(
            EncodingType encoding,
            ServiceMessageContext context,
            byte[] wire,
            bool parser = false)
        {
            using IDecoder decoder = Open(encoding, context, wire, parser);
            return decoder.ReadExtensionObject("F");
        }

        /// <summary>
        /// Opens the selected decoder and positions either XML reader inside the document root.
        /// </summary>
        private static IDecoder Open(EncodingType encoding, ServiceMessageContext context, byte[] wire, bool parser)
        {
            if (encoding == EncodingType.Binary)
            {
                return new BinaryDecoder(wire, context);
            }
            string text = Encoding.UTF8.GetString(wire);
            if (encoding == EncodingType.Json)
            {
                return new JsonDecoder(text, context);
            }
            if (parser)
            {
                var dom = new XmlParser(text, context);
                dom.ReadStartElement();
                dom.PushNamespace(Namespaces.OpcUaXsd);
                return dom;
            }
            var stream = new XmlDecoder(XmlElement.From(text), context);
            stream.ReadStartElement();
            stream.PushNamespace(Namespaces.OpcUaXsd);
            return stream;
        }

        /// <summary>
        /// Selects bodies for capture and records or rejects attempts to forward them.
        /// </summary>
        private sealed class Policy : IExtensionObjectCapturePolicy
        {
            /// <summary>
            /// Gets a value indicating whether capture is restricted to extension objects inside Variants.
            /// </summary>
            public bool VariantsOnly { get; init; }
            /// <summary>
            /// Gets the policy to attach to matching bodies instead of this selector.
            /// </summary>
            public Policy? Selected { get; init; }
            /// <summary>
            /// Gets or sets whether forwarding must fail with an encoding error.
            /// </summary>
            public bool RejectWrites { get; set; }
            /// <summary>
            /// Gets the number of forwarding attempts accepted by the policy.
            /// </summary>
            public int Writes { get; private set; }
            /// <summary>
            /// Gets the field name supplied on the most recent capture decision.
            /// </summary>
            public string? LastField { get; private set; }
            /// <summary>
            /// Gets the type identifier from the last accepted forwarding attempt.
            /// </summary>
            public ExpandedNodeId WrittenId { get; private set; }
            /// <summary>
            /// Gets the body encoding from the last accepted forwarding attempt.
            /// </summary>
            public ExtensionObjectEncoding WrittenEncoding { get; private set; }

            /// <summary>
            /// Records the field and selects a capture policy when the Variant restriction permits it.
            /// </summary>
            public bool TrySelect(
                IServiceMessageContext context,
                ExpandedNodeId typeId,
                string? fieldName,
                bool inVariant,
                [NotNullWhen(true)] out IExtensionObjectCapturePolicy? selected)
            {
                LastField = fieldName;
                if (VariantsOnly && !inVariant)
                {
                    selected = null;
                    return false;
                }
                selected = Selected ?? this;
                return true;
            }

            /// <summary>
            /// Rejects disallowed forwarding or records the accepted body's type identifier and encoding.
            /// </summary>
            public void ValidateForwarding(
                ExpandedNodeId typeId,
                ExtensionObjectEncoding bodyEncoding,
                IEncoder encoder)
            {
                if (RejectWrites)
                {
                    throw new ServiceResultException(StatusCodes.BadEncodingError);
                }
                Writes++;
                WrittenId = typeId;
                WrittenEncoding = bodyEncoding;
            }

            /// <summary>
            /// Accepts the tables of every message.
            /// </summary>
            public bool HasTableSizes(int namespaceCount, int serverCount)
            {
                return true;
            }
        }
    }
}
