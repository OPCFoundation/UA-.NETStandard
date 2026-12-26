// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.WotCon.Server.Registry;
using Opc.Ua.XRegistry;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Pins the adopted draft model NodeSets and representative stable identifiers.
    /// </summary>
    public sealed partial class WotConModelSourceParityTests
    {
        /// <summary>
        /// Verifies that the successor inputs match the reviewed generated artifacts.
        /// </summary>
        /// <param name="fileName">The file name used by this test case.</param>
        /// <param name="digest">The expected digest of the input file.</param>
        [TestCase(RegistryNodeSet, "f018ddd40337b9d2ffeaa35adf743d954f2d83c0e615acddac76d22a0194686d")]
        [TestCase(ConnectivityNodeSet, "3247e55743ed3bdf68cdc84ccdb898d38278feb0246ba6f8fb0a9acb8c184ddc")]
        [TestCase(ConnectivityCsv, "b469edf2ef58a9a0393c0d4cb77ebe332fb583519b09bf341ba6674ce1f82128")]
        public void TheSuccessorInputsMatchTheReviewedGeneratedArtifacts(string fileName, string digest)
        {
            ByteString hash = WotContentDigest.Compute(System.IO.File.ReadAllBytes(FindModel(fileName)));
            Assert.That(WotContentDigest.ToHex(hash), Is.EqualTo(digest));
        }

        /// <summary>
        /// Verifies that generated connectivity metadata uses the accepted release and publication date.
        /// </summary>
        [Test]
        public void GeneratedConnectivityMetadataUsesTheAcceptedReleaseAndPublicationDate()
        {
            ModelDependencyAttribute model = typeof(WoTRegistryState).Assembly
                .GetCustomAttributes<ModelDependencyAttribute>()
                .Single(attribute => attribute.ModelUri == ConnectivityNamespace);

            Assert.That(model.Version, Is.EqualTo("1.1"));
            Assert.That(DateTimeOffset.Parse(
                model.PublicationDate!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                Is.EqualTo(new DateTimeOffset(2026, 9, 21, 0, 0, 0, TimeSpan.Zero)));
        }

        /// <summary>
        /// Verifies that the successor core dependency matches the RC input.
        /// </summary>
        /// <param name="fileName">The file name used by this test case.</param>
        /// <param name="modelUri">The model URI used by this test case.</param>
        [TestCase(RegistryNodeSet, RegistryNamespace)]
        [TestCase(ConnectivityNodeSet, ConnectivityNamespace)]
        public void TheSuccessorCoreDependencyMatchesThePinnedRc(string fileName, string modelUri)
        {
            XElement core = ReadModel(fileName, modelUri).Elements(UaNodeSet + "RequiredModel")
                .Single(model => model.Attribute("ModelUri")?.Value == Ua.Namespaces.OpcUa);

            Assert.That(core.Attribute("Version")?.Value, Is.EqualTo("1.05.06"));
            Assert.That(core.Attribute("PublicationDate")?.Value, Is.EqualTo("2025-11-08T00:00:00Z"));
        }

        /// <summary>
        /// Verifies that successor declarations retain their assigned identity and qualified name.
        /// </summary>
        /// <param name="nodeId">The node ID used by this test case.</param>
        /// <param name="browseName">The browse name used by this test case.</param>
        /// <param name="nodeClass">The node class used by this test case.</param>
        [TestCase("ns=2;i=320", "1:<Version>", "UAObject")]
        [TestCase("ns=2;i=321", "1:Versions", "UAObject")]
        [TestCase("ns=2;i=322", "1:<Version>", "UAObject")]
        [TestCase("ns=2;i=323", "1:Versions", "UAObject")]
        [TestCase("ns=2;i=208", "2:WoTProjectionGroupType", "UAObjectType")]
        [TestCase("ns=2;i=372", "2:ProjectionRoot", "UAVariable")]
        [TestCase("ns=2;i=373", "2:ProjectionMembershipDigest", "UAVariable")]
        public void SuccessorDeclarationsRetainTheirAssignedIdentityAndQualifiedName(
            string nodeId, string browseName, string nodeClass)
        {
            XElement node = XDocument.Load(FindModel(ConnectivityNodeSet)).Root!.Elements()
                .Single(element => element.Attribute("NodeId")?.Value == nodeId);

            Assert.That(node.Name.LocalName, Is.EqualTo(nodeClass));
            Assert.That(node.Attribute("BrowseName")?.Value, Is.EqualTo(browseName));
        }

        /// <summary>
        /// Verifies that generated successor identities and selector values match the model.
        /// </summary>
        [Test]
        public void GeneratedSuccessorIdentitiesAndSelectorValuesMatchTheModel()
        {
            Assert.That((int)WoTDocumentKindEnum.ThingDescription, Is.Zero);
            Assert.That((int)WoTDocumentKindEnum.ThingModel, Is.EqualTo(1));
            Assert.That((int)WoTDocumentKindEnum.All, Is.EqualTo(2));
            Assert.That((int)WoTEventIdentityModeEnum.LocalReEmission, Is.Zero);
            Assert.That((int)WoTEventIdentityModeEnum.TransparentForwarding, Is.EqualTo(1));
            Assert.That(ObjectTypes.WoTEventBindingType, Is.EqualTo(207u));
            Assert.That(ObjectTypes.WoTProjectionGroupType, Is.EqualTo(208u));
            Assert.That(Methods.WoTRegistryType_CreateDocumentGroup, Is.EqualTo(324u));
            Assert.That(Methods.WoTRegistryType_GetOrCreateDocumentGroup, Is.EqualTo(327u));
            Assert.That(Methods.WoTEventBindingType_GetEventProvenance, Is.EqualTo(367u));
            Assert.That(Variables.WoTProjectionGroupType_ProjectionRoot, Is.EqualTo(372u));
            Assert.That(Variables.WoTDocumentType_ProjectionMembershipDigest, Is.EqualTo(373u));
        }

        /// <summary>
        /// Verifies that canonical capabilities retain optional presence in native encoding.
        /// </summary>
        [Test]
        public void CanonicalCapabilitiesRetainOptionalPresenceInNativeEncoding()
        {
            var value = new CapabilitiesSnapshotDataType
            {
                EncodingMask = (uint)(CapabilitiesSnapshotDataTypeFields.Pagination |
                    CapabilitiesSnapshotDataTypeFields.Flags),
                Pagination = false,
                Flags = ["pagination"]
            };
            IServiceMessageContext context = ServiceMessageContext.CreateEmpty(null!);
            byte[] bytes;
            using (var encoder = new BinaryEncoder(context))
            {
                value.Encode(encoder);
                bytes = encoder.CloseAndReturnBuffer()!;
            }
            using var decoder = new BinaryDecoder(bytes, context);
            var decoded = new CapabilitiesSnapshotDataType();
            decoded.Decode(decoder);

            Assert.That(decoded.TypeId, Is.EqualTo(new ExpandedNodeId(128, RegistryNamespace)));
            Assert.That(decoded.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(129, RegistryNamespace)));
            Assert.That(decoded.XmlEncodingId.IsNull, Is.True);
            Assert.That(decoded.EncodingMask, Is.EqualTo(value.EncodingMask));
            Assert.That(decoded.Pagination, Is.False);
            Assert.That(decoded.Flags, Is.EqualTo(value.Flags));
            Assert.That(decoded.EncodingMask & (uint)CapabilitiesSnapshotDataTypeFields.ShortSelf, Is.Zero);
        }

        /// <summary>
        /// Verifies that event provenance retains present null source facts in native encoding.
        /// </summary>
        [Test]
        public void EventProvenanceRetainsPresentNullSourceFactsInNativeEncoding()
        {
            var value = new WoTEventOriginDataType
            {
                EncodingMask = (uint)(WoTEventOriginDataTypeFields.SourceEventId |
                    WoTEventOriginDataTypeFields.SourceBranchId),
                IdentityMode = WoTEventIdentityModeEnum.TransparentForwarding,
                BindingId = "binding",
                Generation = 7,
                SourceDocumentId = "urn:test:source",
                SourceEventId = default,
                SourceBranchId = ExpandedNodeId.Null,
                ReceiveTime = new DateTimeUtc(new DateTime(2026, 9, 12, 1, 2, 3, DateTimeKind.Utc))
            };
            IServiceMessageContext context = ServiceMessageContext.CreateEmpty(null!);
            byte[] bytes;
            using (var encoder = new BinaryEncoder(context))
            {
                value.Encode(encoder);
                bytes = encoder.CloseAndReturnBuffer()!;
            }
            using var decoder = new BinaryDecoder(bytes, context);
            var decoded = new WoTEventOriginDataType();
            decoded.Decode(decoder);

            Assert.That(decoded.TypeId, Is.EqualTo(new ExpandedNodeId(206, ConnectivityNamespace)));
            Assert.That(decoded.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(359, ConnectivityNamespace)));
            Assert.That(decoded.XmlEncodingId.IsNull, Is.True);
            Assert.That(decoded.EncodingMask, Is.EqualTo(value.EncodingMask));
            Assert.That(decoded.IdentityMode, Is.EqualTo(WoTEventIdentityModeEnum.TransparentForwarding));
            Assert.That(decoded.BindingId, Is.EqualTo("binding"));
            Assert.That(decoded.Generation, Is.EqualTo(7));
            Assert.That(decoded.SourceDocumentId, Is.EqualTo("urn:test:source"));
            Assert.That(decoded.SourceEventId.IsNull, Is.True);
            Assert.That(decoded.SourceBranchId.IsNull, Is.True);
            Assert.That(decoded.ReceiveTime, Is.EqualTo(value.ReceiveTime));
            Assert.That(decoded.EncodingMask & (uint)WoTEventOriginDataTypeFields.SourceTime, Is.Zero);
        }

        /// <summary>
        /// Verifies that generated successor method states retain every ordered native argument.
        /// </summary>
        /// <param name="name">The name of the method under test.</param>
        /// <param name="inputNames">The input names used by this test case.</param>
        /// <param name="inputTypes">The input types used by this test case.</param>
        /// <param name="outputNames">The output names used by this test case.</param>
        /// <param name="outputTypes">The output types used by this test case.</param>
        [TestCase("createGroup", "Kind,CatalogUri", "wot:187,23751", "GroupNodeId,AssignedGroupId", "17,12")]
        [TestCase("getGroup", "Kind,CatalogUri", "wot:187,23751", "GroupNodeId,AssignedGroupId,Created", "17,12,1")]
        [TestCase("createTd", "ThingId,VersionId,RequestFileOpen", "23751,12,1",
            "LogicalResourceNodeId,VersionNodeId,AssignedResourceId,AssignedVersionId,FileHandle", "17,17,12,12,7")]
        [TestCase("createTm", "ModelId,VersionId,RequestFileOpen", "23751,12,1",
            "LogicalResourceNodeId,VersionNodeId,AssignedResourceId,AssignedVersionId,FileHandle", "17,17,12,12,7")]
        [TestCase("getTd", "ThingId,VersionId,RequestFileOpen", "23751,12,1",
            "LogicalResourceNodeId,VersionNodeId,AssignedResourceId,AssignedVersionId,FileHandle," +
            "CreatedResource,CreatedVersion",
            "17,17,12,12,7,1,1")]
        [TestCase("getTm", "ModelId,VersionId,RequestFileOpen", "23751,12,1",
            "LogicalResourceNodeId,VersionNodeId,AssignedResourceId,AssignedVersionId,FileHandle," +
            "CreatedResource,CreatedVersion",
            "17,17,12,12,7,1,1")]
        [TestCase("provenance", "EventId", "15", "Origin", "wot:206")]
        public void GeneratedSuccessorMethodStatesRetainEveryOrderedNativeArgument(
            string name, string inputNames, string inputTypes, string outputNames, string outputTypes)
        {
            var context = new SystemContext(null!) { NamespaceUris = new NamespaceTable() };
            context.NamespaceUris.GetIndexOrAppend("urn:test:unrelated");
            context.NamespaceUris.GetIndexOrAppend(ConnectivityNamespace);
            context.NamespaceUris.GetIndexOrAppend(RegistryNamespace);
            MethodState method = name switch
            {
                "createGroup" => context.CreateInstanceOfCreateDocumentGroupMethodType(),
                "getGroup" => context.CreateInstanceOfGetOrCreateDocumentGroupMethodType(),
                "createTd" => context.CreateInstanceOfCreateThingDescriptionResourceMethodType(),
                "createTm" => context.CreateInstanceOfCreateThingModelResourceMethodType(),
                "getTd" => context.CreateInstanceOfGetOrCreateThingDescriptionResourceMethodType(),
                "getTm" => context.CreateInstanceOfGetOrCreateThingModelResourceMethodType(),
                "provenance" => context.CreateInstanceOfGetEventProvenanceMethodType(),
                _ => throw new ArgumentOutOfRangeException(nameof(name))
            };

            Assert.That(method.InputArguments, Is.Not.Null);
            Assert.That(method.OutputArguments, Is.Not.Null);
            AssertSignature(method.InputArguments!.Value, inputNames, inputTypes, context.NamespaceUris);
            AssertSignature(method.OutputArguments!.Value, outputNames, outputTypes, context.NamespaceUris);
        }

        /// <summary>
        /// Verifies that generated projection and event binding nodes retain required typed members.
        /// </summary>
        [Test]
        public void GeneratedProjectionAndEventBindingNodesRetainRequiredTypedMembers()
        {
            var context = new SystemContext(null!) { NamespaceUris = new NamespaceTable() };
            context.NamespaceUris.GetIndexOrAppend("urn:test:unrelated");
            ushort ns = context.NamespaceUris.GetIndexOrAppend(ConnectivityNamespace);
            context.NamespaceUris.GetIndexOrAppend(RegistryNamespace);
            WoTProjectionGroupState group = context.CreateInstanceOfWoTProjectionGroupType();
            WoTEventBindingState binding = context.CreateInstanceOfWoTEventBindingType();

            Assert.That(group.TypeDefinitionId, Is.EqualTo(new NodeId(208, ns)));
            Assert.That(group.ProjectionRoot, Is.Not.Null);
            Assert.That(group.ProjectionRoot!.DataType, Is.EqualTo(Ua.DataTypeIds.NodeId));
            Assert.That(group.ProjectionRoot.ValueRank, Is.EqualTo(ValueRanks.Scalar));
            Assert.That(group.ProjectionRoot.AccessLevel, Is.EqualTo(AccessLevels.CurrentRead));
            Assert.That(group.ProjectionRoot.ModellingRuleId.IsNull, Is.True,
                "An instantiated child does not retain the declaration-only modelling rule.");
            Assert.That(binding.TypeDefinitionId, Is.EqualTo(new NodeId(207, ns)));
            Assert.That(binding.IdentityMode!.DataType, Is.EqualTo(new NodeId(205, ns)));
            Assert.That(binding.Availability!.DataType, Is.EqualTo(Ua.DataTypeIds.StatusCode));
            Assert.That(binding.SourceServerUri, Is.Null);
            Assert.That(binding.GetEventProvenance, Is.Not.Null);
            AssertSignature(binding.GetEventProvenance!.InputArguments!.Value, "EventId", "15", context.NamespaceUris);
            AssertSignature(
                binding.GetEventProvenance.OutputArguments!.Value, "Origin", "wot:206", context.NamespaceUris);
        }

        private static void AssertSignature(
            ArrayOf<Argument> arguments, string names, string types, NamespaceTable namespaces)
        {
            string[] expectedNames = names.Split(',');
            string[] expectedTypes = types.Split(',');
            Assert.That(arguments.Count, Is.EqualTo(expectedNames.Length));
            for (int index = 0; index < arguments.Count; index++)
            {
                string expectedType = expectedTypes[index];
                const string wotPrefix = "wot:";
                bool isWot = expectedType.StartsWith(wotPrefix, StringComparison.Ordinal);
                uint id = uint.Parse(
                    isWot ? expectedType[wotPrefix.Length..] : expectedType, CultureInfo.InvariantCulture);
                var dataType = new NodeId(id, isWot ? namespaces.GetIndexOrAppend(ConnectivityNamespace) : (ushort)0);
                Assert.That(arguments[index].Name, Is.EqualTo(expectedNames[index]));
                Assert.That(arguments[index].DataType, Is.EqualTo(dataType));
                Assert.That(arguments[index].ValueRank, Is.EqualTo(ValueRanks.Scalar));
                Assert.That(arguments[index].ArrayDimensions.Count, Is.Zero);
            }
        }
    }
}
