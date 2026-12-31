// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.XRegistry;
using UaBrowseNames = Opc.Ua.BrowseNames;
using UaDataTypeIds = Opc.Ua.DataTypeIds;
using UaObjectIds = Opc.Ua.ObjectIds;
using UaObjectTypeIds = Opc.Ua.ObjectTypeIds;

namespace Opc.Ua.OpenUsd.ModelHandoff
{
    /// <summary>
    /// Compares the SDK's generated model to the pinned source declarations.
    /// </summary>
    [TestFixture]
    public sealed partial class GeneratedOpenUsdContractTests
    {
        /// <summary>
        /// Checks that the SDK's xRegistry model resolves each imported Binding root.
        /// </summary>
        [Test]
        [Category("CTT-OU-Namespace-02")]
        public void BindingCloudDependencyResolvesInTheCurrentModel()
        {
            XElement binding = ReadBinding();
            XElement required = binding.Descendants(s_nodes + "RequiredModel")
                .Single(node => Attr(node, "ModelUri") == k_cloudUri);
            Assert.That(Attr(required, "ModelVersion"), Is.EqualTo("1.0.0"));
            Assert.That(Attr(required, "XmlSchemaUri"), Is.EqualTo(k_cloudUri + "Types.xsd"));

            string[] ids = ["ns=1;i=1", "ns=1;i=2", "ns=1;i=3", "ns=1;i=115", "ns=1;i=132", "ns=1;i=388"];
            string[] names = ["RegistryType", "GroupType", "ResourceType", "ResourceVersionsType",
                "GroupCollectionType", "ResourceCollectionType"];
            Assert.That(binding.Descendants(s_nodes + "Reference")
                .Where(r => Attr(r, "ReferenceType") == "HasSubtype" &&
                    r.Value.StartsWith("ns=1;", StringComparison.Ordinal))
                .Select(r => r.Value).Distinct(), Is.EquivalentTo(ids));

            var cloud = XElement.Load(Path.Combine(
                TestContext.CurrentContext.TestDirectory, "Models", "Opc.Ua.XRegistry.NodeSet2.xml"));
            XElement imported = cloud.Element(s_nodes + "Models")!.Elements(s_nodes + "Model").Single();
            foreach (string attribute in new[] { "ModelUri", "XmlSchemaUri", "ModelVersion" })
            {
                Assert.That(Attr(imported, attribute), Is.EqualTo(Attr(required, attribute)), attribute);
            }
            Assert.That(cloud.Element(s_nodes + "NamespaceUris")!.Elements().First().Value,
                Is.EqualTo(k_cloudUri));
            Assert.That(cloud.Elements().Count(n => n.Attribute("NodeId") != null), Is.EqualTo(436));
            Assert.That(ids.Select(id => Attr(cloud.Elements(s_nodes + "UAObjectType")
                .Single(n => Attr(n, "NodeId") == id), "BrowseName")),
                Is.EqualTo(names.Select(n => "1:" + n)));
        }

        /// <summary>
        /// Verifies every direct xRegistry import against generated types with both namespace orders.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-OU-Namespace-02")]
        [Category("CTT-OU-Namespace-03")]
        public void ImportedTypesRetainTheRegisteredNamespace(bool cloudFirst)
        {
            SystemContext context = NewContext(cloudFirst);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            XElement binding = ReadBinding();
            string[] uris = binding.Element(s_nodes + "NamespaceUris")!.Elements().Select(n => n.Value).ToArray();
            int imported = 0;
            foreach (XElement type in binding.Elements(s_nodes + "UAObjectType"))
            {
                XElement declaration = type.Element(s_nodes + "References")!.Elements()
                    .Single(r => Attr(r, "ReferenceType") == "HasSubtype" && (bool?)r.Attribute("IsForward") == false);
                var expected = NodeId.Parse(declaration.Value);
                if (expected.NamespaceIndex == 0 || uris[expected.NamespaceIndex - 1] != k_cloudUri)
                {
                    continue;
                }
                var local = NodeId.Parse(Attr(type, "NodeId"));
                BaseObjectTypeState actual = FindType(nodes, local.WithNamespaceIndex(
                    context.NamespaceUris.GetIndexOrAppend(uris[local.NamespaceIndex - 1])));
                Assert.That(context.NamespaceUris.GetString(actual.SuperTypeId.NamespaceIndex),
                    Is.EqualTo(k_cloudUri), actual.BrowseName.ToString());
                Assert.That(actual.SuperTypeId.WithNamespaceIndex(0), Is.EqualTo(expected.WithNamespaceIndex(0)));
                imported++;
            }
            Assert.That(imported, Is.EqualTo(7));
        }

