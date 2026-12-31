// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Checks the acquisition and inspection contracts across the UA codecs.
    /// </summary>
    [TestFixture]
    [Category("Vision")]
    public sealed class PerceptionEncodingTests
    {
        /// <summary>
        /// CTT-Vision-DataTypes-01: the binary characteristic begins with String then LocalizedText.
        /// </summary>
        [Test]
        public void BinaryCharacteristicWritesIdentifierThenLocalizedName()
        {
            ServiceMessageContext context = CreateContext();
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                CreateCharacteristic().Encode(encoder);
            }
            stream.Position = 0;
            using var decoder = new BinaryDecoder(stream, context, true);
            Assert.That(decoder.ReadString(null), Is.EqualTo("fixture/bore-12"));
            Assert.That(decoder.ReadByte(null), Is.EqualTo(3), "LocalizedText contains both locale and text.");
            Assert.That(decoder.ReadString(null), Is.EqualTo("fr-CA"));
            Assert.That(decoder.ReadString(null), Is.EqualTo("Diametre"));
        }

        /// <summary>
        /// CTT-VIS-Media-Inline-04, encoding only: descriptor fields and bytes occupy their declared binary offsets.
        /// </summary>
        [Test]
        public void BinaryEnvelopeDecodesAnIndependentPrimitiveVector()
        {
            ServiceMessageContext context = CreateContext();
            var timestamp = DateTimeUtc.From(new DateTime(2026, 8, 31, 12, 0, 0, DateTimeKind.Utc));
            var bytes = ByteString.From(new byte[] { 1, 3, 5 });
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.WriteString(null, "https://example.test/clip");
                encoder.WriteByteString(null, ByteString.From(new byte[] { 42 }));
                encoder.WriteString(null, "SHA256");
                encoder.WriteInt32(null, 0);
                encoder.WriteString(null, "Mono8");
                encoder.WriteUInt32(null, 2);
                encoder.WriteUInt32(null, 1);
                encoder.WriteUInt32(null, 3);
                encoder.WriteDateTime(null, timestamp);
                encoder.WriteString(null, "acq-17");
                encoder.WriteByteString(null, bytes);
            }
            stream.Position = 0;
            using var decoder = new BinaryDecoder(stream, context, true);
            var envelope = new VisionClipEnvelopeDataType();
            envelope.Decode(decoder);
            Assert.Multiple(() =>
            {
                Assert.That(envelope.Image.AcquisitionId, Is.EqualTo("acq-17"));
                Assert.That(envelope.Image.Timestamp, Is.EqualTo(timestamp));
                Assert.That(envelope.Image.SizeBytes, Is.EqualTo(3u));
                Assert.That(envelope.Bytes, Is.EqualTo(bytes));
                Assert.That(stream.Position, Is.EqualTo(stream.Length));
            });
        }

        /// <summary>
        /// The generated factory resolves a binary envelope ExtensionObject in a remapped namespace.
        /// </summary>
        [Test]
        public void BinaryExtensionObjectResolvesThroughRegisteredVisionEncoding()
        {
            ServiceMessageContext context = CreateContext();
            VisionClipEnvelopeDataType envelope = CreateEnvelope();
            using var stream = new MemoryStream();
            using (var encoder = new BinaryEncoder(stream, context, true))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(envelope));
            }
            stream.Position = 0;
            using var decoder = new BinaryDecoder(stream, context, true);
            ExtensionObject encoded = decoder.ReadExtensionObject(null);
            Assert.That(encoded.TypeId, Is.EqualTo(new ExpandedNodeId(261, k_modelUri)));
            Assert.That(encoded.TryGetValue(out VisionClipEnvelopeDataType? decoded), Is.True);
            Assert.That(decoded!.Image.AcquisitionId, Is.EqualTo("acq-17"));
            Assert.That(decoded.Bytes, Is.EqualTo(envelope.Bytes));
        }

        /// <summary>
        /// Verifies the JSON member shapes and decoding without dropping the locale or acquisition identity.
        /// </summary>
        [Test]
        public void JsonPreservesLocalizedNameAndAcquisitionEnvelope()
        {
            ServiceMessageContext context = CreateContext();
            string json;
            using (var encoder = new JsonEncoder(context))
            {
                encoder.WriteEncodeable("Characteristic", CreateCharacteristic());
                encoder.WriteEncodeable("Envelope", CreateEnvelope());
                json = encoder.CloseAndReturnText();
            }
            using var document = JsonDocument.Parse(json);
            JsonElement value = document.RootElement.GetProperty("Characteristic");
            JsonElement envelope = document.RootElement.GetProperty("Envelope");
            Assert.That(value.GetProperty("CharacteristicId").GetString(), Is.EqualTo("fixture/bore-12"));
            Assert.That(value.GetProperty("Name").GetProperty("Locale").GetString(), Is.EqualTo("fr-CA"));
            Assert.That(value.GetProperty("Name").GetProperty("Text").GetString(), Is.EqualTo("Diametre"));
            Assert.That(envelope.GetProperty("Image").GetProperty("AcquisitionId").GetString(), Is.EqualTo("acq-17"));
            Assert.That(envelope.GetProperty("Bytes").GetString(), Is.EqualTo("AQMF"));

            using var decoder = new JsonDecoder(json, context);
            Assert.That(decoder.ReadEncodeable<VisionCharacteristicDataType>("Characteristic").Name,
                Is.EqualTo(new LocalizedText("fr-CA", "Diametre")));
            Assert.That(decoder.ReadEncodeable<VisionClipEnvelopeDataType>("Envelope").Image.AcquisitionId,
                Is.EqualTo("acq-17"));
        }

        /// <summary>
        /// Verifies the XML field namespaces and values for the same wire contract.
        /// </summary>
        [Test]
        public void XmlPreservesLocalizedNameAndAcquisitionEnvelope()
        {
            ServiceMessageContext context = CreateContext();
            string xml;
            using (var encoder = new XmlEncoder(new XmlQualifiedName("VisionValues", Opc.Ua.Namespaces.OpcUaXsd),
                null!, context))
            {
                encoder.WriteEncodeable("Characteristic", CreateCharacteristic());
                encoder.WriteEncodeable("Envelope", CreateEnvelope());
                xml = encoder.CloseAndReturnText()!;
            }
            var document = XElement.Parse(xml);
            XNamespace vision = k_modelUri;
            XNamespace ua = Opc.Ua.Namespaces.OpcUaXsd;
            XElement name = document.Descendants(vision + "Name").Single();
            Assert.That((string?)name.Element(ua + "Locale"), Is.EqualTo("fr-CA"));
            Assert.That((string?)name.Element(ua + "Text"), Is.EqualTo("Diametre"));
            Assert.That(document.Descendants(vision + "CharacteristicId").Single().Value,
                Is.EqualTo("fixture/bore-12"));
            Assert.That(document.Descendants(vision + "AcquisitionId").Single().Value, Is.EqualTo("acq-17"));
            Assert.That(document.Descendants(vision + "Bytes").Single().Value, Is.EqualTo("AQMF"));

            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, CoreUtils.DefaultXmlReaderSettings());
            using var decoder = new XmlDecoder(reader, context);
            decoder.PushNamespace(Opc.Ua.Namespaces.OpcUaXsd);
            decoder.ReadStartElement();
            Assert.That(decoder.ReadEncodeable<VisionCharacteristicDataType>("Characteristic").Name,
                Is.EqualTo(new LocalizedText("fr-CA", "Diametre")));
            Assert.That(decoder.ReadEncodeable<VisionClipEnvelopeDataType>("Envelope").Image.AcquisitionId,
                Is.EqualTo("acq-17"));
            decoder.PopNamespace();
        }

        private static VisionCharacteristicDataType CreateCharacteristic()
        {
            return new()
            {
                CharacteristicId = "fixture/bore-12",
                Name = new LocalizedText("fr-CA", "Diametre")
            };
        }

        private static VisionClipEnvelopeDataType CreateEnvelope()
        {
            return new()
            {
                Image = new VisionImageReferenceDataType { AcquisitionId = "acq-17", SizeBytes = 3 },
                Bytes = ByteString.From(new byte[] { 1, 3, 5 })
            };
        }

        private static ServiceMessageContext CreateContext()
        {
            var context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.NamespaceUris.GetIndexOrAppend("urn:vision-test:padding");
            context.NamespaceUris.GetIndexOrAppend(k_modelUri);
            context.Factory.Builder.AddOpcUaVisionPerception().Commit();
            return context;
        }

        private const string k_modelUri = "http://opcfoundation.org/UA/Vision/";
    }
}
