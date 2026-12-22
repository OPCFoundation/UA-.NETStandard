// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Opc.Ua.XRegistry.Tests
{
    [TestFixture]
    public sealed class XRegistryTargetWireTests
    {
        [Test]
        public void CapabilitiesViewsUseAnOptionalTrailingField()
        {
            AssertWire<CapabilitiesDataType>(
                10,
                11,
                "01000000 01000000 01000000 46 00000000 01 00 00000000 00 00 00000000 00000000 01000000 01000000 56",
                """
                {"EncodingMask":1,"Flags":["F"],"Mutable":[],"Pagination":true,
                 "SpecVersions":[],"Apis":[],"Schemas":[],"Views":["V"]}
                """);
        }

        [Test]
        public void CapabilitiesOmitUnselectedViews()
        {
            AssertWire<CapabilitiesDataType>(
                10,
                11,
                "00000000 01000000 01000000 46 00000000 01 00 00000000 00 00 00000000 00000000",
                """{"Flags":["F"],"Mutable":[],"Pagination":true,"SpecVersions":[],"Apis":[],"Schemas":[]}""");
        }

        [Test]
        public void SnapshotMasksMissingAvailableIndependentlyOfViews()
        {
            AssertWire<CapabilitiesSnapshotDataType>(
                128,
                129,
                "40040000 01 01000000 01000000 56",
                """{"EncodingMask":1088,"Pagination":true,"Views":["V"]}""");
        }

        [Test]
        public void SnapshotKeepsPresentEmptyAvailableWithoutViews()
        {
            AssertWire<CapabilitiesSnapshotDataType>(
                128,
                129,
                "01000000 00000000",
                """{"EncodingMask":1,"Available":[]}""");
        }

        [Test]
        public void CapabilitiesDocumentWritesViewsAfterTheExistingFields()
        {
            AssertWire<CapabilitiesDocumentDataType>(
                224,
                225,
                "00000000 00000000 000000 000000 01000000 01000000 46 00000000 00000000 00000000 " +
                "00000000 00000000 01 00 01000000 01000000 56",
                """
                {"PresentFields":[],"AdditionalFields":[],"Flags":["F"],"Formats":[],"Ignores":[],
                 "Mutable":[],"SpecVersions":[],"VersionModes":[],"Pagination":true,"Views":["V"]}
                """);
        }

        [Test]
        public void GroupModelWritesTypedConstraintsAfterImportResources()
        {
            AssertWire<GroupModelDataType>(
                260,
                261,
                "00000000 00000000 01000000 47 FFFFFFFF FFFFFFFF FFFFFFFF FFFFFFFF FFFFFFFF " +
                "00000000 000000 000000 01000000 01000000 49 0101C00101 04000000 00000000",
                """
                {
                  "PresentFields":[],
                  "AdditionalFields":[],
                  "Singular":"G",
                  "Includes":[],
                  "ImportResources":["I"],
                  "Constraints":{"UaTypeId":"nsu=http://opcfoundation.org/UA/xRegistry/;i=447","Entries":[]}
                }
                """);
        }

        private static void AssertWire<T>(uint dataTypeId, uint binaryId, string hex, string json)
            where T : IEncodeable, new()
        {
            ITelemetryContext telemetry = DefaultTelemetry.Create(_ => { });
            using var ownedTelemetry = telemetry as IDisposable;
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(telemetry);
            context.NamespaceUris.Append(kNamespace);
            context.Factory.Builder.AddOpcUaXRegistry().Commit();
            byte[] binary = CoreUtils.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));
            var fromBinary = new T();
            Assert.That(fromBinary.TypeId, Is.EqualTo(new ExpandedNodeId(dataTypeId, kNamespace)));
            Assert.That(fromBinary.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(binaryId, kNamespace)));
            using (var decoder = new BinaryDecoder(binary, context))
            {
                fromBinary.Decode(decoder);
                Assert.That(decoder.Position, Is.EqualTo(binary.Length));
            }

            var fromJson = new T();
            using (var decoder = new JsonDecoder(json, context))
            {
                fromJson.Decode(decoder);
            }
            using (var encoder = new BinaryEncoder(context))
            {
                fromJson.Encode(encoder);
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(binary));
            }
            using (var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact))
            {
                fromBinary.Encode(encoder);
                string encoded = encoder.CloseAndReturnText();
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(encoded), JsonNode.Parse(json)), Is.True, encoded);
            }
        }

        private const string kNamespace = "http://opcfoundation.org/UA/xRegistry/";
    }
}