        /// <summary>
        /// Verifies the common authoring contract consumed by composition, telemetry, PubSub, and samples.
        /// </summary>
        [Test]
        public void GeneratedBindingSelectorsAndFieldIdentityMatchFrozenDeclarations()
        {
            SystemContext context = NewContext(cloudFirst: true);
            NodeStateCollection generated = new NodeStateCollection().AddOpcUaOpenUsd(context);
            XElement binding = ReadBinding();
            var declarations = binding.Elements()
                .Where(node => node.Attribute("NodeId") != null)
                .ToDictionary(node => Attr(node, "NodeId"), StringComparer.Ordinal);
            var aliases = binding.Element(s_nodes + "Aliases")!.Elements()
                .ToDictionary(alias => Attr(alias, "Alias"), alias => alias.Value, StringComparer.Ordinal);
            (uint Owner, string[] Properties)[] groups =
            [
                (32, ["Stage", "PrimPath"]),
                (7, ["BindingDefinitionId", "Enabled", "SourceNodeId", "SourceBrowsePath", "TargetStage",
                    "TargetPrimPath", "TargetPropertyName", "TargetUsdTypeName"]),
                (67, ["BindingDefinitionId", "Enabled", "Cardinality", "CompositionArc", "ComponentReferenceType",
                    "ComponentBrowsePath", "ComponentTypeDefinition", "ComponentRepresentation", "TargetPrimPath",
                    "TargetPrimNameSource", "Dynamic", "ChangeEventSource", "ComponentServerUri",
                    "ComponentEndpointUrl", "ComponentExpandedNodeId", "ComponentAssetReference",
                    "ComponentAssetNode"]),
                (142, ["Publication", "DataSetFieldId", "Binding", "OriginServerUri", "ConfigurationRevision",
                    "ReceiptTimeout"])
            ];
            foreach ((uint owner, string[] properties) in groups)
            {
                string ownerId = $"ns=2;i={owner}";
                BaseObjectTypeState type = FindType(generated, Id(context, k_bindingUri, owner));
                foreach (string name in properties)
                {
                    XElement member = binding.Elements(s_nodes + "UAVariable")
                        .Single(node => (string?)node.Attribute("ParentNodeId") == ownerId &&
                            Attr(node, "BrowseName") == "2:" + name);
                    var actual = (BaseVariableState)Child(context, type, Name(context, k_bindingUri, name));
                    string dataType = Attr(member, "DataType");
                    Assert.That(actual.NodeId, Is.EqualTo(Remap(Attr(member, "NodeId"))), name);
                    string dataTypeId = aliases.TryGetValue(dataType, out string? alias) ? alias : dataType;
                    Assert.That(actual.DataType, Is.EqualTo(Remap(dataTypeId)), name);
                    Assert.That(actual.ValueRank, Is.EqualTo((int)member.Attribute("ValueRank")!), name);
                    Assert.That(actual.ReferenceTypeId, Is.EqualTo(Opc.Ua.ReferenceTypeIds.HasProperty), name);
                    Assert.That(actual.ModellingRuleId,
                        Is.EqualTo(Remap(Reference(member, "HasModellingRule"))), name);
                }
            }

            BaseObjectTypeState representation = FindType(generated, Id(context, k_bindingUri, 32));
            foreach (string modelId in new[] { "ns=2;i=36", "ns=2;i=85" })
            {
                XElement member = declarations[modelId];
                string name = Attr(member, "BrowseName")[2..];
                BaseInstanceState actual = Child(context, representation, Name(context, k_bindingUri, name));
                Assert.That(actual.NodeId, Is.EqualTo(Remap(modelId)), name);
                Assert.That(actual.TypeDefinitionId, Is.EqualTo(Remap(Reference(member, "HasTypeDefinition"))), name);
                Assert.That(actual.ReferenceTypeId, Is.EqualTo(Opc.Ua.ReferenceTypeIds.HasComponent), name);
                Assert.That(actual.ModellingRuleId, Is.EqualTo(Remap(Reference(member, "HasModellingRule"))), name);
            }

            NodeId Remap(string text)
            {
                var id = NodeId.Parse(text);
                return id.NamespaceIndex == 2 ? id.WithNamespaceIndex(
                    checked((ushort)context.NamespaceUris.GetIndex(k_bindingUri))) : id;
            }

            static string Reference(XElement node, string kind) =>
                node.Descendants(s_nodes + "Reference").Single(edge => Attr(edge, "ReferenceType") == kind).Value;
        }

        /// <summary>
        /// Checks generated type identities and the direct qualified supertypes across Cloud imports.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-OU-Namespace-03")]
        [Category("CTT-OU-Namespace-04")]
        [Category("CTT-OU-ArtifactRegistry-01")]
        public void GeneratedArtifactTypesResolveExactQualifiedSupertypes(bool cloudFirst)
        {
            SystemContext context = NewContext(cloudFirst);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            XElement binding = ReadBinding();
            var aliases = binding.Element(s_nodes + "Aliases")!.Elements()
                .ToDictionary(alias => Attr(alias, "Alias"), alias => alias.Value, StringComparer.Ordinal);
            var declarations = binding.Elements().ToLookup(n => (string?)n.Attribute("ParentNodeId"));
            (uint Id, string Name, uint BaseId, string BaseUri, Type State, Type Base, bool Abstract)[] types =
            [
                (97, "OpenUsdArtifactRegistryType", 1, k_cloudUri, typeof(OpenUsdArtifactRegistryState),
                    typeof(RegistryState), false),
                (124, "OpenUsdGroupType", 2, k_cloudUri, typeof(OpenUsdGroupState), typeof(GroupState), true),
                (98, "OpenUsdAssetGroupType", 124, k_bindingUri, typeof(OpenUsdAssetGroupState),
                    typeof(OpenUsdGroupState), false),
                (100, "OpenUsdSchemaPluginGroupType", 124, k_bindingUri, typeof(OpenUsdSchemaPluginGroupState),
                    typeof(OpenUsdGroupState), false),
                (88, "OpenUsdAssetType", 3, k_cloudUri, typeof(OpenUsdAssetState), typeof(ResourceState), false),
                (113, "OpenUsdAssetVersionsType", 115, k_cloudUri, typeof(OpenUsdAssetVersionsState),
                    typeof(ResourceVersionsState), false),
                (203, "OpenUsdAssetGroupCollectionType", 132, k_cloudUri, typeof(OpenUsdAssetGroupCollectionState),
                    typeof(GroupCollectionState), false),
                (205, "OpenUsdSchemaPluginGroupCollectionType", 132, k_cloudUri,
                    typeof(OpenUsdSchemaPluginGroupCollectionState), typeof(GroupCollectionState), false),
                (207, "OpenUsdAssetCollectionType", 388, k_cloudUri, typeof(OpenUsdAssetCollectionState),
                    typeof(ResourceCollectionState), false)
            ];
            foreach (var (id, name, baseId, uri, type, superType, isAbstract) in types)
            {
                BaseObjectTypeState node = FindType(nodes, Id(context, k_bindingUri, id));
                Assert.That(node.BrowseName, Is.EqualTo(Name(context, k_bindingUri, name)), name);
                Assert.That(node.SuperTypeId, Is.EqualTo(Id(context, uri, baseId)), name);
                Assert.That(node.IsAbstract, Is.EqualTo(isAbstract), name);
                Assert.That(type.BaseType, Is.EqualTo(superType), name);
                foreach (XElement member in declarations[$"ns=2;i={id}"])
                {
                    string qualified = Attr(member, "BrowseName");
                    string memberUri = qualified.StartsWith("1:", StringComparison.Ordinal) ? k_cloudUri : k_bindingUri;
                    BaseInstanceState child = Child(context, node, Name(context, memberUri, qualified[2..]));
                    Assert.That(child.NodeId, Is.EqualTo(Remap(Attr(member, "NodeId"))), qualified);
                    Assert.That("UA" + child.NodeClass, Is.EqualTo(member.Name.LocalName), qualified);
                    XElement references = member.Element(s_nodes + "References")!;
                    XElement rule = references.Elements().Single(r => Attr(r, "ReferenceType") == "HasModellingRule");
                    Assert.That(child.ModellingRuleId, Is.EqualTo(Remap(rule.Value)), qualified);
                    XElement? definition = references.Elements()
                        .SingleOrDefault(r => Attr(r, "ReferenceType") == "HasTypeDefinition");
                    if (definition is not null)
                    {
                        Assert.That(child.TypeDefinitionId, Is.EqualTo(Remap(definition.Value)), qualified);
                    }
                    if (child is BaseVariableState property)
                    {
                        Assert.That(property.DataType, Is.EqualTo(Remap(Attr(member, "DataType"))), qualified);
                        Assert.That(property.ValueRank, Is.EqualTo((int?)member.Attribute("ValueRank") ?? -1),
                            qualified);
                    }
                }
            }

            NodeId Remap(string text)
            {
                var id = NodeId.Parse(aliases.TryGetValue(text, out string? alias) ? alias : text);
                return id.NamespaceIndex == 2
                    ? id.WithNamespaceIndex(checked((ushort)context.NamespaceUris.GetIndex(k_bindingUri)))
                    : id;
            }
        }

        /// <summary>
        /// Checks the generated empty root and its namespace-qualified discovery children.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-OU-Discovery-02")]
        [Category("CTT-OU-Discovery-03")]
        [Category("CTT-OU-Discovery-04")]
        [Category("CTT-OU-Discovery-05")]
        public void RootFactoryMaterializesQualifiedDiscoveryFolders(bool cloudFirst)
        {
            SystemContext context = NewContext(cloudFirst);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            BaseObjectTypeState type = FindType(nodes, Id(context, k_bindingUri, 37));
            var defaultName = (PropertyState<QualifiedName>)Child(
                context, type, new QualifiedName(UaBrowseNames.DefaultInstanceBrowseName));
            Assert.That(defaultName.NodeId, Is.EqualTo(Id(context, k_bindingUri, 222)));
            Assert.That(defaultName.Value, Is.EqualTo(Name(context, k_bindingUri, "OpenUSD")));

            var server = new BaseObjectState(null) { NodeId = UaObjectIds.Server };
            OpenUsdRootState root = context.CreateInstanceOfOpenUsdRootType(server, defaultName.Value);
            Assert.That(root.BrowseName, Is.EqualTo(defaultName.Value));
            foreach (string name in new[] { "Stages", "Representations" })
            {
                BaseInstanceState folder = Child(context, root, Name(context, k_bindingUri, name));
                Assert.That(folder.TypeDefinitionId, Is.EqualTo(UaObjectTypeIds.FolderType));
                Assert.That(folder.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
                Assert.That(Children(context, folder), Is.Empty);
                Assert.That(Children(context, root).Any(c => c.BrowseName == Name(context, k_cloudUri, name)),
                    Is.False);
            }
            Assert.That(root.Artifacts, Is.Null);
            Assert.That(root.PubSubTargets, Is.Null);
            Assert.That(Child(context, type, Name(context, k_bindingUri, "Artifacts")).TypeDefinitionId,
                Is.EqualTo(Id(context, k_bindingUri, 97)));
            Assert.That(Child(context, type, Name(context, k_bindingUri, "PubSubTargets")).TypeDefinitionId,
                Is.EqualTo(UaObjectTypeIds.FolderType));
        }

        /// <summary>
        /// Exercises the generated mandatory collection topology and the candidate's inherited fields.
        /// </summary>
        [Test]
        [Category("CTT-OU-ArtifactRegistry-02")]
        [Category("CTT-OU-ArtifactRegistry-03")]
        [Category("CTT-OU-ArtifactRegistry-05")]
        public void RegistryFactoriesMaterializeTypedCollectionsAndDropLegacyIds()
        {
            SystemContext context = NewContext(cloudFirst: false);
            OpenUsdRootState root =
                context.CreateInstanceOfOpenUsdRootType(
                    new BaseObjectState(null), Name(context, k_bindingUri, "OpenUSD"));
            OpenUsdArtifactRegistryState registry =
                context.CreateInstanceOfOpenUsdArtifactRegistryType(root, Name(context, k_bindingUri, "Artifacts"));
            BaseInstanceState assetGroups = CheckCollection(context, registry, "usdassetgroups", 203);
            BaseInstanceState pluginGroups = CheckCollection(context, registry, "usdschemaplugingroups", 205);
            var model = (FileState)Child(context, registry, Name(context, k_cloudUri, "Model"));
            Assert.That(model.TypeDefinitionId, Is.EqualTo(UaObjectTypeIds.FileType));
            Assert.That(model.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
            Assert.That(registry.Xid, Is.Not.Null);
            Assert.That(registry.Epoch, Is.Not.Null);
            Assert.That(registry.SpecVersion, Is.Not.Null);
            Assert.That(registry.Capabilities, Is.Not.Null);

            OpenUsdAssetGroupState assetGroup =
                context.CreateInstanceOfOpenUsdAssetGroupType(assetGroups, Name(context, k_cloudUri, "asset"));
            OpenUsdSchemaPluginGroupState pluginGroup =
                context.CreateInstanceOfOpenUsdSchemaPluginGroupType(
                    pluginGroups, Name(context, k_cloudUri, "plugin"));
            Assert.That(assetGroup.AssetContainerId, Is.Not.Null);
            Assert.That(pluginGroup.PluginName, Is.Not.Null);
            BaseInstanceState assets = CheckCollection(context, assetGroup, "usdassets", 207);
            CheckCollection(context, pluginGroup, "usdassets", 207);
            foreach (OpenUsdGroupState group in new OpenUsdGroupState[] { pluginGroup, assetGroup })
            {
                Assert.That(group.Xid, Is.Not.Null);
                Assert.That(group.Epoch, Is.Null);
                group.AddEpoch(context);
                Assert.That(group.Epoch?.BrowseName, Is.EqualTo(Name(context, k_cloudUri, "Epoch")));
                Assert.That(Children(context, group).Any(c => c.BrowseName == Name(context, k_cloudUri, "GroupId")),
                    Is.False);
            }

            OpenUsdAssetState asset = context.CreateInstanceOfOpenUsdAssetType(
                assets, Name(context, k_cloudUri, "item"));
            Assert.That(asset.Xid, Is.Not.Null);
            Assert.That(asset.Epoch, Is.Null);
            asset.AddEpoch(context);
            Assert.That(asset.Epoch?.BrowseName, Is.EqualTo(Name(context, k_cloudUri, "Epoch")));
            Assert.That(asset.Versions, Is.Null);
            Assert.That(asset.VersionId, Is.Null);
            Assert.That(asset.AssetIdentifier, Is.Not.Null);
            Assert.That(asset.AssetKind, Is.Not.Null);
            Assert.That(Children(context, asset).Any(c => c.BrowseName == Name(context, k_cloudUri, "ResourceId")),
                Is.False);
        }

        /// <summary>
        /// Verifies the detached shape needed by delivery without locally admitting a resource.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-OU-ArtifactRegistry-02")]
        [Category("CTT-OU-ArtifactRegistry-03")]
        [Category("CTT-OU-ArtifactRegistry-05")]
        public void GeneratedAssetDeliverySeparatesSourceAndVersionIdentity(bool cloudFirst)
        {
            SystemContext context = NewContext(cloudFirst);
            OpenUsdRootState root = context.CreateInstanceOfOpenUsdRootType(
                new BaseObjectState(null), Name(context, k_bindingUri, "OpenUSD"));
            OpenUsdArtifactRegistryState registry = root.CreateOrReplaceArtifacts(
                context, context.CreateInstanceOfOpenUsdArtifactRegistryType(
                    root, Name(context, k_bindingUri, "Artifacts")));

            registry.Xid!.Value = "/";
            registry.Epoch!.Value = 7u;
            registry.SpecVersion!.Value = "probe-edition";
            Assert.That(((PropertyState<string>)Child(context, registry, Name(context, k_cloudUri, "Xid"))).Value,
                Is.EqualTo("/"));
            Assert.That(((PropertyState<uint>)Child(context, registry, Name(context, k_cloudUri, "Epoch"))).Value,
                Is.EqualTo(7u));
            Assert.That(((PropertyState<string>)Child(context, registry, Name(context, k_cloudUri, "SpecVersion")))
                .Value, Is.EqualTo("probe-edition"));
            BaseInstanceState capabilities = Child(context, registry, Name(context, k_cloudUri, "Capabilities"));
            BaseInstanceState model = Child(context, registry, Name(context, k_cloudUri, "Model"));
            Assert.That(capabilities, Is.SameAs(registry.Capabilities));
            Assert.That(capabilities, Is.Not.SameAs(model));
            foreach (BaseInstanceState file in new[] { capabilities, model })
            {
                Assert.That(file.TypeDefinitionId, Is.EqualTo(UaObjectTypeIds.FileType));
                Assert.That(file.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
            }

            BaseInstanceState groups = CheckCollection(context, registry, "usdassetgroups", 203);
            CheckCollection(context, registry, "usdschemaplugingroups", 205);
            OpenUsdAssetGroupState group =
                context.CreateInstanceOfOpenUsdAssetGroupType(groups, Name(context, k_cloudUri, "pump-cell"));
            group.ReferenceTypeId = ReferenceTypeIds.Organizes;
            groups.AddChild(group);
            group.Xid!.Value = "/usdassetgroups/pump-cell";
            group.AssetContainerId!.Value = "Pump Cell";
            Assert.That(Child(context, groups, Name(context, k_cloudUri, "pump-cell")), Is.SameAs(group));
            Assert.That(Children(context, registry), Does.Not.Contain(group));
            Assert.That(((PropertyState<string>)Child(context, group, Name(context, k_bindingUri, "AssetContainerId")))
                .Value, Is.EqualTo("Pump Cell"));

            BaseInstanceState resources = CheckCollection(context, group, "usdassets", 207);
            OpenUsdAssetState resource =
                context.CreateInstanceOfOpenUsdAssetType(resources, Name(context, k_cloudUri, "pump-layer"));
            resource.ReferenceTypeId = ReferenceTypeIds.Organizes;
            resources.AddChild(resource);
            resource.Xid!.Value = "/usdassetgroups/pump-cell/usdassets/pump-layer";
            resource.AssetIdentifier!.Value = "plant/Pump.usda";
            resource.AddVersionId(context).VersionId!.Value = "v7";
            Assert.That(Child(context, resources, Name(context, k_cloudUri, "pump-layer")), Is.SameAs(resource));
            Assert.That(Children(context, group), Does.Not.Contain(resource));
            Assert.That(
                ((PropertyState<string>)Child(context, resource, Name(context, k_bindingUri, "AssetIdentifier"))).Value,
                Is.EqualTo("plant/Pump.usda"));

            OpenUsdAssetVersionsState versions = resource.CreateOrReplaceVersions(
                context, context.CreateInstanceOfOpenUsdAssetVersionsType(
                    resource, Name(context, k_cloudUri, "Versions")));
            OpenUsdAssetState version = context.CreateInstanceOfOpenUsdAssetType(
                versions, Name(context, k_cloudUri, "v7"));
            version.ReferenceTypeId = ReferenceTypeIds.Organizes;
            versions.AddChild(version);
            version.Xid!.Value = "/usdassetgroups/pump-cell/usdassets/pump-layer/versions/v7";
            Assert.That(Child(context, resource, Name(context, k_cloudUri, "Versions")), Is.SameAs(versions));
            Assert.That(Child(context, versions, Name(context, k_cloudUri, "v7")), Is.SameAs(version));
            Assert.That(version.Parent, Is.SameAs(versions));
            Assert.That(versions.Parent, Is.SameAs(resource));
            Assert.That(version.BrowseName.Name, Is.EqualTo(resource.VersionId!.Value));
            Assert.That(version.Xid.Value, Is.Not.EqualTo(resource.Xid.Value));
            Assert.That(version.VersionId, Is.Null);
            Assert.That(version.Versions, Is.Null);
        }

        /// <summary>
        /// Checks the exact family-specific registration signatures, not registration or retry behavior.
        /// </summary>
        [TestCase(134u, "CreateSchemaPluginGroup", "PluginName", false)]
        [TestCase(152u, "CreateAssetContainerGroup", "AssetContainerId", false)]
        [TestCase(216u, "GetOrCreateAssetContainerGroup", "AssetContainerId", true)]
        [TestCase(219u, "GetOrCreateSchemaPluginGroup", "PluginName", true)]
        [Category("CTT-OU-ArtifactRegistry-07")]
        [Category("CTT-OU-ArtifactRegistry-17")]
        public void GeneratedRegistrationSignaturesAreFamilySpecific(
            uint id, string name, string source, bool getOrCreate)
        {
            SystemContext context = NewContext(cloudFirst: false);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            BaseObjectTypeState type = FindType(nodes, Id(context, k_bindingUri, 97));
            var method = (MethodState)Child(context, type, Name(context, k_bindingUri, name));
            Assert.That(method.NodeId, Is.EqualTo(Id(context, k_bindingUri, id)));
            Assert.That(method.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasComponent));
            Assert.That(method.ModellingRuleId, Is.EqualTo(UaObjectIds.ModellingRule_Optional));
            CheckArguments(context, method.InputArguments!, id + 1, UaBrowseNames.InputArguments,
                [(source, UaDataTypeIds.String)]);
            CheckArguments(context, method.OutputArguments!, id + 2, UaBrowseNames.OutputArguments, getOrCreate
                ? [("GroupNodeId", UaDataTypeIds.NodeId), ("Created", UaDataTypeIds.Boolean)]
                : [("GroupNodeId", UaDataTypeIds.NodeId)]);
        }

        /// <summary>
        /// Checks the exact qualified closure declarations and read-only access masks.
        /// </summary>
        [Test]
        [Category("CTT-OU-AssetDelivery-01")]
        [Category("CTT-OU-AssetDelivery-02")]
        public void ClosureDeclarationsPreserveQualifiedTypesRanksAndReadMasks()
        {
            SystemContext context = NewContext(cloudFirst: true);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            BaseObjectTypeState stage = FindType(nodes, Id(context, k_bindingUri, 27));
            BaseInstanceState manifest = Child(context, stage, Name(context, k_bindingUri, "ClosureManifest"));
            Assert.That(manifest.NodeId, Is.EqualTo(Id(context, k_bindingUri, 191)));
            Assert.That(manifest.TypeDefinitionId, Is.EqualTo(Id(context, k_bindingUri, 182)));
            BaseObjectTypeState entry = FindType(nodes, Id(context, k_bindingUri, 183));
            (uint Id, string Name, NodeId Type, int Rank, bool Optional)[] fields =
            [
                (185, "AssetNodeId", UaDataTypeIds.NodeId, -1, false),
                (186, "VersionId", UaDataTypeIds.String, -1, false),
                (187, "Digest", UaDataTypeIds.ByteString, -1, false),
                (188, "DigestAlgorithm", Id(context, k_bindingUri, 46), -1, false),
                (189, "DependsOn", UaDataTypeIds.String, 1, false),
                (192, "DependencyTargets", UaDataTypeIds.NodeId, 1, false),
                (190, "OriginResourceXid", UaDataTypeIds.String, -1, true)
            ];
            foreach ((uint id, string name, NodeId dataType, int rank, bool optional) in fields)
            {
                var property = (BaseVariableState)Child(context, entry, Name(context, k_bindingUri, name));
                Assert.That(property.NodeId, Is.EqualTo(Id(context, k_bindingUri, id)), name);
                Assert.That(property.DataType, Is.EqualTo(dataType), name);
                Assert.That(property.ValueRank, Is.EqualTo(rank), name);
                Assert.That(property.ModellingRuleId,
                    Is.EqualTo(optional ? UaObjectIds.ModellingRule_Optional : UaObjectIds.ModellingRule_Mandatory),
                    name);
                Assert.That(property.AccessLevel, Is.EqualTo(AccessLevels.CurrentRead), name);
            }
        }

        /// <summary>
        /// Exercises the scalar wire values for the new Layer and an existing digest algorithm.
        /// </summary>
        [Test]
        [Category("CTT-OU-Namespace-05")]
        public void BindingAssetEnumsMatchPeerBinary()
        {
            var context = new ServiceMessageContext(new ProbeTelemetry(), EncodeableFactory.Create());
            byte[] peer = [11, 0, 0, 0, 3, 0, 0, 0];
            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteEnumerated(null, EnumValue.From(OpenUsdAssetKindEnum.Layer));
                encoder.WriteEnumerated(null, EnumValue.From(OpenUsdDigestAlgorithmEnum.Sha512));
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(peer));
            }
            using var decoder = new BinaryDecoder(peer, context);
            Assert.That(decoder.ReadEnumerated(null).Value, Is.EqualTo((int)OpenUsdAssetKindEnum.Layer));
            Assert.That(decoder.ReadEnumerated(null).Value, Is.EqualTo((int)OpenUsdDigestAlgorithmEnum.Sha512));
            Assert.That(decoder.Position, Is.EqualTo(peer.Length));
        }

        /// <summary>
        /// Verifies the Scene structures' generated encoding identities and representative peer wire vectors.
        /// </summary>
        [TestCase(2, false)]
        [TestCase(4, true)]
        [Category("CTT-OUS-CompositionProvenance-04")]
        public void SceneVariantSelectionMatchesPeerBinaryAndJson(int sceneIndex, bool highDetail)
        {
            var layer = new UsdLayerOffsetDataType();
            var reference = new UsdReferenceSpecDataType();
            (string set, string variant) = ("lod", highDetail ? "hi" : "low");
            var value = new UsdVariantSelectionDataType { SetName = set, VariantName = variant };
            (IEncodeable Value, uint DataTypeId, uint BinaryId, uint XmlId)[] encodings =
            [
                (layer, 22, 162, 187), (reference, 23, 163, 188), (value, 24, 164, 189)
            ];
            foreach ((IEncodeable instance, uint dataTypeId, uint binaryId, uint xmlId) in encodings)
            {
                Assert.That(instance.TypeId, Is.EqualTo(new ExpandedNodeId(dataTypeId, k_sceneUri)));
                Assert.That(instance.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(binaryId, k_sceneUri)));
                Assert.That(instance.XmlEncodingId, Is.EqualTo(new ExpandedNodeId(xmlId, k_sceneUri)));
            }

            IEncodeableFactory factory = EncodeableFactory.Create();
            factory.Builder.AddEncodeableType(UsdVariantSelectionDataTypeActivator.Instance).Commit();
            var context = new ServiceMessageContext(new ProbeTelemetry(), factory);
            while (context.NamespaceUris.Count < sceneIndex)
            {
                context.NamespaceUris.Append("urn:probe:" + context.NamespaceUris.Count);
            }
            Assert.That(context.NamespaceUris.Append(k_sceneUri), Is.EqualTo(sceneIndex));

            byte[] peer = highDetail
                ? [1, (byte)sceneIndex, 164, 0, 1, 13, 0, 0, 0, 3, 0, 0, 0, 108, 111, 100, 2, 0, 0, 0, 104, 105]
                : [1, (byte)sceneIndex, 164, 0, 1, 14, 0, 0, 0, 3, 0, 0, 0, 108, 111, 100, 3, 0, 0, 0, 108, 111, 119];
            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(value));
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(peer));
            }
            using (var decoder = new BinaryDecoder(peer, context))
            {
                Assert.That(decoder.ReadExtensionObject(null).TryGetValue(out UsdVariantSelectionDataType? decoded),
                    Is.True);
                Assert.That((decoded!.SetName, decoded.VariantName), Is.EqualTo((set, variant)));
                Assert.That(decoder.Position, Is.EqualTo(peer.Length));
            }

            string json = highDetail ? """{"SetName":"lod","VariantName":"hi"}"""
                : """{"SetName":"lod","VariantName":"low"}""";
            using (var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact))
            {
                value.Encode(encoder);
                string output = encoder.CloseAndReturnText();
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(output), JsonNode.Parse(json)), Is.True, output);
            }
            using var jsonDecoder = new JsonDecoder(json, context);
            var decodedJson = new UsdVariantSelectionDataType();
            decodedJson.Decode(jsonDecoder);
            Assert.That((decodedJson.SetName, decodedJson.VariantName), Is.EqualTo((set, variant)));
        }

        private static SystemContext NewContext(bool cloudFirst)
        {
            var namespaces = new NamespaceTable();
            namespaces.Append("urn:probe:padding");
            foreach (string uri in cloudFirst ? new[] { k_cloudUri, k_sceneUri, k_bindingUri }
                : new[] { k_bindingUri, k_sceneUri, k_cloudUri })
            {
                namespaces.Append(uri);
            }
            return new SystemContext(new ProbeTelemetry()) { NamespaceUris = namespaces };
        }

        private static BaseObjectTypeState FindType(NodeStateCollection nodes, NodeId id)
        {
            return nodes.OfType<BaseObjectTypeState>().Single(state => state.NodeId == id);
        }

        private static NodeId Id(ISystemContext context, string uri, uint id)
        {
            return new(id, (ushort)context.NamespaceUris.GetIndex(uri));
        }

        private static QualifiedName Name(ISystemContext context, string uri, string name)
        {
            return new(name, (ushort)context.NamespaceUris.GetIndex(uri));
        }

        private static List<BaseInstanceState> Children(ISystemContext context, NodeState state)
        {
            var children = new List<BaseInstanceState>();
            state.GetChildren(context, children);
            return children;
        }

        private static BaseInstanceState Child(ISystemContext context, NodeState state, QualifiedName name)
        {
            return Children(context, state).Single(c => c.BrowseName == name);
        }

        private static BaseInstanceState CheckCollection(ISystemContext context, NodeState owner, string key, uint id)
        {
            BaseInstanceState collection = Child(context, owner, Name(context, k_bindingUri, key));
            Assert.That(collection.TypeDefinitionId, Is.EqualTo(Id(context, k_bindingUri, id)), key);
            Assert.That(collection.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.Organizes), key);
            var name = (PropertyState<string>)Child(context, collection, Name(context, k_cloudUri, "CollectionName"));
            Assert.That(name.Value, Is.EqualTo(key));
            Assert.That(Children(context, collection).Any(c => c.ReferenceTypeId == ReferenceTypeIds.Organizes),
                Is.False);
            return collection;
        }

        private static void CheckArguments(
            ISystemContext context,
            PropertyState<ArrayOf<Argument>> property,
            uint id,
            string name,
            (string Name, NodeId Type)[] expected)
        {
            Assert.That(property.NodeId, Is.EqualTo(Id(context, k_bindingUri, id)));
            Assert.That(property.BrowseName, Is.EqualTo(new QualifiedName(name)));
            Assert.That(property.DataType, Is.EqualTo(UaDataTypeIds.Argument));
            Assert.That(property.ValueRank, Is.EqualTo(ValueRanks.OneDimension));
            Argument[] arguments = property.Value.ToArray() ?? throw new InvalidDataException(name);
            Assert.That(arguments.Select(a => (a.Name, a.DataType)), Is.EqualTo(expected));
            Assert.That(arguments.Select(a => a.ValueRank), Is.All.EqualTo(ValueRanks.Scalar));
            Assert.That(arguments.Select(a => a.ArrayDimensions.Count), Is.All.EqualTo(0));
        }

        private static XElement ReadBinding()
        {
            return XElement.Load(
                Path.Combine(TestContext.CurrentContext.TestDirectory, "Models", "Opc.Ua.OpenUsd.NodeSet2.xml"));
        }

        private static string Attr(XElement node, XName name)
        {
            return (string?)node.Attribute(name) ?? throw new InvalidDataException($"Missing {name} on {node.Name}.");
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private const string k_cloudUri = "http://opcfoundation.org/UA/xRegistry/";
        private const string k_bindingUri = "http://opcfoundation.org/UA/OpenUSD/";
        private const string k_sceneUri = "http://opcfoundation.org/UA/OpenUSD/Scene/";
        private static readonly XNamespace s_nodes = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
    }
}
